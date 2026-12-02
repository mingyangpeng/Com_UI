using System;
using System.Runtime.InteropServices;
using System.Globalization;
using System.IO;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Path = Avalonia.Controls.Shapes.Path;
using IOPath = System.IO.Path;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ComUI.Sdk;
using ComUI.Sdk.Ui;

namespace ComUI.Plugin.NodeGraph;

/// <summary>
/// 节点图编辑器（ComfyUI 式）：
/// 节点卡片可拖动、参数内嵌运行时可改；端口拖拽连线（贝塞尔曲线，按类型着色），
/// 从已连线的输入端口拖出=断开重连；画布支持平移与滚轮缩放；
/// 卡片右下角把手拖拽拉伸宽度（ComfyUI 式：高度恒为内容自适应、预览随宽放大、字号不变；持久化 Width）；
/// 修改参数/连线后自动按拓扑序重跑整图，结果经数据总线发布。
/// </summary>
public sealed class NodeEditorView : UserControl, IDisposable, IPanelParamsProvider
{
        // ===== 卡片布局常量（端口中心位置按此精确计算） =====
    // 卡片宽/头部/内边距/行高/端口直径是连线端口锚点公式参数，单一事实源在 EdgeGeometryController；
    // 本类以 const 别名引用，全部调用点零改动。ParamH 仅卡片布局使用，仍留在本类。
    private const double CardW = EdgeGeometryController.CardW, HeaderH = EdgeGeometryController.HeaderH,
        BodyPad = EdgeGeometryController.BodyPad, RowH = EdgeGeometryController.RowH,
        ParamH = 30, PortD = EdgeGeometryController.PortD;
    private const double CloudPreviewRatio = 0.75;   // 3D 预览高/宽比（无图像纵横比可循，取 4:3 视口）
    private const string DragFormat = "NodeDefId";
    private const string PipelineFormat = "PipelinePath";

    private readonly GraphDocument _graph = new();
    private readonly IBus _bus;
    private readonly Action<string> _log;

    private readonly Canvas _world = new();
    private readonly Canvas _edges = new();
    private readonly Canvas _tempLayer = new();   // 连线预览（独立层，松手即清空）
    private readonly Canvas _scopeLayer = new();  // 循环作用域框选可视化（虚线框，最底层）
    private readonly Canvas _nodesLayer = new();
    private readonly ScaleTransform _scaleT = new(1, 1);
    private readonly TranslateTransform _transT = new();
    private readonly Border _editor;
    private readonly EdgeGeometryController _edgeGeom;   // 连线几何（第一刀迁出）：端口锚点中心/整层重绘/锚点命中/端口命中/临时预览线
    private readonly NodeScopeController _scopes;   // 循环作用域（第二刀迁出）：赋作用域/整层重绘/编辑态手柄拖拽/持久化

    private readonly Dictionary<string, Border> _cards = new();
    private readonly Dictionary<string, Ellipse> _dots = new();

    // 分类样式：登记节点卡片内受 Node.Title / Node.Port 控制的 TextBlock，
    // 连同各自的"主题默认 Brush/原字号"一起记住——清除用户覆盖时才能精确回到原外观。
    private readonly record struct StyledText(TextBlock Block, IBrush DefaultForeground, double DefaultSize);
    private readonly Dictionary<string, List<StyledText>> _nodeTitleTexts = new();
    private readonly Dictionary<string, List<StyledText>> _nodePortTexts = new();
    private sealed class PreviewSlot
    {
        public Border Box = null!;
        public Image? Img;                       // 2D 缩略图
        public Sdk.Ui.ICloudPreview? Cloud;      // 3D 迷你视图（经 Sdk 预览契约创建）
        public ImagePayload? LastImage;
        public CloudPayload? LastCloud;
    }

    private readonly Dictionary<string, PreviewSlot> _previewSlots = new();
    private readonly Dictionary<string, Button> _previewExportButtons = new();
    private readonly Dictionary<string, TextBox> _previewNameBoxes = new();   // draw 卡片变量名框（默认名跟随输入）

    private enum DragMode { None, Pan, Node, Connect, Resize, ScopeSelect, Marquee, EdgeBend, ScopeMove, ScopeResize }
    private Point _scopeStart;          // 框选起点（世界坐标）
    private Rectangle? _rubberBand;     // 框选橡皮筋（临时）
    private readonly HashSet<string> _selectedNodes = new();   // 左键框选的多选集合（卡片蓝框高亮）

    // 连线形状拖动：在按下处插入/命中锚点，拖动该锚点实现局部变形（端点不变）
    private Connection? _bendEdge;
    private AnchorPoint? _dragAnchor;              // 正在拖的锚点
    private Point _dragAnchorPrev;                 // 锚点上次位置（增量基准）
    private DragMode _mode = DragMode.None;
    private double _resizeStartW;   // Resize 按压时的卡片宽（增量基于起点；ComfyUI 式仅宽度可拉）
    private Point _lastScreen;
    private bool _panLogged;        // 中键平移诊断：每次拖动只记一次日志
    private bool _ctrlDown;         // 按住 Ctrl = 平移模式（Ctrl+左键拖动平移画布，触摸板友好；仅用于手型光标提示）
    private string? _dragNode;
    private (string Node, string Port, PortType Type)? _pending;
    private string? _selectedNode;   // 选中卡片（Del 删除目标）
    private Connection? _selectedEdge;   // 选中的连线（Del 删除目标；点画布/卡片取消）
    private readonly Dictionary<(string NodeId, string Port, bool Input), Ellipse> _portDots = new();   // 端口点实际控件（连线锚点以其布局位置为准）
    private string? _clipNode;       // 卡片剪贴板（Ctrl+C 的节点片段 JSON）
    private int _pasteSeq;           // 连续粘贴的级联偏移序号

    private bool _autoRun = false;   // 自动运行默认关（用户定案）：改参数不自动重跑，手动 ▶ 运行
    private bool _running;
    private string _algorithmsDir = "";

    /// <summary>本页加载的算法文件路径（null = 未加载文件的新页面）——用于"已打开则跳转"去重。</summary>
    public string? LoadedPath { get; private set; }

    /// <summary>只读模式（加载锁定的算法）：禁止改参数/连线/节点，保存按钮变「复制副本」。</summary>
    private bool _readOnly;
    private Button _saveBtn = null!;
    private Button _runBtn = null!;    // 运行状态视觉反馈：运行中变绿
    private Button _stopBtn = null!;   // 运行状态视觉反馈：空闲置灰禁用
    private Button _toOperatorBtn = null!;   // 转为算子：已是算子后按钮文案反馈
    /// <summary>卡片参数显示刷新回调：(节点Id, 参数名) → 设置卡片编辑器显示。右侧属性面板编辑时调用。</summary>
    private readonly Dictionary<(string NodeId, string Param), Action<string>> _paramRefreshers = new();

