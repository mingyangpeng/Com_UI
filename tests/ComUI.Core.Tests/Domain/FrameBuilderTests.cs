using ComUI.Domain.IO;
using ComUI.Domain.Points;
using OpenTK.Mathematics;
using Xunit;

namespace ComUI.Core.Tests;

/// <summary>
/// Domain·FrameBuilder/Bounds3 语义：Build 前置校验（Xyz 未设/schema 槽位缺失抛）、Wrap 零拷贝契约
/// （引用直传+元素类型/长度校验）、Bounds3 空盒约定与 Union/Contains。
/// </summary>
public class FrameBuilderTests
{
    [Fact]
    public void Build_MissingSchemaSlot_Throws()
    {
        var schema = new PointSchema(
            new PointSlot("xyz", PointSlotKind.Xyz, 3, typeof(float)),
            new PointSlot("rgb", PointSlotKind.ColorRgb, 3, typeof(byte)));
        var b = FrameBuilder.Create(2, schema);
        b.SetXyz(new float[6]);
        Assert.Throws<InvalidOperationException>(() => b.Build());   // rgb 槽缺失
    }

    [Fact]
    public void Build_XyzNotSet_Throws_AndSetSlotValidates()
    {
        var b = FrameBuilder.Create(1, PointSchema.Xyz);
        Assert.Throws<InvalidOperationException>(() => b.Build());   // Xyz 未设

        var b2 = FrameBuilder.Create(2, PointSchema.Xyz);
        Assert.Throws<ArgumentException>(() => b2.SetXyz(new float[3]));              // 长度不符
        Assert.Throws<ArgumentException>(() => b2.SetXyz(new float[9]));
        Assert.Throws<ArgumentException>(() => b2.SetSlot<byte>("xyz", new byte[6])); // 类型不符
        Assert.Throws<ArgumentException>(() => b2.SetSlot<float>("nope", new float[2]));   // 未声明槽
        Assert.Throws<ArgumentException>(() => b2.SetSlot<float>("xyz", new float[4]));    // 槽位长度不符
    }

    [Fact]
    public void Wrap_ZeroCopy_ReferenceContract()
    {
        var xyz = new float[] { 0, 0, 0, 1, 2, 3 };
        var rgb = new byte[] { 9, 8, 7, 6, 5, 4 };
        var intensity = new float[] { 0.1f, 0.2f };
        var schema = new PointSchema(
            new PointSlot("xyz", PointSlotKind.Xyz, 3, typeof(float)),
            new PointSlot("rgb", PointSlotKind.ColorRgb, 3, typeof(byte)),
            new PointSlot("intensity", PointSlotKind.Scalar, 1, typeof(float)));
        var origin = new Origin3(1e5, 2e5, 3e5);   // Origin3=Domain 本地锚点（公共面禁 OpenTK，主线程排雷）；record struct 值语义

        var f = FrameBuilder.Wrap(2, schema, xyz, new Dictionary<string, Array>
        {
            ["rgb"] = rgb,
            ["intensity"] = intensity,
        }, origin);

        // 零拷贝：帧直接引用调用方数组（Wrap 契约：源缓冲此后不再变更）
        Assert.Same(xyz, f.Xyz);
        Assert.Same(rgb, f.ColorRgb);
        Assert.Same(intensity, f.GetScalar("intensity"));

        // 校验通过后正确接线
        Assert.Equal(2, f.Count);
        Assert.Equal(origin, f.Origin);
        Assert.Equal(new Vector3(0, 0, 0), f.Bounds.Min);
        Assert.Equal(new Vector3(1, 2, 3), f.Bounds.Max);
    }

    [Fact]
    public void Wrap_Validation_TypeLengthUnknownSlot()
    {
        var schema = new PointSchema(
            new PointSlot("xyz", PointSlotKind.Xyz, 3, typeof(float)),
            new PointSlot("rgb", PointSlotKind.ColorRgb, 3, typeof(byte)));

        Assert.Throws<ArgumentException>(() =>
            FrameBuilder.Wrap(2, schema, new float[3], null, Origin3.Zero));                       // xyz 长度不符
        Assert.Throws<ArgumentException>(() =>
            FrameBuilder.Wrap(1, schema, new float[3], new Dictionary<string, Array> { ["rgb"] = new byte[6] }, Origin3.Zero));   // 槽长度不符
        Assert.Throws<ArgumentException>(() =>
            FrameBuilder.Wrap(1, schema, new float[3], new Dictionary<string, Array> { ["rgb"] = new float[3] }, Origin3.Zero));  // 槽类型不符
        Assert.Throws<ArgumentException>(() =>
            FrameBuilder.Wrap(1, schema, new float[3], new Dictionary<string, Array> { ["nope"] = new float[1] }, Origin3.Zero)); // schema 未声明的槽
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            FrameBuilder.Wrap(-1, schema, Array.Empty<float>(), null, Origin3.Zero));
    }

    [Fact]
    public void Build_ComputesBounds_AndCarriesWellKnownSlots()
    {
        var schema = new PointSchema(
            new PointSlot("xyz", PointSlotKind.Xyz, 3, typeof(float)),
            new PointSlot("normal", PointSlotKind.Normal, 3, typeof(float)));
        var b = FrameBuilder.Create(3, schema);
        b.SetXyz(new float[] { 1, 5, 2, -3, 7, 0.5f, 0, 0, 0 });
        b.SetSlot<float>("normal", new float[9]);
        var f = b.Build();

        Assert.Equal(new Vector3(-3, 0, 0), f.Bounds.Min);
        Assert.Equal(new Vector3(1, 7, 2), f.Bounds.Max);
        Assert.False(f.Bounds.IsEmpty);
        Assert.Equal(Origin3.Zero, f.Origin);
        Assert.NotNull(f.Normals);   // normal 槽 → 快路径属性接线
    }

    // ==================== Bounds3 ====================

    [Fact]
    public void Bounds3_EmptyConvention_UnionContains()
    {
        var b = Bounds3.Empty;
        Assert.True(b.IsEmpty);
        Assert.False(b.Contains(new Vector3(0, 0, 0)));   // 空盒不含任何点

        b.Union(new Vector3(1, 2, 3));
        b.Union(new Vector3(-1, 4, 3));
        Assert.False(b.IsEmpty);                          // 单点盒（Min==Max 轴）非空：这里已是扩展盒
        Assert.Equal(new Vector3(-1, 2, 3), b.Min);
        Assert.Equal(new Vector3(1, 4, 3), b.Max);
        Assert.Equal(new Vector3(0, 3, 3), b.Center);
        Assert.Equal(new Vector3(2, 2, 0), b.Diagonal);

        // Contains 含边界
        Assert.True(b.Contains(new Vector3(-1, 2, 3)));
        Assert.True(b.Contains(b.Max));
        Assert.False(b.Contains(new Vector3(1.1f, 2, 3)));

        // 盒合并
        var other = Bounds3.Empty;
        other.Union(new Vector3(10, 10, 10));
        b.Union(in other);
        Assert.True(b.Contains(new Vector3(10, 10, 10)));
        Assert.True(b.Contains(new Vector3(-1, 2, 3)));

        var empty2 = Bounds3.Empty;
        empty2.Union(b);
        Assert.False(empty2.IsEmpty);                     // 并入空盒无副作用
    }
}
