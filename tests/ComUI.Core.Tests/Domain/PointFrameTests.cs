using ComUI.Domain.IO;
using ComUI.Domain.Points;
using Xunit;

namespace ComUI.Core.Tests;

/// <summary>
/// Domain·PointSchema/PointFrame 语义：Has 兼容判定、Build 后数组引用语义（同帧两次取=同引用）、
/// 空间索引每帧 ≤2 分辨率 LRU、法线单条目缓存与 +Y 朝向契约、空帧合法（§3.6）。
/// </summary>
public class PointFrameTests
{
    private static PointFrame FrameOf(params float[] xyzFlat)
    {
        var b = FrameBuilder.Create(xyzFlat.Length / 3, PointSchema.Xyz);
        b.SetXyz(xyzFlat);
        return b.Build();
    }

    // ==================== PointSchema ====================

    [Fact]
    public void Schema_Has_MinimalXyz()
    {
        var s = PointSchema.Xyz;
        Assert.True(s.Has("xyz"));
        Assert.False(s.Has("rgb"));
        Assert.False(s.Has("normal"));
        Assert.False(s.Has(""));
        Assert.Single(s.Slots);
        Assert.Equal(PointSlotKind.Xyz, s.Slots[0].Kind);
        Assert.Equal(typeof(float), s.Slots[0].ElementType);
        Assert.Equal(3, s.Slots[0].Components);
    }

    [Fact]
    public void Schema_Has_MultiSlot_AndRejectsDuplicatesAndKindMismatch()
    {
        var s = new PointSchema(
            new PointSlot("xyz", PointSlotKind.Xyz, 3, typeof(float)),
            new PointSlot("rgb", PointSlotKind.ColorRgb, 3, typeof(byte)),
            new PointSlot("intensity", PointSlotKind.Scalar, 1, typeof(float)));
        Assert.True(s.Has("xyz"));
        Assert.True(s.Has("rgb"));
        Assert.True(s.Has("intensity"));
        Assert.False(s.Has("normal"));

        Assert.Throws<ArgumentException>(() => new PointSchema(
            new PointSlot("xyz", PointSlotKind.Xyz, 3, typeof(float)),
            new PointSlot("xyz", PointSlotKind.Xyz, 3, typeof(float))));

        // 类别↔元素类型契约：ColorRgb 必须 byte
        Assert.Throws<ArgumentException>(() => new PointSchema(
            new PointSlot("rgb", PointSlotKind.ColorRgb, 3, typeof(float))));
    }

    // ==================== 帧引用语义 ====================

    [Fact]
    public void Frame_BuiltArrays_AreStableReferences()
    {
        var xyz = new float[] { 0, 0, 0, 1, 2, 3 };
        var rgb = new byte[] { 255, 0, 0, 0, 255, 0 };
        var b = FrameBuilder.Create(2, new PointSchema(
            new PointSlot("xyz", PointSlotKind.Xyz, 3, typeof(float)),
            new PointSlot("rgb", PointSlotKind.ColorRgb, 3, typeof(byte)),
            new PointSlot("intensity", PointSlotKind.Scalar, 1, typeof(float))));
        b.SetXyz(xyz);
        b.SetSlot<byte>("rgb", rgb);
        b.SetSlot<float>("intensity", new float[] { 0.5f, 0.25f });
        var f = b.Build();

        // 同帧两次取 = 同引用（快路径直读 + 慢路径均稳定）
        Assert.Same(f.Xyz, f.Xyz);
        Assert.Same(f.ColorRgb, f.ColorRgb);
        Assert.Same(f.GetBuffer<float>("xyz"), f.Xyz);
        Assert.Same(f.GetBuffer<byte>("rgb"), f.ColorRgb);
        Assert.Same(f.GetScalar("intensity"), f.GetScalar("intensity"));

        // Build 拷贝路径：构造后改源数组不影响帧（冻结语义）
        xyz[0] = 999f;
        rgb[0] = 7;
        Assert.Equal(0f, f.Xyz[0]);
        Assert.Equal((byte)255, f.ColorRgb![0]);

        // FrameId 全局单调
        var f2 = FrameOf(9, 9, 9);
        Assert.True(f2.FrameId > f.FrameId);

        // 未声明槽位 → GetBuffer 返回 null；已声明但类型不符 → 抛
        Assert.Null(f.GetBuffer<float>("nope"));
        Assert.Null(f.GetScalar("normal"));
        Assert.Throws<InvalidOperationException>(() => f.GetBuffer<float>("rgb"));
        Assert.Throws<InvalidOperationException>(() => f.GetBuffer<byte>("xyz"));
    }

