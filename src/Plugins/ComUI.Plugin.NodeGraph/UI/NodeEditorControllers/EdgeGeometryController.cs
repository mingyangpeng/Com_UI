using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Media;
using Path = Avalonia.Controls.Shapes.Path;
using ComUI.Sdk.Ui;

namespace ComUI.Plugin.NodeGraph;

/// <summary>
/// 连线几何控制器（NodeGraph 第一刀，自 NodeEditorView 迁出）：端口锚点中心计算、
/// 连线整层重绘（选中高亮 halo / 反馈虚线 / 锚点手柄 / 透明命中层）、锚点命中与插入、
/// 端口命中判定、临时连线预览。共享状态经构造注入（View 单点传入，禁止 Controller 互引）：
/// 图文档 / 画布层 / 端口点字典为共享实例，选中连线与拖线端点经委托读写（拖拽状态机仍归 View 所有）。
/// 本类拥有的状态：临时连线 Path、连线布局脏标记。
/// </summary>
public sealed class EdgeGeometryController
{
    // ===== 卡片布局常量（端口中心位置按此精确计算；View 以 const 别名引用，调用点零改动） =====
    public const double CardW = 210, HeaderH = 28, BodyPad = 8, RowH = 24, PortD = 12;

    private readonly GraphDocument _graph;
    private readonly Canvas _edges;
    private readonly Canvas _world;
    private readonly Canvas _tempLayer;
    private readonly Dictionary<(string NodeId, string Port, bool Input), Ellipse> _portDots;
    private readonly Func<Connection?> _getSelectedEdge;
    private readonly Action<Connection?> _selectEdge;
    private readonly Action _refreshPreviewNames;
    private readonly Action _focusEditor;
    private readonly Func<(string Node, string Port, PortType Type)?> _getPending;
    private readonly Action<Connection, AnchorPoint, Point, PointerPressedEventArgs> _beginEdgeBend;
    private readonly Action<string> _log;

    private Path? _tempEdge;
    private bool _edgeLayoutDirty;   // 锚点在布局完成前用了公式兜底 → 布局完成后补一次重绘

    public EdgeGeometryController(
        GraphDocument graph,
        Canvas edges,
        Canvas world,
        Canvas tempLayer,
        Dictionary<(string NodeId, string Port, bool Input), Ellipse> portDots,
        Func<Connection?> getSelectedEdge,
        Action<Connection?> selectEdge,
        Action refreshPreviewNames,
        Action focusEditor,
        Func<(string Node, string Port, PortType Type)?> getPending,
        Action<Connection, AnchorPoint, Point, PointerPressedEventArgs> beginEdgeBend,
        Action<string> log)
    {
        _graph = graph;
        _edges = edges;
        _world = world;
        _tempLayer = tempLayer;
        _portDots = portDots;
        _getSelectedEdge = getSelectedEdge;
        _selectEdge = selectEdge;
        _refreshPreviewNames = refreshPreviewNames;
        _focusEditor = focusEditor;
        _getPending = getPending;
        _beginEdgeBend = beginEdgeBend;
        _log = log;
    }

    /// <summary>锚点在布局完成前用了公式兜底 → 布局完成后补一次重绘（脏标记取走即清）。</summary>
    public bool ConsumeLayoutDirty()
    {
        var v = _edgeLayoutDirty;
        _edgeLayoutDirty = false;
        return v;
    }

    private Point OutPortCenter(NodeInstance n, string port)
    {
        if (_portDots.TryGetValue((n.Id, port, false), out var odot))
        {
            if (odot.IsArrangeValid)
            {
                var oc = odot.TranslatePoint(new Point(PortD / 2.0, PortD / 2.0), _world);
                if (oc is { } occ) return occ;   // 实际布局位置优先（draw 卡片预览区会改变端口行位置）
            }
            _edgeLayoutDirty = true;   // 已登记但未布局/未挂树：布局完成后 LayoutUpdated 补画
        }
        var def = NodeDefs.Map[n.DefId];
        int idx = def.Outputs.ToList().FindIndex(p => p.Name == port);
        int inCount = def.Inputs.Length;
        return new Point(n.X + (n.Width ?? CardW) - 15, n.Y + HeaderH + BodyPad + (inCount + idx + 0.5) * RowH);
    }

    private Point InPortCenter(NodeInstance n, string port)
    {
        if (_portDots.TryGetValue((n.Id, port, true), out var idot))
        {
            if (idot.IsArrangeValid)
            {
                var ic = idot.TranslatePoint(new Point(PortD / 2.0, PortD / 2.0), _world);
                if (ic is { } icc) return icc;
            }
            _edgeLayoutDirty = true;
        }
        var def = NodeDefs.Map[n.DefId];
        int idx = def.Inputs.ToList().FindIndex(p => p.Name == port);
        return new Point(n.X + 15, n.Y + HeaderH + BodyPad + (idx + 0.5) * RowH);
    }

