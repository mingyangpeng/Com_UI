using ComUI.Domain.IO;
using ComUI.Domain.Points;
using OpenTK.Mathematics;
using Xunit;

namespace ComUI.Core.Tests;

/// <summary>
/// Domain·SpatialIndex 语义阴性验证：QueryRadiusCount 精确计数（含 r 边界点）、QueryRadius 格网超集+
/// 调用方过滤、QueryKnn 扩环=精确 kNN（含杀朴素"找满即停/只搜邻环"实现的陷阱数据）。
/// 所有结果与暴力扫描对拍。
/// </summary>
public class SpatialIndexTests
{
    private static PointFrame FrameOf(params float[] xyzFlat)
    {
        var b = FrameBuilder.Create(xyzFlat.Length / 3, PointSchema.Xyz);
        b.SetXyz(xyzFlat);
        return b.Build();
    }

    /// <summary>暴力半径扫描（精确基准）。</summary>
    private static List<int> BruteRadius(float[] xyz, Vector3 c, float r)
    {
        var result = new List<int>();
        double r2 = (double)r * r;
        for (int i = 0; i < xyz.Length / 3; i++)
        {
            double dx = xyz[i * 3] - c.X, dy = xyz[i * 3 + 1] - c.Y, dz = xyz[i * 3 + 2] - c.Z;
            if (dx * dx + dy * dy + dz * dz <= r2) result.Add(i);
        }
        return result;
    }

    /// <summary>暴力 kNN（精确基准，距离升序取前 k）。</summary>
    private static List<int> BruteKnn(float[] xyz, Vector3 c, int k)
    {
        var pairs = new List<(int Idx, double D2)>();
        for (int i = 0; i < xyz.Length / 3; i++)
        {
            double dx = xyz[i * 3] - c.X, dy = xyz[i * 3 + 1] - c.Y, dz = xyz[i * 3 + 2] - c.Z;
            pairs.Add((i, dx * dx + dy * dy + dz * dz));
        }
        pairs.Sort((a, b) => a.D2.CompareTo(b.D2));
        return pairs.Take(k).Select(p => p.Idx).ToList();
    }

    // ==================== QueryRadiusCount（精确性） ====================

    [Fact]
    public void QueryRadiusCount_MatchesBruteForce_InclusiveBoundary()
    {
        // 3×3×3 网格（27 点，间距 1）：r=1 含边界点（距离恰为 1 的 6 个轴邻点必须计入）
        var flat = new List<float>();
        for (int x = 0; x <= 2; x++)
            for (int y = 0; y <= 2; y++)
                for (int z = 0; z <= 2; z++)
                    flat.AddRange(new float[] { x, y, z });
        var frame = FrameOf(flat.ToArray());
        var index = frame.GetSpatialIndex(1.0);
        var center = new Vector3(1f, 1f, 1f);

        foreach (var r in new[] { 0.999f, 1.0f, 1.5f, 2.0f, 3.0f })
        {
            int counted = index.QueryRadiusCount(center, r);
            int brute = BruteRadius(frame.Xyz, center, r).Count;
            Assert.Equal(brute, counted);
        }

        // 边界语义显式断言：r=1.0 时 27 点中距中心 ≤1 的恰 7 个（自身+6 轴邻点）；略小于 r → 只剩自身
        Assert.Equal(7, index.QueryRadiusCount(center, 1.0f));
        Assert.Equal(1, index.QueryRadiusCount(center, 0.999999f));

        // 线性两点回归：距离恰为 r 的点计入
        var line = FrameOf(0, 0, 0, 1, 0, 0, 2, 0, 0);
        var li = line.GetSpatialIndex(1.0);
        Assert.Equal(3, li.QueryRadiusCount(new Vector3(0, 0, 0), 2.0f));
        Assert.Equal(2, li.QueryRadiusCount(new Vector3(0, 0, 0), 1.999f));
        Assert.Equal(0, li.QueryRadiusCount(new Vector3(100, 100, 100), 1.0f));
    }

    // ==================== QueryRadius（超集语义 + 调用方过滤） ====================

