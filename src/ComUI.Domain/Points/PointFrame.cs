using System;
using System.Collections.Generic;
using System.Threading;
using OpenTK.Mathematics;

namespace ComUI.Domain.Points;

/// <summary>
/// 点云帧（不可变）：SoA 槽位化 + float32 局部坐标 + double 锚点 Origin（蓝图 §3.2/§3.3）。
/// 构造内部化——只有 <see cref="ComUI.Domain.IO.FrameBuilder"/> 的 Build/Wrap 能造帧；
/// 冻结后任何路径不得变更数组内容（不可变纪律，§3.6）。
/// 快路径：Xyz/ColorRgb/Normals 直读属性；慢路径：GetBuffer&lt;T&gt;(slot) / GetScalar(name)。
/// </summary>
public sealed class PointFrame
{
    private static long _frameCounter;   // 全局单调：渲染桥判同帧跳过重传、命令历史判引用

    /// <summary>快路径槽位名：坐标。</summary>
    public const string XyzSlot = "xyz";

    /// <summary>快路径槽位名：颜色（0~255 byte×3）。</summary>
    public const string RgbSlot = "rgb";

    /// <summary>快路径槽位名：法线。</summary>
    public const string NormalSlot = "normal";

    private const int MaxNormalNeighbors = 64;   // 法线 PCA 邻域上限（同现 CloudNormals 契约）

    private readonly Dictionary<string, Array> _buffers;
    private readonly object _indexLock = new();
    private readonly object _normalsLock = new();
    private Dictionary<double, (SpatialIndex Index, long Tick)>? _indexCache;   // 每帧 ≤2 个分辨率（LRU）
    private long _indexTick;
    private float[]? _normalsCache;      // 单条目缓存

    /// <summary>帧 Id（全局单调递增，进程内唯一）。</summary>
    public long FrameId { get; }

    /// <summary>点数（上限 int.MaxValue；&gt;2³¹ 明确不支持）。空帧合法（算法须显式处理 Count=0）。</summary>
    public int Count { get; }

    /// <summary>槽位清单。</summary>
    public PointSchema Schema { get; }

    /// <summary>地理锚点（double 精度，Domain 本地类型——公共表面禁用 OpenTK，见 Origin3 注释）。
    /// 数据边界语义：IO 导出/算子交换/面板显示用 Origin + local；
    /// 不进渲染管线（渲染维持 float 局部坐标，§3.3）。</summary>
    public Origin3 Origin { get; }

    /// <summary>包围盒（构造时计算缓存；空帧=空盒约定 Min≥Max）。</summary>
    public Bounds3 Bounds { get; }

    /// <summary>坐标缓冲，SoA float[3·Count]（12B/点，恒有）。</summary>
    public float[] Xyz { get; }

    /// <summary>颜色缓冲，SoA byte[3·Count]（3B/点；schema 未声明 rgb 槽时为 null）。</summary>
    public byte[]? ColorRgb { get; }

    /// <summary>法线槽缓冲（SoA float[3·Count]；schema 未声明 normal 槽时为 null）。
    /// 注意与 <see cref="GetNormals"/> 的区别：本属性=帧携带的法线数据槽；GetNormals()=派生计算+缓存。</summary>
    public float[]? Normals { get; }

    /// <summary>内部构造：仅 FrameBuilder.Build / FrameBuilder.Wrap 调用。</summary>
    internal PointFrame(int count, PointSchema schema, Origin3 origin, float[] xyz,
        Dictionary<string, Array> buffers, Bounds3 bounds)
    {
        FrameId = Interlocked.Increment(ref _frameCounter);
        Count = count;
        Schema = schema;
        Origin = origin;
        Xyz = xyz;
        _buffers = buffers;
        Bounds = bounds;

        // 快路径槽接线（schema 已保证类别↔元素类型契约）
        ColorRgb = buffers.TryGetValue(RgbSlot, out var rgb) && rgb is byte[] b ? b : null;
        Normals = buffers.TryGetValue(NormalSlot, out var n) && n is float[] f ? f : null;
    }

    /// <summary>标量槽读取（外部标量：intensity/confidence 等；几何派生量不入槽不占内存）。未声明/非 float 槽返回 null。</summary>
    public float[]? GetScalar(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _buffers.TryGetValue(name, out var buf) && buf is float[] f ? f : null;
    }

    /// <summary>通用槽慢路径（未知槽随加随用）。槽未声明返回 null；元素类型与声明不符抛 InvalidOperationException。</summary>
    public T[]? GetBuffer<T>(string slot)
    {
        ArgumentNullException.ThrowIfNull(slot);
        if (!_buffers.TryGetValue(slot, out var buf)) return null;
        if (buf is not T[] typed)
            throw new InvalidOperationException(
                $"槽位 {slot} 元素类型为 {buf.GetType().GetElementType()?.Name ?? "?"}，与请求 {typeof(T).Name} 不符");
        return typed;
    }