    public void RedrawEdges()
    {
        // 整层重建：清掉所有连线相关子项（Path 可视线/halo/命中层 + Ellipse 锚点圆点），
        // 只保留临时预览线（不在本层）。此前只删 Path 导致锚点圆点残留越积越多。
        for (int i = _edges.Children.Count - 1; i >= 0; i--)
            if (!ReferenceEquals(_edges.Children[i], _tempEdge))
                _edges.Children.RemoveAt(i);

        foreach (var c in _graph.Connections)
        {
            var from = _graph.FindNode(c.FromNode);
            var to = _graph.FindNode(c.ToNode);
            if (from is null || to is null) continue;
            var p0 = OutPortCenter(from, c.FromPort);
            var p1 = InPortCenter(to, c.ToPort);
            var type = NodeDefs.Map[from.DefId].Outputs.First(o => o.Name == c.FromPort).Type;
            bool selected = ReferenceEquals(c, _getSelectedEdge());

            // 选中高亮：白色宽线垫底（先画，位于可视线下方）
            if (selected)
            {
                var halo = EdgePath(p0, p1, ThemeService.Current.AdaptiveBrush(Color.FromRgb(0xE8, 0xE8, 0xEC)), 7, c.Bend, c.Bend2, c.Anchors);
                halo.IsHitTestVisible = false;
                _edges.Children.Add(halo);
            }

            // 可视线：反馈边=琥珀色虚线（回灌上一轮结果）；普通边=类型色；选中时略加粗
            var path = EdgePath(p0, p1, c.Feedback
                ? ThemeService.Current.AdaptiveBrush(Color.FromRgb(0xEF, 0x9F, 0x27))
                : PortBrush(type), selected ? 3 : 2.2, c.Bend, c.Bend2, c.Anchors);
            if (c.Feedback) path.StrokeDashArray = new AvaloniaList<double> { 6, 4 };
            path.IsHitTestVisible = false;
            _edges.Children.Add(path);

            // 选中时画出锚点手柄（纯显示；点击由下方命中层接管，按位置判断是否是已有锚点）
            if (selected)
                foreach (var an in c.Anchors)
                {
                    var dot = new Ellipse
                    {
                        Width = 9, Height = 9,
                        Fill = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0xEF, 0x9F, 0x27)),
                        Stroke = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x23, 0x23, 0x26)),
                        StrokeThickness = 1.5,
                        IsHitTestVisible = false,
                    };
                    Canvas.SetLeft(dot, an.X - 4.5);
                    Canvas.SetTop(dot, an.Y - 4.5);
                    _edges.Children.Add(dot);
                }

            // 透明粗命中层：14px 扩大点击区，盖在最上。
            // 第一次点击=选中点亮；已点亮时再次点击=直接拖拽改变曲线走向（端点不变）。
            var hit = EdgePath(p0, p1, Brushes.Transparent, 14, c.Bend, c.Bend2, c.Anchors);
            hit.Tag = c;
            hit.Cursor = new Cursor(selected ? StandardCursorType.SizeAll : StandardCursorType.Hand);
            ToolTip.SetTip(hit, selected
                ? "再次单击拖锚点（局部变形）· Backspace 重置为直线 · Del 删除 · 点空白取消"
                : "单击选中连线；选中后再次单击可在按下处插入锚点并拖动");
            hit.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(hit).Properties.IsLeftButtonPressed) return;
                e.Handled = true;
                _focusEditor();   // 确保键盘焦点在本控件树内，Del 才能删除选中连线
                bool wasSelected = ReferenceEquals(_getSelectedEdge(), c);
                _selectEdge(c);     // 已选中时内部去重直接 return，不会重绘打断本次拖拽
                if (wasSelected)
                {
                    // 已点亮 → 再次点击即可拖拽（端点不变）。
                    // 局部变形：命中已有锚点就拖它；否则在按下处的曲线上插入一个新锚点再拖。
                    var press = e.GetPosition(_world);
                    const double hitR = 14;   // 锚点命中半径（世界坐标）
                    const int maxAnchors = 3; // 每条连线锚点上限，防止点满屏小圆点
                    var existing = c.Anchors.FirstOrDefault(a =>
                        Math.Abs(a.X - press.X) < hitR && Math.Abs(a.Y - press.Y) < hitR);
                    if (existing is null)
                    {
                        if (c.Anchors.Count >= maxAnchors)
                        {
                            // 已达上限：不插入，改拖离按下处最近的锚点
                            existing = c.Anchors.OrderBy(a => Distance(new Point(a.X, a.Y), press)).First();
                            _log($"锚点已达上限（{maxAnchors} 个），改为拖动最近锚点；Backspace 可清空重设");
                        }
                        else
                        {
                            existing = new AnchorPoint();
                            // 插在曲线上离按下点最近的位置（按锚点顺序）
                            var at = CurvePointAt(p0, p1, c.Bend, c.Bend2, c.Anchors, press);
                            existing.X = at.X; existing.Y = at.Y;
                            int ins = 0;
                            while (ins < c.Anchors.Count && c.Anchors[ins].X < existing.X) ins++;
                            c.Anchors.Insert(ins, existing);
                            if (c.Anchors.Count == 1) { c.Bend = 0; c.Bend2 = 0; }   // 清掉旧单段模式残留偏移，锚点几何自足
                        }
                    }
                    // 锚点拖拽启动：拖拽状态机字段（_bendEdge/_dragAnchor/_dragAnchorPrev/_mode+指针捕获）仍归 View，
                    // 经单点回调进入（语句序列与迁移前 1:1：登记拖拽状态 → 捕获 → 重绘 → 日志）。
                    _beginEdgeBend(c, existing, press, e);
                }
            };
            _edges.Children.Add(hit);
        }
        _edges.InvalidateVisual();
        _refreshPreviewNames();   // 连接变化 → 未自定义的变量名跟随新输入源
    }

    /// <summary>贝塞尔两控制点的水平外伸距离（随两端水平距离自适应；回连时加大避开卡片）。</summary>
    public static double EdgeDx(Point p0, Point p1)
    {
        double dx = Math.Clamp(Math.Abs(p1.X - p0.X) * 0.55, 30, 160);
        if (p1.X < p0.X) dx = Math.Clamp(dx + 90, 120, 260);
        return dx;
    }

    /// <summary>求曲线上离鼠标最近的世界坐标点（与 EdgeFigure 同构：无锚点单段 / 有锚点多段）。
    /// 插入新锚点时用它定位锚点初始位置，保证插下去的瞬间线不变形。</summary>
    public static Point CurvePointAt(Point p0, Point p1, double bend, double bend2,
        IReadOnlyList<AnchorPoint>? anchors, Point mouse)
    {
        Point best = p0;
        double bestD = double.MaxValue;
        void Consider(double x, double y)
        {
            double d = (x - mouse.X) * (x - mouse.X) + (y - mouse.Y) * (y - mouse.Y);
            if (d < bestD) { bestD = d; best = new Point(x, y); }
        }
        void SampleBezier(Point a, Point c1, Point c2, Point b, int steps)
        {
            for (int i = 0; i <= steps; i++)
            {
                double t = (double)i / steps, u = 1 - t;
                double x = u * u * u * a.X + 3 * u * u * t * c1.X + 3 * u * t * t * c2.X + t * t * t * b.X;
                double y = u * u * u * a.Y + 3 * u * u * t * c1.Y + 3 * u * t * t * c2.Y + t * t * t * b.Y;
                Consider(x, y);
            }
        }

        if (anchors is null || anchors.Count == 0)
        {
            double dx = EdgeDx(p0, p1);
            SampleBezier(p0, new Point(p0.X + dx, p0.Y + bend),
                new Point(p1.X - dx, p1.Y + bend2), p1, 80);
        }
        else
        {
            // 与 EdgeFigure 锚点模式同构：水平切线多段采样（bend/bend2 在锚点模式下不参与）
            var pts = new List<Point> { p0 };
            foreach (var an in anchors) pts.Add(new Point(an.X, an.Y));
            pts.Add(p1);
            for (int i = 0; i < pts.Count - 1; i++)
            {
                var A = pts[i];
                var B = pts[i + 1];
                double dx = EdgeDx(A, B);
                SampleBezier(A, new Point(A.X + dx, A.Y), new Point(B.X - dx, B.Y), B, 40);
            }
        }
        return best;
    }

    /// <summary>构造连线几何：无锚点=单段贝塞尔（bend/bend2）；有锚点=水平切线多段贝塞尔
    /// 平滑穿过 p0→锚点…→p1（锚点局部可拖，端点不变）。返回 PathFigure 供可视层/命中层共用。</summary>
    public static PathFigure EdgeFigure(Point p0, Point p1, double bend = 0, double bend2 = 0,
        IReadOnlyList<AnchorPoint>? anchors = null)
    {
        var fig = new PathFigure { StartPoint = p0, IsClosed = false };
        var seg = new PolyBezierSegment();

        if (anchors is null || anchors.Count == 0)
        {
            double dx = EdgeDx(p0, p1);
            seg.Points.Add(new Point(p0.X + dx, p0.Y + bend));
            seg.Points.Add(new Point(p1.X - dx, p1.Y + bend2));
            seg.Points.Add(p1);
        }
        else
        {
            // 水平切线模式（节点编辑器标准走线）：每段控制点沿水平方向外伸。
            // 不用 Catmull-Rom——锚点稀少时切线估计 (pAfter-pPrev)/6 跨度过大导致过冲突起。
            // 水平切线：曲线平缓、端口水平出入，锚点两侧同为水平切线 → 平滑无鼓包。
            var pts = new List<Point> { p0 };
            foreach (var a in anchors) pts.Add(new Point(a.X, a.Y));
            pts.Add(p1);
            for (int i = 0; i < pts.Count - 1; i++)
            {
                var A = pts[i];
                var B = pts[i + 1];
                double dx = EdgeDx(A, B);
                seg.Points.Add(new Point(A.X + dx, A.Y));   // 出控制点（水平外伸）
                seg.Points.Add(new Point(B.X - dx, B.Y));   // 入控制点（水平外伸）
                seg.Points.Add(B);
            }
        }
        fig.Segments.Add(seg);
        return fig;
    }

    private static Path EdgePath(Point p0, Point p1, IBrush brush, double thickness = 2.2,
        double bend = 0, double bend2 = 0, IReadOnlyList<AnchorPoint>? anchors = null)
    {
        return new Path
        {
            Stroke = brush,
            StrokeThickness = thickness,
            Data = new PathGeometry { Figures = { EdgeFigure(p0, p1, bend, bend2, anchors) } },
        };
    }

    public (NodeInstance node, PortDef port)? HitPort(Point world, bool inputsOnly = false)
    {
        (NodeInstance, PortDef)? best = null;
        double bestDist = 16;
        foreach (var n in _graph.Nodes)
        {
            var def = NodeDefs.Map[n.DefId];
            for (int i = 0; i < def.Inputs.Length; i++)
            {
                double d = Distance(world, InPortCenter(n, def.Inputs[i].Name));
                if (d < bestDist) { bestDist = d; best = (n, def.Inputs[i]); }
            }
            if (inputsOnly) continue;   // 目标必须是输入口（避免自连接时误命中近旁的输出口）
            for (int i = 0; i < def.Outputs.Length; i++)
            {
                double d = Distance(world, OutPortCenter(n, def.Outputs[i].Name));
                if (d < bestDist) { bestDist = d; best = (n, def.Outputs[i]); }
            }
        }
        return best;
    }

    public static double Distance(Point a, Point b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    public void StartTempEdge(Point world) => UpdateTempEdge(world);

    /// <summary>重建预览线：整层清空后只放一条贝塞尔曲线（杜绝任何残留/重复）。</summary>
    public void UpdateTempEdge(Point world)
    {
        var pending = _getPending();
        if (pending is null) return;
        _tempLayer.Children.Clear();
        var p0 = OutPosOf(pending.Value);
        double dx = Math.Clamp(Math.Abs(world.X - p0.X) * 0.55, 30, 160);
        if (world.X < p0.X) dx = Math.Clamp(dx + 90, 120, 260);

        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            g.BeginFigure(p0, false);
            g.CubicBezierTo(new Point(p0.X + dx, p0.Y), new Point(world.X - dx, world.Y), world);
            g.EndFigure(false);
        }
        _tempEdge = new Path { Stroke = ThemeService.Current.Brush(ThemePalette.Text), StrokeThickness = 2.2, Data = geo };
        _tempLayer.Children.Add(_tempEdge);
    }

    private Point OutPosOf((string Node, string Port, PortType Type) pending)
    {
        var n = _graph.FindNode(pending.Node)!;
        var def = NodeDefs.Map[n.DefId];
        // 从输入端口拆线拖出时，起点是上游的输出端口
        return def.Outputs.Any(o => o.Name == pending.Port)
            ? OutPortCenter(n, pending.Port)
            : InPortCenter(n, pending.Port);
    }

    public void RemoveTempEdge()
    {
        _tempLayer.Children.Clear();   // 清空整个预览层，杜绝残留直线
        if (_tempEdge is null) return;
        _edges.Children.Remove(_tempEdge);
        _tempEdge = null;
    }

    /// <summary>端口类型 → 连线/端口圆点着色（迁自 NodeEditorView.PortBrush，单一事实源随连线几何在本类）。</summary>
    public static IBrush PortBrush(PortType t) => t switch
    {
        PortType.Image => ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x4F, 0xC3, 0xF7)),   // 图像=蓝
        PortType.Control => ThemeService.Current.AdaptiveBrush(Color.FromRgb(0xE0, 0xA4, 0x51)), // 控制（循环计数/作用域标记）=琥珀
        _ => ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x81, 0xC7, 0x84)),                // 点云=绿
    };
}