    [Fact]
    public void QueryRadius_Superset_ThenExactFilter_MatchesBruteForce()
    {
        var flat = new List<float>();
        var rnd = new Random(20261122);
        for (int i = 0; i < 200; i++)
            flat.AddRange(new float[] { (float)(rnd.NextDouble() * 10), (float)(rnd.NextDouble() * 10), (float)(rnd.NextDouble() * 10) });
        var frame = FrameOf(flat.ToArray());
        var index = frame.GetSpatialIndex(1.0);

        var center = new Vector3(5f, 5f, 5f);
        const float r = 2.5f;
        var candidates = new List<int>();
        index.QueryRadius(center, r, candidates);

        var brute = BruteRadius(frame.Xyz, center, r);

        // 超集：候选必须包含全部精确命中（格网语义——允许超集，不允许漏）
        foreach (var i in brute)
            Assert.Contains(i, candidates);

        // 调用方精确距离过滤后 == 暴力基准
        double r2 = (double)r * r;
        var filtered = candidates
            .Where(i =>
            {
                double dx = frame.Xyz[i * 3] - center.X, dy = frame.Xyz[i * 3 + 1] - center.Y, dz = frame.Xyz[i * 3 + 2] - center.Z;
                return dx * dx + dy * dy + dz * dz <= r2;
            })
            .OrderBy(i => i).ToList();
        Assert.Equal(brute.OrderBy(i => i).ToList(), filtered);

        // 复用缓冲：第二次调用先 Clear（不叠加）。超集候选允许超出 r（格网语义），但
        // 必须落在查询盒的体素邻域内（|Δ|≤r+cell）；按精确距离过滤后 == 暴力基准。
        index.QueryRadius(center, 0.1f, candidates);
        double bound2 = (0.1 + 1.0) * (0.1 + 1.0) * 3.0 + 1e-6;   // (r+cell)² × 3 轴
        Assert.All(candidates, i =>
        {
            double dx = frame.Xyz[i * 3] - center.X, dy = frame.Xyz[i * 3 + 1] - center.Y, dz = frame.Xyz[i * 3 + 2] - center.Z;
            Assert.True(dx * dx + dy * dy + dz * dz <= bound2);
        });
        var filteredNear = candidates
            .Where(i =>
            {
                double dx = frame.Xyz[i * 3] - center.X, dy = frame.Xyz[i * 3 + 1] - center.Y, dz = frame.Xyz[i * 3 + 2] - center.Z;
                return dx * dx + dy * dy + dz * dz <= 0.1 * 0.1;
            })
            .OrderBy(i => i).ToList();
        Assert.Equal(BruteRadius(frame.Xyz, center, 0.1f).OrderBy(i => i).ToList(), filteredNear);
    }

    // ==================== QueryKnn（扩环 = 精确 kNN，阴性验证） ====================

    [Fact]
    public void QueryKnn_RingTrap_KillsNaiveFoundKEarlyStop()
    {
        // 陷阱数据（阴性验证）：中心 (0.99,0.5,0.5) 紧贴体素边界、cell=1。
        // 真 kNN 第 4 近 = T（d≈1.02）在切比雪夫环 2 体素 (2,0,0)；而环 1 内已有 6 个候选
        // （A,B,C + 3 个 d≈1.1~1.22 的干扰点）。朴素实现「找满 k 即停」会返回 A,B,C,D3 —— 被 T 杀掉。
        float[] xyz =
        {
            0.9f, 0.5f, 0.5f,    // A  d≈0.09
            0.7f, 0.5f, 0.5f,    // B  d≈0.29
            0.3f, 0.5f, 0.5f,    // C  d≈0.69
            2.01f, 0.5f, 0.5f,   // T  d≈1.02   ← 真第 4 近，环 2
            1.99f, 1.0f, 1.0f,   // D1 d≈1.2247 环 1
            1.99f, 0.0f, 1.0f,   // D2 d≈1.2247 环 1
            0.99f, 1.6f, 0.5f,   // D3 d≈1.10   环 1
        };
        var frame = FrameOf(xyz);
        var index = frame.GetSpatialIndex(1.0);
        var center = new Vector3(0.99f, 0.5f, 0.5f);

        var knn = new List<int>();
        index.QueryKnn(center, 4, knn);

        var brute = BruteKnn(frame.Xyz, center, 4);   // [A,B,C,T]
        Assert.Equal(brute, knn);                     // 距离升序一致
        Assert.Contains(3, knn);                      // T（索引 3）必须在结果里
        Assert.DoesNotContain(4, knn);                // D1 不得混入
        Assert.DoesNotContain(5, knn);                // D2 不得混入
        Assert.DoesNotContain(6, knn);                // D3 不得混入
    }

    [Fact]
    public void QueryKnn_MatchesBruteForce_OnScatteredCloud()
    {
        var flat = new List<float>();
        var rnd = new Random(42);
        for (int i = 0; i < 120; i++)
            flat.AddRange(new float[] { (float)(rnd.NextDouble() * 20 - 10), (float)(rnd.NextDouble() * 20 - 10), (float)(rnd.NextDouble() * 20 - 10) });
        var frame = FrameOf(flat.ToArray());
        var index = frame.GetSpatialIndex(2.0);

        foreach (var (center, k) in new[]
        {
            (new Vector3(0f, 0f, 0f), 5),
            (new Vector3(-9.5f, 9.5f, 0.1f), 8),
            (new Vector3(5f, 5f, 5f), 120),      // k = 全部点数（穷尽路径）
            (new Vector3(5f, 5f, 5f), 200),      // k > 点数（截断到全部）
        })
        {
            var knn = new List<int>();
            index.QueryKnn(center, k, knn);
            Assert.Equal(BruteKnn(frame.Xyz, center, Math.Min(k, 120)), knn);
        }

        // k≤0 → 空结果
        var empty = new List<int> { 1, 2, 3 };
        index.QueryKnn(new Vector3(0, 0, 0), 0, empty);
        Assert.Empty(empty);
    }
}