    /// <summary>
    /// 空间索引（记忆化派生数据）：每帧最多缓存 2 个分辨率（LRU 淘汰）；同帧同分辨率返回同一实例。
    /// 帧不可变 ⇒ 索引构造后只读，多线程并发查询安全。
    /// </summary>
    public SpatialIndex GetSpatialIndex(double cell)
    {
        if (cell <= 0 || !double.IsFinite(cell))
            throw new ArgumentOutOfRangeException(nameof(cell), "体素边长须为正有限值");

        lock (_indexLock)
        {
            _indexCache ??= new Dictionary<double, (SpatialIndex, long)>();
            if (_indexCache.TryGetValue(cell, out var hit))
            {
                _indexCache[cell] = (hit.Index, ++_indexTick);
                return hit.Index;
            }

            var index = new SpatialIndex(Xyz, Count, cell);
            if (_indexCache.Count >= 2)
            {
                double evictKey = 0;
                long minTick = long.MaxValue;
                foreach (var kv in _indexCache)
                {
                    if (kv.Value.Tick < minTick)
                    {
                        minTick = kv.Value.Tick;
                        evictKey = kv.Key;
                    }
                }
                _indexCache.Remove(evictKey);
            }
            _indexCache[cell] = (index, ++_indexTick);
            return index;
        }
    }

    /// <summary>
    /// 法线（记忆化派生数据，单条目缓存）：schema 已带 normal 槽时直接返回该槽；否则按规范半径
    /// （包围盒对角/点数立方根×2，同现 CloudNormals 自动估算）做格网加速 PCA 估计并缓存。
    /// 朝向契约：翻转至 +Y 半球（平台 Y=高度轴，顶面朝上）；孤立点（邻域&lt;3）兜底 (0,1,0)。
    /// 同帧重复调用返回同一引用（不可变帧的安全红利）。
    /// </summary>
    public float[]? GetNormals()
    {
        if (Normals is not null) return Normals;          // 帧自带法线槽 → 直接用
        if (Count == 0) return Array.Empty<float>();
        lock (_normalsLock)
        {
            _normalsCache ??= ComputeNormals();
            return _normalsCache;
        }
    }

    // ==================== 法线估计（格网加速 PCA，同现 CloudNormals 语义） ====================

    /// <summary>估算法线邻域半径：包围盒对角 / 点数的立方根 ×2（平均间距的两倍量级）。</summary>
    private double EstimateNormalsRadius()
    {
        if (Count <= 0 || Bounds.IsEmpty) return 1e-6;
        var d = Bounds.Diagonal;
        double diag = Math.Sqrt(
            (double)d.X * d.X + (double)d.Y * d.Y + (double)d.Z * d.Z);
        return Math.Max(diag / Math.Max(Math.Cbrt(Count), 1) * 2.0, 1e-9);
    }

    private float[] ComputeNormals()
    {
        int count = Count;
        double radius = EstimateNormalsRadius();
        double r2 = radius * radius;
        var index = GetSpatialIndex(radius);
        var normals = new float[count * 3];
        var nb = new float[MaxNormalNeighbors * 3];   // 邻域坐标缓冲（复用，每点重填）
        var candidates = new List<int>(MaxNormalNeighbors + 1);

        for (int i = 0; i < count; i++)
        {
            double x = Xyz[i * 3], y = Xyz[i * 3 + 1], z = Xyz[i * 3 + 2];

            index.QueryRadius(new Vector3((float)x, (float)y, (float)z), (float)radius, candidates);
            int m = 0;   // 收集精确半径内邻域点（超集候选 → 精确过滤；上限 MaxNeighbors）
            for (int t = 0; t < candidates.Count && m < MaxNormalNeighbors; t++)
            {
                int j = candidates[t];
                if (j == i) continue;
                double ddx = Xyz[j * 3] - x, ddy = Xyz[j * 3 + 1] - y, ddz = Xyz[j * 3 + 2] - z;
                if (ddx * ddx + ddy * ddy + ddz * ddz > r2) continue;
                nb[m * 3] = Xyz[j * 3]; nb[m * 3 + 1] = Xyz[j * 3 + 1]; nb[m * 3 + 2] = Xyz[j * 3 + 2];
                m++;
            }
            candidates.Clear();

            if (m < 3)
            {
                normals[i * 3] = 0; normals[i * 3 + 1] = 1; normals[i * 3 + 2] = 0;   // 孤立点兜底朝上
                continue;
            }

            // 邻域质心
            double cx = 0, cy = 0, cz = 0;
            for (int t = 0; t < m; t++)
            {
                cx += nb[t * 3]; cy += nb[t * 3 + 1]; cz += nb[t * 3 + 2];
            }
            cx /= m; cy /= m; cz /= m;

            // 协方差 3×3（对称，只存上三角 6 项）
            double cxx = 0, cxy = 0, cxz = 0, cyy = 0, cyz = 0, czz = 0;
            for (int t = 0; t < m; t++)
            {
                double qx = nb[t * 3] - cx, qy = nb[t * 3 + 1] - cy, qz = nb[t * 3 + 2] - cz;
                cxx += qx * qx; cxy += qx * qy; cxz += qx * qz;
                cyy += qy * qy; cyz += qy * qz;
                czz += qz * qz;
            }

            var n = SmallestEigenvector3x3(cxx, cxy, cxz, cyy, cyz, czz);

            // 朝向契约：翻转至 +Y 半球（顶面朝上）
            if (n[1] < 0) { n[0] = -n[0]; n[1] = -n[1]; n[2] = -n[2]; }
            normals[i * 3] = (float)n[0];
            normals[i * 3 + 1] = (float)n[1];
            normals[i * 3 + 2] = (float)n[2];
        }
        return normals;
    }

