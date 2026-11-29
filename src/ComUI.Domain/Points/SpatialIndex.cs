using System;
using System.Collections.Generic;
using OpenTK.Mathematics;

namespace ComUI.Domain.Points;

/// <summary>
/// 体素哈希空间索引（每帧按分辨率缓存，由 <see cref="PointFrame.GetSpatialIndex"/> 构造）。
/// 体素哈希 = Dictionary&lt;VoxelKey, Bucket&gt;：桶内存精确体素坐标 + 点索引表；int 键哈希碰撞时
/// 以坐标精确匹配区分同键体素（碰撞链），查询结果不受碰撞影响。
/// </summary>
/// <remarks>
/// 线程安全：帧不可变，本索引构造后只读——多线程并发查询安全（内部结构构造完成后无写入）。
/// 语义约定（蓝图 §3.2）：
/// <list type="bullet">
/// <item><see cref="QueryRadiusCount"/>：精确计数（双重精度距离过滤），零分配——SOR 主用例。</item>
/// <item><see cref="QueryRadius"/>：格网超集——候选可能超出半径，调用方须按精确距离后过滤；缓冲复用零分配。</item>
/// <item><see cref="QueryKnn"/>：扩环搜索 = 精确 kNN（结果按距离升序，至多 k 个）。</item>
/// </list>
/// </remarks>
public sealed class SpatialIndex
{
    private readonly float[] _xyz;      // 引用帧的 Xyz 缓冲（帧不可变 → 只读安全，零拷贝）
    private readonly int _count;
    private readonly double _cell;      // 体素边长
    private readonly Dictionary<int, Bucket> _buckets;
    private readonly int _minVx, _maxVx, _minVy, _maxVy, _minVz, _maxVz;   // 建库体素范围（kNN 穷尽判定用）

    private sealed class Bucket
    {
        public readonly int Vx;
        public readonly int Vy;
        public readonly int Vz;
        public readonly List<int> Indices = new();
        public Bucket? Next;   // 同 int 键上不同体素的碰撞链

        public Bucket(int vx, int vy, int vz)
        {
            Vx = vx; Vy = vy; Vz = vz;
        }
    }

    /// <summary>由 Frame 内部构造（点坐标取自 xyz 前三倍 count 个分量）。</summary>
    internal SpatialIndex(float[] xyz, int count, double cell)
    {
        ArgumentNullException.ThrowIfNull(xyz);
        if (xyz.Length < count * 3)
            throw new ArgumentException($"xyz 长度 {xyz.Length} 不足以承载 {count} 个点", nameof(xyz));
        if (cell <= 0 || !double.IsFinite(cell))
            throw new ArgumentOutOfRangeException(nameof(cell), "体素边长须为正有限值");

        _xyz = xyz;
        _count = count;
        _cell = cell;
        _buckets = new Dictionary<int, Bucket>(Math.Max(16, count / 2));
        _minVx = _minVy = _minVz = int.MaxValue;
        _maxVx = _maxVy = _maxVz = int.MinValue;

        for (int i = 0; i < count; i++)
        {
            int vx = VoxelIndex(xyz[i * 3]);
            int vy = VoxelIndex(xyz[i * 3 + 1]);
            int vz = VoxelIndex(xyz[i * 3 + 2]);
            var b = FindOrAddBucket(vx, vy, vz);
            b.Indices.Add(i);
            if (vx < _minVx) _minVx = vx;
            if (vx > _maxVx) _maxVx = vx;
            if (vy < _minVy) _minVy = vy;
            if (vy > _maxVy) _maxVy = vy;
            if (vz < _minVz) _minVz = vz;
            if (vz > _maxVz) _maxVz = vz;
        }
    }

    /// <summary>点所在体素的哈希键（碰撞由桶坐标精确匹配消解，本值仅作散列用途）。</summary>
    public int VoxelKey(Vector3 p)
        => Hash(VoxelIndex(p.X), VoxelIndex(p.Y), VoxelIndex(p.Z));