    [Fact]
    public void Frame_Empty_IsLegal_WithEmptyBoxConvention()
    {
        var b = FrameBuilder.Create(0, PointSchema.Xyz);
        b.SetXyz(Array.Empty<float>());
        var f = b.Build();
        Assert.Equal(0, f.Count);
        Assert.True(f.Bounds.IsEmpty);
        Assert.Empty(f.Xyz);
        Assert.Empty(f.GetNormals()!);
        Assert.Equal(0, f.GetSpatialIndex(1.0).QueryRadiusCount(new OpenTK.Mathematics.Vector3(0, 0, 0), 10f));
    }

    // ==================== 空间索引 LRU ====================

    [Fact]
    public void Frame_GetSpatialIndex_LruKeepsAtMostTwo()
    {
        var f = FrameOf(0, 0, 0, 1, 0, 0, 2, 0, 0);
        var a = f.GetSpatialIndex(1.0);
        var b = f.GetSpatialIndex(2.0);
        Assert.Same(a, f.GetSpatialIndex(1.0));   // 命中缓存 → a 刷新为最近使用

        var c = f.GetSpatialIndex(3.0);           // 第 3 个分辨率 → 淘汰 LRU（b：最久未用）
        Assert.NotSame(a, c);
        Assert.NotSame(b, c);
        Assert.Same(a, f.GetSpatialIndex(1.0));   // a 仍在缓存（刚被用过——杀 FIFO 朴素实现：FIFO 会淘汰 a）
        Assert.NotSame(b, f.GetSpatialIndex(2.0));   // b 已被淘汰 → 重建（新实例）

        Assert.Throws<ArgumentOutOfRangeException>(() => f.GetSpatialIndex(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => f.GetSpatialIndex(-1.0));
    }

    // ==================== 法线（记忆化派生数据） ====================

    [Fact]
    public void Frame_GetNormals_Cached_PlaneFacesUpY()
    {
        // 5×5 水平网格（y=0）：平面拟合 → 法线 ±Y，朝向契约翻至 +Y（顶面朝上）
        var flat = new List<float>();
        for (int x = 0; x < 5; x++)
            for (int z = 0; z < 5; z++)
                flat.AddRange(new float[] { x, 0f, z });
        var f = FrameOf(flat.ToArray());

        var n1 = f.GetNormals();
        Assert.NotNull(n1);
        Assert.Same(n1, f.GetNormals());   // 单条目缓存：同引用

        for (int i = 0; i < f.Count; i++)
        {
            float ny = n1[i * 3 + 1];
            Assert.True(ny > 0.99f, $"点 {i} 法线未朝 +Y：ny={ny}");
            double len = Math.Sqrt(n1[i * 3] * n1[i * 3] + ny * ny + n1[i * 3 + 2] * n1[i * 3 + 2]);
            Assert.True(Math.Abs(len - 1.0) < 1e-5, $"点 {i} 法线未归一：|n|={len}");
        }
    }

    [Fact]
    public void Frame_GetNormals_SlotTakesPrecedence_OverComputation()
    {
        var schemaNormals = new PointSchema(
            new PointSlot("xyz", PointSlotKind.Xyz, 3, typeof(float)),
            new PointSlot("normal", PointSlotKind.Normal, 3, typeof(float)));
        var b = FrameBuilder.Create(1, schemaNormals);
        b.SetXyz(new float[] { 0, 0, 0 });
        b.SetSlot<float>("normal", new float[] { 1, 0, 0 });
        var f = b.Build();

        Assert.Same(f.Normals, f.GetNormals());   // 帧自带法线槽 → 直接返回，不做估计
        Assert.Equal(new[] { 1f, 0f, 0f }, f.GetNormals()![..3]);
    }
}