    private static readonly IBrush RunActiveBrush = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x2E, 0x8B, 0x3E));
    private const long MinRunVisibleMs = 600;   // 运行态最短可见时长（瞬间完成的流水线也保持反馈）

    /// <summary>算法保存成功后触发（文件名, 完整路径）—— 算子库据此新增"算法"条目并即时注册子流程算子。</summary>
    public event Action<string, string>? AlgorithmSaved;

    /// <summary>设置算法保存目录（宿主 config/algorithms）。</summary>
    public void SetAlgorithmsDir(string dir) => _algorithmsDir = dir;

    /// <summary>获取算子库现有栏目列表（转算子时供用户选择归属栏目）。由插件注入。</summary>
    public Func<IReadOnlyList<string>>? GroupSource { get; set; }
    private readonly DispatcherTimer _debounce;
    private CancellationTokenSource? _runCts;
    private bool _fitViewPending;   // 打开流水线后待适配视野：视口布局就绪时执行一次

    private static readonly Brush Hairline = ThemeService.Current.AdaptiveBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
    private static readonly Brush DimText = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x9D, 0x9D, 0x9D));

    public NodeEditorView(IBus bus, Action<string> log)
    {
        _bus = bus;
        _log = log;
        GraphExecutor.busPublish = (t, v) => _bus.Publish(t, v);
        GraphExecutor.PreviewReady += OnNodePreview;   // draw 卡片内嵌预览（按 nodeId 过滤本页卡片）

        _world.Children.Add(_scopeLayer);   // 最底层：循环作用域虚线框（双击可编辑）
        _scopeLayer.IsHitTestVisible = true;
        _world.Children.Add(_edges);
        _edges.IsHitTestVisible = true;   // 连线需要可点击选中（节点层在其后添加，仍优先命中节点）
        _world.Children.Add(_tempLayer);
        _tempLayer.IsHitTestVisible = false;
        _world.Children.Add(_nodesLayer);
        // 关键：Avalonia 的 RenderTransformOrigin 默认是元素中心(50%,50%)，缩放会绕 _world 中心进行，
        // 但本类所有坐标公式（FitAll/滚轮缩放/中键平移/坐标反算）都假设绕原点(0,0)：
        //     screen = world * scale + translate
        // 若留默认值，缩放中心偏移会让平移被抵消——表现就是点\"视野内\"后卡片整体跑出视口\"消失\"。
        // 显式设为 0,0 使实际变换与公式严格一致。
        _world.RenderTransformOrigin = new RelativePoint(0, 0, RelativeUnit.Relative);
        _world.RenderTransform = new TransformGroup { Children = { _scaleT, _transT } };

        _editor = new Border
        {
            Background = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x14, 0x14, 0x19)),
            Child = _world,
            ClipToBounds = true,
            Focusable = true,   // 点画布即聚焦：Ctrl+S 等快捷键可达本视图
        };

        // 连线几何控制器（第一刀迁出）：共享状态经构造注入（View 单点传入，禁止 Controller 互引）——
        // 与 Cloud3D V3 CloudToolbarController 同模式；选中连线/拖线端点/锚点拖拽状态机经委托读写，仍归 View 所有。
        _edgeGeom = new EdgeGeometryController(
            _graph, _edges, _world, _tempLayer, _portDots,
            () => _selectedEdge, SelectEdge,
            RefreshPreviewNames,
            () => _editor.Focus(),
            () => _pending,
            BeginEdgeBend,
            _log);

        // 循环作用域控制器（第二刀迁出）：共享状态经构造注入（View 单点传入，禁止 Controller 互引）——
        // 与第一刀 EdgeGeometryController 同模式；作用域编辑态归控制器所有，进入拖拽
        // （_mode = ScopeMove/ScopeResize + 指针捕获）经注入委托回调，拖拽状态机仍归 View 所有。
        _scopes = new NodeScopeController(
            _graph, _scopeLayer, _world,
            () => _readOnly,
            () => LoadedPath,
            _log,
            e => { _mode = DragMode.ScopeMove; e.Pointer.Capture(this); },
            e => { _mode = DragMode.ScopeResize; e.Pointer.Capture(this); });

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        root.Children.Add(BuildToolbar());
        _editor.SetValue(Grid.RowProperty, 1);
        root.Children.Add(_editor);
        Content = root;

        // 布局就绪后若有待办视野适配（打开流水线时登记），执行一次。
        // 打开瞬间 _editor.Bounds 可能为 0，FitAll 会早退；LayoutUpdated 保证视口尺寸有效后再适配。
        LayoutUpdated += (_, _) =>
        {
            if (!_fitViewPending) return;
            if (_editor.Bounds.Width <= 0 || _editor.Bounds.Height <= 0) return;
            _fitViewPending = false;   // 一次性：只适配一次，之后用户可自由平移缩放
            FitAllNodesInView();
        };

        // Ctrl 按住状态：仅用于手型光标提示；松开/失焦必须清掉，避免光标卡在 Hand
        // 真正的平移判定在 EditorPressed 里直接读 e.KeyModifiers.Control，不依赖此状态（更可靠）
        KeyUp += (_, e) =>
        {
            if (e.Key is Key.LeftCtrl or Key.RightCtrl) { _ctrlDown = false; _editor.Cursor = Cursor.Default; }
        };
        LostFocus += (_, _) => { _ctrlDown = false; _editor.Cursor = Cursor.Default; };   // 切走焦点时兜底复位

        // Ctrl+S = 保存（已加载文件直接写回；新页面弹另存对话框；锁定页复制副本）
        KeyDown += (_, e) =>
        {
            // 按住 Ctrl：光标变手型提示可平移（Ctrl 组合键仍需照常处理，不 return）
            if (e.Key is Key.LeftCtrl or Key.RightCtrl && !_ctrlDown)
            {
                _ctrlDown = true;
                _editor.Cursor = new Cursor(StandardCursorType.Hand);
            }
            if (e.Key == Key.S && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                e.Handled = true;
                _ = SaveOrCopyAsync();
            }
            else if (e.Key == Key.Delete && !e.Handled && !_readOnly && _scopes.HasEditScope)
            {
                // 作用域编辑态 Del = 清除该循环节点的作用域框（回退连线闭包作用域）——优先于删节点
                e.Handled = true;
                _scopes.ClearEditScope();
            }
            else if (e.Key == Key.Back && !e.Handled && !_readOnly && _selectedEdge is { } resetEdge)
            {
                // Backspace = 重置选中连线的形状（清锚点+Bend，恢复直线），不删除连线本身
                e.Handled = true;
                resetEdge.Anchors.Clear();
                resetEdge.Bend = resetEdge.Bend2 = 0;
                RedrawEdges();
                SaveScopeConfig();
                _log("已重置连线形状为直线（锚点已清除）；Del 才是删除连线");
            }
            else if (e.Key == Key.Delete && !e.Handled && !_readOnly && _selectedEdge is { } edge)
            {
                e.Handled = true;
                var fromNode = _graph.FindNode(edge.FromNode);
                var toNode = _graph.FindNode(edge.ToNode);
                _graph.Connections.RemoveAll(c => ReferenceEquals(c, edge));
                _selectedEdge = null;
                RedrawEdges();
                ScheduleAutoRun();
                if (fromNode is not null && toNode is not null)
                    _log($"删除连线「{NodeDefs.Map[fromNode.DefId].Name} → {NodeDefs.Map[toNode.DefId].Name}」");
            }
            else if (e.Key == Key.Delete && !e.Handled && !_readOnly && _selectedNodes.Count > 1)
            {
                // 框选多选：一次删除全部（先清空集合与选中态，避免删节点时逐个触发残留高亮）
                e.Handled = true;
                var ids = _selectedNodes.ToList();
                _selectedNodes.Clear();
                SelectCard(null);
                int n = 0;
                foreach (var id in ids) { DeleteNode(id); n++; }
                _log($"已删除框选的 {n} 个算子卡片");
            }
            else if (e.Key == Key.Delete && !e.Handled && !_readOnly && _selectedNode is { } sel)
            {
                e.Handled = true;
                SelectCard(null);
                DeleteNode(sel);
            }
            else if (e.Key == Key.A && e.KeyModifiers.HasFlag(KeyModifiers.Control) && !e.Handled
                     && e.Source is not TextBox)
            {
                // Ctrl+A：全选所有算子卡片（框选多选的键盘快捷方式）
                e.Handled = true;
                SelectAllNodes();
            }
            else if (e.Key == Key.C && e.KeyModifiers.HasFlag(KeyModifiers.Control) && !e.Handled
                     && e.Source is not TextBox)
            {
                // 多选优先：框选/Ctrl+A 的整组一起复制；否则退回主选中单节点
                var ids = (_selectedNodes.Count > 0
                    ? _selectedNodes.ToList()
                    : (_selectedNode is not null ? new List<string> { _selectedNode } : new List<string>()))
                    .Where(id => _graph.FindNode(id) is not null).Distinct().ToList();
                if (ids.Count == 0) return;
                e.Handled = true;
                _clipNode = _graph.CopyNodesToJson(ids);
                _pasteSeq = 0;
                _log(ids.Count > 1
                    ? $"已复制 {ids.Count} 个节点——Ctrl+V 粘贴整组（含组内连线）"
                    : $"已复制节点「{NodeDefs.Map[_graph.FindNode(ids[0])!.DefId].Name}」——Ctrl+V 粘贴副本");
            }
            else if (e.Key == Key.V && e.KeyModifiers.HasFlag(KeyModifiers.Control) && !e.Handled
                     && _clipNode is not null && !_readOnly && e.Source is not TextBox)
            {
                e.Handled = true;
                _pasteSeq++;
                var pasted = _graph.PasteNodes(_clipNode, 24 * _pasteSeq, 24 * _pasteSeq);
                if (pasted.Count == 0) return;
                foreach (var n in pasted)
                    BuildCard(n, NodeDefs.Map[n.DefId]);
                RedrawEdges();   // 组内连线也要画出来（单节点粘贴时为空，零开销）
                // 粘贴出的整组成为新的当前选中：单节点走单选，多节点走多选高亮
                if (pasted.Count == 1) SelectCard(pasted[0].Id);
                else SetMultiSelection(pasted.Select(n => n.Id));
                ScheduleAutoRun();
                _log(pasted.Count > 1
                    ? $"已粘贴 {pasted.Count} 个节点（含组内连线）"
                    : $"已粘贴节点「{NodeDefs.Map[pasted[0].DefId].Name}」");
            }
        };

        // 画布平移 / 缩放
        // 用 handledEventsToo 保证即使按在卡片/端口/参数 TextBox 上（子控件已把事件
        // 标记 Handled），按压/移动/释放仍能冒泡到 _editor / this，中键平移不失效。
        _editor.AddHandler(PointerPressedEvent, EditorPressed, RoutingStrategies.Bubble, true);
        _editor.PointerWheelChanged += EditorWheel;
        AddHandler(PointerMovedEvent, OnPointerMoved, RoutingStrategies.Bubble, true);
        AddHandler(PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Bubble, true);

        // 端口锚点依赖布局：卡片尺寸变化（如预览区出现）/标签激活后的首次布局都要补画连线
        _world.LayoutUpdated += (_, _) =>
        {
            if (_edgeGeom.ConsumeLayoutDirty()) RedrawEdges();   // 脏标记迁至 EdgeGeometryController（取走即清）
        };

        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _debounce.Tick += (_, _) => { _debounce.Stop(); if (_autoRun) RunGraph(); };

        // 画布接收算子库拖拽
        _editor.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = e.Data.Contains(DragFormat) || e.Data.Contains(PipelineFormat)
                ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        _editor.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            if (_readOnly) { _log("算法已锁定（只读），解锁或复制副本后才能修改"); return; }
            var p = e.GetPosition(_world);
            if (e.Data.Contains(DragFormat))
            {
                AddNodeAtCenter((string)e.Data.Get(DragFormat)!, p.X, p.Y);
                e.Handled = true;
            }
            else if (e.Data.Contains(PipelineFormat) && e.Data.Get(PipelineFormat) is string path && File.Exists(path))
            {
                PasteGraphFile(path, p);   // 拖入已保存的算法 = 展开整段编排
                e.Handled = true;
            }
        });

        // 分类样式变更即时刷新节点标题/端口文字；Dispose 时退订。
        UiStyleService.Current.StyleChanged += RefreshNodeTextStyles;
    }

    /// <summary>释放 draw 卡片内嵌的 3D 预览控件（每个持有一个 GL 上下文）。
    /// 必须在任何会丢弃卡片的路径调用：删除节点/重建全部/清空/销毁视图，
    /// 否则每次运行或重开流水线都会泄漏一个 GL 上下文，累积到驱动上限后新预览创建失败（显示"无 GL 上下文"）。</summary>
    private void DisposePreview(string nodeId)
    {
        if (_previewSlots.Remove(nodeId, out var slot))
        {
            try { slot.Cloud?.Dispose(); } catch { }
            slot.Cloud = null;
        }
    }

    private void DisposeAllPreviews()
    {
        foreach (var id in _previewSlots.Keys.ToList()) DisposePreview(id);
    }

    public void Dispose()
    {
        DisposeAllPreviews();   // 释放所有内嵌 3D 预览的 GL 上下文（随标签页关闭）
        UiStyleService.Current.StyleChanged -= RefreshNodeTextStyles;
        _nodeTitleTexts.Clear();
        _nodePortTexts.Clear();

        // 视图销毁时若仍在全屏，恢复窗口并解绑 Esc 监听，避免残留
        if (_fullscreenWindow is { } win)
        {
            if (_fullscreenKeyHandler is not null) win.KeyDown -= _fullscreenKeyHandler;
            if (win.WindowState == WindowState.FullScreen) win.WindowState = _fullscreenPrevState;
            _fullscreenWindow = null;
            _fullscreenKeyHandler = null;
        }
    }

    // ==================== 工具栏 ====================

    // 工具栏图标（纯图标按钮，名称在 ToolTip）
    private const string IconRun = "▶";       // 运行
    private const string IconRunning = "⏸";   // 运行中（点击/状态指示）
    private const string IconStop = "■";       // 停止
    private const string IconAuto = "⚡";      // 自动运行
    private const string IconSave = "💾";      // 保存算法
    private const string IconCopy = "📋";      // 复制副本（只读）
    private const string IconClear = "🧹";     // 清空画布（扫帚，比垃圾桶更贴切"清扫"）
    private const string IconExport = "⬇";     // 导出 C++
    private const string IconToOp = "⬆";       // 转为算子
    private const string IconIsOp = "✓";       // 已是算子
    private const string IconFullscreen = "⛶"; // 全屏（Esc 退出）
    private const string IconFit = "⊡";        // 视野内（全部节点落入视口）

    private Button? _autoBtn;
    private readonly List<Button> _toolIconButtons = new();  // 工具栏图标按钮（样式刷新用）
    private Window? _fullscreenWindow;         // 当前由本视图切入全屏的窗口
    private WindowState _fullscreenPrevState = WindowState.Normal;   // 进入全屏前的窗口状态
    private EventHandler<KeyEventArgs>? _fullscreenKeyHandler;   // Esc 退出全屏的窗口级监听

    private Control BuildToolbar()
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

        // ＋ 添加节点 / 示例图 已移除（用户定案）：建节点走算子库拖拽/单击；示例不再预置
        var runBtn = ToolIcon(IconRun, "运行流水线");
        runBtn.Click += (_, _) => RunGraph();
        _runBtn = runBtn;
        bar.Children.Add(runBtn);

        var stopBtn = ToolIcon(IconStop, "停止运行");
        stopBtn.Click += (_, _) =>
        {
            if (!_running || _runCts is null) { _log("当前没有正在执行的流水线"); return; }
            _runCts.Cancel();   // RunGraph 捕获取消并记日志"流水线已取消"
        };
        _stopBtn = stopBtn;
        bar.Children.Add(stopBtn);
        SetRunState(false);   // 初始：停止钮置灰禁用

        var autoBtn = ToolIcon(IconAuto, "自动运行：关");
        _autoBtn = autoBtn;
        UpdateAutoVisual(autoBtn);
        autoBtn.Click += (_, _) =>
        {
            _autoRun = !_autoRun;
            UpdateAutoVisual(autoBtn);
            _log($"自动运行已{(_autoRun ? "开启" : "关闭")}");
        };
        bar.Children.Add(autoBtn);

        var saveBtn = ToolIcon(IconSave, "保存算法");
        saveBtn.Click += (_, _) => _ = SaveOrCopyAsync();
        _saveBtn = saveBtn;
        bar.Children.Add(saveBtn);

        var clearBtn = ToolIcon(IconClear, "清空画布");
        clearBtn.Click += async (_, _) =>
        {
            if (_readOnly) { _log("算法已锁定（只读），解锁或复制副本后才能修改"); return; }
            if (_graph.Nodes.Count == 0 && _graph.Connections.Count == 0) { _log("画布已是空的"); return; }
            var owner = TopLevel.GetTopLevel(this) as Window;
            bool confirmed = await ConfirmDialog.ShowAsync(
                owner, "清空画布",
                $"将移除当前页面全部 {_graph.Nodes.Count} 个算子和 {_graph.Connections.Count} 条连线，且无法撤销。确定继续？",
                "清空", danger: true);
            if (confirmed) ClearAll();
        };
        bar.Children.Add(clearBtn);

        var exportCppBtn = ToolIcon(IconExport, "导出 C++ 工程");
        exportCppBtn.Click += (_, _) => _ = ExportCppAsync();
        bar.Children.Add(exportCppBtn);

        var toOpBtn = ToolIcon(IconToOp, "转为算子");
        toOpBtn.Click += (_, _) => _ = ToOperatorAsync();
        _toOperatorBtn = toOpBtn;
        bar.Children.Add(toOpBtn);

        // —— 视图操作组 ——
        var fitBtn = ToolIcon(IconFit, "视野内：所有算子卡片落入视口");
        fitBtn.Click += (_, _) => FitAllNodesInView();
        bar.Children.Add(fitBtn);

        var fullBtn = ToolIcon(IconFullscreen, "全屏（Esc 退出）");
        fullBtn.Click += (_, _) => ToggleFullscreen();
        bar.Children.Add(fullBtn);

        return new Border
        {
            Background = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x23, 0x23, 0x26)),
            BorderBrush = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x31, 0x31, 0x35)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 8, 12, 8),
            Child = bar,
        };
    }

    private static Button Ghost(string text)
    {
        var b = new Button { Content = text };
        b.Classes.Add("ghost");
        return b;
    }

    /// <summary>
    /// macOS 工具栏纯图标按钮：固定小方块 + 统一图标尺寸，完整名称放 ToolTip。
    /// 图标用 Viewbox 归一化到 15×15，避免 emoji 在不同字体下大小不一。
    /// </summary>
    private Button ToolIcon(string icon, string tip)
    {
        var b = new Button
        {
            Width = 30, Height = 26, Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = new Viewbox
            {
                Width = 15, Height = 15, Stretch = Stretch.Uniform,
                Child = new TextBlock
                {
                    Text = icon, FontSize = 13,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            },
        };
        b.Classes.Add("ghost");
        ToolTip.SetTip(b, tip);
        _toolIconButtons.Add(b);
        ApplyToolbarIconSize(b);
        return b;
    }

    /// <summary>工具栏图标尺寸跟随样式项：字号 13 = 原尺寸，按比例缩放按钮与 Viewbox。</summary>
    private void ApplyToolbarIconSize(Button? only = null)
    {
        var size = UiStyleService.Current.FontSize(UiStyleCatalog.NodeToolbarIcon, 13);
        var scale = size / 13.0;
        void ApplyOne(Button b)
        {
            b.Width = Math.Max(18, 30 * scale);
            b.Height = Math.Max(16, 26 * scale);
            if (b.Content is Viewbox vb)
            {
                vb.Width = vb.Height = Math.Max(10, 15 * scale);
                if (vb.Child is TextBlock tb) tb.FontSize = size;
            }
        }
        if (only is not null) ApplyOne(only);
        else foreach (var b in _toolIconButtons) ApplyOne(b);
    }

    /// <summary>更新自动运行按钮：开=亮色前景，关=灰色前景；ToolTip 显示状态。</summary>
    private void UpdateAutoVisual(Button btn)
    {
        btn.Opacity = _autoRun ? 1.0 : 0.45;
        ToolTip.SetTip(btn, _autoRun ? "自动运行：开（点击关闭）" : "自动运行：关（点击开启）");
    }

    /// <summary>替换图标按钮的图标字符（保留 Viewbox 结构）并同步 ToolTip。</summary>
    private static void SetIcon(Button btn, string icon, string? tip = null)
    {
        if (btn.Content is Viewbox vb && vb.Child is TextBlock tb)
            tb.Text = icon;
        if (tip is not null) ToolTip.SetTip(btn, tip);
    }

    /// <summary>视野内：调整缩放和平移，使所有算子卡片落入当前视口（留 8% 边距）。</summary>
    private void FitAllNodesInView()
    {
        if (_graph.Nodes.Count == 0) { _log("画布为空，无需调整视野"); return; }
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        int counted = 0, skipped = 0;
        foreach (var n in _graph.Nodes)
        {
            // 过滤 NaN/Inf 坐标：单个坏节点会把整个包围盒污染成 NaN → scale=NaN → 画布渲染异常
            if (!double.IsFinite(n.X) || !double.IsFinite(n.Y)) { skipped++; continue; }
            // card.Bounds 是未经 RenderTransform 的布局尺寸，与 n.X/n.Y 同为世界坐标单位
            double w = _cards.TryGetValue(n.Id, out var card) && card.Bounds.Width > 0 ? card.Bounds.Width : (n.Width ?? AutoCardWidth(NodeDefs.Map[n.DefId]));
            double h = _cards.TryGetValue(n.Id, out var c2) && c2.Bounds.Height > 0 ? c2.Bounds.Height : 160;
            if (!double.IsFinite(w) || w <= 0) w = CardW;
            if (!double.IsFinite(h) || h <= 0) h = 160;
            minX = Math.Min(minX, n.X);
            minY = Math.Min(minY, n.Y);
            maxX = Math.Max(maxX, n.X + w);
            maxY = Math.Max(maxY, n.Y + h);
            counted++;
        }
        if (counted == 0 || !double.IsFinite(minX)) { _log("节点坐标无效，无法计算视野"); return; }
        var vp = _editor.Bounds;
        if (vp.Width <= 0 || vp.Height <= 0) { _log("视口尚未就绪，请稍后再试"); return; }

        double contentW = Math.Max(1, maxX - minX), contentH = Math.Max(1, maxY - minY);
        const double margin = 0.92;
        double scale = Math.Min(vp.Width / contentW, vp.Height / contentH) * margin;
        // 关键：Fit-to-view 只负责"把内容全部纳入视野"，不该放大超过 1:1。
        // 上限 2.5 会把单个小卡片（如 t1 的 204px 宽）放大 2.5 倍，卡片被推到视口外 → 看似"消失"。
        // 上限设为 1.0：内容小则保持原尺寸居中，内容大则缩小适配。
        scale = Math.Clamp(scale, 1e-4, 1.0);
        // 自我校正：中心对齐时内容占屏 = content*scale，必须 <= 视口*margin。
        // 若被 clamp 下限卡住（有节点被拖到极远处、所需 scale 极小），这里强制回退到能全部落入的值。
        if (contentW * scale > vp.Width * margin || contentH * scale > vp.Height * margin)
            scale = Math.Min(vp.Width * margin / contentW, vp.Height * margin / contentH);
        _scaleT.ScaleX = _scaleT.ScaleY = scale;
        double cx = (minX + maxX) / 2, cy = (minY + maxY) / 2;
        _transT.X = vp.Width / 2 - cx * scale;
        _transT.Y = vp.Height / 2 - cy * scale;
        // 诊断：按变换公式推算内容最终落在视口的屏幕矩形（screen = world*scale + trans）
        double sx0 = minX * scale + _transT.X, sy0 = minY * scale + _transT.Y;
        double sx1 = maxX * scale + _transT.X, sy1 = maxY * scale + _transT.Y;
        _log($"视野已调整：{counted} 个节点（内容 {contentW:F0}×{contentH:F0}，视口 {vp.Width:F0}×{vp.Height:F0}，缩放 {scale:F3}×，屏幕矩形 ({sx0:F0},{sy0:F0})-({sx1:F0},{sy1:F0})）" +
             (skipped > 0 ? $"，跳过 {skipped} 个坐标无效节点" : ""));
    }

    /// <summary>切换_fullscreen：本视图所在窗口进入全屏；Esc 退出并恢复原窗口状态。</summary>
    private void ToggleFullscreen()
    {
        var win = TopLevel.GetTopLevel(this) as Window;
        if (win is null) { _log("无法获取顶层窗口，全屏不可用"); return; }

        // 已在全屏 → 退出
        if (_fullscreenWindow is not null && ReferenceEquals(_fullscreenWindow, win) &&
            win.WindowState == WindowState.FullScreen)
        {
            ExitFullscreen();
            return;
        }

        // 进入全屏：记录窗口与原状态，挂窗口级 Esc 监听（画布内任意焦点都能响应）
        // 若本视图之前挂在别的窗口上（页面重开等），先清理旧监听
        if (_fullscreenWindow is not null && _fullscreenKeyHandler is not null)
            _fullscreenWindow.KeyDown -= _fullscreenKeyHandler;
        _fullscreenWindow = win;
        _fullscreenPrevState = win.WindowState;
        _fullscreenKeyHandler = (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                ExitFullscreen();
            }
        };
        win.KeyDown += _fullscreenKeyHandler;
        win.WindowState = WindowState.FullScreen;
        _log("已进入全屏（Esc 退出）");
    }

    private void ExitFullscreen()
    {
        if (_fullscreenWindow is not { } win) return;
        if (_fullscreenKeyHandler is not null) win.KeyDown -= _fullscreenKeyHandler;
        _fullscreenKeyHandler = null;
        if (win.WindowState == WindowState.FullScreen)
            win.WindowState = _fullscreenPrevState;
        _fullscreenWindow = null;
        _log("已退出全屏");
    }

    // ==================== 坐标 / 视图 ====================

    private Point ViewportCenter()
    {
        var c = _editor.Bounds.Center;
        return new Point((c.X - _transT.X) / _scaleT.ScaleX, (c.Y - _transT.Y) / _scaleT.ScaleY);
    }

    private void EditorPressed(object? sender, PointerPressedEventArgs e)
    {
        // 中键：无论按在画布空白、卡片头部、端口还是参数 TextBox 上，一律进入画布平移。
        // 必须放在 e.Handled 判断之前——子控件经常把中键按压标记为已处理。
        // 关键：这里不设置 e.Handled。之前"隧道 + Handled"方案之所以按下无反应/拖动失效，
        // 是因为标记 Handled 后 Avalonia 不再把后续 PointerMoved 路由到捕获元素。
        var pressProps = e.GetCurrentPoint(_editor).Properties;
        bool ctrlPan = e.KeyModifiers.HasFlag(KeyModifiers.Control) && pressProps.IsLeftButtonPressed;
        if (pressProps.IsMiddleButtonPressed || ctrlPan)
        {
            // 中键拖动 或 Ctrl+左键拖动 = 平移画布（任意位置，含卡片/端口/输入框上）
            // 直接读 e.KeyModifiers 判定 Ctrl，不依赖 KeyDown 状态（焦点在别处时也能平移）
            _mode = DragMode.Pan;
            _lastScreen = e.GetPosition(this);
            _panLogged = false;
            e.Pointer.Capture(this);
            e.Handled = true;   // 吞掉按压，避免 Ctrl+左键同时触发卡片选中/连线
            _editor.Focus();
            _log($"平移开始（{(pressProps.IsMiddleButtonPressed ? "中键" : "Ctrl+左键")}，源={e.Source?.GetType().Name ?? "null"}）");
            return;
        }
        // 连线等子元素已 Handled 的事件不处理，避免冒泡到这里把刚选中的连线又清空
        if (e.Handled) return;
        SelectCard(null);
        SelectEdge(null);   // 点画布空白同时取消连线选中（内部去重，无选中时零开销）
        ClearMultiSelect(); // 点空白清空框选多选（把卡片蓝框恢复）
        _scopes.ExitEditScope();   // 退出作用域编辑态（未在编辑时内部直接返回，零开销）
        var props = e.GetCurrentPoint(_editor).Properties;
        // 仅空白画布（world/_editor 自身）触发平移/框选；节点、滑块等内部 Border 不得抢捕获
        bool onBackground = ReferenceEquals(e.Source, _world) || ReferenceEquals(e.Source, _editor) ||
                            ReferenceEquals(e.Source, _edges) || ReferenceEquals(e.Source, _scopeLayer);
        if (props.IsRightButtonPressed && onBackground && !_readOnly)
        {
            // 右击空白拖动 = 框选循环作用域（松开时赋给框内最近的循环节点）
            _mode = DragMode.ScopeSelect;
            _scopeStart = e.GetPosition(_world);
            e.Pointer.Capture(this);
            e.Handled = true;
            _editor.Focus();
        }
        else if (props.IsLeftButtonPressed && onBackground)
        {
            // 左键空白拖动 = 框选区域选中多个算子卡片
            _mode = DragMode.Marquee;
            _scopeStart = e.GetPosition(_world);
            e.Pointer.Capture(this);
            e.Handled = true;
            _editor.Focus();
        }
    }

    private void EditorWheel(object? sender, PointerWheelEventArgs e)
    {
        double old = _scaleT.ScaleX;
        double factor = e.Delta.Y > 0 ? 1.15 : 1 / 1.15;
        double @new = Math.Clamp(old * factor, 0.03, 2.5);
        if (Math.Abs(@new - old) < 0.001) return;

        var mouse = e.GetPosition(_editor);
        double wx = (mouse.X - _transT.X) / old, wy = (mouse.Y - _transT.Y) / old;
        _scaleT.ScaleX = _scaleT.ScaleY = @new;
        _transT.X = mouse.X - wx * @new;
        _transT.Y = mouse.Y - wy * @new;
        e.Handled = true;
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        switch (_mode)
        {
            case DragMode.Pan:
            {
                var p = e.GetPosition(this);
                _transT.X += p.X - _lastScreen.X;
                _transT.Y += p.Y - _lastScreen.Y;
                _lastScreen = p;
                if (!_panLogged)
                {
                    _panLogged = true;
                    _log($"中键平移生效：平移量=({_transT.X:F0},{_transT.Y:F0})");
                }
                break;
            }
            case DragMode.Node when _dragNode is not null:
            {
                var p = e.GetPosition(this);
                double dx = (p.X - _lastScreen.X) / _scaleT.ScaleX;
                double dy = (p.Y - _lastScreen.Y) / _scaleT.ScaleY;
                _lastScreen = p;
                // 多选：拖其中一个 → 框选集合内所有卡片一起移动（主节点也在集合内）
                var moveIds = _selectedNodes.Count > 1 && _selectedNodes.Contains(_dragNode)
                    ? _selectedNodes.ToList() : new List<string> { _dragNode };
                foreach (var id in moveIds)
                {
                    var n = _graph.FindNode(id)!;
                    n.X += dx; n.Y += dy;
                    if (_cards.TryGetValue(id, out var card))
                    {
                        Canvas.SetLeft(card, n.X);
                        Canvas.SetTop(card, n.Y);
                    }
                }
                RedrawEdges();
                break;
            }
            case DragMode.Resize when _dragNode is not null:
            {
                var p = e.GetPosition(this);
                // ComfyUI 式拉伸：仅宽度（行横向跟随变宽、预览随宽放大、字号不变）；
                // 高度恒为内容自适应，不存在独立拉高 → 永无底部空白。增量始终基于按压起点
                double w = Math.Clamp(_resizeStartW + (p.X - _lastScreen.X) / _scaleT.ScaleX, CardW, 900);
                if (_graph.FindNode(_dragNode) is { } rn) rn.Width = w;
                if (_cards.TryGetValue(_dragNode, out var rcard)) rcard.Width = w;
                RedrawEdges();   // 输出端口随宽度右移，连线即时跟随
                break;   // 不更新 _lastScreen：增量始终基于按压起点
            }
            case DragMode.Connect:
            {
                var w = e.GetPosition(_world);
                _edgeGeom.UpdateTempEdge(w);
                break;
            }
            case DragMode.EdgeBend when _bendEdge is not null:
            {
                if (_dragAnchor is not null)
                {
                    // 拖锚点：整个位移直接给该锚点，只有它所在的两段跟手，端点与其它锚点不动
                    var p = e.GetPosition(_world);
                    _dragAnchor.X += p.X - _dragAnchorPrev.X;
                    _dragAnchor.Y += p.Y - _dragAnchorPrev.Y;
                    _dragAnchorPrev = p;
                }
                RedrawEdges();
                break;
            }
            case DragMode.ScopeMove when _scopes.HasEditScope:
            {
                _scopes.MoveScopeDrag(e.GetPosition(_world));
                break;
            }
            case DragMode.ScopeResize when _scopes.HasEditScope:
            {
                _scopes.ResizeScopeDrag(e.GetPosition(_world));
                break;
            }
            case DragMode.ScopeSelect:
            case DragMode.Marquee:
            {
                var w = e.GetPosition(_world);
                double x = Math.Min(_scopeStart.X, w.X), y = Math.Min(_scopeStart.Y, w.Y);
                double width = Math.Abs(w.X - _scopeStart.X), height = Math.Abs(w.Y - _scopeStart.Y);
                _tempLayer.Children.Clear();
                bool marquee = _mode == DragMode.Marquee;
                _rubberBand = new Rectangle
                {
                    Stroke = ThemeService.Current.AdaptiveBrush(marquee
                        ? Color.FromRgb(0x0A, 0x84, 0xFF) : Color.FromRgb(0x7F, 0x77, 0xDD)),
                    StrokeThickness = 1.5,
                    StrokeDashArray = marquee ? null : new AvaloniaList<double> { 5, 3 },
                    Fill = ThemeService.Current.AdaptiveBrush(marquee
                        ? Color.FromArgb(0x20, 0x0A, 0x84, 0xFF) : Color.FromArgb(0x18, 0x7F, 0x77, 0xDD)),
                    IsHitTestVisible = false,
                };
                Canvas.SetLeft(_rubberBand, x);
                Canvas.SetTop(_rubberBand, y);
                _rubberBand.Width = width;
                _rubberBand.Height = height;
                _tempLayer.Children.Add(_rubberBand);
                break;
            }
        }
    }

    private void OnPointerReleased(object? sender, PointerEventArgs e)
    {
        if (_mode == DragMode.ScopeSelect)
        {
            var w = e.GetPosition(_world);
            double x = Math.Min(_scopeStart.X, w.X), y = Math.Min(_scopeStart.Y, w.Y);
            double width = Math.Abs(w.X - _scopeStart.X), height = Math.Abs(w.Y - _scopeStart.Y);
            _tempLayer.Children.Clear();
            _rubberBand = null;
                if (width > 20 && height > 20)
                    _scopes.ApplyScopeRect(new ScopeRect { X = x, Y = y, W = width, H = height });
        }
        else if (_mode == DragMode.Marquee)
        {
            var w = e.GetPosition(_world);
            double x = Math.Min(_scopeStart.X, w.X), y = Math.Min(_scopeStart.Y, w.Y);
            double width = Math.Abs(w.X - _scopeStart.X), height = Math.Abs(w.Y - _scopeStart.Y);
            _tempLayer.Children.Clear();
            _rubberBand = null;
            // 有效框（>6px）才多选；单击空白不框选（EditorPressed 已清空选中）
            if (width > 6 && height > 6)
                ApplyMarqueeSelect(x, y, width, height);
        }
        else if (_mode == DragMode.Connect && _pending is not null)
        {
            var w = e.GetPosition(_world);
            // 只找输入口：拖动起点恒为连线输出侧（点输入口拖动时也已换算成其上游输出）。
            // 允许同节点自连接（模糊输出→模糊输入 = 迭代自反馈，成环检测会自动标 Feedback）。
            var hit = _edgeGeom.HitPort(w, inputsOnly: true);
            // 类型相配才可落；例外：Control 起线（flow.for/while 的「计数」作用域标记）可落任意输入口
            if (hit is { } target && (target.port.Type == _pending.Value.Type || _pending.Value.Type == PortType.Control))
            {
                bool selfLoop = target.node.Id == _pending.Value.Node;
                _graph.Connect(_pending.Value.Node, _pending.Value.Port, target.node.Id, target.port.Name);
                if (selfLoop)
                    _log("已建立自反馈：本节点输出回灌自己的输入（迭代处理，逐轮累积）");
                RedrawEdges();          // 立即显示新连线（否则要等下一次节点拖动才重绘）
                ScheduleAutoRun();
            }
            _edgeGeom.RemoveTempEdge();
        }
        else if (_mode == DragMode.EdgeBend)
        {
            _bendEdge = null;
            _dragAnchor = null;
            if (!_readOnly) SaveScopeConfig();   // 锚点随 pipeline.json 持久化
        }
        else if (_mode is DragMode.ScopeMove or DragMode.ScopeResize)
        {
            _scopes.EndScopeDrag();   // Scope 随 pipeline.json 持久化 + 退出编辑态重画（无手柄）
        }
            _mode = DragMode.None;
            _dragNode = null;
            _pending = null;
            // 拖动时指针被捕获到根元素；不释放会让后续按下（含双击改名）不再路由到卡片头部
            e.Pointer.Capture(null);
        }

    // ==================== 节点卡片 ====================

    /// <summary>
    /// 按算子参数数量/标签内容推算合理的卡片初始宽度：
    /// 参数越多 → 卡片越宽（参数行的编辑器更舒展）；无/少参数 → 收紧不浪费。
    /// 有输出预览（draw 类）保证足够宽展示图像。仅在算子首次放置（node.Width 未拉伸）时生效，
    /// 用户手动拉伸过的宽度优先保留。
    /// </summary>
    private static double AutoCardWidth(NodeDef def)
    {
        // 数量维度：参数每多一个给编辑器+标签多一点余量（封顶 8 个，避免超宽）
        double byCount = 176 + Math.Min(def.Params.Length, 8) * 14;   // 176 .. 288

        // 内容维度：最长标签（参数名/端口名）按 11px 字估算，保证不被裁、编辑器至少 96px
        double maxLabel = 44;
        foreach (var p in def.Params)
            maxLabel = Math.Max(maxLabel, EstimateLabelPx(p.Label) + 12);
        foreach (var port in def.Inputs)
            maxLabel = Math.Max(maxLabel, EstimateLabelPx(port.Name) + 12);
        foreach (var port in def.Outputs)
            maxLabel = Math.Max(maxLabel, EstimateLabelPx(port.Name) + 12);
        double byContent = 20 + maxLabel + 96;   // 左右 padding + 标签列 + 编辑器列

        double w = Math.Max(byCount, byContent);
        if (def.HasPreview) w = Math.Max(w, 250);   // 预览算子留足图像宽度
        return Math.Clamp(w, 176, 320);
    }

    /// <summary>11px 字体的文本估算宽度：CJK 全角≈11px，ASCII≈6px。</summary>
    private static double EstimateLabelPx(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        double px = 0;
        foreach (var c in text) px += c > 0x2E80 ? 11.0 : 6.0;
        return px;
    }

    private NodeInstance AddNode(string defId, double x, double y)
    {
        var def = NodeDefs.Map[defId];
        var node = new NodeInstance
        {
            DefId = def.Id, X = Math.Max(8, x), Y = Math.Max(8, y),
            Width = AutoCardWidth(def),   // 按参数数量自动定宽（用户后续可拉伸覆盖）
        };
        foreach (var p in def.Params)
            node.Params[p.Name] = p.Default;
        _graph.AddNode(node);
        BuildCard(node, def);
        RedrawEdges();
        ScheduleAutoRun();
        _log($"添加节点「{def.Name}」");
        return node;
    }

    /// <summary>以落点为中心添加节点（按该算子的实际宽度居中，避免固定 CardW 造成偏移）。</summary>
    private NodeInstance? AddNodeAtCenter(string defId, double centerX, double centerY)
    {
        if (!NodeDefs.Map.TryGetValue(defId, out var def)) return null;
        return AddNode(defId, centerX - AutoCardWidth(def) / 2, centerY - 30);
    }

    /// <summary>draw 卡片内嵌预览：按 nodeId 路由到本页卡片（执行线程触发，封送 UI）。</summary>
    private void OnNodePreview(string nodeId, object payload)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_previewSlots.TryGetValue(nodeId, out var slot)) return;   // 非本页卡片
            switch (payload)
            {
                case ImagePayload img:
                    slot.LastImage = img;
                    if (slot.Img is { } image)
                    {
                        var wb = new WriteableBitmap(new PixelSize(img.Width, img.Height), new Vector(96, 96), PixelFormats.Bgra8888, AlphaFormat.Opaque);
                        using (var fb = wb.Lock())
                            Marshal.Copy(img.PixelsBgra, 0, fb.Address, Math.Min(img.PixelsBgra.Length, img.Width * img.Height * 4));
                        image.Source = wb;
                        image.IsVisible = true;
                        slot.Box.IsVisible = true;
                    }
                    if (_previewExportButtons.TryGetValue(nodeId, out var btn2d)) btn2d.IsEnabled = true;
                    break;

                case CloudPayload cloud:
                    slot.LastCloud = cloud;
                    if (slot.Cloud is null && Sdk.Ui.PreviewSurfaces.CloudPreview is { } factory)
                    {
                        slot.Cloud = factory(new CloudPayload { Id = "预览", Points = cloud.Points, ColorsRgb = cloud.ColorsRgb, Count = cloud.Count });
                        slot.Box.Child = slot.Cloud.Control;
                        slot.Box.IsVisible = true;
                    }
                    slot.Cloud?.SetCloud(cloud);
                    if (_previewExportButtons.TryGetValue(nodeId, out var btn3d)) btn3d.IsEnabled = true;
                    break;
            }
        });
    }

    /// <summary>draw 卡片「→ 工作台」：把最近预览的输出发布到工作台主题（快速导入）。</summary>
    private void ExportPreview(string nodeId, bool isCloud)
    {
        if (!_previewSlots.TryGetValue(nodeId, out var slot)) return;
        var name = ResolveExportName(nodeId);
        if (isCloud)
        {
            if (slot.LastCloud is not { } cloud) return;
            var exported = new CloudPayload { Id = name, Points = cloud.Points, ColorsRgb = cloud.ColorsRgb, Count = cloud.Count, Source = "流水线预览" };
            _bus.Publish(BusTopics.CloudMerged, exported);
            _log($"已导入 3D 工作台：{name}（{exported.Count:N0} 点）");
        }
        else
        {
            if (slot.LastImage is not { } img) return;
            var exported = new ImagePayload { Id = name, Width = img.Width, Height = img.Height, PixelsBgra = img.PixelsBgra, Source = img.Source };
            _bus.Publish(BusTopics.ImageStitched, exported);
            _log($"已导入 2D 工作台：{name}（{img.Width}×{img.Height}）");
        }
    }

    /// <summary>导入数据名：卡片变量名 &gt; 输入连线源节点名 &gt; 卡片标题。</summary>
    private string ResolveExportName(string nodeId)
    {
        var node = _graph.FindNode(nodeId);
        if (node is not null
            && node.Params.TryGetValue("__varName", out var v)
            && v is string s && !string.IsNullOrWhiteSpace(s))
            return s.Trim();
        var conn = node is null ? null : _graph.FindInputConnection(nodeId, "输入");
        if (conn is not null)
        {
            var src = _graph.FindNode(conn.FromNode);
            if (src is not null)
                return src.Title ?? NodeDefs.Map[src.DefId].Name;
        }
        if (node is null) return "预览";
        return node.Title ?? NodeDefs.Map[node.DefId].Name;
    }

    private static void RegisterStyledText(Dictionary<string, List<StyledText>> store, string nodeId,
        TextBlock block, IBrush defaultForeground, double defaultFontSize)
    {
        if (!store.TryGetValue(nodeId, out var list))
            store[nodeId] = list = new List<StyledText>();
        list.Add(new StyledText(block, defaultForeground, defaultFontSize));
    }

    /// <summary>
    /// 分类样式变更：只改已登记 TextBlock 的字号/字色，不重建卡片——
    /// 避免破坏连线缓存、预览 GL 上下文、拖拽与选中状态。
    /// </summary>
    private void RefreshNodeTextStyles()
    {
        foreach (var list in _nodeTitleTexts.Values)
            foreach (var t in list)
            {
                t.Block.FontSize = UiStyleService.Current.FontSize(UiStyleCatalog.NodeTitle, t.DefaultSize);
                t.Block.Foreground = UiStyleService.Current.Foreground(UiStyleCatalog.NodeTitle, t.DefaultForeground);
            }
        foreach (var list in _nodePortTexts.Values)
            foreach (var t in list)
            {
                t.Block.FontSize = UiStyleService.Current.FontSize(UiStyleCatalog.NodePort, t.DefaultSize);
                t.Block.Foreground = UiStyleService.Current.Foreground(UiStyleCatalog.NodePort, t.DefaultForeground);
            }
        ApplyToolbarIconSize();
    }

    private void BuildCard(NodeInstance node, NodeDef def)
    {
        var dot = new Ellipse { Width = 8, Height = 8, Fill = IdleBrush, VerticalAlignment = VerticalAlignment.Center };
        _dots[node.Id] = dot;
        _cards[node.Id] = BuildCardVisual(node, def, dot);
        _nodesLayer.Children.Add(_cards[node.Id]);
        Canvas.SetLeft(_cards[node.Id], node.X);
        Canvas.SetTop(_cards[node.Id], node.Y);
    }

    private Border BuildCardVisual(NodeInstance node, NodeDef def, Ellipse dot)
    {
        var headerBrush = def.Category switch
        {
            "源" => ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x2F, 0x6B, 0x3A)),
            "输出" => ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x8A, 0x5A, 0x1F)),
            _ => ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x15, 0x5A, 0x8A)),
        };

        var header = new Border
        {
            Background = headerBrush,
            Height = HeaderH,
            CornerRadius = new CornerRadius(8, 8, 0, 0),
            Padding = new Thickness(10, 0, 8, 0),
            Cursor = new Cursor(StandardCursorType.SizeAll),
        };
        var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var titleBlock = new TextBlock
        {
            Text = node.Title ?? def.Name,
            FontSize = UiStyleService.Current.FontSize(UiStyleCatalog.NodeTitle, 12),
            FontWeight = FontWeight.SemiBold,
            Foreground = UiStyleService.Current.Foreground(UiStyleCatalog.NodeTitle, Brushes.White),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 6, 0),
        };
        RegisterStyledText(_nodeTitleTexts, node.Id, titleBlock, Brushes.White, 12);
        headerGrid.Children.Add(titleBlock);
        dot.HorizontalAlignment = HorizontalAlignment.Right;
        dot.SetValue(Grid.ColumnProperty, 1);
        headerGrid.Children.Add(dot);
        header.Child = headerGrid;

        // 头部拖动节点 / 右键删除 / 双击改名
        var dbl = new DoubleClickDetector();
        header.PointerPressed += (_, e) =>
        {
            if (_readOnly)
            {
                _log("算法已锁定（只读），解锁或复制副本后才能拖动/编辑");
                return;   // 锁定算法只读：不拖动/不删除/不改名
            }
            var props = e.GetCurrentPoint(header).Properties;
            if (props.IsRightButtonPressed)
            {
                DeleteNode(node.Id);
                e.Handled = true;
                return;
            }
            if (!props.IsLeftButtonPressed) return;
            if (e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;   // Ctrl+左键 = 平移画布，不拖动本卡片
            // 450ms 内两次左键 = 行内改名（Sdk.Ui.DoubleClickDetector，每卡独立实例避免跨卡误判）
            if (dbl.IsDouble())
            {
                BeginNodeRename(node, headerGrid, titleBlock);
                e.Handled = true;
                return;
            }
            _mode = DragMode.Node;
            _dragNode = node.Id;
            _lastScreen = e.GetPosition(this);
            e.Pointer.Capture(this);
            e.Handled = true;
            RaiseCard(node.Id);
            // 多选组内卡片：保留整组选中态以支持整组拖动；组外卡片才回退单选（清掉多选高亮）
            if (_selectedNodes.Count > 1 && _selectedNodes.Contains(node.Id))
            {
                _selectedNode = node.Id;   // 主选中切到拖动的卡片，属性面板同步
                RefreshNodeProps();
                PushNodeToProps();
            }
            else SelectCard(node.Id);
            // 头部按压=拖动会标记 Handled，卡片级处理器的聚焦条件（!e.Handled）因此失败——
            // 键盘焦点必须在这里补上，否则点标题栏后 Ctrl+C/V/Del 全部不可达（复制失效的根因）
            if (_cards.TryGetValue(node.Id, out var selfCard)) selfCard.Focus();
        };

        var body = new StackPanel { Margin = new Thickness(BodyPad, BodyPad, BodyPad, BodyPad) };

        if (def.HasPreview)
        {
            // 变量名（导入工作台时数据树里的数据名）：空 = 跟随输入源节点名
            var nameBox = new TextBox
            {
                Watermark = "跟随输入", FontSize = 11, Height = 26,
                Padding = new Thickness(6, 1, 6, 1), HorizontalContentAlignment = HorizontalAlignment.Left,
            };
            if (node.Params.TryGetValue("__varName", out var vn) && vn is string vnS && vnS.Length > 0)
                nameBox.Text = vnS;
            else
                nameBox.Text = ResolveExportName(node.Id);   // 默认名直接显示（跟随输入源），不只给灰水印
            if (_readOnly) nameBox.IsEnabled = false;   // 锁定算法只读
            void CommitName()
            {
                var t = nameBox.Text?.Trim() ?? "";
                if (t.Length == 0) node.Params.Remove("__varName");
                else node.Params["__varName"] = t;
            }
            nameBox.KeyDown += (_, ke) => { if (ke.Key == Key.Enter) { CommitName(); nameBox.Focus(); ke.Handled = true; } };
            nameBox.LostFocus += (_, _) => CommitName();
            var nameLabel = new TextBlock
            {
                Text = "名字",
                FontSize = UiStyleService.Current.FontSize(UiStyleCatalog.NodePort, 11),
                Foreground = UiStyleService.Current.Foreground(UiStyleCatalog.NodePort, DimText),
                VerticalAlignment = VerticalAlignment.Center,
                MinWidth = 44, Margin = new Thickness(0, 0, 6, 0),   // CJK 度量偏小（BUG-050）
            };
            RegisterStyledText(_nodePortTexts, node.Id, nameLabel, DimText, 11);
            Grid.SetColumn(nameLabel, 0);
            Grid.SetColumn(nameBox, 1);
            var nameRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(0, 0, 0, 4) };
            nameRow.Children.Add(nameLabel);
            nameRow.Children.Add(nameBox);

            // 内嵌输出预览（draw 卡片）：2D=缩略图；3D=迷你交互视图（Sdk 预览契约）
            var previewBorder = new Border
            {
                Background = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x14, 0x14, 0x19)),
                CornerRadius = new CornerRadius(3),
                IsVisible = false,
            };
            var slot = new PreviewSlot { Box = previewBorder };
            if (def.Id == "draw.3d" && Sdk.Ui.PreviewSurfaces.CloudPreview is { } factory)
            {
                // 3D 迷你视图占位：首帧数据到达时创建（避免无输入时空转）
                slot.Cloud = null;
                previewBorder.Child = new TextBlock
                {
                    Text = "等待点云输入…", FontSize = 11, Foreground = ThemeService.Current.Brush(ThemePalette.Text),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                // 3D 预览无图像纵横比可循：高 = 宽 × CloudPreviewRatio——宽随卡片拉伸时预览区
                // 对角放大（与 2D 图像"高=宽/纵横比"行为对齐）；GL 视口随控件 SizeChanged 自适应
                previewBorder.SizeChanged += (_, e) =>
                {
                    if (e.NewSize.Width > 0)
                        previewBorder.Height = e.NewSize.Width * CloudPreviewRatio;
                };
            }
            else
            {
                // 2D 预览不设固定高：Stretch=Uniform 在定宽约束下自动"宽=卡片宽、高=宽/纵横比"
                // ——拉伸卡片宽度即放大预览（ComfyUI 式），卡片高度随内容自适应
                var previewImage = new Image { Stretch = Stretch.Uniform, IsVisible = false };
                previewBorder.Child = previewImage;
                slot.Img = previewImage;
            }

            // 「→ 工作台」快速导入按钮（收到输出后可用）
            var exportBtn = new Button
            {
                Content = def.Id == "draw.3d" ? "→ 3D 工作台" : "→ 2D 工作台",
                Classes = { "ghost" },
                FontSize = 11,
                IsEnabled = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 4, 0, 0),
            };
            var exportKey = node.Id;
            var exportIsCloud = def.Id == "draw.3d";
            exportBtn.Click += (_, _) => ExportPreview(exportKey, exportIsCloud);
            body.Children.Add(nameRow);
            body.Children.Add(previewBorder);
            body.Children.Add(exportBtn);
            _previewSlots[node.Id] = slot;
            _previewExportButtons[node.Id] = exportBtn;
            _previewNameBoxes[node.Id] = nameBox;
        }

        foreach (var port in def.Inputs)
        {
            body.Children.Add(PortRow(node, port, isInput: true));
        }
        foreach (var port in def.Outputs)
        {
            body.Children.Add(PortRow(node, port, isInput: false));
        }

        foreach (var p in def.Params)
        {
            var editor = BuildParamEditor(node, p);
            var paramLabel = new TextBlock
            {
                Text = p.Label,
                FontSize = UiStyleService.Current.FontSize(UiStyleCatalog.NodePort, 11),
                Foreground = UiStyleService.Current.Foreground(UiStyleCatalog.NodePort, DimText),
                VerticalAlignment = VerticalAlignment.Center,
                // 中文字符度量宽度偏小（"主题"实测 19px、渲染需 22px）会裁掉末字右侧，
                // 保留 4 汉字宽度 + 6px 间距，编辑框也随列对齐
                MinWidth = 44,
                Margin = new Thickness(0, 0, 6, 0),
            };
            RegisterStyledText(_nodePortTexts, node.Id, paramLabel, DimText, 11);
            var prow = new Grid
            {
                Height = ParamH,
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                Children = { paramLabel, editor },
            };
            if (!string.IsNullOrWhiteSpace(p.Description))
                ToolTip.SetTip(prow, p.Description);   // 卡片空间紧：说明走悬浮提示
            body.Children.Add(prow);
            var ed = (Control)editor;
            ed.SetValue(Grid.ColumnProperty, 1);
            ed.Margin = new Thickness(8, 4, 0, 4);
            if (_readOnly) ed.IsEnabled = false;   // 锁定算法只读：参数不可改
        }

        var card = new Border
        {
            Width = node.Width ?? AutoCardWidth(def),   // 角把手拉伸；未拉伸时按参数数量自动定宽（高度恒为内容自适应）
            Background = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x26, 0x26, 0x29)),
            BorderBrush = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x3F, 0x3F, 0x44)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            ClipToBounds = false,
            Focusable = true,   // 选中后获得键盘焦点（Del 删除可达）
        };
        var content = new StackPanel { Children = { header, body } };
        var overlay = new Grid();
        overlay.Children.Add(content);

        // 右下角拉伸手柄（ComfyUI 式）：拖拽改卡片宽度，高度随内容自适应
        var grip = new Border
        {
            Width = 14, Height = 14,
            Background = Brushes.Transparent,   // 透明可命中
            Cursor = new Cursor(StandardCursorType.SizeWestEast),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = new TextBlock
            {
                Text = "◢", FontSize = 9,
                Foreground = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x6E, 0x6E, 0x76)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        ToolTip.SetTip(grip, "拖动调整卡片宽度（预览随宽放大，高度自适应）");
        grip.PointerPressed += (_, e) =>
        {
            if (_readOnly) return;   // 锁定算法只读：不可拉伸
            if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
            _mode = DragMode.Resize;
            _dragNode = node.Id;
            _resizeStartW = card.Width;
            _lastScreen = e.GetPosition(this);
            e.Pointer.Capture(this);
            e.Handled = true;
            SelectCard(node.Id);
        };
        overlay.Children.Add(grip);
        card.Child = overlay;
        // 任意位置按下=选中（handledEventsToo：头部把 Pressed 标记 Handled 用于拖动/改名，这里也要收到）
        card.AddHandler(PointerPressedEvent, (_, e) =>
        {
            // 中键/Ctrl+左键交给画布平移，不改卡片选中态（本处理器 handledEventsToo 会收到，直接跳过）
            if (e.GetCurrentPoint(card).Properties.IsMiddleButtonPressed || e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
            // 多选组内卡片按下不清多选（配合 header 的整组拖动）；组外卡片才回退单选
            if (!(_selectedNodes.Count > 1 && _selectedNodes.Contains(node.Id)))
                SelectCard(node.Id);
            // 只在"无控件处理过该按压"时才把键盘焦点交给卡片（Del 删除可达）。
            // 不能只判 e.Source 类型：TextBox/Button 是模板控件，e.Source 是其模板内元素，
            // 误抢焦点会打断输入框光标和按钮点击（导入失效的根因）。
            if (!e.Handled && e.Source is not TextBox && e.Source is not Button) card.Focus();
        }, RoutingStrategies.Bubble, true);
        return card;
    }

    /// <summary>双击节点头部 → 行内改名（Sdk.Ui.InlineRename 统一组件）；空或等于算子名 = 还原为算子名。</summary>
    private void BeginNodeRename(NodeInstance node, Grid headerGrid, TextBlock titleBlock)
    {
        var def = NodeDefs.Map[node.DefId];
        TextBox box = null!;
        void Restore()
        {
            var idx = headerGrid.Children.IndexOf(box);
            if (idx >= 0) headerGrid.Children.RemoveAt(idx);
            if (!headerGrid.Children.Contains(titleBlock))
            {
                headerGrid.Children.Insert(0, titleBlock);
                titleBlock.SetValue(Grid.ColumnProperty, 0);
            }
        }
        box = InlineRename.Begin(node.Title ?? def.Name,
            t =>
            {
                node.Title = string.IsNullOrEmpty(t) || t == def.Name ? null : t;
                titleBlock.Text = node.Title ?? def.Name;
                Restore();
            },
            Restore);   // Esc = 取消，还原原名
        box.VerticalAlignment = VerticalAlignment.Center;
        headerGrid.Children.Remove(titleBlock);
        headerGrid.Children.Insert(0, box);
        box.SetValue(Grid.ColumnProperty, 0);
    }

    /// <summary>自绘紧凑滑杆：轨道+填充+圆钮全自绘。模板 Slider 的圆钮在紧凑行里会被
    /// 相邻行盖掉下半（多次修复无效），自绘后布局完全可控。
    /// 返回 (控件, 外部设值)；changed 仅在用户交互（点击/拖拽）时回调。</summary>

    private Control PortRow(NodeInstance node, PortDef port, bool isInput)
    {
        var ellipse = new Ellipse
        {
            Width = PortD,
            Height = PortD,
            Fill = EdgeGeometryController.PortBrush(port.Type),
            Stroke = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x14, 0x14, 0x19)),
            StrokeThickness = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        _portDots[(node.Id, port.Name, isInput)] = ellipse;   // 连线锚点=实际布局位置（draw 卡片预览区会推低端口行）

        ellipse.PointerPressed += (_, e) =>
        {
            if (_readOnly) return;   // 锁定算法只读：不允许连线/拆线
            if (!e.GetCurrentPoint(ellipse).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            var w = e.GetPosition(_world);

            if (isInput)
            {
                // 已连线 → 断开并从上游输出重新拖出
                var conn = _graph.FindInputConnection(node.Id, port.Name);
                if (conn is not null)
                {
                    _pending = (conn.FromNode, conn.FromPort, port.Type);
                    _graph.DisconnectInput(node.Id, port.Name);
                    RedrawEdges();
                }
                else
                {
                    _pending = (node.Id, port.Name, port.Type);
                }
            }
            else
            {
                // 输出端口：直接拖出新线（一对多扇出；输入端一对一，接到已占用输入=换源）
                _pending = (node.Id, port.Name, port.Type);
            }

            if (_pending is not null)
            {
                _mode = DragMode.Connect;
                e.Pointer.Capture(this);
                _edgeGeom.StartTempEdge(e.GetPosition(_world));
            }
        };

        // 端口名原先未显式设 Foreground（继承主题文字色），这里用同一主题文字 Brush 作默认值，
        // 用户未设置 Node.Port 时外观与原来完全一致。
        var portTextDefault = ThemeService.Current.Brush(ThemePalette.Text);
        var text = new TextBlock
        {
            Text = port.Name,
            FontSize = UiStyleService.Current.FontSize(UiStyleCatalog.NodePort, 11.5),
            Foreground = UiStyleService.Current.Foreground(UiStyleCatalog.NodePort, portTextDefault),
            VerticalAlignment = VerticalAlignment.Center,
        };
        RegisterStyledText(_nodePortTexts, node.Id, text, portTextDefault, 11.5);

        var row = new Grid { Height = RowH };
        if (isInput)
        {
            // 圆点完整置于卡片内（外伸部分会被裁成半圆），连线端点公式同步内收
            ellipse.HorizontalAlignment = HorizontalAlignment.Left;
            ellipse.Margin = new Thickness(0);
            text.Margin = new Thickness(16, 0, 0, 0);
            text.HorizontalAlignment = HorizontalAlignment.Left;
            row.Children.Add(ellipse);
            row.Children.Add(text);
        }
        else
        {
            ellipse.HorizontalAlignment = HorizontalAlignment.Right;
            ellipse.Margin = new Thickness(0);
            text.Margin = new Thickness(0, 0, 16, 0);
            text.HorizontalAlignment = HorizontalAlignment.Right;
            row.Children.Add(text);
            row.Children.Add(ellipse);
        }
        return row;
    }

    private Control BuildParamEditor(NodeInstance node, ComUI.Sdk.AlgoParam p, bool registerRefresher = true)
    {
        object? current = node.Params.TryGetValue(p.Name, out var v) ? v : p.Default;

        // 编辑值写回节点参数 + 刷新卡片显示（右侧属性面板与卡片双向同步的桥）
        void Write(object? val)
        {
            node.Params[p.Name] = val;
            ScheduleAutoRun();
            if (registerRefresher && _paramRefreshers.TryGetValue((node.Id, p.Name), out var refresh))
                refresh(val?.ToString() ?? "");
        }

        Control editor;
        switch (p.Type)
        {
            case ComUI.Sdk.AlgoParamType.Enum when p.Options is { Length: > 0 } opts:
            {
                var combo = new ComboBox
                {
                    ItemsSource = opts,
                    SelectedItem = current?.ToString(),
                    MinHeight = 26,
                    FontSize = 11.5,
                };
                combo.SelectionChanged += (_, _) => Write(combo.SelectedItem?.ToString() ?? "");
                editor = combo;
                break;
            }
            case ComUI.Sdk.AlgoParamType.Boolean:
            {
                var cb = new CheckBox
                {
                    IsChecked = current is bool b && b,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    MinHeight = 22,
                };
                cb.IsCheckedChanged += (_, _) => Write(cb.IsChecked == true);
                editor = cb;
                break;
            }
            case ComUI.Sdk.AlgoParamType.Int:
            {
                int curV = Convert.ToInt32(current ?? 0);
                var min = p.Min is { } imin ? (int)Math.Round(imin) : int.MinValue;
                var max = p.Max is { } imax2 ? (int)Math.Round(imax2) : int.MaxValue;
                var box = MakeNumBox(FormatNum(curV));
                void Commit()
                {
                    if (double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var nv))
                    {
                        nv = Math.Clamp(Math.Round(nv), min, max);
                        if (Math.Abs(nv - curV) > 1e-9) { curV = (int)nv; node.Params[p.Name] = curV; box.Text = FormatNum(curV); ScheduleAutoRun(); }
                        else box.Text = FormatNum(curV);
                    }
                    else box.Text = FormatNum(curV);
                }
                box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(); e.Handled = true; } };
                box.LostFocus += (_, _) => Commit();
                editor = box;
                break;
            }
            case ComUI.Sdk.AlgoParamType.Number:
            {
                double curV = Convert.ToDouble(current ?? 0.0);
                double min = p.Min ?? double.MinValue, max = p.Max ?? double.MaxValue;
                var box = MakeNumBox(FormatNum(curV));
                void Commit()
                {
                    if (double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var nv))
                    {
                        nv = Math.Clamp(nv, min, max);
                        if (Math.Abs(nv - curV) > 1e-9) { curV = nv; node.Params[p.Name] = nv; box.Text = FormatNum(curV); ScheduleAutoRun(); }
                        else box.Text = FormatNum(curV);
                    }
                    else box.Text = FormatNum(curV);
                }
                box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(); e.Handled = true; } };
                box.LostFocus += (_, _) => Commit();
                editor = box;
                break;
            }
            default:
            {
                var tb = new TextBox { Text = current?.ToString() ?? "", MinHeight = 26, FontSize = 11.5, Padding = new Thickness(6, 2, 6, 2) };
                tb.TextChanged += (_, _) => Write(tb.Text);
                editor = tb;
                break;
            }
        }

        // 卡片显示刷新回调：右侧属性面板编辑时同步卡片数值（面板编辑为权威，卡片为显示）
        if (registerRefresher)
        {
            _paramRefreshers[(node.Id, p.Name)] = display =>
            {
                switch (editor)
                {
                    case TextBox tb: tb.Text = display; break;
                    case ComboBox cb when cb.Items.Cast<object>().Any(o => o?.ToString() == display):
                        cb.SelectedItem = display; break;
                    case CheckBox cb2: cb2.IsChecked = display == "True" || display == "true"; break;
                }
            };
        }
        return editor;
    }

    /// <summary>参数输入框（统一输入模式：无滑杆；带浅底色的可编辑域样式）。</summary>
    private static TextBox MakeNumBox(string text)
    {
        return new TextBox
        {
            Text = text,
            FontSize = 11.5,
            MinHeight = 26,
            Padding = new Thickness(6, 2, 6, 2),
            HorizontalContentAlignment = HorizontalAlignment.Right,
        };
    }


    private static string FormatNum(double v) => Math.Abs(v - Math.Round(v)) < 0.005
        ? Math.Round(v).ToString("F0")
        : v.ToString("F2");

    /// <summary>把卡片提到最上层，避免节点重叠时内容被压住。</summary>
    private void RaiseCard(string nodeId)
    {
        if (!_cards.TryGetValue(nodeId, out var card)) return;
        _nodesLayer.Children.Remove(card);
        _nodesLayer.Children.Add(card);
    }

    /// <summary>在当前视口中心添加一个节点（算子库单击时调用）。返回新节点实例（算子库参数覆盖应用用）。</summary>
    public NodeInstance? AddNodeCentered(string defId)
    {
        var c = ViewportCenter();
        return AddNodeAtCenter(defId, c.X, c.Y);
    }

    /// <summary>「⬆ 转为算子」：把当前流水线标记为算子并保存——宿主启动/重载时注册进算子库
    /// 「子流程」栏目（输入端口=图内需外部数据的节点端口，输出端口=末端节点输出），同步写参数配置文件。</summary>
    private async Task ToOperatorAsync()
    {
        if (_readOnly) { _log("算法已锁定（只读），解锁或复制副本后才能转为算子"); return; }
        if (_graph.Nodes.Count == 0) { _log("当前页面是空的，没有可转为算子的内容"); return; }

        // 选择归属栏目（可输入新栏目名）——用户取消则不转
        var groups = GroupSource?.Invoke() ?? new[] { "子流程" };
        var group = await GroupPickerDialog.ShowAsync(
            TopLevel.GetTopLevel(this) as Window, groups,
            string.IsNullOrWhiteSpace(_graph.OperatorGroup) ? "子流程" : _graph.OperatorGroup);
        if (string.IsNullOrWhiteSpace(group)) { _log("已取消转为算子"); return; }

        _graph.IsOperator = true;
        _graph.OperatorGroup = group!;
        await SaveOrCopyAsync();
        SetIcon(_toOperatorBtn, IconIsOp, $"已是算子（{group}）");
        _log($"已转为算子「{group}」栏目（即时出现在算子库）");
    }

    /// <summary>算子拖拽放置：按屏幕坐标落点创建节点（仅当落点在画布内）。返回新节点实例。</summary>
    public NodeInstance? PlaceNodeAtScreen(string defId, PixelPoint screen)
    {
        if (_editor.GetVisualRoot() is null) { _log("请先切换到流水线页面再放置节点"); return null; }
        var client = _editor.PointToClient(screen);
        if (!_editor.Bounds.Contains(client))
        {
            _log("请在流水线画布区域内放置节点");
            return null;
        }
        var world = _world.PointToClient(screen);
        return AddNodeAtCenter(defId, world.X, world.Y);
    }

    /// <summary>已保存算法拖拽放置：在落点展开整段编排。</summary>
    public void PlacePipelineAtScreen(string path, PixelPoint screen)
    {
        if (_editor.GetVisualRoot() is null) { _log("请先切换到流水线页面再展开算法"); return; }
        var client = _editor.PointToClient(screen);
        if (!_editor.Bounds.Contains(client))
        {
            _log("请在流水线画布区域内展开算法");
            return;
        }
        var world = _world.PointToClient(screen);
        _graph.PasteFromJson(File.ReadAllText(path), world);
        RebuildAllCards();
        RedrawEdges();
        ScheduleAutoRun();
        _log($"已展开算法: {IOPath.GetFileNameWithoutExtension(path)}");
    }

    private void SelectCard(string? nodeId)
    {
        if (_selectedNode == nodeId && _selectedNodes.Count == 0) return;
        if (_selectedNode is { } prev && _cards.TryGetValue(prev, out var prevCard))
            prevCard.BorderBrush = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x3F, 0x3F, 0x44));
        _selectedNode = nodeId;
        // 单选卡片即取消框选多选，并清掉多选残留高亮
        if (_selectedNodes.Count > 0)
        {
            foreach (var id in _selectedNodes)
                if (_cards.TryGetValue(id, out var mc) && id != nodeId)
                    mc.BorderBrush = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x3F, 0x3F, 0x44));
            _selectedNodes.Clear();
        }
        if (nodeId is { } selId && _cards.TryGetValue(selId, out var card))
            card.BorderBrush = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x0A, 0x84, 0xFF));
        RefreshNodeProps();   // 兼容旧的 IPanelParamsProvider 路径（宿主持有本控件实例时原地刷新）
        PushNodeToProps();    // 统一通道：与算子库共用 PropsShow 总线，确保属性栏一定显示当前节点
    }

    /// <summary>左键框选完成：矩形与卡片世界矩形相交即选中（ComfyUI 式：碰到即算），蓝框高亮。
    /// 主选中取框内首节点（属性面板显示），Del 将作用于整个多选集合。</summary>
    private void ApplyMarqueeSelect(double x, double y, double width, double height)
    {
        var sel = new Rect(x, y, width, height);
        var hits = _graph.Nodes.Where(n =>
        {
            double w = _cards.TryGetValue(n.Id, out var c) && c.Bounds.Width > 0
                ? c.Bounds.Width : (n.Width ?? AutoCardWidth(NodeDefs.Map[n.DefId]));
            double h = _cards.TryGetValue(n.Id, out var c2) && c2.Bounds.Height > 0
                ? c2.Bounds.Height : 120;
            return sel.Intersects(new Rect(n.X, n.Y, w, h));
        }).ToList();

        ClearMultiSelect();
        if (hits.Count == 0)
        {
            _log("框选区域内没有算子卡片");
            return;
        }
        foreach (var n in hits)
        {
            _selectedNodes.Add(n.Id);
            if (_cards.TryGetValue(n.Id, out var c))
                c.BorderBrush = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x0A, 0x84, 0xFF));
        }
        // 主选中设为首节点属性面板可见；多选高亮不被 SelectCard 的早退清掉（直接赋值 + Push）
        if (_selectedNode is { } old && _cards.TryGetValue(old, out var oc) && !_selectedNodes.Contains(old))
            oc.BorderBrush = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x3F, 0x3F, 0x44));
        _selectedNode = hits[0].Id;
        RefreshNodeProps();
        PushNodeToProps();
        _log($"已框选 {hits.Count} 个算子卡片（Del 删除全部；拖动其中一个一起移动；点空白或单卡片取消）");
    }

    /// <summary>清空框选多选：所有多选卡片蓝框恢复默认（不动主选中）。</summary>
    private void ClearMultiSelect()
    {
        if (_selectedNodes.Count == 0) return;
        foreach (var id in _selectedNodes)
            if (_cards.TryGetValue(id, out var c) && id != _selectedNode)
                c.BorderBrush = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x3F, 0x3F, 0x44));
        _selectedNodes.Clear();
    }

    /// <summary>把给定节点设为当前多选（粘贴整组后调用）：全部蓝框，主选中取第一个供属性面板显示。</summary>
    private void SetMultiSelection(IEnumerable<string> ids)
    {
        ClearMultiSelect();
        var list = ids.Where(id => _cards.ContainsKey(id)).ToList();
        foreach (var id in list)
        {
            _selectedNodes.Add(id);
            _cards[id].BorderBrush = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x0A, 0x84, 0xFF));
        }
        if (list.Count == 0) return;
        if (_selectedNode is { } old && _cards.TryGetValue(old, out var oc) && !_selectedNodes.Contains(old))
            oc.BorderBrush = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x3F, 0x3F, 0x44));
        _selectedNode = list[0];
        RefreshNodeProps();
        PushNodeToProps();
    }

    /// <summary>Ctrl+A：全选所有算子卡片，全部蓝框高亮。</summary>
    private void SelectAllNodes()
    {
        ClearMultiSelect();
        var all = _graph.Nodes.ToList();
        foreach (var n in all)
        {
            _selectedNodes.Add(n.Id);
            if (_cards.TryGetValue(n.Id, out var c))
                c.BorderBrush = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x0A, 0x84, 0xFF));
        }
        if (all.Count == 0) return;
        if (_selectedNode is { } old && _cards.TryGetValue(old, out var oc) && !_selectedNodes.Contains(old))
            oc.BorderBrush = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x3F, 0x3F, 0x44));
        _selectedNode = all[0].Id;
        RefreshNodeProps();
        PushNodeToProps();
        _log($"已全选 {all.Count} 个算子卡片");
    }

    /// <summary>
    /// 画布节点选中 → 经总线把节点信息/参数控件推给属性栏（与左侧算子库同一条 PropsShow 通道）。
    /// 之前画布走 IPanelParamsProvider.CreateParamsContent 旧路径，会被算子库的对象模式 SetParams 挤掉，
    /// 导致"点了画布节点右边没反应"。统一走总线后两条路径不再打架。
    /// 参数控件每次新建（Avalonia 控件不能重复挂载），删除按钮回写节点删除。
    /// </summary>
    private void PushNodeToProps()
    {
        if (_selectedNode is null || _graph.FindNode(_selectedNode) is not { } node)
        {
            // 取消选中：清空属性栏，避免残留上一个节点的信息
            _bus.Publish(BusTopics.PropsShow, new PropsRequest
            {
                SectionTitle = "算子",
                Title = "未选中节点",
                Description = "单击画布算子卡片查看说明并调节参数",
                Rows = Array.Empty<(string, string)>(),
                ParamsContent = null,
            });
            return;
        }
        var def = NodeDefs.Map.TryGetValue(node.DefId, out var d) ? d : null;
        if (def is null) return;

        // 每次构建全新参数控件（不复用字段实例，避免已被挂载的控件二次 Add 抛异常）
        var paramsRoot = new StackPanel { Spacing = 6 };
        var editorHost = new StackPanel { Spacing = 8 };
        foreach (var p in def.Params)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 3) };
            var labelHost = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            labelHost.Children.Add(new TextBlock
            {
                Text = p.Label, FontSize = 11, Foreground = DimText,
                TextWrapping = TextWrapping.Wrap,
            });
            if (!string.IsNullOrWhiteSpace(p.Description))
            {
                labelHost.Children.Add(new TextBlock
                {
                    Text = p.Description, FontSize = 10, Foreground = DimText,
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 0),
                    Opacity = 0.75,
                });
                ToolTip.SetTip(row, p.Description);
            }
            row.Children.Add(labelHost);
            var editor = BuildParamEditor(node, p, registerRefresher: false);
            editor.SetValue(Grid.ColumnProperty, 1);
            row.Children.Add(editor);
            editorHost.Children.Add(row);
        }
        if (def.Params.Length == 0)
            editorHost.Children.Add(new TextBlock { Text = "本算子无参数", FontSize = 11, Foreground = DimText });
        paramsRoot.Children.Add(editorHost);

        if (!_readOnly)
        {
            var delBtn = new Button
            {
                Content = TrashGlyph.WithText("删除节点（Del）", 13), Classes = { "ghost" },
                FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            delBtn.Click += (_, _) => DeleteNode(node.Id);
            paramsRoot.Children.Add(delBtn);
        }

        var vis = OperatorGlyphs.For(def);
        var rows = new List<(string, string)>
        {
            ("类型 Id", def.Id),
            ("分组", def.Group),
            ("子模块", vis.Sub),
            ("状态", node.Status.ToString()),
            ("输入端口", def.Inputs.Length == 0 ? "无" : string.Join("、", def.Inputs.Select(p => p.Name))),
            ("输出端口", def.Outputs.Length == 0 ? "无" : string.Join("、", def.Outputs.Select(p => p.Name))),
            ("参数个数", def.Params.Length.ToString()),
        };
        _bus.Publish(BusTopics.PropsShow, new PropsRequest
        {
            SectionTitle = "算子",
            Title = $"{vis.Icon}  {node.Title ?? def.Name}",
            Description = string.IsNullOrEmpty(def.Description) ? "（该算子未提供详细说明）" : def.Description,
            Rows = rows,
            ParamsContent = paramsRoot,
        });
    }

    // ==================== 右侧属性面板（IPanelParamsProvider） ====================

    private TextBlock? _nodePropsTitle;
    private TextBlock? _nodePropsDesc;
    private TextBlock? _nodePropsStatus;
    private StackPanel? _nodePropsEditorHost;
    private Button? _nodePropsDeleteBtn;

    /// <summary>右侧属性面板内容（自更新控件实例——选中卡片原地刷新，宿主零改动）：
    /// 选中卡片时显示名称/说明/状态/参数编辑器（编辑直接写节点参数并同步卡片显示）。</summary>
    public Control? CreateParamsContent()
    {
        var root = new StackPanel { Spacing = 6 };
        _nodePropsTitle = new TextBlock { FontSize = 12, FontWeight = FontWeight.SemiBold };
        _nodePropsDesc = new TextBlock { FontSize = 11, Foreground = DimText, TextWrapping = TextWrapping.Wrap };
        _nodePropsStatus = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        _nodePropsEditorHost = new StackPanel { Spacing = 6 };
        _nodePropsDeleteBtn = new Button
        {
            Content = TrashGlyph.WithText("删除节点（Del）", 13),
            Classes = { "ghost" },
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        _nodePropsDeleteBtn.Click += (_, _) =>
        {
            if (_selectedNode is { } sel && !_readOnly) DeleteNode(sel);
        };
        root.Children.Add(_nodePropsTitle);
        root.Children.Add(_nodePropsDesc);
        root.Children.Add(_nodePropsStatus);
        root.Children.Add(_nodePropsEditorHost);
        root.Children.Add(_nodePropsDeleteBtn);
        RefreshNodeProps();
        return root;
    }

    /// <summary>选中卡片变化：刷新右侧面板（名称/说明/状态/参数编辑器——编辑直写节点参数并同步卡片）。</summary>
    private void RefreshNodeProps()
    {
        if (_nodePropsTitle is null || _nodePropsDesc is null || _nodePropsEditorHost is null ||
            _nodePropsDeleteBtn is null || _nodePropsStatus is null)
            return;
        _nodePropsEditorHost.Children.Clear();

        if (_selectedNode is null || !_graph.Nodes.Any(n => n.Id == _selectedNode))
        {
            _nodePropsTitle.Text = "未选中算子卡片";
            _nodePropsDesc.Text = "单击画布卡片查看说明并调节参数";
            _nodePropsStatus.IsVisible = false;
            _nodePropsDeleteBtn.IsVisible = false;
            return;
        }

        var node = _graph.FindNode(_selectedNode)!;
        var def = NodeDefs.Map[node.DefId];
        _nodePropsTitle.Text = node.Title ?? def.Name;
        _nodePropsDesc.Text = string.IsNullOrEmpty(def.Description) ? def.Id : def.Description;
        _nodePropsDeleteBtn.IsVisible = !_readOnly;

        // 状态行（错误红 / 运行黄 / 正常隐藏）
        if (node.Status == NodeStatus.Error && !string.IsNullOrEmpty(node.Error))
        {
            _nodePropsStatus.Text = "⚠ " + node.Error;
            _nodePropsStatus.Foreground = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0xF1, 0x4C, 0x4C));
            _nodePropsStatus.IsVisible = true;
        }
        else _nodePropsStatus.IsVisible = false;

        foreach (var p in def.Params)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("76,*") };
            var labelHost = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            labelHost.Children.Add(new TextBlock
            {
                Text = p.Label,
                FontSize = 11,
                Foreground = DimText,
                TextWrapping = TextWrapping.Wrap,
            });
            if (!string.IsNullOrWhiteSpace(p.Description))
            {
                labelHost.Children.Add(new TextBlock
                {
                    Text = p.Description, FontSize = 10, Foreground = DimText,
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 0),
                    Opacity = 0.75,
                });
                ToolTip.SetTip(row, p.Description);
            }
            row.Children.Add(labelHost);
            // 面板编辑器不注册卡片刷新回调（面板是权威），写节点参数后反向刷新卡片显示
            var editor = BuildParamEditor(node, p, registerRefresher: false);
            editor.SetValue(Grid.ColumnProperty, 1);
            row.Children.Add(editor);
            _nodePropsEditorHost.Children.Add(row);
        }
        if (def.Params.Length == 0)
            _nodePropsEditorHost.Children.Add(new TextBlock { Text = "本算子无参数", FontSize = 11, Foreground = DimText });
    }

    /// <summary>选中/取消选中连线（高亮 + Del 删除目标切换；与节点选中互斥）。</summary>
    private void SelectEdge(Connection? edge)
    {
        if (ReferenceEquals(_selectedEdge, edge)) return;
        _selectedEdge = edge;
        if (edge is not null)
        {
            SelectCard(null);   // 选中连线 = 取消节点选中（互斥，Del 目标唯一）
            _log("已选中连线（Del 删除）");
        }
        RedrawEdges();   // 高亮垫底线随重绘恢复
    }

    private void DeleteNode(string nodeId)
    {
        var node = _graph.FindNode(nodeId);
        if (node is null) return;
        if (_selectedNode == nodeId) _selectedNode = null;
        _selectedNodes.Remove(nodeId);
        _log($"删除节点「{NodeDefs.Map[node.DefId].Name}」");
        _graph.RemoveNode(nodeId);
        DisposePreview(nodeId);   // 释放内嵌 3D 预览的 GL 上下文
        foreach (var k in _portDots.Keys.Where(k => k.NodeId == nodeId).ToList()) _portDots.Remove(k);
        foreach (var k in _paramRefreshers.Keys.Where(k => k.NodeId == nodeId).ToList()) _paramRefreshers.Remove(k);
        if (_cards.Remove(nodeId, out var card)) _nodesLayer.Children.Remove(card);
        if (_dots.Remove(nodeId, out var dot)) _nodesLayer.Children.Remove(dot);
        _nodeTitleTexts.Remove(nodeId);   // 分类样式登记表同步清理，避免持有已删除卡片
        _nodePortTexts.Remove(nodeId);
        RedrawEdges();
        RedrawScopes();   // 删除循环节点 → 去掉对应作用域框
        ScheduleAutoRun();
    }

    private void ClearAll()
    {
        DisposeAllPreviews();   // 释放所有内嵌 3D 预览的 GL 上下文
        _graph.Connections.Clear();
        foreach (var n in _graph.Nodes.ToList())
            _graph.RemoveNode(n.Id);
        _nodesLayer.Children.Clear();
        _cards.Clear();
        _dots.Clear();
        _portDots.Clear();
        _nodeTitleTexts.Clear();
        _nodePortTexts.Clear();
        RedrawEdges();
        RedrawScopes();
    }

    // ==================== 连线 ====================

    /// <summary>整层重绘连线（端口锚点中心/几何/命中层已迁至 EdgeGeometryController——NodeGraph 第一刀）；
    /// 此处仅委托，本类 17 处调用点零改动。</summary>
    private void RedrawEdges() => _edgeGeom.RedrawEdges();

    /// <summary>连线命中层「已选中再次点击」→ 启动锚点拖拽：拖拽状态机字段（_bendEdge/_dragAnchor/
    /// _dragAnchorPrev/_mode + 指针捕获）仍归本 View 所有，经构造注入的回调进入（Cloud3D V3 同款 View 单点传入）。
    /// 语句序列与迁移前 1:1：登记 _bendEdge → 登记锚点增量基准 → 置 EdgeBend 模式 → 捕获指针 → 重绘 → 日志。</summary>
    private void BeginEdgeBend(Connection edge, AnchorPoint anchor, Point press, PointerPressedEventArgs e)
    {
        _bendEdge = edge;
        _dragAnchor = anchor;
        _dragAnchorPrev = press;
        _mode = DragMode.EdgeBend;
        e.Pointer.Capture(this);
        RedrawEdges();
        _log("锚点拖拽中：只有按住的这一段跟手，端点不变；Del 删除连线，双击空白处取消选中");
    }

    /// <summary>draw 卡片变量名框刷新：未自定义（Params 无 __varName）时显示当前解析结果（输入源节点名）。</summary>
    private void RefreshPreviewNames()
    {
        foreach (var kv in _previewNameBoxes)
        {
            if (kv.Value.IsFocused) continue;   // 正在输入不打断
            var node = _graph.FindNode(kv.Key);
            var custom = node is not null
                && node.Params.TryGetValue("__varName", out var v)
                && v is string vs && vs.Length > 0 ? vs : null;
            var want = custom ?? ResolveExportName(kv.Key);
            if (kv.Value.Text != want) kv.Value.Text = want;
        }
    }

    // ==================== 循环作用域框选 ====================

    // 循环作用域框选已整体迁至 NodeScopeController（NodeGraph 第二刀）：右击框选赋作用域、
    // 虚线框整层重绘（边框命中条带 + 编辑态 8 手柄）、拖动/缩放状态机、Del 清除、持久化写回。
    // 共享状态构造注入（View 单点传入，禁止 Controller 互引），进入拖拽经注入委托回调（拖拽
    // 状态机 _mode/指针捕获仍归 View 所有）；作用域编辑态归控制器所有。
    // 本类保留两个同名委托锚点——其余调用点（KeyDown Backspace 重置连线、EdgeBend 松手、
    // DeleteNode、ClearAll、LoadGraphFile）零改动，与第一刀 RedrawEdges 同款。

    /// <summary>重绘所有循环节点的作用域虚线框（委托 NodeScopeController，锚点别名）。</summary>
    private void RedrawScopes() => _scopes.RedrawScopes();

    /// <summary>框选/拖拽后自动持久化作用域（委托 NodeScopeController，锚点别名）。</summary>
    private void SaveScopeConfig() => _scopes.SaveScopeConfig();

    private static readonly IBrush IdleBrush = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x77, 0x77, 0x7C));

    // ==================== 运行 ====================

    /// <summary>运行状态视觉反馈：运行中「⏸」图标+绿底、「■ 停止」可用；
    /// 空闲用 ClearValue 清局部值回落 ghost 样式（置 null 是局部值会压掉样式——按钮会整个不可见）、停止置灰禁用。</summary>
    private void SetRunState(bool running)
    {
        if (running)
        {
            _runBtn.Background = RunActiveBrush;
            SetIcon(_runBtn, IconRunning, "运行中（停止可中断）");
        }
        else
        {
            _runBtn.ClearValue(Button.BackgroundProperty);
            SetIcon(_runBtn, IconRun, "运行流水线");
        }
        _stopBtn.IsEnabled = running;
    }

    private void ScheduleAutoRun()
    {
        if (!_autoRun) return;
        _debounce.Stop();
        _debounce.Start();
    }

    private async void RunGraph()
    {
        if (_running) { _log("上一轮还在执行，已忽略本次触发"); return; }
        _running = true;
        SetRunState(true);
        _runCts = new CancellationTokenSource();

        foreach (var n in _graph.Nodes) SetStatus(n, NodeStatus.Idle, null);

        var started = Environment.TickCount64;
        try
        {
            await GraphExecutor.RunAsync(_graph, SetStatus, m => _log(m), _runCts.Token);
            _log($"流水线执行完成（{_graph.Nodes.Count} 节点 / {_graph.Connections.Count} 连线）");
        }
        catch (OperationCanceledException) { _log("流水线已取消"); }
        catch (Exception ex) { _log($"流水线执行失败: {ex.Message}"); }
        finally
        {
            // 运行态最短可见 600ms：瞬间完成的流水线绿态一闪而过，反馈等于没有
            // （只是视觉保持，结果早已发布；期间 _running=true，重复触发按"上一轮还在执行"忽略）
            var hold = MinRunVisibleMs - (Environment.TickCount64 - started);
            if (hold > 0) await Task.Delay((int)hold);
            _running = false;
            SetRunState(false);
        }
    }

    private void SetStatus(NodeInstance node, NodeStatus status, string? error)
    {
        node.Status = status;
        node.Error = error;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_dots.TryGetValue(node.Id, out var dot)) return;
            dot.Fill = status switch
            {
                NodeStatus.Running => ThemeService.Current.AdaptiveBrush(Color.FromRgb(0xE5, 0xC0, 0x7B)),
                NodeStatus.Done => ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x89, 0xD1, 0x85)),
                NodeStatus.Error => ThemeService.Current.AdaptiveBrush(Color.FromRgb(0xF1, 0x4C, 0x4C)),
                _ => IdleBrush,
            };
            ToolTip.SetTip(dot, status switch
            {
                NodeStatus.Error => $"错误: {error}",
                NodeStatus.Done => "执行成功",
                NodeStatus.Running => "执行中…",
                _ => "待执行",
            });
        });
    }

    // ==================== 算法保存 / 展开 ====================

    private async Task SaveAlgorithmAsync()
    {
        if (_graph.Nodes.Count == 0) { _log("当前页面是空的，没有可保存的内容"); return; }

        var name = await NamePrompt.ShowAsync(TopLevel.GetTopLevel(this) as Window ?? new Window(),
            "保存算法", "算法将保存到左侧「算法」侧边栏，单击可展开复用。", "我的算法");
        if (string.IsNullOrWhiteSpace(name)) return;

        try
        {
            Directory.CreateDirectory(_algorithmsDir);
            var safe = string.Join("_", name.Split(IOPath.GetInvalidFileNameChars())).Trim();
            var path = IOPath.Combine(_algorithmsDir, safe + ".pipeline.json");
            await File.WriteAllTextAsync(path, _graph.Serialize(name));
            WriteParamsConfig(path);
            AlgorithmSaved?.Invoke(name, path);
            _log($"算法已保存: {name} → {path}" + (_graph.IsOperator ? "（已转为算子，含参数配置文件）" : ""));
        }
        catch (Exception ex)
        {
            _log($"保存失败: {ex.Message}");
        }
    }


    /// <summary>保存同步写参数配置文件（<算子>.params.json）：各节点参数快照 + 是否已转为算子。
    /// 键锚定节点 Id（<节点Id>.<参数名>，与子流程注册端同键——子图节点改名后参数覆盖不再失配）。
    /// 宿主启动/重载据此把已转算子的流水线注册进算子库「子流程」栏目。</summary>
    private void WriteParamsConfig(string pipelinePath)
    {
        var name = IOPath.GetFileNameWithoutExtension(pipelinePath).Replace(".pipeline", "");
        var cfgPath = IOPath.Combine(IOPath.GetDirectoryName(pipelinePath)!, name + ".params.json");
        var flat = new Dictionary<string, object?>();
        foreach (var n in _graph.Nodes)
            foreach (var kv in n.Params)
                flat[$"{n.Id}.{kv.Key}"] = kv.Value;
        var cfg = new Dictionary<string, object?>
        {
            ["isOperator"] = _graph.IsOperator,
            ["group"] = _graph.OperatorGroup,
            ["params"] = flat,
        };
        File.WriteAllText(cfgPath, System.Text.Json.JsonSerializer.Serialize(cfg,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    /// <summary>保存按钮 / Ctrl+S 的统一入口：锁定页 → 复制副本；已加载文件的页面 → 直接写回原文件；
    /// 新页面 → 弹另存对话框。</summary>
    private async Task SaveOrCopyAsync()
    {
        if (_readOnly) { await SaveCopyAsync(); return; }
        if (LoadedPath is not null && File.Exists(LoadedPath)) { SaveToLoadedPath(); return; }
        await SaveAlgorithmAsync();
    }

    /// <summary>直接写回当前加载的算法文件（Ctrl+S / 保存按钮）。</summary>
    private void SaveToLoadedPath()
    {
        try
        {
            var name = IOPath.GetFileNameWithoutExtension(LoadedPath!).Replace(".pipeline", "");
            File.WriteAllText(LoadedPath!, _graph.Serialize(name));
            WriteParamsConfig(LoadedPath!);
            _log($"算法已保存: {name} → {LoadedPath}" + (_graph.IsOperator ? "（含参数配置文件）" : ""));
            // 已加载文件（如 show1）转算子走这里——必须触发保存事件，否则算子库不会即时注册/刷新（BUG）。
            // 非算子仅普通保存不触发，避免重复污染算法列表。
            if (_graph.IsOperator)
                AlgorithmSaved?.Invoke(name, LoadedPath!);
        }
        catch (Exception ex)
        {
            _log($"保存失败: {ex.Message}");
        }
    }

    /// <summary>锁定算法的「复制副本」：以「原名 副本」保存一份解锁副本并发布 pipeline/open 打开可编辑页。</summary>
    private async Task SaveCopyAsync()
    {
        if (_graph.Nodes.Count == 0) { _log("当前页面是空的，没有可保存的内容"); return; }

        var baseName = LoadedPath is null
            ? "我的算法"
            : IOPath.GetFileNameWithoutExtension(LoadedPath).Replace(".pipeline", "");
        var name = baseName + " 副本";

        try
        {
            Directory.CreateDirectory(_algorithmsDir);
            var safe = string.Join("_", name.Split(IOPath.GetInvalidFileNameChars())).Trim();
            var path = IOPath.Combine(_algorithmsDir, safe + ".pipeline.json");
            var locked = _graph.Locked;
            _graph.Locked = false;   // 副本解锁
            await File.WriteAllTextAsync(path, _graph.Serialize(name));
            _graph.Locked = locked;
            WriteParamsConfig(path);
            AlgorithmSaved?.Invoke(name, path);
            _bus.Publish(BusTopics.PipelineOpen, path);   // 新标签页打开可编辑副本
            _log($"已复制副本: {name} → {path}（解锁可编辑）");
        }
        catch (Exception ex)
        {
            _log($"复制副本失败: {ex.Message}");
        }
    }

    /// <summary>「⬇ 导出 C++」：把当前图导出为完整可编译的 C++ 控制台工程
    /// （main.cpp + 算子真实源码副本 + CMakeLists；native 算子直接编译进可执行文件，
    /// 无源码的节点生成 TODO 桩）。选文件夹落盘。</summary>
    private async Task ExportCppAsync()
    {
        if (_graph.Nodes.Count == 0) { _log("当前页面是空的，没有可导出的内容"); return; }
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) { _log("无法打开文件夹选择对话框"); return; }
        var folder = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择导出 C++ 工程的文件夹",
            AllowMultiple = false,
        });
        if (folder.Count == 0) return;
        var dir = folder[0].TryGetLocalPath();
        if (string.IsNullOrEmpty(dir)) { _log("所选文件夹不是本地路径"); return; }

        var name = LoadedPath is not null
            ? IOPath.GetFileNameWithoutExtension(LoadedPath).Replace(".pipeline", "")
            : "pipeline";
        try
        {
            var err = CppExporter.Export(_graph, dir, name);
            if (err is not null) { _log($"导出失败：{err}"); return; }
            _log($"已导出 C++ 工程 → {dir}（main.cpp + 算子源码 + CMakeLists.txt，CMake 直接构建）");
        }
        catch (Exception ex)
        {
            _log($"导出失败: {ex.Message}");
        }
    }

    /// <summary>从算法文件完整加载（新页面打开场景）：替换当前图，保留连线与参数。</summary>
    public void LoadGraphFile(string path)    {
        _graph.LoadFromJson(File.ReadAllText(path));
        LoadedPath = path;
        SetReadOnly(_graph.Locked);   // 锁定的算法以只读打开
        if (!_readOnly && _saveBtn is not null) SetIcon(_saveBtn, IconSave, "保存（写回原文件）");   // 文件语义：直接写回
        RebuildAllCards();
        RedrawEdges();
        RedrawScopes();   // 恢复持久化的循环作用域虚线框
        ScheduleAutoRun();
        // 打开流水线时默认把所有算子卡片纳入视野。
        // 视口已布局（宽度>0）则立即适配；否则登记待办，等 LayoutUpdated 视口就绪后执行一次。
        if (_editor.Bounds.Width > 0 && _editor.Bounds.Height > 0)
            FitAllNodesInView();
        else
            _fitViewPending = true;
        _log($"已加载算法: {IOPath.GetFileNameWithoutExtension(path)}{(_graph.Locked ? "（已锁定·只读）" : "")}");
    }

    /// <summary>切换只读模式（锁定/解锁联动）：重建卡片以启用/禁用参数编辑，保存按钮切换形态。</summary>
    public void SetReadOnly(bool readOnly)
    {
        if (_readOnly == readOnly) return;
        _readOnly = readOnly;
        _graph.Locked = readOnly;
        if (_saveBtn is not null)
            SetIcon(_saveBtn, _readOnly ? IconCopy : IconSave, _readOnly ? "复制副本（算法已锁定）" : "保存算法");
        // 卡片已存在时重建（参数编辑器启用状态随 _readOnly 变化）
        if (_nodesLayer.Children.Count > 0)
        {
            RebuildAllCards();
            RedrawEdges();
        }
        _log(_readOnly ? "算法已锁定：只读模式（解锁或复制副本后可修改）" : "算法已解锁：可编辑");
    }

    /// <summary>从算法文件展开整段编排到当前画布（算子库拖拽/单击）。</summary>
    public void PasteGraphFile(string path, Point? center = null)
    {
        var c = center ?? ViewportCenter();
        _graph.PasteFromJson(File.ReadAllText(path), c);
        RebuildAllCards();
        RedrawEdges();
        ScheduleAutoRun();
        _log($"已展开算法: {IOPath.GetFileNameWithoutExtension(path)}");
    }

    /// <summary>重建全部节点卡片（结构批量变化后调用）。</summary>
    private void RebuildAllCards()
    {
        DisposeAllPreviews();   // 旧卡片连同其内嵌 3D 预览一并丢弃：先释放 GL 上下文再重建
        _nodesLayer.Children.Clear();
        _cards.Clear();
        _dots.Clear();
        _nodeTitleTexts.Clear();   // 旧卡片即将丢弃，样式登记表一并清空后由 BuildCard 重新登记
        _nodePortTexts.Clear();
        foreach (var n in _graph.Nodes)
        {
            BuildCard(n, NodeDefs.Map[n.DefId]);
            Canvas.SetLeft(_cards[n.Id], n.X);
            Canvas.SetTop(_cards[n.Id], n.Y);
        }
    }

}