    /// <summary>
    /// 半径内点数（精确计数：对候选做双重精度平方距离过滤）。纯计数零分配——SOR 百万点主用例。
    /// </summary>
    public int QueryRadiusCount(Vector3 center, float r)
    {
        if (_count == 0 || r < 0 || !float.IsFinite(r)) return 0;
        double r2 = (double)r * r;
        int total = 0;

        foreach (var b in CandidatesRange(center, r))
        {
            var idx = b.Indices;
            for (int t = 0; t < idx.Count; t++)
            {
                int i = idx[t];
                double dx = (double)_xyz[i * 3] - center.X;
                double dy = (double)_xyz[i * 3 + 1] - center.Y;
                double dz = (double)_xyz[i * 3 + 2] - center.Z;
                if (dx * dx + dy * dy + dz * dz <= r2) total++;
            }
        }
        return total;
    }

    /// <summary>
    /// 半径邻域候选（格网超集语义）：候选点可能超出半径 r，<b>调用方须按精确距离过滤</b>。
    /// 结果写入复用缓冲 <paramref name="into"/>（先 Clear）——调用侧零分配。
    /// </summary>
    public void QueryRadius(Vector3 center, float r, List<int> into)
    {
        ArgumentNullException.ThrowIfNull(into);
        into.Clear();
        if (_count == 0 || r < 0 || !float.IsFinite(r)) return;

        foreach (var b in CandidatesRange(center, r))
            into.AddRange(b.Indices);
    }

    /// <summary>
    /// 精确 kNN（扩环搜索）：从中心体素起按切比雪夫距离逐环外扩，直到「已找满 k 个且当前环距
    /// 大于第 k 近距离」或穷尽所有体素，再对候选做精确距离排序——结果即精确 kNN。
    /// 结果写入 <paramref name="into"/>（先 Clear），按距离升序排列，至多 k 个索引。
    /// </summary>
    public void QueryKnn(Vector3 center, int k, List<int> into)
    {
        ArgumentNullException.ThrowIfNull(into);
        into.Clear();
        if (k <= 0 || _count == 0) return;
        if (k > _count) k = _count;

        // 环外扩：切比雪夫距离 ring 的体素壳。终止条件保证精确性：
        // 未被环 R 覆盖的点必有距离 ≥ R·cell（体素偏移 ≤ 1+⌊d/cell⌋），故 R·cell > 第 k 近距离后无更近点。
        var candidates = new List<int>();
        var distances = new List<double>(_count < 64 ? _count : 64);
        double kthBest = double.MaxValue;
        int ring = 0;
        int cvx = VoxelIndex(center.X), cvy = VoxelIndex(center.Y), cvz = VoxelIndex(center.Z);

        while (true)
        {
            CollectRing(cvx, cvy, cvz, ring, candidates);

            // 重算候选精确距离（候选无重复：每点恰属一个桶，环壳不重访）
            distances.Clear();
            for (int t = 0; t < candidates.Count; t++)
            {
                int i = candidates[t];
                double dx = (double)_xyz[i * 3] - center.X;
                double dy = (double)_xyz[i * 3 + 1] - center.Y;
                double dz = (double)_xyz[i * 3 + 2] - center.Z;
                distances.Add(dx * dx + dy * dy + dz * dz);
            }
            if (distances.Count >= k)
            {
                distances.Sort();
                kthBest = distances[k - 1];
            }

            bool exhausted = ring > MaxRingFrom(cvx, cvy, cvz);
            if (exhausted || (distances.Count >= k && ring * _cell > Math.Sqrt(kthBest))) break;
            ring++;
        }

        // 最终排序取前 k（距离升序）
        var pairs = new List<(int Idx, double D2)>(candidates.Count);
        for (int t = 0; t < candidates.Count; t++)
        {
            int i = candidates[t];
            double dx = (double)_xyz[i * 3] - center.X;
            double dy = (double)_xyz[i * 3 + 1] - center.Y;
            double dz = (double)_xyz[i * 3 + 2] - center.Z;
            pairs.Add((i, dx * dx + dy * dy + dz * dz));
        }
        pairs.Sort((a, b) => a.D2.CompareTo(b.D2));
        int take = Math.Min(k, pairs.Count);
        for (int t = 0; t < take; t++) into.Add(pairs[t].Idx);
    }

    // ==================== 内部 ====================

