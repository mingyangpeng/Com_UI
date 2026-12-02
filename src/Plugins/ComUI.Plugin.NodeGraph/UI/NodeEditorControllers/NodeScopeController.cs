using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Media;
using IOPath = System.IO.Path;
using ComUI.Sdk.Ui;

namespace ComUI.Plugin.NodeGraph;

/// <summary>
/// 循环作用域控制器（NodeGraph 第二刀，自 NodeEditorView 迁出）：右击框选把矩形赋给框内循环节点、
/// 作用域虚线框整层重绘（视觉框 + 边框命中条带 + 编辑态 8 手柄）、作用域拖动/缩放状态机、
/// Del 清除作用域、pipeline.json 写回持久化。
/// 共享状态经构造注入（View 单点传入，禁止 Controller 互引）——与第一刀 EdgeGeometryController 同模式：
/// 图文档 / 作用域层 / 世界画布为共享实例；只读态与已加载文件路径经委托读取；
/// 进入拖拽（View 的 _mode = ScopeMove/ScopeResize + 指针捕获）经注入委托回调——
/// Controller 禁反向改 View 状态字段，拖拽状态机仍归 View 所有。
/// 本类拥有的状态：_editScope / _editScopeNodeId / _scopeHandle / _scopeDragStart / _scopeDragOriginal（作用域编辑态）。
/// </summary>
public sealed class NodeScopeController
{
    /// <summary>编辑态手柄：None=非编辑态；Move=拖边框整体移动；L/R/T/B=拖边；TL/TR/BL/BR=拖角。</summary>
    public enum ScopeHandle { None, Move, L, R, T, B, TL, TR, BL, BR }

    private readonly GraphDocument _graph;
    private readonly Canvas _scopeLayer;
    private readonly Canvas _world;
    private readonly Func<bool> _isReadOnly;
    private readonly Func<string?> _getLoadedPath;
    private readonly Action<string> _log;
    private readonly Action<PointerPressedEventArgs> _beginScopeMoveDrag;    // View 单点回调：_mode = ScopeMove + 捕获指针
    private readonly Action<PointerPressedEventArgs> _beginScopeResizeDrag;  // View 单点回调：_mode = ScopeResize + 捕获指针

    private ScopeRect? _editScope;                 // 正在编辑的作用域（指向循环节点的 Scope 实例）
    private string? _editScopeNodeId;              // 拥有该 Scope 的循环节点 Id
    private ScopeHandle _scopeHandle;
    private Point _scopeDragStart;                 // 拖动起点（世界坐标）
    private ScopeRect _scopeDragOriginal;          // 拖动开始时的矩形副本

    public NodeScopeController(
        GraphDocument graph,
        Canvas scopeLayer,
        Canvas world,
        Func<bool> isReadOnly,
        Func<string?> getLoadedPath,
        Action<string> log,
        Action<PointerPressedEventArgs> beginScopeMoveDrag,
        Action<PointerPressedEventArgs> beginScopeResizeDrag)
    {
        _graph = graph;
        _scopeLayer = scopeLayer;
        _world = world;
        _isReadOnly = isReadOnly;
        _getLoadedPath = getLoadedPath;
        _log = log;
        _beginScopeMoveDrag = beginScopeMoveDrag;
        _beginScopeResizeDrag = beginScopeResizeDrag;
    }

    /// <summary>是否处于作用域编辑态（View 的 EditorPressed 退出分支 / Del 分支 / 拖动分支判定用）。</summary>
    public bool HasEditScope => _editScope is not null;

    /// <summary>点画布空白退出作用域编辑态（NodeEditorView.EditorPressed 委托进入）：清编辑引用并重画（无手柄）。</summary>
    public void ExitEditScope()
    {
        if (_editScope is not null)
        {
            _editScope = null;
            _editScopeNodeId = null;
            RedrawScopes();
        }
    }