    /// <summary>对称 3×3 协方差最小特征值对应的特征向量（解析式：特征多项式三实根 + adjugate 列方向）。
    /// 行主序 a = {{cxx, cxy, cxz}, {cxy, cyy, cyz}, {cxz, cyz, czz}}。</summary>
    private static double[] SmallestEigenvector3x3(
        double cxx, double cxy, double cxz, double cyy, double cyz, double czz)
    {
        double tr = cxx + cyy + czz;
        double q = tr / 3;
        double m00 = cxx - q, m11 = cyy - q, m22 = czz - q;
        double r2 = m00 * m00 + m11 * m11 + m22 * m22 + 2 * (cxy * cxy + cxz * cxz + cyz * cyz);
        if (r2 < 1e-24)
            return new double[] { 0, 1, 0 };   // 各向同性（退化）→ 朝上兜底
        double pFact = Math.Sqrt(r2 / 6);
        double invP = 1 / pFact;
        double b00 = invP * m00, b11 = invP * m11, b22 = invP * m22;
        double b01 = invP * cxy, b02 = invP * cxz, b12 = invP * cyz;
        double detB = b00 * (b11 * b22 - b12 * b12) - b01 * (b01 * b22 - b12 * b02) + b02 * (b01 * b12 - b11 * b02);
        double halfDetB = Math.Clamp(detB / 2, -1, 1);
        double angle = Math.Acos(halfDetB) / 3;
        // 三个特征值 = q + 2p·cos(angle + 2πk/3)，k=0,1,2；最小者 l1、最大者 l3
        double l1 = q + 2 * pFact * Math.Cos(angle + 2 * Math.PI / 3);   // 最小
        double l3 = q + 2 * pFact * Math.Cos(angle);                     // 最大
        double l2 = tr - l1 - l3;

        // 最小特征值对应特征向量 = (M − λ₂I)·(M − λ₃I) 的任一列（该矩阵秩 1，列方向即特征向量）
        double A = cxx - l2, B = cxy, C = cxz;
        double D = cxy, E = cyy - l2, F = cyz;
        double G = cxz, H = cyz, I = czz - l2;
        double B2 = cxx - l3, C2 = cxy, D2 = cxz, E2 = cyy - l3, F2 = cyz, G2 = cxz, H2 = cyz, I2 = czz - l3;

        double col0x = A * B2 + B * D2 + C * G2, col0y = D * B2 + E * D2 + F * G2, col0z = G * B2 + H * D2 + I * G2;
        double col1x = A * C2 + B * E2 + C * H2, col1y = D * C2 + E * E2 + F * H2, col1z = G * C2 + H * E2 + I * H2;
        double col2x = A * C2 + B * F2 + C * I2, col2y = D * C2 + E * F2 + F * I2, col2z = G * C2 + H * F2 + I * I2;

        // 取模最大的列（数值稳定）
        double n0 = col0x * col0x + col0y * col0y + col0z * col0z;
        double n1 = col1x * col1x + col1y * col1y + col1z * col1z;
        double n2 = col2x * col2x + col2y * col2y + col2z * col2z;
        double[] col;
        if (n0 >= n1 && n0 >= n2) col = new[] { col0x, col0y, col0z };
        else if (n1 >= n2) col = new[] { col1x, col1y, col1z };
        else col = new[] { col2x, col2y, col2z };

        double len = Math.Sqrt(col[0] * col[0] + col[1] * col[1] + col[2] * col[2]);
        if (len < 1e-12)
            return new double[] { 0, 1, 0 };   // 退化兜底
        return new double[] { col[0] / len, col[1] / len, col[2] / len };
    }
}