    /// <summary>半径查询的候选桶序列：体素范围遍历；范围体积过大时退化为全桶扫描（防止空旷大半径 O(体积) 爆炸）。</summary>
    private IEnumerable<Bucket> CandidatesRange(Vector3 center, float r)
    {
        int minx = VoxelIndex(center.X - r), maxx = VoxelIndex(center.X + r);
        int miny = VoxelIndex(center.Y - r), maxy = VoxelIndex(center.Y + r);
        int minz = VoxelIndex(center.Z - r), maxz = VoxelIndex(center.Z + r);

        // (max−min+1) 以 double 计算：极端半径下 int 直接相乘会溢出
        double volume = ((double)maxx - minx + 1) * ((double)maxy - miny + 1) * ((double)maxz - minz + 1);
        if (volume > (double)_buckets.Count * 4.0 + 8.0)
        {
            foreach (var kv in _buckets)
            {
                for (var b = kv.Value; b is not null; b = b.Next) yield return b;
            }
            yield break;
        }

        for (int vz = minz; vz <= maxz; vz++)
            for (int vy = miny; vy <= maxy; vy++)
                for (int vx = minx; vx <= maxx; vx++)
                {
                    var b = FindBucket(vx, vy, vz);
                    if (b is not null) yield return b;
                }
    }

    /// <summary>收集切比雪夫距离恰为 ring 的体素壳内的全部点索引（追加到 into；不重访内环 → 候选无重复）。</summary>
    private void CollectRing(int cvx, int cvy, int cvz, int ring, List<int> into)
    {
        if (ring == 0)
        {
            var b = FindBucket(cvx, cvy, cvz);
            if (b is not null) into.AddRange(b.Indices);
            return;
        }
        for (int dz = -ring; dz <= ring; dz++)
            for (int dy = -ring; dy <= ring; dy++)
                for (int dx = -ring; dx <= ring; dx++)
                {
                    // 只取壳：切比雪夫距离恰为 ring（max(|dx|,|dy|,|dz|)==ring）
                    if (dx != ring && dx != -ring && dy != ring && dy != -ring && dz != ring && dz != -ring) continue;
                    var b = FindBucket(cvx + dx, cvy + dy, cvz + dz);
                    if (b is not null) into.AddRange(b.Indices);
                }
    }

    /// <summary>中心体素到建库体素范围的最大切比雪夫距离（环数超过即已穷尽所有点；空索引返回 0）。</summary>
    private int MaxRingFrom(int cvx, int cvy, int cvz)
    {
        if (_buckets.Count == 0) return 0;
        int dx = Math.Max(cvx - _minVx, _maxVx - cvx);
        int dy = Math.Max(cvy - _minVy, _maxVy - cvy);
        int dz = Math.Max(cvz - _minVz, _maxVz - cvz);
        return Math.Max(dx, Math.Max(dy, dz));
    }

    private Bucket? FindBucket(int vx, int vy, int vz)
    {
        var key = Hash(vx, vy, vz);
        if (!_buckets.TryGetValue(key, out var b)) return null;
        for (; b is not null; b = b.Next)
        {
            if (b.Vx == vx && b.Vy == vy && b.Vz == vz) return b;
        }
        return null;
    }

    private Bucket FindOrAddBucket(int vx, int vy, int vz)
    {
        var key = Hash(vx, vy, vz);
        if (_buckets.TryGetValue(key, out var head))
        {
            for (var b = head; b is not null; b = b.Next)
            {
                if (b.Vx == vx && b.Vy == vy && b.Vz == vz) return b;
            }
            var nb = new Bucket(vx, vy, vz) { Next = head };
            _buckets[key] = nb;
            return nb;
        }
        var fresh = new Bucket(vx, vy, vz);
        _buckets.Add(key, fresh);
        return fresh;
    }

    /// <summary>坐标 → 体素索引（⌊coord/cell⌋，钳制到 int 范围防溢出）。</summary>
    private int VoxelIndex(double coord)
    {
        double v = Math.Floor(coord / _cell);
        if (v <= int.MinValue) return int.MinValue;
        if (v >= int.MaxValue) return int.MaxValue;
        return (int)v;
    }

    private static int Hash(int x, int y, int z)
    {
        unchecked
        {
            // 空间散列常用质数混合（碰撞由桶坐标精确匹配消解）
            return (int)((uint)x * 73856093u ^ (uint)y * 19349663u ^ (uint)z * 83492791u);
        }
    }
}
