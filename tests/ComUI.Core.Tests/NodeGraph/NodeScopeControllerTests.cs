using ComUI.Plugin.NodeGraph;
using Xunit;

namespace ComUI.Core.Tests;

/// <summary>
/// NodeGraph 第二刀行为测试：NodeScopeController 的作用域框纯几何/纯判定函数（自 NodeEditorView
/// 迁出，与迁移前语句 1:1）。锁定语义：ResizeRect 手柄缩放的"对边锚定 + 最小尺寸 60 夹取"、
/// BorderBands 四条边框命中条带几何（沿边框线中心 ±band/2，左右条带角部让位）、
/// IsLoopInBox 循环算子判定（flow.for/flow.while 且卡片左上角落入矩形，与 GraphExecutor 一致）。
/// </summary>
public class NodeScopeControllerTests
{
    private static ScopeRect Rect(double x, double y, double w, double h)
        => new ScopeRect { X = x, Y = y, W = w, H = h };

    // ---------- ResizeRect：手柄缩放几何（原 OnPointerMoved ScopeResize 分支内联 switch） ----------

    [Fact]
    public void ResizeRect_RightHandle_GrowsWithDx_ClampsToMin()
    {
        var o = Rect(100, 100, 200, 150);
        // 右手柄只改宽：w = max(min, W + dx)，x/y/h 不变
        Assert.Equal((100.0, 100.0, 250.0, 150.0),
            NodeScopeController.ResizeRect(o, NodeScopeController.ScopeHandle.R, 50, 0));
        // 向左拖过头：宽被夹到最小 60
        Assert.Equal((100.0, 100.0, 60.0, 150.0),
            NodeScopeController.ResizeRect(o, NodeScopeController.ScopeHandle.R, -300, 0));
    }

    [Fact]
    public void ResizeRect_LeftHandle_RightEdgeAnchored_NeverCollapses()
    {
        var o = Rect(100, 100, 200, 150);
        // 左手柄：x = min(X+dx, X+W-min)，宽 = 右缘(300) - x → 右缘锚定
        Assert.Equal((150.0, 100.0, 150.0, 150.0),
            NodeScopeController.ResizeRect(o, NodeScopeController.ScopeHandle.L, 50, 0));
        // 向右拖过头：x 夹在 右缘-min=240，宽保底 60，右缘仍 300
        Assert.Equal((240.0, 100.0, 60.0, 150.0),
            NodeScopeController.ResizeRect(o, NodeScopeController.ScopeHandle.L, 300, 0));
    }

    [Fact]
    public void ResizeRect_TopLeftCorner_BothOppositeEdgesAnchored()
    {
        var o = Rect(100, 100, 200, 150);
        // TL：右缘 300 / 下缘 250 锚定不动，x/y 各右/下移，宽高同步收缩
        Assert.Equal((130.0, 120.0, 170.0, 130.0),
            NodeScopeController.ResizeRect(o, NodeScopeController.ScopeHandle.TL, 30, 20));
    }

    [Fact]
    public void ResizeRect_MoveOrNone_ReturnsOriginalUnchanged()
    {
        var o = Rect(100, 100, 200, 150);
        // Move/None 无缩放语义：拖动增量不作用于矩形（Move 由 MoveScopeDrag 平移）
        Assert.Equal((100.0, 100.0, 200.0, 150.0),
            NodeScopeController.ResizeRect(o, NodeScopeController.ScopeHandle.Move, 40, 40));
        Assert.Equal((100.0, 100.0, 200.0, 150.0),
            NodeScopeController.ResizeRect(o, NodeScopeController.ScopeHandle.None, 40, 40));
    }

    // ---------- BorderBands：四条边框命中条带几何（原 AddScopeBorderHits 内联数组） ----------

    [Fact]
    public void BorderBands_FourBands_CenteredOnBorderLines()
    {
        var bands = NodeScopeController.BorderBands(Rect(10, 20, 100, 80), band: 10);
        Assert.Equal(4, bands.Length);
        Assert.Equal((5.0, 15.0, 110.0, 10.0), bands[0]);    // 上：沿上边线中心 ±5，左右各外伸 band/2
        Assert.Equal((5.0, 95.0, 110.0, 10.0), bands[1]);    // 下
        Assert.Equal((5.0, 25.0, 10.0, 70.0), bands[2]);     // 左：高 = H-band（角部由上/下条带覆盖）
        Assert.Equal((105.0, 25.0, 10.0, 70.0), bands[3]);   // 右
    }

    [Fact]
    public void BorderBands_ThinRect_SideBandHeightClampedToZero()
    {
        // H=5 < band=10：左右条带高 Math.Max(0, H-band) = 0（AddScopeBorderHits 按非正尺寸跳过）
        var bands = NodeScopeController.BorderBands(Rect(0, 0, 50, 5));
        Assert.Equal(0.0, bands[2].H);
        Assert.Equal(0.0, bands[3].H);
    }

    // ---------- IsLoopInBox：框内循环算子判定（原 ApplyScopeRect 内联 lambda） ----------

    [Fact]
    public void IsLoopInBox_OnlyLoopOperators_WithTopLeftCornerInRect()
    {
        var rect = Rect(0, 0, 100, 100);
        Assert.True(NodeScopeController.IsLoopInBox(
            new NodeInstance { DefId = "flow.for", X = 10, Y = 10 }, rect));
        // 判定与执行器一致：r.Contains 含等号（x <= X+W），角落恰在边框上也算框内
        Assert.True(NodeScopeController.IsLoopInBox(
            new NodeInstance { DefId = "flow.while", X = 100, Y = 100 }, rect));
        // 非循环算子即使落在框内也不算
        Assert.False(NodeScopeController.IsLoopInBox(
            new NodeInstance { DefId = "io.image", X = 10, Y = 10 }, rect));
        // 循环算子但左上角在框外：不算
        Assert.False(NodeScopeController.IsLoopInBox(
            new NodeInstance { DefId = "flow.for", X = 101, Y = 10 }, rect));
    }
}
