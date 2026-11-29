using Avalonia;
using Avalonia.Media;
using ComUI.Plugin.NodeGraph;
using Xunit;

namespace ComUI.Core.Tests;

/// <summary>
/// NodeGraph 第一刀行为测试：EdgeGeometryController 的连线几何纯函数（自 NodeEditorView 迁出，
/// 与迁移前 1:1）。锁定语义：EdgeDx 水平外伸距离的正反向夹取规则、CurvePointAt 曲线过端点/锚点、
/// EdgeFigure 单段贝塞尔控制点公式与锚点模式水平切线多段结构。
/// </summary>
public class EdgeGeometryControllerTests
{
    private static void AssertPt(Point actual, double x, double y, int precision = 9)
        => Assert.Equal(x, actual.X, precision);

    // ---------- EdgeDx：贝塞尔两控制点的水平外伸距离 ----------

    [Fact]
    public void EdgeDx_Forward_ClampedTo30To160()
    {
        // 前向（p1.X >= p0.X）：|dx|*0.55 夹取到 [30,160]
        AssertPt(new Point(EdgeGeometryController.EdgeDx(new Point(0, 0), new Point(200, 0)), 0), 110, 0);   // 区间内原样
        AssertPt(new Point(EdgeGeometryController.EdgeDx(new Point(0, 0), new Point(10, 0)), 0), 30, 0);     // 下限 30
        AssertPt(new Point(EdgeGeometryController.EdgeDx(new Point(0, 0), new Point(1000, 0)), 0), 160, 0);  // 上限 160
    }

    [Fact]
    public void EdgeDx_Backward_Extra90ClampedTo120To260()
    {
        // 回连（p1.X < p0.X）：先夹取 [30,160] 再 +90、夹取 [120,260]——加大外伸避开卡片
        AssertPt(new Point(EdgeGeometryController.EdgeDx(new Point(500, 0), new Point(100, 0)), 0), 250, 0); // 220→160→+90=250
        AssertPt(new Point(EdgeGeometryController.EdgeDx(new Point(50, 0), new Point(40, 0)), 0), 120, 0);   // 5.5→30→+90=120
        AssertPt(new Point(EdgeGeometryController.EdgeDx(new Point(0, 0), new Point(-1000, 0)), 0), 250, 0); // 550→160→+90=250
    }

    // ---------- CurvePointAt：曲线上离鼠标最近的世界坐标点 ----------

    [Fact]
    public void CurvePointAt_NoAnchors_ReachableEndpointsExact()
    {
        // 无锚点单段贝塞尔：端点 p0/p1 是采样端点，鼠标在端点处必须精确返回端点
        var p0 = new Point(0, 0);
        var p1 = new Point(400, 120);
        AssertPt(EdgeGeometryController.CurvePointAt(p0, p1, 0, 0, null, p0), 0, 0);
        AssertPt(EdgeGeometryController.CurvePointAt(p0, p1, 0, 0, null, p1), 400, 120);
        // bend/bend2 不影响端点
        AssertPt(EdgeGeometryController.CurvePointAt(p0, p1, 50, -30, null, p0), 0, 0);
        AssertPt(EdgeGeometryController.CurvePointAt(p0, p1, 50, -30, null, p1), 400, 120);
    }

    [Fact]
    public void CurvePointAt_WithAnchors_PassesThroughAnchorAndEndpoints()
    {
        // 锚点模式：曲线平滑穿过 p0→锚点…→p1（锚点是段端点，采样精确命中）
        var p0 = new Point(0, 0);
        var p1 = new Point(400, 0);
        var anchors = new List<AnchorPoint> { new() { X = 200, Y = 50 } };
        var anchor = new Point(200, 50);
        AssertPt(EdgeGeometryController.CurvePointAt(p0, p1, 0, 0, anchors, anchor), 200, 50);
        AssertPt(EdgeGeometryController.CurvePointAt(p0, p1, 0, 0, anchors, p0), 0, 0);
        AssertPt(EdgeGeometryController.CurvePointAt(p0, p1, 0, 0, anchors, p1), 400, 0);
    }

    // ---------- EdgeFigure：连线几何构造 ----------

    [Fact]
    public void EdgeFigure_NoAnchor_SingleCubicWithHorizontalControlOffset()
    {
        var p0 = new Point(0, 0);
        var p1 = new Point(300, 0);
        var fig = EdgeGeometryController.EdgeFigure(p0, p1, 30, -20);

        Assert.Equal(p0, fig.StartPoint);
        Assert.False(fig.IsClosed);
        var seg = Assert.IsType<PolyBezierSegment>(Assert.Single(fig.Segments));
        double dx = EdgeGeometryController.EdgeDx(p0, p1);
        AssertPt(seg.Points[0], p0.X + dx, p0.Y + 30);   // 出控制点：水平外伸 + bend
        AssertPt(seg.Points[1], p1.X - dx, p1.Y - 20);   // 入控制点：水平外伸 + bend2
        AssertPt(seg.Points[2], 300, 0);                 // 终点
        Assert.Equal(3, seg.Points.Count);               // 单段三次贝塞尔（起点 p0 在 StartPoint，段内只含 2 控制点+终点）
    }

    [Fact]
    public void EdgeFigure_WithAnchors_HorizontalTangentsThroughAnchors()
    {
        // 锚点模式：p0→a1→a2→p1 逐段贝塞尔，控制点水平外伸（同 Y）→ 端口水平出入、平滑无鼓包
        var p0 = new Point(0, 0);
        var p1 = new Point(600, 0);
        var anchors = new List<AnchorPoint>
        {
            new() { X = 150, Y = 40 },
            new() { X = 450, Y = -30 },
        };
        var fig = EdgeGeometryController.EdgeFigure(p0, p1, 999, 888, anchors);   // 锚点模式下 bend/bend2 不参与

        Assert.Equal(p0, fig.StartPoint);
        var seg = Assert.IsType<PolyBezierSegment>(Assert.Single(fig.Segments));
        Assert.Equal(9, seg.Points.Count);   // 每段 3 点 × 3 段

        // 段1 p0→a1：出控制点水平（Y=p0.Y）、入控制点水平（Y=a1.Y）、段端=a1
        AssertPt(seg.Points[0], 0 + EdgeGeometryController.EdgeDx(p0, new Point(150, 40)), 0);
        AssertPt(seg.Points[1], 150 - EdgeGeometryController.EdgeDx(p0, new Point(150, 40)), 40);
        AssertPt(seg.Points[2], 150, 40);
        // 段2 a1→a2
        AssertPt(seg.Points[3], 150 + EdgeGeometryController.EdgeDx(new Point(150, 40), new Point(450, -30)), 40);
        AssertPt(seg.Points[4], 450 - EdgeGeometryController.EdgeDx(new Point(150, 40), new Point(450, -30)), -30);
        AssertPt(seg.Points[5], 450, -30);
        // 段3 a2→p1
        AssertPt(seg.Points[6], 450 + EdgeGeometryController.EdgeDx(new Point(450, -30), p1), -30);
        AssertPt(seg.Points[7], 600 - EdgeGeometryController.EdgeDx(new Point(450, -30), p1), 0);
        AssertPt(seg.Points[8], 600, 0);
    }

    // ---------- Distance ----------

    [Fact]
    public void Distance_ClassicTriangle()
        => Assert.Equal(5, EdgeGeometryController.Distance(new Point(0, 0), new Point(3, 4)), 9);
}