    /// <summary>Del 清除正在编辑的作用域框（回退连线闭包作用域）——优先于删节点。</summary>
    public void ClearEditScope()
    {
        var owner = _editScopeNodeId is not null ? _graph.FindNode(_editScopeNodeId) : null;
        if (owner is not null) owner.Scope = null;
        _editScope = null;
        _editScopeNodeId = null;
        RedrawScopes();
        SaveScopeConfig();
        _log("已清除循环作用域——作用域回退为「计数」连线闭包");
    }

    /// <summary>右击框选完成：把矩形赋给框内循环节点，并重绘作用域可视化。</summary>
    public void ApplyScopeRect(ScopeRect rect)
    {
        // 框内找循环算子——判定规则与执行器一致：卡片左上角落入矩形（GraphExecutor r.Contains(n.X, n.Y)）
        var loopsInBox = _graph.Nodes.Where(n => IsLoopInBox(n, rect)).ToList();

        if (loopsInBox.Count == 0)
        {
            _log("框内没有循环算子（For/While）——请把循环算子也框进来");
            return;
        }

        // 每个框内循环节点都应用该矩形（多循环的并集执行器会处理）
        foreach (var n in loopsInBox) n.Scope = rect;
        RedrawScopes();
        int count = _graph.Nodes.Count(n => rect.Contains(n.X, n.Y));
        _log($"已设置循环作用域：{count} 个节点在框内（每轮迭代执行），框外节点只执行一次；右键框选可重设");
        if (!_isReadOnly()) SaveScopeConfig();
    }

