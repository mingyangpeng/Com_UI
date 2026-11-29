using ComUI.Domain.Points;
using ComUI.Plugin.NodeGraph;
using ComUI.Sdk;
using Xunit;

namespace ComUI.Core.Tests;

/// <summary>
/// PayloadFrameAdapter 字段映射 100% 单测（TOPLEVEL-REDESIGN 阶段 3 派工）：
/// 零拷贝引用契约（Wrap 直传）、schema 特征构建（有色=Xyz+ColorRgb/无色=Xyz-only）、
/// roundtrip 字段一致、边界策略（null/Count=0/长度不符 → 类型化异常，不返回 null）。
/// </summary>
public class PayloadFrameAdapterTests
{
    private static CloudPayload MakePayload(int count, bool withColor)
    {
        var xyz = new float[count * 3];
        for (int i = 0; i < count; i++) xyz[i * 3 + 1] = i;               // y=i 便于 Bounds 断言
        return new CloudPayload
        {
            Id = "测试点云",
            Source = "单测",
            Points = xyz,
            ColorsRgb = withColor ? MakeRgb(count) : null,
            Count = count,
        };
    }

    private static byte[] MakeRgb(int count)
    {
        var rgb = new byte[count * 3];
        for (int i = 0; i < count * 3; i++) rgb[i] = (byte)(i % 256);
        return rgb;
    }

    [Fact]
    public void Roundtrip_PayloadToFrameToPayload_FieldsMatch()
    {
        var payload = MakePayload(3, withColor: true);
        payload.Points[0] = 1.5f; payload.Points[1] = -2f; payload.Points[2] = 3.25f;

        var frame = PayloadFrameAdapter.ToFrame(payload);
        var back = PayloadFrameAdapter.ToPayload(frame);

        // 数据字段 100% 对账：Count 数值一致，数组为同一引用（两向全零拷贝链）
        Assert.Equal(payload.Count, back.Count);
        Assert.Same(payload.Points, back.Points);
        Assert.Same(payload.ColorsRgb, back.ColorsRgb);
        // 身份字段不参与映射（PointFrame 无身份字段——适配器 XML 注释载明的契约行为）
        Assert.Null(back.Id);
        Assert.Null(back.Source);
    }

    [Fact]
    public void ToFrame_ZeroCopy_ReferenceContract()
    {
        var payload = MakePayload(4, withColor: true);

        var frame = PayloadFrameAdapter.ToFrame(payload);

        // 零拷贝：帧直接引用载荷底层数组（Wrap 契约：源缓冲此后不再变更）
        Assert.True(ReferenceEquals(payload.Points, frame.Xyz));
        Assert.True(ReferenceEquals(payload.ColorsRgb, frame.ColorRgb));

        // 正确接线：数量/颜色/包围盒（y=i → Min.y=0, Max.y=3）
        Assert.Equal(4, frame.Count);
        Assert.Equal(new byte[] { 0, 1, 2 }, frame.ColorRgb!.AsSpan(0, 3).ToArray());
        Assert.Equal(0f, frame.Bounds.Min.Y);
        Assert.Equal(3f, frame.Bounds.Max.Y);
        Assert.Equal(Origin3.Zero, frame.Origin);   // 载荷无锚点语义 → 零锚点
    }

    [Fact]
    public void ToFrame_NoColorPayload_XyzOnlySchema()
    {
        var payload = MakePayload(2, withColor: false);

        var frame = PayloadFrameAdapter.ToFrame(payload);

        // 无色载荷 → Xyz-only schema（不声明 rgb 槽）
        Assert.False(frame.Schema.Has(PointFrame.RgbSlot));
        Assert.True(frame.Schema.Has(PointFrame.XyzSlot));
        Assert.Single(frame.Schema.Slots);
        Assert.Null(frame.ColorRgb);
        Assert.Equal(2, frame.Count);

        // 反向：无色帧 → 载荷 ColorsRgb=null（可选契约），其余字段零拷贝一致
        var back = PayloadFrameAdapter.ToPayload(frame);
        Assert.Null(back.ColorsRgb);
        Assert.Same(payload.Points, back.Points);
        Assert.Equal(2, back.Count);
    }

    [Fact]
    public void ToFrame_CountZero_EmptyFrame()
    {
        // Count=0 是合法边界（Domain 约定：空帧合法，算法须显式处理 Count=0）——不抛不返 null
        var payload = MakePayload(0, withColor: false);

        var frame = PayloadFrameAdapter.ToFrame(payload);

        Assert.Equal(0, frame.Count);
        Assert.Empty(frame.Xyz);
        Assert.True(frame.Bounds.IsEmpty);
        Assert.False(frame.Schema.Has(PointFrame.RgbSlot));   // 空帧=Xyz-only

        var back = PayloadFrameAdapter.ToPayload(frame);
        Assert.Equal(0, back.Count);
        Assert.Empty(back.Points);
    }

    [Fact]
    public void ToFrame_ContractViolation_Throws_Typed()
    {
        // 契约长度不符 → ArgumentException（一致性裁定：不裁剪不宽容，不返回 null）
        Assert.Throws<ArgumentException>(() => PayloadFrameAdapter.ToFrame(new CloudPayload
        {
            Points = new float[3],      // Count=0 ⇒ 期望长度 0，实为 3
            Count = 0,
        }));
        Assert.Throws<ArgumentException>(() => PayloadFrameAdapter.ToFrame(new CloudPayload
        {
            Points = new float[9],
            ColorsRgb = new byte[6],    // 期望 9，实为 6
            Count = 3,
        }));

        // null 参数 → ArgumentNullException
        Assert.Throws<ArgumentNullException>(() => PayloadFrameAdapter.ToFrame(null!));
        Assert.Throws<ArgumentNullException>(() => PayloadFrameAdapter.ToPayload(null!));
    }

    [Fact]
    public void ToFrame_ColoredSchema_CarriesRgbSlot()
    {
        var frame = PayloadFrameAdapter.ToFrame(MakePayload(2, withColor: true));

        // 有色载荷 → Xyz+ColorRgb 双槽 schema，快路径属性接线
        Assert.True(frame.Schema.Has(PointFrame.RgbSlot));
        Assert.Equal(2, frame.Schema.Slots.Count);
        Assert.NotNull(frame.ColorRgb);
        Assert.Equal(6, frame.ColorRgb!.Length);
    }
}