    /// <summary>重绘所有循环节点的作用域虚线框（世界坐标）。</summary>
    public void RedrawScopes()
    {
        _scopeLayer.Children.Clear();
        foreach (var n in _graph.Nodes)
        {
            if (n.Scope is not { } r) continue;
            bool editing = ReferenceEquals(r, _editScope);
            // 视觉框：纯显示，不参与命中——框内空白点击应穿透到画布（平移/取消选中），只有边框线可点
            var box = new Rectangle
            {
                Stroke = ThemeService.Current.AdaptiveBrush(editing
                    ? Color.FromRgb(0xEF, 0x9F, 0x27) : Color.FromRgb(0x7F, 0x77, 0xDD)),
                StrokeThickness = editing ? 2 : 1.5,
                StrokeDashArray = new AvaloniaList<double> { 6, 4 },
                Fill = ThemeService.Current.AdaptiveBrush(Color.FromArgb(0x0E, 0x7F, 0x77, 0xDD)),
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(box, r.X);
            Canvas.SetTop(box, r.Y);
            box.Width = r.W;
            box.Height = r.H;
            _scopeLayer.Children.Add(box);

            // 四条边框命中条带（透明、10px 宽）：点击边框线=选中并可整体拖动
            AddScopeBorderHits(r, n, editing);

            if (editing) AddScopeHandles(r, n.Id);
        }
    }

    /// <summary>ScopeMove 拖动（View 的 OnPointerMoved ScopeMove 分支委托进入）：整体平移编辑中的作用域框。</summary>
    public void MoveScopeDrag(Point p)
    {
        if (_editScope is not { } es) return;
        double dx = p.X - _scopeDragStart.X, dy = p.Y - _scopeDragStart.Y;
        es.X = _scopeDragOriginal.X + dx;
        es.Y = _scopeDragOriginal.Y + dy;
        RedrawScopes();
    }

    /// <summary>ScopeResize 拖动（View 的 OnPointerMoved ScopeResize 分支委托进入）：按手柄方向缩放编辑中的作用域框。</summary>
    public void ResizeScopeDrag(Point p)
    {
        if (_editScope is not { } es) return;
        double dx = p.X - _scopeDragStart.X, dy = p.Y - _scopeDragStart.Y;
        var o = _scopeDragOriginal;
        var rect = ResizeRect(o, _scopeHandle, dx, dy);
        es.X = rect.X; es.Y = rect.Y; es.W = rect.W; es.H = rect.H;
        RedrawScopes();
    }

    /// <summary>ScopeMove/ScopeResize 松手（View 的 OnPointerReleased 分支委托进入）：持久化 + 退出编辑态重画（无手柄）。</summary>
    public void EndScopeDrag()
    {
        if (!_isReadOnly()) SaveScopeConfig();   // Scope 随 pipeline.json 持久化
        RedrawScopes();   // 退出编辑态重画（无手柄）
    }

    /// <summary>手柄缩放几何（自 OnPointerMoved ScopeResize 提取的静态纯函数）：对原矩形应用拖动增量，
    /// 按手柄方向调整对应边并保证最小尺寸 min（左/上类手柄锚定对边）。Move/None 不变形状。测试锚点。</summary>
    public static (double X, double Y, double W, double H) ResizeRect(ScopeRect o, ScopeHandle handle, double dx, double dy, double min = 60)
    {
        double x = o.X, y = o.Y, w = o.W, h = o.H;
        switch (handle)
        {
            case ScopeHandle.L: x = Math.Min(o.X + dx, o.X + o.W - min); w = o.X + o.W - x; break;
            case ScopeHandle.R: w = Math.Max(min, o.W + dx); break;
            case ScopeHandle.T: y = Math.Min(o.Y + dy, o.Y + o.H - min); h = o.Y + o.H - y; break;
            case ScopeHandle.B: h = Math.Max(min, o.H + dy); break;
            case ScopeHandle.TL: x = Math.Min(o.X + dx, o.X + o.W - min); w = o.X + o.W - x; y = Math.Min(o.Y + dy, o.Y + o.H - min); h = o.Y + o.H - y; break;
            case ScopeHandle.TR: w = Math.Max(min, o.W + dx); y = Math.Min(o.Y + dy, o.Y + o.H - min); h = o.Y + o.H - y; break;
            case ScopeHandle.BL: x = Math.Min(o.X + dx, o.X + o.W - min); w = o.X + o.W - x; h = Math.Max(min, o.H + dy); break;
            case ScopeHandle.BR: w = Math.Max(min, o.W + dx); h = Math.Max(min, o.H + dy); break;
        }
        return (x, y, w, h);
    }

    /// <summary>四条边框命中条带矩形（自 AddScopeBorderHits 提取的静态纯函数）：10px 带沿边框线中心 ±band/2，
    /// 左右条带高 = H-band（角部由上/下条带覆盖），过薄矩形夹到 0。返回顺序 上/下/左/右。测试锚点。</summary>
    public static (double X, double Y, double W, double H)[] BorderBands(ScopeRect r, double band = 10)
    {
        return new (double X, double Y, double W, double H)[]
        {
            (r.X - band / 2, r.Y - band / 2, r.W + band, band),              // 上
            (r.X - band / 2, r.Y + r.H - band / 2, r.W + band, band),        // 下
            (r.X - band / 2, r.Y + band / 2, band, Math.Max(0, r.H - band)), // 左
            (r.X + r.W - band / 2, r.Y + band / 2, band, Math.Max(0, r.H - band)), // 右
        };
    }

    /// <summary>框内循环算子判定（自 ApplyScopeRect 提取的静态纯函数）：flow.for/flow.while 且
    /// 卡片左上角落入矩形——判定规则与执行器一致（GraphExecutor r.Contains(n.X, n.Y)）。测试锚点。</summary>
    public static bool IsLoopInBox(NodeInstance n, ScopeRect rect)
        => n.DefId is "flow.for" or "flow.while" && rect.Contains(n.X, n.Y);

    /// <summary>四条边框命中条带：只有点在边框线上才能选中/拖动作用域框。
    /// 框内空白不设命中，点击会穿透到画布（平移画布 / 取消选中），避免误触。</summary>
    private void AddScopeBorderHits(ScopeRect r, NodeInstance owner, bool editing)
    {
        const double band = 10;   // 命中带宽（世界坐标），沿边框线中心 ±5
        var bands = BorderBands(r, band);
        foreach (var (bx, by, bw, bh) in bands)
        {
            if (bw <= 0 || bh <= 0) continue;
            var b = new Border
            {
                Background = Brushes.Transparent,   // 透明但可命中
                Cursor = new Cursor(editing ? StandardCursorType.SizeAll : StandardCursorType.Hand),
            };
            Canvas.SetLeft(b, bx);
            Canvas.SetTop(b, by);
            b.Width = bw;
            b.Height = bh;
            b.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(b).Properties.IsLeftButtonPressed) return;
                e.Handled = true;   // 阻止冒泡到画布（否则会立刻取消选中）
                _editScope = r;
                _editScopeNodeId = owner.Id;
                _scopeHandle = ScopeHandle.Move;
                _scopeDragStart = e.GetPosition(_world);
                _scopeDragOriginal = new ScopeRect { X = r.X, Y = r.Y, W = r.W, H = r.H };
                _beginScopeMoveDrag(e);   // View 单点回调：_mode = ScopeMove + 捕获指针（拖拽状态机仍归 View）
                RedrawScopes();   // 重画显示手柄 + 琥珀色选中态
                if (!editing) _log("已选中作用域框：拖边框整体移动、拖四角/四边缩放、Del 清除；点框内空白或画布空白退出");
            };
            _scopeLayer.Children.Add(b);
        }
    }

    /// <summary>编辑态作用域框的 8 个手柄（4角4边），拖动缩放矩形。</summary>
    private void AddScopeHandles(ScopeRect r, string nodeId)
    {
        var handles = new (double X, double Y, ScopeHandle H, StandardCursorType Cursor)[]
        {
            (r.X, r.Y, ScopeHandle.TL, StandardCursorType.TopLeftCorner),
            (r.X + r.W, r.Y, ScopeHandle.TR, StandardCursorType.TopRightCorner),
            (r.X, r.Y + r.H, ScopeHandle.BL, StandardCursorType.BottomLeftCorner),
            (r.X + r.W, r.Y + r.H, ScopeHandle.BR, StandardCursorType.BottomRightCorner),
            (r.X + r.W / 2, r.Y, ScopeHandle.T, StandardCursorType.SizeNorthSouth),
            (r.X + r.W / 2, r.Y + r.H, ScopeHandle.B, StandardCursorType.SizeNorthSouth),
            (r.X, r.Y + r.H / 2, ScopeHandle.L, StandardCursorType.SizeWestEast),
            (r.X + r.W, r.Y + r.H / 2, ScopeHandle.R, StandardCursorType.SizeWestEast),
        };
        foreach (var (hx, hy, h, cursor) in handles)
        {
            var handle = new Rectangle
            {
                Width = 10, Height = 10,
                Fill = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0xEF, 0x9F, 0x27)),
                Stroke = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x23, 0x23, 0x26)),
                StrokeThickness = 1,
                Cursor = new Cursor(cursor),
            };
            Canvas.SetLeft(handle, hx - 5);
            Canvas.SetTop(handle, hy - 5);
            handle.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return;
                e.Handled = true;
                _editScope = r;
                _editScopeNodeId = nodeId;
                _scopeHandle = h;
                _scopeDragStart = e.GetPosition(_world);
                _scopeDragOriginal = new ScopeRect { X = r.X, Y = r.Y, W = r.W, H = r.H };
                _beginScopeResizeDrag(e);   // View 单点回调：_mode = ScopeResize + 捕获指针（拖拽状态机仍归 View）
            };
            _scopeLayer.Children.Add(handle);
        }
    }

    /// <summary>框选后自动持久化作用域（若已加载算法文件，直接写回；新页等用户保存）。</summary>
    public void SaveScopeConfig()
    {
        var loaded = _getLoadedPath();
        if (loaded is null || !File.Exists(loaded) || _isReadOnly()) return;
        try
        {
            var name = IOPath.GetFileNameWithoutExtension(loaded).Replace(".pipeline", "");
            File.WriteAllText(loaded, _graph.Serialize(name));
        }
        catch { /* 作用域内存态已生效，写回失败不影响本次运行 */ }
    }
}
