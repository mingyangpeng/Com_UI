using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using ComUI.Sdk;
using ComUI.Plugin.Cloud3D.Workbench;
using OpenTK.Mathematics;
using ComUI.Sdk.Ui;

namespace ComUI.Plugin.Cloud3D;

/// <summary>
/// 3D 点云查看器（M5 多实体）：四元数翻滚相机（左键旋转/滚轮缩放/右键平移/Ctrl+左键拾取与框选）。
/// 按 Id 管理多个点云实体（同 Id 重发=更新），分块渐进上传、交互抽稀、XYZ 指示器；
/// 点云树侧边栏通过 CloudsChanged/GetCloudInfos/SetCloudVisible/RemoveCloud 驱动。
/// D3c 单账本化：实体账本=<see cref="Document"/>（WorkbenchDocument.Entities）单一来源——
/// 实体=EntityView（帧+样式+变换+选区），上传游标/精确边界等渲染管线状态在 View 侧
/// （_uploadCursor），一切变更经命令 Apply 或 Notify 事件供能（Document.Changed → 渲染映射表/树刷新）。
/// </summary>
public sealed partial class Cloud3DView : UserControl, IDisposable, IPanelParamsProvider,
    ICloudWorkbench, IRenderBridge, ICloudWorkbenchView, IThemeAware
{
    private static readonly Brush Dim = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x9D, 0x9D, 0x9D));

    private const string SelfId = "ui.cloud3d.view";

    /// <summary>点云树展示用快照。</summary>
    public readonly record struct CloudInfo(string Id, int Count, int Loaded, bool Visible, int SelCount,
        Vector3 BoundsMin, Vector3 BoundsMax, string? Source, int ColorMode, float PointSize,
        Vector3 SingleColor, double[] Xform, bool Locked);

    private readonly GlCloudRenderer _renderer;
    private readonly IBus _bus;
    private readonly IPluginContext? _ctx;   // 快照开动态文档页用（embed/测试场景可空）
    private readonly Image _image = new() { Stretch = Stretch.None, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly Border _viewArea;
    private readonly CloudParamsPanelController _params;   // 参数面板控制器（B3 第二刀：属性面板全套迁出，锚点 1:1）
    /// <summary>远裁剪（截断）距离：0=自动（dist*100），正数=固定 far，放大时可避免远处点云被截掉。</summary>
    private float _farClip;
    private readonly TextBlock _cloudInfo = new() { FontSize = 12, Foreground = Dim, TextWrapping = TextWrapping.Wrap, FontFamily = new Avalonia.Media.FontFamily("Cascadia Mono, Consolas, monospace") };
    private readonly TextBlock _pickInfo = new() { FontSize = 12, Foreground = Dim, TextWrapping = TextWrapping.Wrap, Text = "无（Ctrl+左键单击拾取）", FontFamily = new Avalonia.Media.FontFamily("Cascadia Mono, Consolas, monospace") };
    private readonly TextBlock _selInfo = new() { FontSize = 12, Foreground = Dim, TextWrapping = TextWrapping.Wrap, Text = "无（Ctrl+左键拖拽框选）", FontFamily = new Avalonia.Media.FontFamily("Cascadia Mono, Consolas, monospace") };
    private readonly StackPanel _paramsContent;
    // 覆盖层：框选橡皮筋 + 拾取标记（不参与命中测试）
    private readonly Canvas _overlay = new() { IsHitTestVisible = false };
    private readonly Rectangle _rubber = new()
    {
        IsVisible = false, StrokeThickness = 1,
        Stroke = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x4F, 0xC3, 0xF7)),
        StrokeDashArray = new AvaloniaList<double> { 4, 2 },
    };
    private readonly Ellipse _pickMark = new()
    {
        IsVisible = false, Width = 11, Height = 11, StrokeThickness = 1.5,
        Stroke = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0xFF, 0x26, 0xFF)),
    };

    // 右下角 XYZ 坐标轴指示器
    private readonly Canvas _tripod = new()
    {
        Width = 72, Height = 72, IsHitTestVisible = false,
        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
        Margin = new Thickness(0, 0, 10, 10),
    };
    private readonly Line _axX = AxisLine(0xE5, 0x39, 0x35);
    private readonly Line _axY = AxisLine(0x43, 0xA0, 0x47);
    private readonly Line _axZ = AxisLine(0x42, 0xA5, 0xF5);
    private readonly TextBlock _axXl = AxisLabel("X", 0xE5, 0x39, 0x35);
    private readonly TextBlock _axYl = AxisLabel("Y", 0x43, 0xA0, 0x47);
    private readonly TextBlock _axZl = AxisLabel("Z", 0x42, 0xA5, 0xF5);

    private IDisposable? _busSub;
    private IDisposable? _busSubRemove;
    private string _sourceTopic = CloudPayload.TopicMerged;   // 当前订阅的数据源主题（可切换；面板下拉归 CloudParamsPanelController）
    private WriteableBitmap? _wb;
    private byte[] _frame = Array.Empty<byte>();
    private bool _hasColors;
    private double _scaling = 1;
    private int _vpW, _vpH;

    private Quaternion _orientation = Quaternion.Identity;
    private double _dist = 10;
    private Vector3 _target = Vector3.Zero;
    private float _fitRadius = 5;
    // 沿视线的推进量（穿行）：>0 相机持续朝 fwd 前进、可越过中心到背面；_dist 只作为初始适配基准不再随滚轮变。
    private double _travel;

    // 多实体点云（D3c 单账本：实体集=Document.Entities；本字典仅为渐进上传游标——渲染管线状态，非账本：
    // 键随文档增删/改名同步，值=已揭示点数（后台 worker 未就绪时累进、就绪后跳进的现行为），无键=全量）
    private const long InteractCap = 5_000_000;       // 交互时渲染点数上限（定案约 500 万）
    private const int UploadChunkPoints = 2_000_000;  // 分块上传每块点数
    private readonly Dictionary<string, int> _uploadCursor = new();
    private string? _pickedCloud;
    private int _pickedIndex = -1;
    private int _stride = 1;                          // 用户抽稀间隔
    private bool _interacting;                        // 相机交互中（交互抽稀生效）
    private Avalonia.Threading.DispatcherTimer? _uploadTimer;
    private Avalonia.Threading.DispatcherTimer? _idleTimer;

    private Point? _orbitLast;
    private Point? _panLast;
    private Point? _pickStart;

    // ==================== 工具（CloudCompare 风格：提取/剔除/距离量测/算子调用） ====================
    private readonly CloudToolRunner _toolRunner;    // 工具执行器（B4 第三刀：工具体/对话框编排/算子直调；构造吃 ICloudWorkbenchView）
    private bool _measureMode;                        // 距离量测模式：连续两次拾取 = 一条量测
    private (string Cloud, int Index)? _measureFirst; // 量测第一点（待第二点）
    private Button? _measureBtn;                      // 量测模式按钮（激活高亮）
    private bool _polyMode;                           // 多边形选取模式（左键加点/右键或 Enter 闭合）
    private readonly List<Point> _polyPts = new();    // 当前多边形顶点（视图 DIP 坐标）
    private Button? _polyBtn;                         // 多边形模式按钮（激活高亮）
    private sealed class Measurement
    {
        /// <summary>折线顶点（≥2）：两点=普通距离量测；右键/Enter 结束后新拾取开始下一条独立折线。</summary>
        public readonly List<(string Cloud, int Index)> Points = new();
    }
    private readonly List<Measurement> _measurements = new();
    private Measurement? _activeMeasure;              // 折线续拾取中的活动链（右键/Enter 结束）
    private readonly Canvas _measureLayer = new() { IsHitTestVisible = false };   // 量测线+距离标签（跟随相机重投影）
    private readonly TextBlock _measureInfo = new() { FontSize = 11.5, Foreground = Dim, TextWrapping = TextWrapping.Wrap, FontFamily = new Avalonia.Media.FontFamily("Cascadia Mono, Consolas, monospace") };
    private readonly TextBlock _pickHistoryInfo = new() { FontSize = 11.5, Foreground = Dim, TextWrapping = TextWrapping.Wrap, Text = "无（拾取命中自动记录）" };
    private (double x, double y, double z, double w, double h)? _lastSelBounds;   // 最近框选的世界包围盒（ROI 类参数预填）
    private static readonly Brush MeasureBrush = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0xFF, 0xD6, 0x0A));
    private static readonly Brush PolyBrush = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0xBF, 0x5A, 0xF2));
    private static readonly Brush RegistBrush = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0xFF, 0x26, 0xFF));
    private static readonly Brush ActiveTintYellow = ThemeService.Current.AdaptiveBrush(Color.FromArgb(0x2E, 0xFF, 0xD6, 0x0A));   // 量测激活（systemYellow tint）
    private static readonly Brush ActiveTintPurple = ThemeService.Current.AdaptiveBrush(Color.FromArgb(0x2E, 0xBF, 0x5A, 0xF2));   // 多边形激活（systemPurple tint）
    private static readonly Brush ActiveTintMagenta = ThemeService.Current.AdaptiveBrush(Color.FromArgb(0x26, 0xFF, 0x26, 0xFF));  // 配准激活（magenta tint）
    private static readonly Brush ActiveTintBlue = ThemeService.Current.AdaptiveBrush(Color.FromArgb(0x2E, 0x0A, 0x84, 0xFF));     // 锁俯仰激活（systemBlue tint）
    private readonly TextBlock _emptyState = new()
    {
        Text = "Ctrl+左键框选 · 拖拽导入点云 · 按住把手拖动工具组",
        FontSize = 12,
        Foreground = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x9D, 0x9D, 0x9D)),
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false,
        IsVisible = false,
    };
    private Border? _helpOverlay;                     // 快捷键帮助浮层（? 键开关）
    private CloudToolbarController? _toolbarController;  // 工具条控制器（V3 拆刀：分组渲染/拖拽/右键菜单/持久化）
    private string? _settingsPath;                    // config/cloud3d_view.json（视图设置持久化）
    private readonly List<(double X, double Y, double Z)> _pickHistory = new();
    private const int PickHistoryMax = 50;
    private const double PointSizeStep = 0.5;
    private readonly Polyline _polyPreview = new()    // 多边形预览线（overlay 层，随加点更新）
    {
        IsVisible = false, StrokeThickness = 1.5, Stroke = PolyBrush,
    };

    private bool _lockPitch;                          // 锁定竖直轴旋转：orbit 只绕世界竖直轴水平转（俯视巡检）
    private Button? _lockPitchBtn;

    // 点对配准：两片点云交替拾取对应点对（≥3 对）→ Horn 刚体变换粗配准 → 衔接 ICP 算子精配
    private bool _registMode;
    private Button? _registBtn;                        // 配准模式按钮（激活高亮）
    private (string Cloud, int Index)? _registPending; // 已拾取的移动侧点（待对应参考点）
    private string? _registMovingCloud;                // 移动实体（第一对的拾取侧锁定）
    private readonly List<((string Cloud, int Index) Moving, (string Cloud, int Index) Ref)> _registPairs = new();
    private readonly Canvas _registLayer = new() { IsHitTestVisible = false };   // 配对线（洋红）

    /// <summary>工作台文档（D3c 单账本）：View 构造创建，实体集=唯一实体账本（树序=插入序）；
    /// 一切实体变更经命令 Apply（可撤销/派生）或 Notify（不可撤销视图级直改）发出 Changed。</summary>
    public WorkbenchDocument Document { get; } = new WorkbenchDocument();

    /// <summary>实体已揭示（渐进上传已可见）点数：上传游标读数；无游标=全量（Frame.Count）。
    /// 渲染管线状态（蓝图 §3.4 外——上传动画不入文档语义）。</summary>
    private int LoadedOf(EntityView e) => _uploadCursor.TryGetValue(e.Id, out var v) ? v : e.Frame.Count;

    /// <summary>点云集合变化（新增/上传完成/删除/显隐）——点云树订阅刷新。</summary>
    public event Action? CloudsChanged;

    // ==================== 数据源切换（退订/清空/重订在 View；下拉重填归 CloudParamsPanelController） ====================

    /// <summary>切换数据源：退订旧主题 → 清空未锁定实体（锁定的保留——用户拍板）→ 订阅新主题
    /// （总线保留帧自动送达，有数据立即显示）。cloud/removed 控制订阅不受影响。</summary>
    private void SwitchSource(string topic)
    {
        if (topic == _sourceTopic) return;
        _sourceTopic = topic;
        _busSub?.Dispose();
        int kept = Document.Entities.Count(e => e.Style.Locked);
        foreach (var id in Document.Entities.Where(e => !e.Style.Locked).Select(e => e.Id).ToList())
            RemoveCloud(id);
        _busSub = _bus.Subscribe<CloudPayload>(topic,
            p => SetCloud(p.Count, p.Points, p.ColorsRgb, p.Source, p.Id), uiThread: true);
        _ctx?.SetStatus(kept > 0 ? $"3D 工作台数据源 → {topic}（已锁定保留 {kept} 实体）" : $"3D 工作台数据源 → {topic}");
        Draw();
    }

    /// <summary>快照创建完成（参数=快照视图）——插件据此登记跟踪（关闭后下次快照时回收 GL 资源）。</summary>
    public event Action<Control>? SnapshotCreated;

    /// <summary>冻结当前可见实体与相机姿态为只读快照标签页：点/色数组引用共享（载荷约定不可变），
    /// 上传未完成的实体按已揭示点数截取（所见即所得）；restoreKey=null 不进会话。</summary>
    private void Snapshot()
    {
        if (_ctx is null) return;
        if (!HasCloud)
        {
            _ctx.SetStatus("无点云可快照");
            return;
        }
        var ents = Document.Entities
            .Where(e => _renderer.IsVisible(e.Id) && LoadedOf(e) > 0)
            .Select(e => new CloudSnapshotView.SnapEntity(
                e.Id, e.Frame.Xyz, e.Frame.ColorRgb, Math.Min(LoadedOf(e), e.Frame.Count),
                e.Frame.Bounds.Min, e.Frame.Bounds.Max, e.Style.ColorMode, e.Style.PointSize, e.Style.SingleColor,
                (double[])e.Transform.Clone()))
            .ToList();
        if (ents.Count == 0)
        {
            _ctx.SetStatus("无可见点云可快照");
            return;
        }
        var snap = new CloudSnapshotView(ents, _orientation, _dist, _target, _travel);
        _ctx.OpenDocument($"📷 快照 · 3D 点云 {DateTime.Now:HH:mm:ss}", snap, null);
        SnapshotCreated?.Invoke(snap);
    }

    private bool HasCloud => Document.Entities.Count > 0;

    private readonly bool _embed;

    public Cloud3DView(IBus bus, bool embed = false, IPluginContext? ctx = null)
    {
        _bus = bus;
        _ctx = ctx;
        _renderer = new GlCloudRenderer(allowBackgroundWorker: !embed);   // 内嵌预览禁后台 worker（多 worker GL 上下文互卡死锁）
        Background = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x1E, 0x1E, 0x20));
        Focusable = true;
        if (embed)
        {
            // 内嵌模式（draw 预览卡片用）：不订阅总线（数据由上游直喂 SetCloud）
            _embed = true;
        }

        // 参数面板控制器（B3 第二刀 / B4 收敛）：属性面板控件树与提交逻辑在 CloudParamsPanelController（锚点 1:1）；
        // 构造收敛为 ICloudWorkbenchView 过渡面（22 委托长参消除）——渲染器操作与共享状态（选区/量测/拾取
        // 历史/源主题/抽稀/截断/锁俯仰）经 View 过渡面读写（D2/D3 数据层接管后收缩为 ICloudWorkbench）
        _params = new CloudParamsPanelController(this, bus, this);

        // 工具执行器（B4 第三刀）：提取/剔除/盒裁剪/变换/…/算子直调执行体迁入 CloudToolRunner（方法名锚点 1:1）
        _toolRunner = new CloudToolRunner(this);

        // D3a 命令接线 → D3c 单账本化：一切实体变更（命令 Do 或 Notify 直改）→ Changed 事件统一
        // 供能渲染（映射表分派桥操作）与树/统计刷新（OnDocumentChanged 内广播 CloudsChanged）。
        Document.Changed += OnDocumentChanged;
        // D3b 渲染路径切换：渲染唯一链=Do/Notify→Changed→映射表→桥（RenderMapper 接线于事件订阅之后
        // ——分派于 OnDocumentChanged 尾段调用）。渲染器零直调余量（D3b 命令路径 + D3c 非命令路径全收编）。
        RenderMapper = new DocumentRenderMapper(Document, this);

        // 数据源下拉的初始化移到属性面板构建处（数据源已迁入右侧属性面板）
        _paramsContent = _params.BuildParams(!_embed && ctx is not null, _selInfo, _cloudInfo, _pickInfo, _measureInfo, _pickHistoryInfo);

        // 「实体统计」事件驱动刷新：实体增删/上传完成/变换/提取剔除（CloudsChanged）触发重算（禁每帧重算）
        CloudsChanged += () => _params.UpdateStatsText();

        // 工具栏（Apple：无填充、底边 hairline 分隔、图标统一底座）
        // 工具条控制器（V3 拆刀）：分组渲染/拖拽/右键菜单/tool_groups.json 持久化迁入 CloudToolbarController；
        // 路径经 Sdk.AppPaths.ConfigDir（曾手工 BaseDirectory 上推 5 级，3 级时写错目录——结构性根治）
        _toolbarController = new CloudToolbarController(
            this,
            GroupFactories,
            OpenOperatorMenu,
            ApplyToolButtonState,
            ctx is not null ? System.IO.Path.Combine(ComUI.Sdk.AppPaths.ConfigDir, "tool_groups.json") : null);
        _toolbarController.LoadToolOrder();

        // 视图设置持久化路径 + 加载（抽稀/截断/切片/色带域/投影/锁定轴）
        if (ctx is not null && _settingsPath is null)
        {
            try
            {
                // 仓库根 config/（同 tool_groups.json：走 Sdk.AppPaths 结构性根治手工上推）
                _settingsPath = System.IO.Path.Combine(ComUI.Sdk.AppPaths.ConfigDir, "cloud3d_view.json");
                var vs = CloudViewSettings.Load(_settingsPath);
                _stride = vs.Stride;
                _farClip = (float)vs.FarClip;
                _params.ApplyLoadedSettings(vs);   // 盒文本/切片带/色带域/锁俯仰/投影回填（触发顺序与原实现 1:1）
            }
            catch (Exception ex) { _ctx?.SetStatus($"视图设置加载失败：{ex.Message}"); }
        }

        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(8, 6, 8, 0),
        };
        if (!_embed && ctx is not null)
        {
            // 顶部只放图标：快照按钮用矢量相机图标，去掉文字；数据源已迁入属性面板
            var snapBtn = new Button
            {
                Classes = { "ghost" },
                Content = BuildCameraIcon(),
                Cursor = new Cursor(StandardCursorType.Hand),
                Width = 24, Height = 22,
                Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
            };
            snapBtn.Click += (_, _) => Snapshot();
            ToolTip.SetTip(snapBtn, "快照：把当前可见点云与视角冻结为只读标签页（用于对比；不随数据更新，不进会话）");
            toolbar.Children.Add(snapBtn);

            _toolbarController!.BuildToolbar(toolbar);        // 按功能分组渲染（tool_groups.json 持久化在控制器内）
            _toolbarController!.AttachToolbarDragHandlers(toolbar);
        }

        _overlay.Children.Add(_rubber);
        _overlay.Children.Add(_pickMark);
        _overlay.Children.Add(_measureLayer);
        _overlay.Children.Add(_registLayer);
        _overlay.Children.Add(_polyPreview);
        _overlay.Children.Add(_emptyState);
        _tripod.Children.Add(new Ellipse
        {
            Width = 72, Height = 72,
            Stroke = ThemeService.Current.AdaptiveBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)),
            StrokeThickness = 1,
        });
        _tripod.Children.Add(_axZ);
        _tripod.Children.Add(_axY);
        _tripod.Children.Add(_axX);
        _tripod.Children.Add(_axZl);
        _tripod.Children.Add(_axYl);
        _tripod.Children.Add(_axXl);

        _viewArea = new Border
        {
            Background = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x16, 0x16, 0x18)),
            ClipToBounds = true,
            Child = new Grid { Children = { _image, _overlay, _tripod } },
        };
        _viewArea.PointerWheelChanged += OnWheel;
        _viewArea.PointerPressed += OnPress;
        _viewArea.PointerMoved += OnMove;
        _viewArea.PointerReleased += OnRelease;
        _viewArea.PointerCaptureLost += (_, _) => { _orbitLast = null; _panLast = null; };
        _viewArea.SizeChanged += (_, e) =>
        {
            _scaling = (TopLevel.GetTopLevel(this)?.RenderScaling) ?? 1;
            _vpW = Math.Max(1, (int)(e.NewSize.Width * _scaling));
            _vpH = Math.Max(1, (int)(e.NewSize.Height * _scaling));
            _frame = new byte[_vpW * _vpH * 4];
            _wb = null;
            Draw();
        };
        KeyDown += (_, e) =>
        {
            // 文本框聚焦：全键交还编辑器（工具快捷键/撤销链不误触输入）
            if (e.Source is TextBox) return;

            var action = CloudHotkeys.Resolve(e.Key, e.KeyModifiers, _measureMode, _polyMode, _registMode);
            if (action == CloudAction.None) return;
            e.Handled = true;
            switch (action)
            {
                case CloudAction.ModeConfirm:
                    if (_polyMode) ApplyPolygonSelection();
                    else if (_registMode) ApplyRegistPairs();
                    else if (_measureMode && _activeMeasure is not null) { _activeMeasure = null; _ctx?.SetStatus("折线已结束——继续拾取开始新折线"); }
                    return;
                case CloudAction.ModeBack:
                    if (_registMode) UndoRegistStep();
                    else UndoMeasureStep();
                    return;
                case CloudAction.ModeCancel:
                    if (_polyMode) { EndPolyMode(); _ctx?.SetStatus("多边形选取已取消"); }
                    else if (_registMode) { EndRegistMode(); _ctx?.SetStatus("点对配准已退出"); }
                    else if (_measureMode) { _measureFirst = null; _ctx?.SetStatus("已取消挂起的起点（继续拾取重新开始）"); }
                    else
                    {
                        _pickedCloud = null; _pickedIndex = -1; ClearSelection();
                        if (_pickHistory.Count > 0) { _pickHistory.Clear(); UpdatePickHistoryInfo(); _ctx?.SetStatus("已清空拾取历史"); }
                    }
                    Draw();
                    return;
                case CloudAction.MeasureToggle: ToggleMeasure(); return;
                case CloudAction.PolyToggle: TogglePoly(); return;
                case CloudAction.RegistToggle: ToggleRegist(); return;
                case CloudAction.LockPitchToggle: ToggleLockPitch(); return;
                case CloudAction.ExtractInside: _toolRunner.ExtractSelected(keepInside: true); return;
                case CloudAction.ExtractOutside: _toolRunner.ExtractSelected(keepInside: false); return;
                case CloudAction.BoxCrop: _toolRunner.BoxCropTool(); return;
                case CloudAction.SelectAll: SelectAllPoints(); return;
                case CloudAction.SelectInvert: InvertSelection(); return;
                case CloudAction.SelectClear: _pickedCloud = null; _pickedIndex = -1; ClearSelection(); Draw(); return;
                case CloudAction.FocusEntity: FocusSelectedTool(); return;
                case CloudAction.ResetView: ResetView(); return;
                case CloudAction.Preset1: ApplyPreset(0); return;
                case CloudAction.Preset2: ApplyPreset(1); return;
                case CloudAction.Preset3: ApplyPreset(2); return;
                case CloudAction.Preset4: ApplyPreset(3); return;
                case CloudAction.Preset5: ApplyPreset(4); return;
                case CloudAction.Preset6: ApplyPreset(5); return;
                case CloudAction.Preset7: ApplyPreset(6); return;
                case CloudAction.ProjToggle: _params.ToggleProj(); return;
                case CloudAction.NudgeLeft: NudgeCamera(-5, 0); return;
                case CloudAction.NudgeRight: NudgeCamera(5, 0); return;
                case CloudAction.NudgeUp: NudgeCamera(0, 5); return;
                case CloudAction.NudgeDown: NudgeCamera(0, -5); return;
                case CloudAction.PanLeft: PanBy(-0.05, 0); return;
                case CloudAction.PanRight: PanBy(0.05, 0); return;
                case CloudAction.PanUp: PanBy(0, 0.05); return;
                case CloudAction.PanDown: PanBy(0, -0.05); return;
                case CloudAction.PointSizeUp: AdjustPointSize(+0.5); return;
                case CloudAction.PointSizeDown: AdjustPointSize(-0.5); return;
                case CloudAction.RandomSample: _toolRunner.RandomSampleTool(); return;
                case CloudAction.OutlierFilter: _toolRunner.OutlierTool(); return;
                case CloudAction.PlaneSplit: _toolRunner.RansacTool(); return;
                case CloudAction.Merge: _toolRunner.MergeTool(); return;
                case CloudAction.Transform: _toolRunner.TransformTool(); return;
                case CloudAction.Normals: _toolRunner.NormalsTool(); return;
                case CloudAction.HeightMap: _toolRunner.HeightMapTool(); return;
                case CloudAction.Import: _toolRunner.ImportTool(); return;
                case CloudAction.Export: _toolRunner.ExportTool(); return;
                case CloudAction.OperatorMenu: OpenOperatorMenu(); return;
                case CloudAction.CopyMeasurements: CopyMeasurements(); return;
                case CloudAction.Undo: PerformUndo(); return;
                case CloudAction.Redo: PerformRedo(); return;
                case CloudAction.Help: ToggleHelp(); return;
            }
        };

        // 工具栏底边 hairline（跨全宽）
        var toolbarHost = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        toolbarHost.Children.Add(toolbar);
        toolbarHost.Children.Add(new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom, Height = 1,
            Background = ThemeService.Current.AdaptiveBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)),
        });

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        root.Children.Add(toolbarHost);
        _viewArea.SetValue(Grid.RowProperty, 1);
        root.Children.Add(_viewArea);
        Content = root;

        if (!_renderer.Ok)
        {
            _viewArea.Child = new TextBlock
            {
                Text = "无 GL 上下文",
                Foreground = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0xF1, 0x4C, 0x4C)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }

        if (!_embed)
        {
            _busSub = bus.Subscribe<CloudPayload>(CloudPayload.TopicMerged,
                p => SetCloud(p.Count, p.Points, p.ColorsRgb, p.Source, p.Id), uiThread: true);
            _busSubRemove = bus.Subscribe<CloudPayload>(CloudPayload.TopicRemoved,
                p => { if (!string.IsNullOrWhiteSpace(p.Id)) RemoveCloud(p.Id); }, uiThread: true);
        }
    }

    // ==================== 属性面板参数区（构建/刷新/提交/导出迁 CloudParamsPanelController，B3 第二刀） ====================

    public Control? CreateParamsContent() => _paramsContent;

    /// <summary>纯矢量相机图标（快照按钮）：机身圆角矩形 + 顶部取景凸起 + 镜头圆。
    /// 用 Viewbox 统一缩放（镜头圆也等比缩小），size 即最终像素边长。</summary>
    private static Control BuildCameraIcon(double size = 13)
    {
        // 基于 16×16 本地坐标系绘制，再由 Viewbox 缩放到 size
        const string body =
            "M2.2,5.2 L13.8,5.2 A1.6,1.6 0 0 1 15.4,6.8 L15.4,13.2 A1.6,1.6 0 0 1 13.8,14.8 L2.2,14.8 A1.6,1.6 0 0 1 0.6,13.2 L0.6,6.8 A1.6,1.6 0 0 1 2.2,5.2 Z";
        const string top = "M5.4,5.2 L6.2,3.2 L9.8,3.2 L10.6,5.2";
        var brush = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0xE8, 0xE8, 0xEA));
        var canvas = new Panel { Width = 16, Height = 16 };
        canvas.Children.Add(new Avalonia.Controls.Shapes.Path
        {
            Data = StreamGeometry.Parse(body + " " + top),
            Stroke = brush,
            StrokeThickness = 1.3,
            StrokeLineCap = PenLineCap.Round,
            Stretch = Stretch.Uniform,
            Width = 16, Height = 16,
        });
        canvas.Children.Add(new Ellipse
        {
            Width = 5.2, Height = 5.2,
            Stroke = brush, StrokeThickness = 1.3,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 1.4, 0, 0),
        });
        return new Viewbox { Child = canvas, Width = size, Height = size, Stretch = Stretch.Uniform };
    }

    private static Line AxisLine(byte r, byte g, byte b) => new()
    {
        Stroke = new SolidColorBrush(Color.FromRgb(r, g, b)),
        StrokeThickness = 1.6,
        StartPoint = new Point(36, 36),
        EndPoint = new Point(36, 36),
    };

    private static TextBlock AxisLabel(string text, byte r, byte g, byte b) => new()
    {
        Text = text, FontSize = 10, FontWeight = FontWeight.SemiBold,
        Foreground = new SolidColorBrush(Color.FromRgb(r, g, b)),
    };

    // ==================== 点云实体管理 ====================

    /// <summary>同 Id 重发=更新（换帧引用赋值 + 选区清空，样式/变换/锁定/法线保留），新 Id=新增并取景。
    /// keepCamera=true 跳过新实体取景（提取/剔除等对比场景不打断当前视角）。
    /// D3c 单账本：文档即账本——新增走 AddEntityCmd（不入历史，现行为非撤销路径）→ Changed(Added)
    /// → OnDocumentChanged（上传计时器+树刷新）→ 映射表 UploadFrame（壳/样式/变换/光照/色带域跟随）；
    /// 重发走 ReplaceFrame + Notify(FrameReplaced) → 映射表整帧重传（法线由桥实现自渲染域读回保留）。
    /// 渲染器零直调（原 BeginUpload 五调用摘除——双写去重）。</summary>
    public void SetCloud(int count, float[] points, byte[]? colorsRgb, string? source, string? id, bool keepCamera = false)
    {
        if (!_renderer.Ok || count <= 0 || points.Length < count * 3) return;
        string cloudId = string.IsNullOrWhiteSpace(id) ? "点云" : id.Trim();
        bool isNew = !Document.ContainsId(cloudId);

        // 同 Id 重发更小点云：清空拾取引用（否则拾取标记按旧索引越界崩溃）
        if (_pickedCloud == cloudId && _pickedIndex >= count)
        {
            _pickedCloud = null;
            _pickedIndex = -1;
        }

        // 零拷贝帧（Wrap 内做精确 O(n) 边界；Union 对 NaN 分量天然跳过——坏点不毒化边界）
        byte[]? col = colorsRgb is not null && colorsRgb.Length >= count * 3 ? colorsRgb : null;
        var frame = CloudFrames.BuildFrame(count, points, col);
        if (frame.Bounds.IsEmpty) return;   // 全部无效点：不入库（避免 NaN 边界毒化相机）

        if (isNew)
        {
            _hasColors = col is not null;
            var ev = new EntityView(cloudId, frame, string.IsNullOrWhiteSpace(source) ? null : source);
            ev.Style.ColorMode = _hasColors ? 0 : 1;   // 点大小/单色=DisplayStyle 初值（与原账本初值一致）
            Document.Apply(new AddEntityCmd(ev, $"新建「{cloudId}」"), recordHistory: false);
            if (!keepCamera) FitCameraTo(ev);
        }
        else
        {
            var e = Document.Find(cloudId)!;
            e.ReplaceFrame(frame);   // 换帧=引用赋值；选区随换帧清空（§3.4，同重发清选区语义）
            _uploadCursor[cloudId] = 0;   // 重传游标复位（渐进揭示重新开始）
            Document.Notify(new DocumentChange(ChangeKind.FrameReplaced, cloudId));
            EnsureUploadTimers();
            _uploadTimer!.Stop();
            _uploadTimer!.Start();
        }
        UpdateCloudInfoText();
    }

    /// <summary>新实体取景（原 SetCloud 内联段：target=中心、距离=半径×2.5、NaN 兜底）。</summary>
    private void FitCameraTo(EntityView e)
    {
        var min = e.Frame.Bounds.Min;
        var max = e.Frame.Bounds.Max;
        _target = (min + max) / 2;
        _fitRadius = Math.Max(0.01f, (max - min).Length / 2);
        if (!float.IsFinite(_fitRadius)) _fitRadius = 10f;   // NaN 兜底（坏点毒化边界时整视图永久空白）
        ResetView();
    }

    /// <summary>上传/空闲计时器懒创建（Added 事件与 SetCloud 重发共用——分块渐进上传驱动）。</summary>
    private void EnsureUploadTimers()
    {
        if (_uploadTimer is null)
        {
            _uploadTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            _uploadTimer.Tick += UploadTick;
        }
        if (_idleTimer is null)
        {
            _idleTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            _idleTimer.Tick += (_, _) => { _interacting = false; _idleTimer?.Stop(); Draw(); };
        }
    }

    /// <summary>分块上传驱动：后台模式每拍仅揭示一块（GL 上传在 worker 共享上下文执行，UI 零阻塞）；
    /// 同步回退路径每拍在 UI 线程传一块（帧边界=精确值，无需逐块合并——原采样估界逐块收敛随
    /// Frame.Bounds 精确化退役）。游标=View 侧 _uploadCursor（账本外渲染管线状态，D3c）。</summary>
    private void UploadTick(object? sender, EventArgs e)
    {
        var ent = Document.Entities.FirstOrDefault(x => LoadedOf(x) < x.Frame.Count);
        if (ent is null || !_renderer.Ok) { _uploadTimer?.Stop(); return; }
        int count = ent.Frame.Count;
        int loaded = LoadedOf(ent);
        int n = Math.Min(UploadChunkPoints, count - loaded);
        if (_renderer.BackgroundUpload)
        {
            _uploadCursor[ent.Id] = loaded + n;
            _renderer.SetRevealed(ent.Id, loaded + n);   // 数据已一次性进显存，此处仅揭示进度
        }
        else
        {
            _renderer.UploadChunk(ent.Id, ent.Frame.Xyz, ent.Frame.ColorRgb, loaded, n,
                ent.Frame.Bounds.Min, ent.Frame.Bounds.Max);
            _uploadCursor[ent.Id] = loaded + n;
        }
        if (loaded + n >= count)
        {
            UpdateCloudInfoText();   // 完成时刷新"（上传中）"标记
            CloudsChanged?.Invoke();
        }
        Draw();
    }

    /// <summary>移除点云实体（锁定=拒绝并提示，返回 false——树删除/Del/总线移除指令/切源清理统一走此闸）。
    /// D3a 命令接线：删除=RemoveEntityCmd 入文档命令历史（Ctrl+Z 经 Document.Undo 恢复）；
    /// Do→Changed(Removed)→OnDocumentChanged→RemoveCloudCore 视图引用/游标清理 → 映射表 RemoveVisual
    /// 渲染跟随（D3b 唯一渲染链）。树/统计刷新由 Removed 广播供能（D3c）。</summary>
    public bool RemoveCloud(string id)
    {
        if (Document.Find(id) is not { } data) return false;
        if (data.Style.Locked)
        {
            _ctx?.SetStatus($"「{id}」已锁定，先解锁再删除");
            return false;
        }
        bool registAffected = _registMode && _registPairs.Any(p => p.Moving.Cloud == id || p.Ref.Cloud == id);   // 预捕（Changed 处理器先清配对）
        Document.Apply(new RemoveEntityCmd(id, $"删除「{id}」"));
        // 量测折线引用了被删实体：整条移除，层重建 + 清单刷新（量测覆盖层=View 域，不入命令语义）
        if (_measurements.Any(m => m.Points.Any(p => p.Cloud == id)))
        {
            _measurements.RemoveAll(m => m.Points.Any(p => p.Cloud == id));
            _activeMeasure = null;
            RebuildMeasureLayer();
            UpdateMeasureInfo();
        }
        if (registAffected)
            _ctx?.SetStatus("配准点对引用了被删除的实体——已清空，请重新拾取");
        Draw();
        return true;
    }

    /// <summary>删除核心（Document.Changed Removed 统一刷新体：命令删除/撤销新建 → 视图引用跟随；
    /// 幂等——文档由命令先行更新，无账本步骤（D3c 单账本）。渲染跟随由尾段映射表分派 RemoveVisual。</summary>
    private void RemoveCloudCore(string id)
    {
        _uploadCursor.Remove(id);
        if (_pickedCloud == id) { _pickedCloud = null; _pickedIndex = -1; UpdatePickMark(); }
        if (_registMode && _registPairs.Any(p => p.Moving.Cloud == id || p.Ref.Cloud == id))
        {
            _registPairs.Clear();
            _registPending = null;
            RebuildRegistLayer();
        }
        if (_workingEntity == id) _workingEntity = null;
        UpdateCloudInfoText();
    }

    /// <summary>锁定/解锁点云实体（锁定=不可删除/改名、切数据源保留；数据树锁徽标切换）。
    /// D3c：Style.Locked 直改 + Notify(StyleChanged)（渲染跟随幂等重应用）。</summary>
    public void SetCloudLocked(string id, bool locked)
    {
        if (Document.Find(id) is not { } e) return;
        e.Style.Locked = locked;
        Document.Notify(new DocumentChange(ChangeKind.StyleChanged, id));
        CloudsChanged?.Invoke();
    }

    /// <summary>数据树提示通道（树自身无状态栏，借工作台上下文反馈）。</summary>
    public void TreeStatus(string msg) => _ctx?.SetStatus(msg);

    /// <summary>实体显隐：可见性=实体状态（Style.Visible）+ Notify(StyleChanged) → 映射表 ApplyStyle
    /// （SetEntityStyle+SetVisible 渲染跟随入事件链——原渲染器直调收编，D3c）。</summary>
    public void SetCloudVisible(string id, bool visible)
    {
        if (Document.Find(id) is not { } e) return;
        e.Style.Visible = visible;
        Document.Notify(new DocumentChange(ChangeKind.StyleChanged, id));
        Draw();
        CloudsChanged?.Invoke();
    }

    /// <summary>重命名点云实体（同名/空名/锁定拒绝）。成功后拾取引用同步换 Id。
    /// D3c 单账本：EntityView.Id 不可变 → 同帧引用重建实例（风格/变换/选区搬运），原位重插保树序；
    /// 文档换名经内部 mutator + Notify(Renamed)（改名不可撤销=现行为），渲染器换名直调（旧 Id 仅本处可见）。</summary>
    public bool RenameCloud(string oldId, string newId)
    {
        newId = newId?.Trim() ?? "";
        if (oldId == newId || string.IsNullOrEmpty(newId) || Document.ContainsId(newId)) return false;
        if (Document.Find(oldId) is not { } old) return false;
        if (old.Style.Locked) { _ctx?.SetStatus($"「{oldId}」已锁定，先解锁再改名"); return false; }
        int index = Document.IndexOf(oldId);
        var fresh = new EntityView(newId, old.Frame, old.Source) { Transform = old.Transform, Selection = old.Selection };
        fresh.Style.ColorMode = old.Style.ColorMode;
        fresh.Style.PointSize = old.Style.PointSize;
        fresh.Style.SingleColor = old.Style.SingleColor;
        fresh.Style.Locked = old.Style.Locked;
        Document.RemoveById(oldId);
        Document.Insert(index, fresh);
        Document.Notify(new DocumentChange(ChangeKind.Renamed, newId));
        _renderer.RenameEntity(oldId, newId);
        if (_uploadCursor.Remove(oldId, out var cur)) _uploadCursor[newId] = cur;
        if (_pickedCloud == oldId) _pickedCloud = newId;
        if (_workingEntity == oldId) _workingEntity = newId;
        foreach (var m in _measurements)   // 量测/配对引用同步改名
            for (int i = 0; i < m.Points.Count; i++)
                if (m.Points[i].Cloud == oldId) m.Points[i] = (newId, m.Points[i].Index);
        for (int i = 0; i < _registPairs.Count; i++)
        {
            var (mc, mi) = _registPairs[i].Moving;
            var (rc, ri) = _registPairs[i].Ref;
            if (mc == oldId) mc = newId;
            if (rc == oldId) rc = newId;
            _registPairs[i] = ((mc, mi), (rc, ri));
        }
        UpdateCloudInfoText();
        Draw();
        CloudsChanged?.Invoke();
        return true;
    }

    /// <summary>点云树展示快照（D3c 单账本：来源=Document.Entities；Loaded=上传游标；
    /// 边界=Frame.Bounds 精确值——原采样估界待上传完成收敛的过渡态随单账本化消除）。</summary>
    public IReadOnlyList<CloudInfo> GetCloudInfos() => Document.Entities
        .Select(e => new CloudInfo(e.Id, e.Frame.Count, LoadedOf(e), _renderer.IsVisible(e.Id),
            e.Selection?.Count ?? 0,
            e.Frame.Bounds.Min, e.Frame.Bounds.Max, e.Source.Length > 0 ? e.Source : null,
            e.Style.ColorMode, e.Style.PointSize, e.Style.SingleColor, (double[])e.Transform.Clone(), e.Style.Locked))
        .ToList();

    /// <summary>复制点云实体（CloudCompare 式克隆：数据数组深拷贝=独立帧，样式/变换一致，新 Id 后缀 -副本）。
    /// D3c：AddEntityCmd（不入历史，现行为非撤销路径）→ Changed(Added) → 上传计时器/树刷新/映射表
    /// UploadFrame 全部经事件供能（原渲染器三直调摘除——双写去重）。返回新实体 Id（源不存在返回 null）。</summary>
    public string? DuplicateCloud(string id)
    {
        if (Document.Find(id) is not { } src) return null;
        string newId = UniqueCopyId(id);
        var frame = CloudFrames.BuildFrame(src.Frame.Count,
            (float[])src.Frame.Xyz.Clone(),
            src.Frame.ColorRgb is null ? null : (byte[])src.Frame.ColorRgb.Clone());
        var ev = new EntityView(newId, frame, src.Source) { Transform = src.Transform };
        ev.Style.ColorMode = src.Style.ColorMode;
        ev.Style.PointSize = src.Style.PointSize;
        ev.Style.SingleColor = src.Style.SingleColor;   // 复制单色（此前丢失：副本落到默认色）
        Document.Apply(new AddEntityCmd(ev, $"复制「{id}」→「{newId}」"), recordHistory: false);
        return newId;
    }

    private string UniqueCopyId(string id)
    {
        string first = id + "-副本";
        if (!Document.ContainsId(first)) return first;
        for (int k = 2; k < 1000; k++)
        {
            string s = first + k;
            if (!Document.ContainsId(s)) return s;
        }
        return id + "-副本-" + Guid.NewGuid().ToString("N").Substring(0, 6);
    }

    /// <summary>设置单个实体的独立样式（点云树"每点云自己的属性"）。
    /// D3c：Style 直改 + Notify(StyleChanged) → 映射表 ApplyStyle 渲染跟随（原渲染器直调收编）。</summary>
    public void SetCloudStyle(string id, int? colorMode, float? pointSize, Vector3? singleColor = null)
    {
        if (Document.Find(id) is not { } e) return;
        if (colorMode is { } m) e.Style.ColorMode = m;
        if (pointSize is { } ps) e.Style.PointSize = ps;
        if (singleColor is { } sc) e.Style.SingleColor = sc;
        Document.Notify(new DocumentChange(ChangeKind.StyleChanged, id));
        Draw();
    }

    /// <summary>设置实体变换矩阵（x = UI 行主序 16 元素，末列平移）。
    /// D3c：TransformEntityCmd（recordHistory:false=现行为非撤销路径）→ Changed(Transformed)
    /// → 账本即文档（无跟随步骤）+ 映射表 ApplyTransform 渲染跟随 + 树刷新广播。</summary>
    public void SetCloudXform(string id, double[] x)
    {
        if (x.Length < 16 || !Document.ContainsId(id)) return;
        Document.Apply(new TransformEntityCmd(id, x, $"变换「{id}」"), recordHistory: false);
        Draw();
    }

    private void UpdateCloudInfoText()
    {
        if (Document.Entities.Count == 0) { _cloudInfo.Text = "无"; return; }
        long total = Document.Entities.Sum(e => (long)e.Frame.Count);
        var text = $"{Document.Entities.Count} 实体 · 共 {total:N0} 点" +
                   (Document.Entities.Any(e => LoadedOf(e) < e.Frame.Count) ? "（上传中）" : "");

        // 世界包围盒三轴尺寸（跨实体合并）+ 密度（点数/包围盒体积）
        Vector3 wmin = new(float.MaxValue), wmax = new(float.MinValue);
        foreach (var e in Document.Entities)
        {
            for (int i = 0; i < 8; i++)
            {
                var lp = new Vector3((i & 1) == 0 ? e.Frame.Bounds.Min.X : e.Frame.Bounds.Max.X,
                                     (i & 2) == 0 ? e.Frame.Bounds.Min.Y : e.Frame.Bounds.Max.Y,
                                     (i & 4) == 0 ? e.Frame.Bounds.Min.Z : e.Frame.Bounds.Max.Z);
                var w = new Vector3(
                    (float)(e.Transform[0] * lp.X + e.Transform[1] * lp.Y + e.Transform[2] * lp.Z + e.Transform[3]),
                    (float)(e.Transform[4] * lp.X + e.Transform[5] * lp.Y + e.Transform[6] * lp.Z + e.Transform[7]),
                    (float)(e.Transform[8] * lp.X + e.Transform[9] * lp.Y + e.Transform[10] * lp.Z + e.Transform[11]));
                wmin = Vector3.ComponentMin(wmin, w);
                wmax = Vector3.ComponentMax(wmax, w);
            }
        }
        var size = wmax - wmin;
        if (size.X > 0 && size.Y > 0 && size.Z > 0)
        {
            double vol = (double)size.X * size.Y * size.Z;
            var dens = vol > 0 ? total / vol : 0;
            var densText = dens >= 0.01 ? dens.ToString("N1", CultureInfo.InvariantCulture) : "—";
            text += $"  包围盒 {size.X:F1}×{size.Y:F1}×{size.Z:F1} · 密度 {densText} 点/unit³";
        }
        long sel = Document.Entities.Sum(e => (long)(e.Selection?.Count ?? 0));
        if (sel > 0) text += $"  选中 {sel:N0} 点";
        _cloudInfo.Text = text;
    }

    /// <summary>有效抽稀间隔 = 用户设置 与 交互上限（可见点>500 万时交互自动抽稀）取大者。</summary>
    private int EffStride
    {
        get
        {
            int s = _stride;
            long visible = _renderer.VisiblePoints;
            if (_interacting && visible > InteractCap)
                s = Math.Max(s, (int)Math.Ceiling(visible / (double)InteractCap));
            return Math.Clamp(s, 1, 1000);
        }
    }

    /// <summary>标记相机交互开始：进入交互抽稀，静止 0.2s 后由空闲计时器补画全量。</summary>
    private void MarkInteract()
    {
        if (_renderer.VisiblePoints <= InteractCap) return;
        _interacting = true;
        _idleTimer?.Stop();
        _idleTimer?.Start();
    }

    /// <summary>视角预设：等轴/前/后/左/右/上/下（只改朝向，不动距离与目标点）。</summary>
    private void ApplyPreset(int idx)
    {
        if (!HasCloud) return;
        MarkInteract();
        _orientation = idx switch
        {
            1 => ViewQuat(0, 0),        // 前：相机在 +Z
            2 => ViewQuat(180, 0),      // 后
            3 => ViewQuat(-90, 0),      // 左：相机在 -X
            4 => ViewQuat(90, 0),       // 右：相机在 +X
            5 => ViewQuat(0, -90),      // 上：俯视
            6 => ViewQuat(0, 90),       // 下：仰视
            _ => ViewQuat(45, -35.26f), // 等轴
        };
        Draw();
    }

    /// <summary>先绕 X 俯仰、再绕 Y 偏航得到的相机姿态（与 ResetView 同一构造方式）。</summary>
    private static Quaternion ViewQuat(double yawDeg, double pitchDeg) => Quaternion.Normalize(
        Quaternion.FromAxisAngle(Vector3.UnitY, MathHelper.DegreesToRadians((float)yawDeg)) *
        Quaternion.FromAxisAngle(Vector3.UnitX, MathHelper.DegreesToRadians((float)pitchDeg)));

    private void ResetView()
    {
        _orientation = ViewQuat(30, -15);
        _dist = _fitRadius * 2.5f;
        _travel = 0;   // 回到全景起点（未穿行）
        Draw();
    }

    // ==================== 交互 ====================

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!HasCloud) return;
        if (_polyMode) { e.Handled = true; return; }   // 多边形选取锁定视角（屏幕顶点随缩放失效）
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            // Ctrl+滚轮：全部可见实体点大小 ±0.5（快捷键 +/- 的鼠标替代；穿行语义不动）
            MarkInteract();
            AdjustPointSize(e.Delta.Y > 0 ? +0.5 : -0.5);
            e.Handled = true;
            return;
        }
        MarkInteract();
        // 滚轮 = 沿视线穿行。上滚前进（可越过中心、穿过前面点云继续靠近背面点），下滚后退。
        // 步长取场景半径的比例，让不同尺度的点云手感一致；下界 -半径*1.5 允许略微后退到全景之外。
        // 不设上界：可一路穿过整个点云。_dist 固定为初始适配基准，点大小由真实相机距离决定，
        // 因此越靠近的点在窗口中越大。
        double step = Math.Max(_fitRadius * 0.12, 1e-4);
        _travel += e.Delta.Y > 0 ? step : -step;
        _travel = Math.Max(_travel, -_fitRadius * 1.5);
        Draw();
        e.Handled = true;
    }

    private void OnPress(object? sender, PointerPressedEventArgs e)
    {
        var pt = e.GetCurrentPoint(_viewArea);
        Focus();   // 让 Esc 清选区生效
        if (_polyMode)
        {
            // 多边形选取模式：左键加点、右键闭合——绘制期视角完全锁定（旋转/平移/缩放均不生效，
            // 顶点是屏幕坐标，相机一动投影就失效），Esc 取消、Enter 闭合
            if (pt.Properties.IsLeftButtonPressed) PolyAddPoint(pt.Position);
            else if (pt.Properties.IsRightButtonPressed) ApplyPolygonSelection();
            e.Handled = true;
            return;
        }
        if (_measureMode && pt.Properties.IsRightButtonPressed)
        {
            if (_activeMeasure is not null) { _activeMeasure = null; _ctx?.SetStatus("折线已结束——继续拾取开始新折线"); }
            e.Handled = true;
            return;
        }
        if (_registMode)
        {
            // 配准模式：普通左键单击=拾取（免 Ctrl，配准要点很多）；右键=应用 ≥3 对
            if (pt.Properties.IsRightButtonPressed) { ApplyRegistPairs(); e.Handled = true; return; }
            if (pt.Properties.IsLeftButtonPressed) { PickAt(pt.Position); e.Handled = true; return; }
            return;
        }
        if (pt.Properties.IsLeftButtonPressed && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            _pickStart = pt.Position;
            _orbitLast = null; _panLast = null;
        }
        else if (pt.Properties.IsLeftButtonPressed) { _orbitLast = pt.Position; _panLast = null; }
        else if (pt.Properties.IsRightButtonPressed) { _panLast = pt.Position; _orbitLast = null; }
        e.Pointer.Capture(_viewArea);
        e.Handled = true;
    }

    private void OnMove(object? sender, PointerEventArgs e)
    {
        var pos = e.GetPosition(_viewArea);
        var pt = e.GetCurrentPoint(_viewArea);
        if (_orbitLast is { } o && pt.Properties.IsLeftButtonPressed)
        {
            MarkInteract();
            double dxDeg = -(pos.X - o.X) * 0.35;
            double dyDeg = -(pos.Y - o.Y) * 0.35;   // 拖下 → 从下方看（与拖拽方向一致的 grab 手感）
            var qYaw = Quaternion.FromAxisAngle(Vector3.UnitY, MathHelper.DegreesToRadians((float)dxDeg));
            if (_lockPitch)
            {
                _orientation = Quaternion.Normalize(qYaw * _orientation);   // 锁定竖直轴：只水平旋转
            }
            else
            {
                var right = Vector3.Transform(Vector3.UnitX, _orientation);
                var qPitch = Quaternion.FromAxisAngle(right, MathHelper.DegreesToRadians((float)dyDeg));
                _orientation = Quaternion.Normalize(qPitch * qYaw * _orientation);
            }
            _orbitLast = pos;
            Draw();
        }
        else if (_panLast is { } p && pt.Properties.IsRightButtonPressed)
        {
            MarkInteract();
            double dx = (pos.X - p.X) * _scaling;
            double dy = (pos.Y - p.Y) * _scaling;
            // 相机自身 right/up：含 roll 也始终与屏幕对齐，视线过极点时不退化
            var right = Vector3.Transform(Vector3.UnitX, _orientation);
            var up = Vector3.Transform(Vector3.UnitY, _orientation);
            double s = _dist * 0.0016;
            // grab 语义（相机反向移动）：拖右 → 云右；拖下 → 云下
            _target += (-right * (float)dx + up * (float)dy) * (float)s;
            _panLast = pos;
            Draw();
        }
        else if (_pickStart is { } s && pt.Properties.IsLeftButtonPressed)
        {
            UpdateRubber(s, pos);
        }
    }

    private void OnRelease(object? sender, PointerReleasedEventArgs e)
    {
        if (_pickStart is { } s)
        {
            var pos = e.GetPosition(_viewArea);
            _rubber.IsVisible = false;
            if (Math.Abs(pos.X - s.X) + Math.Abs(pos.Y - s.Y) < 4) PickAt(s);
            else BoxSelect(s, pos);
            _pickStart = null;
        }
        _orbitLast = null; _panLast = null;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    // ==================== 拾取 / 框选 ====================

    /// <summary>与顶点着色器完全一致的投影（先过实体变换矩阵再过 MVP；OpenTK 行主序上传后
    /// GL 按列主序解释，按分量展开避免约定歧义）。返回归一化屏幕坐标（y 向下）与 NDC 深度；
    /// 相机后方时 x 为 NaN。</summary>
    private static (double sx, double sy, float z) Project(float[] pts, double[] xf, Matrix4 m, int i)
    {
        float x = pts[i * 3], y = pts[i * 3 + 1], z = pts[i * 3 + 2];
        float mx = (float)(xf[0] * x + xf[1] * y + xf[2] * z + xf[3]);
        float my = (float)(xf[4] * x + xf[5] * y + xf[6] * z + xf[7]);
        float mz = (float)(xf[8] * x + xf[9] * y + xf[10] * z + xf[11]);
        float cx = m.M11 * mx + m.M21 * my + m.M31 * mz + m.M41;
        float cy = m.M12 * mx + m.M22 * my + m.M32 * mz + m.M42;
        float cz = m.M13 * mx + m.M23 * my + m.M33 * mz + m.M43;
        float cw = m.M14 * mx + m.M24 * my + m.M34 * mz + m.M44;
        if (cw <= 1e-6f) return (double.NaN, double.NaN, 0);
        return ((cx / cw + 1) * 0.5, (0.5 - cy / cw * 0.5), cz / cw);
    }

    private void PickAt(Point p)
    {
        if (!HasCloud || _vpW <= 0) return;
        double mx = p.X * _scaling, my = p.Y * _scaling;
        double r2 = 144 * _scaling * _scaling;   // 12 DIP 拾取半径
        var m = _renderer.LastMvp;
        int stride = EffStride;
        int best = -1;
        string bestCloud = "";
        float bestZ = float.MaxValue;
        foreach (var c in Document.Entities)
        {
            if (!_renderer.IsVisible(c.Id)) continue;
            var pts = c.Frame.Xyz;
            var xf = c.Transform;
            for (int i = 0; i < LoadedOf(c); i += stride)
            {
                var (sx, sy, z) = Project(pts, xf, m, i);
                if (double.IsNaN(sx)) continue;
                double dx = sx * _vpW - mx, dy = sy * _vpH - my;
                if (dx * dx + dy * dy <= r2 && z < bestZ) { bestZ = z; best = i; bestCloud = c.Id; }
            }
        }
        _pickedCloud = best >= 0 ? bestCloud : null;
        _pickedIndex = best;
        if (best >= 0)
        {
            var c = Document.Find(bestCloud)!;
            var pts = c.Frame.Xyz;
            var xf = c.Transform;
            float px = pts[best * 3], py = pts[best * 3 + 1], pz = pts[best * 3 + 2];
            // 变换后世界坐标（渲染即所见）
            float wx = (float)(xf[0] * px + xf[1] * py + xf[2] * pz + xf[3]);
            float wy = (float)(xf[4] * px + xf[5] * py + xf[6] * pz + xf[7]);
            float wz = (float)(xf[8] * px + xf[9] * py + xf[10] * pz + xf[11]);
            _pickInfo.Text = $"[{bestCloud}] #{best}  ({wx:F3}, {wy:F3}, {wz:F3})";

            // 归一化 uv（X→u, Z→v，Y 为高度）：关联数据（高度图等）据此映射到图像像素
            double[]? uv = null;
            double sxSpan = c.Frame.Bounds.Max.X - c.Frame.Bounds.Min.X, szSpan = c.Frame.Bounds.Max.Z - c.Frame.Bounds.Min.Z;
            if (sxSpan > 1e-9 && szSpan > 1e-9)
                uv = new[] { (px - c.Frame.Bounds.Min.X) / sxSpan, (pz - c.Frame.Bounds.Min.Z) / szSpan };
            _bus.Publish(SelectionPayload.TopicPoint3D, new SelectionPayload(
                SelectionKind.Point3D, SelfId,
                new double[] { wx, wy, wz },
                null, $"[{bestCloud}] #{best}", null, uv));
        }
        else
        {
            _pickInfo.Text = "无（Ctrl+左键单击拾取）";
        }
        if (best >= 0 && _measureMode) MeasureCapture(bestCloud, best);   // 量测模式：拾取点进入折线流水
        if (best >= 0 && _registMode) RegistCapture(bestCloud, best);     // 配准模式：拾取点进入配对流水
        if (best >= 0)
        {
            var wc = WorldOf(bestCloud, best);
            if (wc is { } w) AppendPickHistory(w.X, w.Y, w.Z);
        }
        Draw();
    }

    /// <summary>选区写点（D3c 单一表示=EntityView.Selection）：hits=选中索引集，null/空=全未选。
    /// 写后 Notify(SelectionChanged) → 映射表 ApplySelection 渲染跟随（原 Sel 字节掩码直写 + 镜像重照 +
    /// 渲染器直调三段收编为一次事件）。已有选区且写空=幂等不发（对齐原 SelCount==0 跳过）。</summary>
    private void ApplySelMask(EntityView e, List<int>? hits)
    {
        if (hits is null || hits.Count == 0)
        {
            if (e.Selection is null) return;
            e.Selection = null;
        }
        else
        {
            (e.Selection ??= new SelectionMask()).SetAll(hits);
        }
        Document.Notify(new DocumentChange(ChangeKind.SelectionChanged, e.Id));
    }

    private void BoxSelect(Point a, Point b)
    {
        if (!HasCloud || _vpW <= 0) return;
        double x0 = Math.Min(a.X, b.X) * _scaling, x1 = Math.Max(a.X, b.X) * _scaling;
        double y0 = Math.Min(a.Y, b.Y) * _scaling, y1 = Math.Max(a.Y, b.Y) * _scaling;
        var m = _renderer.LastMvp;
        int stride = EffStride;
        int total = 0;
        var aggMin = new Vector3(float.MaxValue);
        var aggMax = new Vector3(float.MinValue);
        var aggC = Vector3.Zero;
        var parts = new List<string>();
        foreach (var c in Document.Entities)
        {
            if (!_renderer.IsVisible(c.Id)) { ApplySelMask(c, null); continue; }   // 隐藏实体选区清空（事件→渲染清高亮）
            var pts = c.Frame.Xyz;
            var xf = c.Transform;
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);
            var ctr = Vector3.Zero;
            var hits = new List<int>();
            for (int i = 0; i < LoadedOf(c); i += stride)
            {
                var (sx, sy, z) = Project(pts, xf, m, i);
                if (!double.IsNaN(sx) && sx * _vpW >= x0 && sx * _vpW <= x1 && sy * _vpH >= y0 && sy * _vpH <= y1)
                {
                    hits.Add(i);
                    var v = new Vector3(
                        (float)(xf[0] * pts[i * 3] + xf[1] * pts[i * 3 + 1] + xf[2] * pts[i * 3 + 2] + xf[3]),
                        (float)(xf[4] * pts[i * 3] + xf[5] * pts[i * 3 + 1] + xf[6] * pts[i * 3 + 2] + xf[7]),
                        (float)(xf[8] * pts[i * 3] + xf[9] * pts[i * 3 + 1] + xf[10] * pts[i * 3 + 2] + xf[11]));
                    min = Vector3.ComponentMin(min, v);
                    max = Vector3.ComponentMax(max, v);
                    ctr += v;
                }
            }
            ApplySelMask(c, hits);   // 框选标记（整帧替换语义——未命中点随 SetAll 清出，原逐点写 0 等价）
            if (hits.Count > 0)
            {
                total += hits.Count;
                aggMin = Vector3.ComponentMin(aggMin, min);
                aggMax = Vector3.ComponentMax(aggMax, max);
                aggC += ctr;
                parts.Add($"{c.Id} {hits.Count:N0}");
                ctr /= hits.Count;
                _bus.Publish(SelectionPayload.TopicCloudBox, new SelectionPayload(
                    SelectionKind.CloudBox, SelfId, null, null,
                    $"[{c.Id}] {hits.Count:N0} 点",
                    new double[] { min.X, min.Y, min.Z, max.X, max.Y, max.Z }));
            }
        }
        if (total > 0)
        {
            aggC /= total;
            _lastSelBounds = (aggMin.X, aggMin.Y, aggMin.Z, aggMax.X - aggMin.X, aggMax.Y - aggMin.Y);   // ROI 类工具参数预填源
            _selInfo.Text = $"共 {total:N0} 点（{string.Join(" · ", parts)}）\n" +
                            $"质心 ({aggC.X:F3}, {aggC.Y:F3}, {aggC.Z:F3}) 范围 X[{aggMin.X:F3}, {aggMax.X:F3}] Y[{aggMin.Y:F3}, {aggMax.Y:F3}] Z[{aggMin.Z:F3}, {aggMax.Z:F3}]";
        }
        else _selInfo.Text = "框选 0 点（范围内无点）";
        _params.UpdateStatsText();   // 选区变化 → 实体统计（选中率）事件驱动刷新（B3 迁 CloudParamsPanelController）
        Draw();
    }

    private void ClearSelection()
    {
        foreach (var c in Document.Entities)
            ApplySelMask(c, null);
        _selInfo.Text = "无（Ctrl+左键拖拽框选）";
        _params.UpdateStatsText();   // 选区清空 → 实体统计刷新（B3 迁 CloudParamsPanelController）
    }

    private void UpdateRubber(Point a, Point b)
    {
        _rubber.IsVisible = true;
        _rubber.Width = Math.Abs(b.X - a.X);
        _rubber.Height = Math.Abs(b.Y - a.Y);
        Canvas.SetLeft(_rubber, Math.Min(a.X, b.X));
        Canvas.SetTop(_rubber, Math.Min(a.Y, b.Y));
    }

    private void UpdatePickMark()
    {
        if (_pickedIndex < 0 || _pickedCloud is null || Document.Find(_pickedCloud) is not { } c ||
            _pickedIndex >= c.Frame.Count)   // 同 Id 重发更小点云后旧索引越界——清引用防崩溃
        {
            _pickedCloud = null;
            _pickedIndex = -1;
            _pickMark.IsVisible = false;
            return;
        }
        var (sx, sy, z) = Project(c.Frame.Xyz, c.Transform, _renderer.LastMvp, _pickedIndex);
        if (double.IsNaN(sx) || sx < 0 || sx > 1 || sy < 0 || sy > 1)
        {
            _pickMark.IsVisible = false;
            return;
        }
        _pickMark.IsVisible = true;
        Canvas.SetLeft(_pickMark, sx * _vpW / _scaling - 5.5);
        Canvas.SetTop(_pickMark, sy * _vpH / _scaling - 5.5);
    }

    private void UpdateTripod()
    {
        var camRight = Vector3.Transform(Vector3.UnitX, _orientation);
        var camUp = Vector3.Transform(Vector3.UnitY, _orientation);
        UpdateAxis(_axX, _axXl, Vector3.UnitX, camRight, camUp);
        UpdateAxis(_axY, _axYl, Vector3.UnitY, camRight, camUp);
        UpdateAxis(_axZ, _axZl, Vector3.UnitZ, camRight, camUp);
    }

    private static void UpdateAxis(Line line, TextBlock label, Vector3 axis, Vector3 camRight, Vector3 camUp)
    {
        double dx = Vector3.Dot(axis, camRight);
        double dy = -Vector3.Dot(axis, camUp);   // 屏幕 y 向下
        line.StartPoint = new Point(36, 36);
        line.EndPoint = new Point(36 + dx * 25, 36 + dy * 25);
        Canvas.SetLeft(label, 36 + dx * 33 - 4);
        Canvas.SetTop(label, 36 + dy * 33 - 7);
    }

    // ==================== 工具：提取/剔除/量测/算子 ====================

    private void ToggleMeasure()
    {
        if (!_measureMode)
        {
            if (_polyMode) EndPolyMode();       // 模式互斥：开量测先收多边形
            if (_registMode) EndRegistMode();   // 开量测先收配准
        }
        _measureMode = !_measureMode;
        if (_measureBtn is not null)
        {
            if (_measureMode)
                _measureBtn.Background = ActiveTintYellow;
            else
                _measureBtn.ClearValue(Button.BackgroundProperty);   // 置 null 会压样式（BUG-083 同族）
        }
        _measureFirst = null;
        UpdateModeCursor();
        _ctx?.SetStatus(_measureMode
            ? "距离量测：Ctrl+左键拾取第一点（再拾取第二点成线）"
            : "距离量测已关闭");
    }

    private void TogglePoly()
    {
        if (_polyMode) { EndPolyMode(); return; }
        if (_measureMode) ToggleMeasure();
        if (_registMode) ToggleRegist();
        _polyMode = true;
        _polyPts.Clear();
        _polyPreview.Points.Clear();
        _polyPreview.IsVisible = false;
        if (_polyBtn is not null) _polyBtn.Background = ActiveTintPurple;
        UpdateModeCursor();
        _ctx?.SetStatus("多边形选取：左键加点（≥3 个），右键/Enter 闭合应用选区；Esc 取消");
    }

    private void EndPolyMode()
    {
        _polyMode = false;
        _polyPts.Clear();
        _polyPreview.IsVisible = false;
        _polyPreview.Points.Clear();
        if (_polyBtn is not null) _polyBtn.ClearValue(Button.BackgroundProperty);
        UpdateModeCursor();
        Draw();
    }

    private void PolyAddPoint(Point p)
    {
        _polyPts.Add(p);
        _polyPreview.IsVisible = true;
        _polyPreview.Points.Add(p);
        Draw();
    }

    /// <summary>多边形闭合：对可见实体逐点屏幕投影 → 射线法判定 → 选区标记（与框选同一后处理：
    /// 高亮渲染 + 聚合信息 + CloudBox 广播 + _lastSelBounds 记录），随后 ⧉/✂ 即可提取/剔除。</summary>
    private void ApplyPolygonSelection()
    {
        if (_polyPts.Count < 3)
        {
            _ctx?.SetStatus("多边形至少 3 个顶点（继续左键加点或 Esc 取消）");
            return;
        }
        var poly = _polyPts.Select(p => (p.X, p.Y)).ToList();
        var m = _renderer.LastMvp;
        int stride = EffStride;
        int total = 0;
        var aggMin = new Vector3(float.MaxValue);
        var aggMax = new Vector3(float.MinValue);
        var aggC = Vector3.Zero;
        var parts = new List<string>();
        foreach (var c in Document.Entities)
        {
            if (!_renderer.IsVisible(c.Id)) { ApplySelMask(c, null); continue; }   // 隐藏实体选区清空（事件→渲染清高亮）
            var pts = c.Frame.Xyz;
            var xf = c.Transform;
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);
            var ctr = Vector3.Zero;
            var hits = new List<int>();
            for (int i = 0; i < LoadedOf(c); i += stride)
            {
                var (sx, sy, _) = Project(pts, xf, m, i);
                bool hit = !double.IsNaN(sx) &&
                           CloudToolOps.PointInPolygon(poly, sx * _vpW / _scaling, sy * _vpH / _scaling);
                if (hit)
                {
                    hits.Add(i);
                    var v = new Vector3(
                        (float)(xf[0] * pts[i * 3] + xf[1] * pts[i * 3 + 1] + xf[2] * pts[i * 3 + 2] + xf[3]),
                        (float)(xf[4] * pts[i * 3] + xf[5] * pts[i * 3 + 1] + xf[6] * pts[i * 3 + 2] + xf[7]),
                        (float)(xf[8] * pts[i * 3] + xf[9] * pts[i * 3 + 1] + xf[10] * pts[i * 3 + 2] + xf[11]));
                    min = Vector3.ComponentMin(min, v);
                    max = Vector3.ComponentMax(max, v);
                    ctr += v;
                }
            }
            ApplySelMask(c, hits);   // 多边形标记（整帧替换语义，原逐点写 0/255 等价）
            if (hits.Count > 0)
            {
                total += hits.Count;
                aggMin = Vector3.ComponentMin(aggMin, min);
                aggMax = Vector3.ComponentMax(aggMax, max);
                aggC += ctr;
                parts.Add($"{c.Id} {hits.Count:N0}");
                ctr /= hits.Count;
                _bus.Publish(SelectionPayload.TopicCloudBox, new SelectionPayload(
                    SelectionKind.CloudBox, SelfId, null, null,
                    $"[{c.Id}] 多边形 {hits.Count:N0} 点",
                    new double[] { min.X, min.Y, min.Z, max.X, max.Y, max.Z }));
            }
        }
        if (total > 0)
        {
            aggC /= total;
            _lastSelBounds = (aggMin.X, aggMin.Y, aggMin.Z, aggMax.X - aggMin.X, aggMax.Y - aggMin.Y);
            _selInfo.Text = $"多边形选区 共 {total:N0} 点（{string.Join(" · ", parts)}）——⧉ 提取 / ✂ 剔除";
        }
        else _selInfo.Text = "多边形选区 0 点";
        _params.UpdateStatsText();   // 选区变化 → 实体统计（选中率）事件驱动刷新（B3 迁 CloudParamsPanelController）
        EndPolyMode();
        _ctx?.SetStatus($"多边形选区应用：{total:N0} 点（⧉ 提取 / ✂ 剔除）");
        Draw();
    }

    // ==================== 工具条分组与拖拽排序 ====================

    /// <summary>组定义：名称 → 按钮描述（图标/悬浮提示/点击）。toggle 按钮的字段赋值在工厂内（重建后引用刷新）。</summary>
    private System.Collections.Generic.Dictionary<string, List<(string Icon, string Tip, Action Click)>> GroupFactories() => new()
    {
        ["视图"] = new()
        {
            ("focus", "聚焦选中实体：把视角对准当前实体（有选区者优先）——多实体场景逐个查看", FocusSelectedTool),
            ("lockpitch", "锁定竖直轴旋转：开关——只绕世界竖直轴水平旋转（俯视巡检，防止翻滚）", ToggleLockPitch),
        },
        ["选取"] = new()
        {
            ("extract", "提取框内：把框选选中的点集生成为新点云实体（按当前抽稀间隔采样）", () => _toolRunner.ExtractSelected(keepInside: true)),
            ("crop", "剔除框内：把框选未选中的点集（框外）生成为新点云实体（原实体保留）", () => _toolRunner.ExtractSelected(keepInside: false)),
            ("boxcrop", "盒裁剪：轴对齐包围盒（实体局部坐标，预填当前包围盒）保留盒内/盒外点为新实体", _toolRunner.BoxCropTool),
            ("polygon", "多边形选取：左键依次加点、右键/Enter 闭合——选区内点高亮，之后 提取 / 剔除；Esc 取消当前多边形", TogglePoly),
        },
        ["量测"] = new()
        {
            ("measure", "距离量测：开关模式——开启后 Ctrl+左键连续拾取：两点=距离，继续拾取=折线累段；右键/Enter 结束当前折线；清除按钮删全部", ToggleMeasure),
            ("copy", "复制量测清单：把全部量测（折线点数/总长/逐段/首末差）以文本复制到剪贴板（报表粘贴用）", CopyMeasurements),
            ("clear", "清除全部量测线", () => { _measurements.Clear(); _activeMeasure = null; _measureFirst = null; RebuildMeasureLayer(); UpdateMeasureInfo(); Draw(); }),
        },
        ["配准"] = new()
        {
            ("regist", "点对配准：在两片点云上交替拾取对应点对（≥3 对）→ 刚体粗配准（RMS 进状态栏）→ 可再跑 ⚙「手动配准(ICP)」精配；左键拾取、右键/Enter 应用、Esc 退出", ToggleRegist),
            ("match", "质心对齐：把移动实体平移到基准实体质心重合（粗配准第一步；配对点拾取/ICP 前用）", _toolRunner.MatchCentersTool),
        },
        ["处理"] = new()
        {
            ("random", "随机下采样：按比例均匀随机保留点（新实体；大数据先抽稀再做去噪/对比）", _toolRunner.RandomSampleTool),
            ("outlier", "离群点滤波：半径邻域计数不足的点剔除（新实体=内点；悬浮提示含调参建议）", _toolRunner.OutlierTool),
            ("clip", "平面分割：RANSAC 提取最大平面——平面点集/残差点集各成新实体（悬浮提示含调参建议）", _toolRunner.RansacTool),
            ("merge", "合并实体：把全部可见已加载实体按世界坐标合并为一个新实体", _toolRunner.MergeTool),
            ("transform", "变换工具：平移/三轴旋转/指定轴缩放/镜像（叠加到实体当前变换，数据树可看 4×4）", _toolRunner.TransformTool),
            ("normal", "法线估计+光照：半径邻域 PCA 逐点法线 → Lambert 光照显示（立体感；再点关闭光照）", _toolRunner.NormalsTool),
            ("heightmap", "高度图：点云按 XY 网格聚合高度 → jet 色带图发布到 2D 工作台联动显示", _toolRunner.HeightMapTool),
            ("voxel", "体素抽稀：确定性每体素取首点（本地处理；与算子库质心版语义不同）", _toolRunner.VoxelSampleTool),
        },
        ["文件"] = new()
        {
            ("import", "导入点云：PLY（ascii/binary）或 XYZ/CSV 文本 → 新实体", _toolRunner.ImportTool),
            ("export", "导出点云：当前实体保存为 PLY（含 RGB）或 XYZ/CSV 文件", _toolRunner.ExportTool),
        },
        ["算子"] = new()
        {
            ("operator", "算子工具：直接调用算子库 Point3D 算子（体素抽稀/平面量测/圆孔量测/剖面量测/点云对比…）作用于当前实体", () => { }),
        },
    };

    /// <summary>拾取成功后进入量测流水（_measureMode 时）：第一点挂起；第二点成折线；后续拾取续段（右键/Enter 结束当前折线）。</summary>
    private void MeasureCapture(string cloudId, int index)
    {
        if (_measureFirst is not { } first) { _measureFirst = (cloudId, index); return; }
        if (_activeMeasure is null)
        {
            var m = new Measurement();
            m.Points.Add(first);
            m.Points.Add((cloudId, index));
            _measurements.Add(m);
            _activeMeasure = m;
        }
        else
        {
            _activeMeasure.Points.Add((cloudId, index));   // 折线续段：新点接在链尾
        }
        _measureFirst = null;
        RebuildMeasureLayer();
        UpdateMeasureInfo();
        var m0 = _activeMeasure;
        var lastW = WorldOf(cloudId, index);
        var prevW = WorldOf(m0.Points[^2].Cloud, m0.Points[^2].Index);
        if (lastW is { } b && prevW is { } a)
            _ctx?.SetStatus($"量测 {MeasurementsCount}：本段 {Vector3.Distance(a, b):F3}｜折线总长 {PolyTotal(m0):F3}（{m0.Points.Count} 点，右键/Enter 结束）");
        Draw();
    }

    private int MeasurementsCount => _measurements.Count;

    /// <summary>量测模式 Backspace：优先撤挂起起点 → 撤活动折线末段（<2 点整条移除）→ 撤上一条完整折线。</summary>
    private void UndoMeasureStep()
    {
        if (_measureFirst is not null)
        {
            _measureFirst = null;
            _ctx?.SetStatus("已撤销挂起的起点——重新拾取");
            return;
        }
        if (_activeMeasure is not null)
        {
            if (_activeMeasure.Points.Count > 2)
            {
                _activeMeasure.Points.RemoveAt(_activeMeasure.Points.Count - 1);
                RebuildMeasureLayer();
                UpdateMeasureInfo();
                _ctx?.SetStatus($"已撤回折线末段（剩 {_activeMeasure.Points.Count} 点，总长 {PolyTotal(_activeMeasure):F3}）");
            }
            else
            {
                _measurements.Remove(_activeMeasure);
                _activeMeasure = null;
                RebuildMeasureLayer();
                UpdateMeasureInfo();
                _ctx?.SetStatus("已撤销整条量测——继续拾取开始新量测");
            }
            Draw();
            return;
        }
        if (_measurements.Count > 0)
        {
            _measurements.RemoveAt(_measurements.Count - 1);
            RebuildMeasureLayer();
            UpdateMeasureInfo();
            Draw();
            _ctx?.SetStatus($"已撤销上一条量测（剩余 {_measurements.Count} 条）");
        }
    }

    /// <summary>折线总长（失效点段跳过）。</summary>
    private double PolyTotal(Measurement m)
    {
        double sum = 0;
        for (int i = 1; i < m.Points.Count; i++)
        {
            var (pa, pb) = (WorldOf(m.Points[i - 1].Cloud, m.Points[i - 1].Index), WorldOf(m.Points[i].Cloud, m.Points[i].Index));
            if (pa is { } a && pb is { } b) sum += Vector3.Distance(a, b);
        }
        return sum;
    }

    /// <summary>点（局部坐标）经实体变换后的世界坐标；实体不存在/索引越界返回 null。</summary>
    private Vector3? WorldOf(string cloudId, int index)
    {
        if (Document.Find(cloudId) is not { } c || index < 0 || index >= c.Frame.Count) return null;
        float x = c.Frame.Xyz[index * 3], y = c.Frame.Xyz[index * 3 + 1], z = c.Frame.Xyz[index * 3 + 2];
        return new Vector3(
            (float)(c.Transform[0] * x + c.Transform[1] * y + c.Transform[2] * z + c.Transform[3]),
            (float)(c.Transform[4] * x + c.Transform[5] * y + c.Transform[6] * z + c.Transform[7]),
            (float)(c.Transform[8] * x + c.Transform[9] * y + c.Transform[10] * z + c.Transform[11]));
    }

    /// <summary>量测清单变化后重建覆盖层控件（每折线 = 各段线 + 末点总长标签；位置在 Draw→UpdateMeasurements 每帧重投影）。</summary>
    private void RebuildMeasureLayer()
    {
        _measureLayer.Children.Clear();
        foreach (var m in _measurements)
        {
            for (int s = 0; s < m.Points.Count - 1; s++)
                _measureLayer.Children.Add(new Line { Stroke = MeasureBrush, StrokeThickness = 1.5, IsVisible = false });
            var label = new TextBlock
            {
                FontSize = 11, Foreground = MeasureBrush, IsVisible = false,
                Background = ThemeService.Current.AdaptiveBrush(Color.FromArgb(0x88, 0x20, 0x20, 0x22)),
                Padding = new Thickness(3, 1),
            };
            _measureLayer.Children.Add(label);
        }
    }

    /// <summary>相机每帧重投影量测折线（Draw 调用）：端点世界坐标（WorldOf 已过实体变换）→ MVP（与渲染同管线）。</summary>
    private void UpdateMeasurements()
    {
        var mvp = _renderer.LastMvp;
        double ProjX(Vector3 w)
        {
            float cw = mvp.M14 * w.X + mvp.M24 * w.Y + mvp.M34 * w.Z + mvp.M44;
            if (cw <= 1e-6f) return double.NaN;
            float cc = mvp.M11 * w.X + mvp.M21 * w.Y + mvp.M31 * w.Z + mvp.M41;
            return (cc / cw + 1) * 0.5;
        }
        double ProjY(Vector3 w)
        {
            float cw = mvp.M14 * w.X + mvp.M24 * w.Y + mvp.M34 * w.Z + mvp.M44;
            if (cw <= 1e-6f) return double.NaN;
            float cc = mvp.M12 * w.X + mvp.M22 * w.Y + mvp.M32 * w.Z + mvp.M42;
            return 0.5 - cc / cw * 0.5;
        }
        bool ProjVisible(Vector3 w, out double px, out double py)
        {
            px = ProjX(w); py = ProjY(w);
            return !double.IsNaN(px) && !double.IsNaN(py) && px >= 0 && px <= 1 && py >= 0 && py <= 1;
        }

        int k = 0;
        foreach (var m in _measurements)
        {
            var world = m.Points.Select(pt => WorldOf(pt.Cloud, pt.Index)).ToList();
            for (int s = 0; s < m.Points.Count - 1; s++, k++)
            {
                var line = (Line)_measureLayer.Children[k];
                if (world[s] is not { } a || world[s + 1] is not { } b ||
                    !ProjVisible(a, out var ax, out var ay) || !ProjVisible(b, out var bx, out var by))
                { line.IsVisible = false; continue; }
                line.IsVisible = true;
                line.StartPoint = new Point(ax * _vpW / _scaling, ay * _vpH / _scaling);
                line.EndPoint = new Point(bx * _vpW / _scaling, by * _vpH / _scaling);
            }
            // 末点标签：折线总长
            var label = (TextBlock)_measureLayer.Children[k]; k++;
            if (world[^1] is not { } last || !ProjVisible(last, out var lx, out var ly) || m.Points.Count < 2)
            { label.IsVisible = false; continue; }
            label.IsVisible = true;
            label.Text = m.Points.Count == 2
                ? PolyTotal(m).ToString("F3")
                : $"{m.Points.Count}点 {PolyTotal(m):F3}";
            Canvas.SetLeft(label, lx * _vpW / _scaling + 6);
            Canvas.SetTop(label, ly * _vpH / _scaling - 8);
        }
    }

    private void UpdateMeasureInfo()
    {
        if (_measurements.Count == 0) { _measureInfo.Text = "无（📏 开启后 Ctrl+左键拾取，连续拾取=折线；右键/Enter 结束）"; return; }
        var parts = new List<string>();
        for (int i = 0; i < _measurements.Count; i++)
        {
            var m = _measurements[i];
            var p0 = WorldOf(m.Points[0].Cloud, m.Points[0].Index);
            var pn = WorldOf(m.Points[^1].Cloud, m.Points[^1].Index);
            parts.Add(p0 is { } a && pn is { } b
                ? $"#{i + 1} {m.Points.Count}点 总长 {PolyTotal(m):F3}  Δ首末({b.X - a.X:F2}, {b.Y - a.Y:F2}, {b.Z - a.Z:F2})"
                : $"#{i + 1}（点已失效）");
        }
        _measureInfo.Text = string.Join('\n', parts);
    }

    /// <summary>量测清单复制到剪贴板：折线点数/总长/逐段/首末差，报表可直接粘贴。</summary>
    private async void CopyMeasurements()
    {
        if (_measurements.Count == 0) { _ctx?.SetStatus("无量测可复制"); return; }
        var lines = new List<string> { $"# ComUI 3D 量测清单 {DateTime.Now:yyyy-MM-dd HH:mm:ss}" };
        for (int i = 0; i < _measurements.Count; i++)
        {
            var m = _measurements[i];
            var p0 = WorldOf(m.Points[0].Cloud, m.Points[0].Index);
            var pn = WorldOf(m.Points[^1].Cloud, m.Points[^1].Index);
            lines.Add($"#{i + 1} {m.Points.Count}点 总长 {PolyTotal(m):F3}");
            for (int s = 1; s < m.Points.Count; s++)
            {
                var (pa, pb) = (WorldOf(m.Points[s - 1].Cloud, m.Points[s - 1].Index), WorldOf(m.Points[s].Cloud, m.Points[s].Index));
                if (pa is { } a && pb is { } b)
                    lines.Add($"  段{s}: ({a.X:F3},{a.Y:F3},{a.Z:F3}) -> ({b.X:F3},{b.Y:F3},{b.Z:F3})  |Δ|={Vector3.Distance(a, b):F3}");
            }
            if (p0 is { } st && pn is { } en)
                lines.Add($"  首末: Δ({en.X - st.X:F3}, {en.Y - st.Y:F3}, {en.Z - st.Z:F3})");
        }
        var text = string.Join('\n', lines);
        var top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard is null) { _ctx?.SetStatus("剪贴板不可用"); return; }
        try
        {
            await top.Clipboard.SetTextAsync(text);
            _ctx?.SetStatus($"量测清单已复制（{_measurements.Count} 条）——可直接粘贴到报表");
        }
        catch (Exception ex) { _ctx?.SetStatus($"复制失败：{ex.Message}"); }
    }

    /// <summary>视图设置持久化（变更即存）：抽稀/截断/切片/色带域/投影/锁定轴（面板域经控制器捕获）。</summary>
    private void SaveViewSettings()
    {
        if (_settingsPath is null) return;   // 豁免：路径未解析=非宿主环境，运行时构造必赋值（W4 审计）
        var vs = new CloudViewSettings { Stride = _stride, FarClip = _farClip, LockPitch = _lockPitch };
        _params.CaptureViewSettings(vs);   // 切片/色带/投影自面板控件读取（控制器单点，B3）
        CloudViewSettings.Save(_settingsPath, vs);
    }

    /// <summary>量测折线世界坐标序列（每条折线 3 项/点 x,y,z）：面板导出 CSV 数据源（WorldOf 已过实体变换）。
    /// 与 _measurements 一一对应（面板控制器 ExportMeasurementsCsv 前置守卫用条数判断）。</summary>
    private double[][] MeasurePolylines()
    {
        var polylines = new List<double[]>();
        foreach (var m in _measurements)
        {
            var pl = new List<double>();
            foreach (var pt in m.Points)
                if (WorldOf(pt.Cloud, pt.Index) is { } w) { pl.Add(w.X); pl.Add(w.Y); pl.Add(w.Z); }
            polylines.Add(pl.ToArray());
        }
        return polylines.ToArray();
    }

    /// <summary>拾取历史追加（纯函数截断+去重）。</summary>
    private void AppendPickHistory(double x, double y, double z)
    {
        _pickHistory.Add((x, y, z));
        var trimmed = CloudMeasurements.TrimHistory(_pickHistory, PickHistoryMax);
        if (trimmed.Length != _pickHistory.Count)
        {
            _pickHistory.Clear();
            foreach (var p in trimmed) _pickHistory.Add(p);
        }
        UpdatePickHistoryInfo();
    }

    private void UpdatePickHistoryInfo()
    {
        if (_pickHistory.Count == 0) { _pickHistoryInfo.Text = "无（拾取命中自动记录）"; return; }
        var parts = new List<string>();
        int show = Math.Min(3, _pickHistory.Count);
        for (int i = _pickHistory.Count - show; i < _pickHistory.Count; i++)
        {
            var p = _pickHistory[i];
            parts.Add($"({p.X:F2}, {p.Y:F2}, {p.Z:F2})");
        }
        _pickHistoryInfo.Text = $"共 {_pickHistory.Count} 点：" + string.Join("  ", parts) + (_pickHistory.Count > 3 ? " …" : "");
    }

    private void ToggleLockPitch()
    {
        _lockPitch = !_lockPitch;
        if (_lockPitchBtn is not null)
        {
            if (_lockPitch)
                _lockPitchBtn.Background = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x2A, 0x3A, 0x5A));
            else
                _lockPitchBtn.ClearValue(Button.BackgroundProperty);
        }
        _ctx?.SetStatus(_lockPitch ? "已锁定竖直轴：左键拖拽只水平旋转（俯视巡检）" : "竖直轴锁定已解除（自由翻滚）");
    SaveViewSettings();
    }

    // ==================== 快捷键动作：选区/投影/步进/点大小/算子菜单/帮助 ====================

    /// <summary>全选工作实体（按抽稀间隔采样语义，与框选一致；揭示前缀内全选中——渐进上传期间语义与
    /// 原 Sel[Loaded 前缀] 等价）。</summary>
    private void SelectAllPoints()
    {
        var src = PickWorkingEntity();
        if (src is null || LoadedOf(src) <= 0) { _ctx?.SetStatus("全选需要先有加载完成的点云实体"); return; }
        var hits = new List<int>();
        for (int i = 0; i < LoadedOf(src); i++) hits.Add(i);
        ApplySelMask(src, hits);
        _selInfo.Text = $"全选 {hits.Count:N0} 点（{src.Id}）——提取 / 剔除 / 反选可用";
        _params.UpdateStatsText();   // 选区变化 → 实体统计（选中率）事件驱动刷新（B3 迁 CloudParamsPanelController）
        Draw();
        _ctx?.SetStatus($"已全选「{src.Id}」{hits.Count:N0} 点");
    }

    /// <summary>反选工作实体选区（揭示前缀内 255↔0，原 CloudSelection.Invert 语义）。</summary>
    private void InvertSelection()
    {
        var src = PickWorkingEntity();
        if (src is null || (src.Selection?.Count ?? 0) <= 0 || LoadedOf(src) <= 0) { _ctx?.SetStatus("反选需要先有选区（框选/全选后）"); return; }
        int loaded = LoadedOf(src);
        var hits = new List<int>();
        for (int i = 0; i < loaded; i++)
            if (!src.Selection!.Contains(i)) hits.Add(i);
        ApplySelMask(src, hits);
        _selInfo.Text = $"反选后 {hits.Count:N0} 点（{src.Id}）——提取 / 剔除可用";
        _params.UpdateStatsText();   // 选区变化 → 实体统计（选中率）事件驱动刷新（B3 迁 CloudParamsPanelController）
        Draw();
        _ctx?.SetStatus($"已反选：{hits.Count:N0} 点");
    }

    /// <summary>配准模式 Backspace：撤挂起点 → 撤最后一对。</summary>
    private void UndoRegistStep()
    {
        if (_registPending is not null) { _registPending = null; _ctx?.SetStatus("已撤销挂起的移动点——重新拾取"); return; }
        if (_registPairs.Count > 0)
        {
            _registPairs.RemoveAt(_registPairs.Count - 1);
            RebuildRegistLayer();
            _ctx?.SetStatus($"已撤销最后一对（剩余 {_registPairs.Count} 对）");
            Draw();
        }
    }

    /// <summary>方向键相机步进（旋转 ±5°，与拖拽同公式；锁定竖直轴时 pitch 忽略）。</summary>
    private void NudgeCamera(double yawDeg, double pitchDeg)
    {
        if (_lockPitch) pitchDeg = 0;
        _orientation = CloudCamera.NudgeOrientation(_orientation, yawDeg, pitchDeg);
        Draw();
    }

    /// <summary>Shift+方向键平移步进（相机 right/up 向 0.05×半径）。</summary>
    private void PanBy(double dx, double dy)
    {
        MarkInteract();
        var right = Vector3.Transform(Vector3.UnitX, _orientation);
        var up = Vector3.Transform(Vector3.UnitY, _orientation);
        double s = _fitRadius * 0.05;
        _target += (-right * (float)(dx * s) + up * (float)(dy * s));
        Draw();
    }

    /// <summary>点大小步进（全部可见实体 ±step，clamp 1..10）。
    /// D3c：Style.PointSize 直改 + Notify(StyleChanged) → 映射表 ApplyStyle 渲染跟随（O(1) 热路径安全）。</summary>
    private void AdjustPointSize(double step)
    {
        int touched = 0;
        foreach (var c in Document.Entities)
        {
            if (!_renderer.IsVisible(c.Id) || LoadedOf(c) <= 0) continue;
            c.Style.PointSize = Math.Clamp(c.Style.PointSize + (float)step, 1f, 10f);
            Document.Notify(new DocumentChange(ChangeKind.StyleChanged, c.Id));
            touched++;
        }
        if (touched == 0) { _ctx?.SetStatus("无可见实体可调点大小"); return; }
        Draw();
        SaveViewSettings();
        _ctx?.SetStatus($"点大小 {(step > 0 ? "+" : "")}{step:F1}（{touched} 个可见实体）");
    }

    /// <summary>算子工具菜单（Q 键 / ⚙ 按钮共用）。菜单构建在 CloudToolRunner（B4 第三刀，随算子直调迁出）。</summary>
    private void OpenOperatorMenu()
    {
        var opsBtn = _toolbarController?.ToolOpsButton;
        if (opsBtn is null) return;
        var menu = _toolRunner.BuildToolMenu();
        menu.Open(opsBtn);
    }

    /// <summary>工具按钮创建回调（V3 拆刀）：toggle 四键刷新字段引用并按当前模式恢复激活态底色
    /// （N3 tint 按图标恢复——重建后引用必须指向新控件）。非 toggle 图标不处理。</summary>
    private void ApplyToolButtonState(string icon, Button btn)
    {
        switch (icon)
        {
            case "measure":
                _measureBtn = btn;
                if (_measureMode) btn.Background = ActiveTintYellow;
                break;
            case "polygon":
                _polyBtn = btn;
                if (_polyMode) btn.Background = ActiveTintPurple;
                break;
            case "regist":
                _registBtn = btn;
                if (_registMode) btn.Background = ActiveTintMagenta;
                break;
            case "lockpitch":
                _lockPitchBtn = btn;
                if (_lockPitch) btn.Background = ActiveTintBlue;
                break;
        }
    }

    /// <summary>快捷键帮助浮层开关（? 键）。</summary>
    private void ToggleHelp()
    {
        if (_helpOverlay is not null && _overlay.Children.Contains(_helpOverlay))
        {
            _overlay.Children.Remove(_helpOverlay);
            Draw();
            return;
        }
        var tb = new TextBlock
        {
            FontSize = 11.5,
            Foreground = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0xD8, 0xD8, 0xDC)),
            FontFamily = new Avalonia.Media.FontFamily("Cascadia Mono, Consolas, monospace"),
        };
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("快捷键（焦点在画布时生效；文本框输入不受影响）");
        sb.AppendLine();
        foreach (var (_, keys, desc) in CloudHotkeys.Bindings)
            sb.AppendLine($"  {keys,-14} {desc}");
        tb.Text = sb.ToString();
        _helpOverlay = new Border
        {
            Background = ThemeService.Current.AdaptiveBrush(Color.FromArgb(0xE8, 0x1A, 0x1A, 0x1C)),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(18, 14),
            MaxWidth = 560,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = tb,
        };
        _overlay.Children.Add(_helpOverlay);
        Draw();
    }

    // ==================== Undo/Redo（CloudCompare 惯例：Ctrl+Z / Ctrl+Y；D3a=文档命令历史，CloudUndo 快照栈退役） ====================

    /// <summary>Document.Changed 统一刷新（D3a 命令接线 → D3c 单账本化核心，蓝图 §3.4"由 Document.Changed
    /// 事件统一刷新"）：文档即账本——本处理器只做 View 侧跟随（上传计时器/引用清理），渲染跟随经映射表
    /// 分派桥操作（唯一渲染链：Do/Notify→Changed→RenderMapper.Dispatch→IRenderBridge，全 Kind 覆盖）；
    /// 树/统计刷新广播（CloudsChanged）对拓扑/几何/变换类变更在此统一触发——Undo(Removed/Added) 缺口
    /// （§五收编①）随单账本化自然消除；样式/选区沿用原位点显式触发（树面板行编辑中不被重建）。</summary>
    private void OnDocumentChanged(DocumentChange ch)
    {
        switch (ch.Kind)
        {
            case ChangeKind.Added:
                // 文档即账本：无账本重建步骤——上传计时器渐进揭示（渲染壳由下方映射表 UploadFrame 创建）
                _uploadCursor.TryAdd(ch.EntityId, 0);
                EnsureUploadTimers();
                _uploadTimer!.Stop();
                _uploadTimer!.Start();
                UpdateCloudInfoText();
                break;
            case ChangeKind.Removed:
                RemoveCloudCore(ch.EntityId);   // 命令删除/撤销新建：视图引用/游标清理（幂等；渲染跟随=下方映射表分派）
                break;
        }
        // D3b 渲染映射表：Changed → 桥操作（文档先行更新，分派回查实体现态）
        RenderMapper.Dispatch(ch);
        if (ch.Kind is ChangeKind.Added or ChangeKind.Removed or ChangeKind.Transformed or ChangeKind.FrameReplaced)
            CloudsChanged?.Invoke();   // 树/统计刷新（渲染壳就位后触发——D3a 时序保留）
    }

    private void PerformUndo()
    {
        if (!Document.CanUndo) { _ctx?.SetStatus("没有可撤销的操作"); return; }
        Document.Undo();   // Changed → OnDocumentChanged 统一刷新（账本+渲染跟随）
        UpdateCloudInfoText();
        UpdateMeasureInfo();
        Draw();
        _ctx?.SetStatus($"已撤销：{Document.LastReverted?.Description ?? "操作"}（Ctrl+Y 重做）");
    }

    private void PerformRedo()
    {
        if (!Document.CanRedo) { _ctx?.SetStatus("没有可重做的操作"); return; }
        Document.Redo();
        UpdateCloudInfoText();
        UpdateMeasureInfo();
        Draw();
        _ctx?.SetStatus($"已重做：{Document.LastReverted?.Description ?? "操作"}");
    }

    /// <summary>聚焦选中实体：视角对准该实体（target=中心、距离=半径×2.5；保持当前朝向）。</summary>
    private void FocusSelectedTool()
    {
        var src = PickWorkingEntity();
        if (src is null) { _ctx?.SetStatus("聚焦需要先有加载完成的点云实体"); return; }
        // 实体世界包围盒（8 角过变换）
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        for (int i = 0; i < 8; i++)
        {
            var lp = new Vector3((i & 1) == 0 ? src.Frame.Bounds.Min.X : src.Frame.Bounds.Max.X,
                                 (i & 2) == 0 ? src.Frame.Bounds.Min.Y : src.Frame.Bounds.Max.Y,
                                 (i & 4) == 0 ? src.Frame.Bounds.Min.Z : src.Frame.Bounds.Max.Z);
            var w = new Vector3(
                (float)(src.Transform[0] * lp.X + src.Transform[1] * lp.Y + src.Transform[2] * lp.Z + src.Transform[3]),
                (float)(src.Transform[4] * lp.X + src.Transform[5] * lp.Y + src.Transform[6] * lp.Z + src.Transform[7]),
                (float)(src.Transform[8] * lp.X + src.Transform[9] * lp.Y + src.Transform[10] * lp.Z + src.Transform[11]));
            min = Vector3.ComponentMin(min, w);
            max = Vector3.ComponentMax(max, w);
        }
        _target = (min + max) / 2;
        _fitRadius = Math.Max(0.01f, (max - min).Length / 2);
        _dist = _fitRadius * 2.5f;
        _travel = 0;
        if (!float.IsFinite(_fitRadius)) _fitRadius = 10f;
        Draw();
        _ctx?.SetStatus($"已聚焦「{src.Id}」（{LoadedOf(src):N0} 点）");
    }

    private string? _workingEntity;                   // 树面板显式指定的工作实体（M7 联动）

    /// <summary>树面板点选实体 → 工作实体跟随（工具条 F/E/S 等作用于该实体）。</summary>
    public void SetWorkingEntity(string? id)
    {
        if (id is not null && Document.ContainsId(id)) _workingEntity = id;
        else _workingEntity = null;
        _params.UpdateStatsText();   // 工作实体切换 → 「实体统计」分段跟随刷新（事件驱动；B3 迁 CloudParamsPanelController）
    }

    /// <summary>工作实体（D3c 单账本=文档实体）：树显式指定 → 有选区者优先 → 第一个可见已加载 → 任意已加载。</summary>
    private EntityView? PickWorkingEntity()
    {
        if (_workingEntity is not null && Document.Find(_workingEntity) is { } we && LoadedOf(we) > 0)
            return we;
        return Document.Entities.FirstOrDefault(c => (c.Selection?.Count ?? 0) > 0 && LoadedOf(c) > 0)
        ?? Document.Entities.FirstOrDefault(c => _renderer.IsVisible(c.Id) && LoadedOf(c) > 0)
        ?? Document.Entities.FirstOrDefault(c => LoadedOf(c) > 0);
    }

    /// <summary>点对配准模式：交替拾取两片点云的对应点（第一对锁定移动实体），≥3 对后右键/Enter 应用刚体变换。</summary>
    private void ToggleRegist()
    {
        if (_registMode) { EndRegistMode(); return; }
        if (_measureMode) ToggleMeasure();
        if (_polyMode) EndPolyMode();
        _registMode = true;
        _registPending = null;
        _registMovingCloud = null;
        _registPairs.Clear();
        RebuildRegistLayer();
        if (_registBtn is not null) _registBtn.Background = ActiveTintMagenta;
        UpdateModeCursor();
        _ctx?.SetStatus("点对配准：Ctrl+左键在移动点云拾取第一点，再在参考点云拾取对应点……（≥3 对后右键/Enter 应用）");
    }

    private void EndRegistMode()
    {
        _registMode = false;
        _registPending = null;
        _registMovingCloud = null;
        _registPairs.Clear();
        RebuildRegistLayer();
        if (_registBtn is not null) _registBtn.ClearValue(Button.BackgroundProperty);
        UpdateModeCursor();
        Draw();
    }

    /// <summary>配准拾取流水：pending 空 = 拾取移动侧并锁定实体；否则必须在另一片点云拾取对应参考点成对。</summary>
    private void RegistCapture(string cloudId, int index)
    {
        if (_registPending is not { } pending)
        {
            _registMovingCloud ??= cloudId;
            if (cloudId != _registMovingCloud)
            {
                _ctx?.SetStatus($"配准约定：第一对拾取的「{_registMovingCloud}」为移动实体——请在它上面拾取移动点");
                return;
            }
            _registPending = (cloudId, index);
            return;
        }
        if (cloudId == _registMovingCloud)
        {
            _ctx?.SetStatus("请在另一片点云（参考云）上拾取对应点——同一片内的点无法配准");
            return;
        }
        // 侧别锁定：首对确定 移动云（Pending 侧）与参考云（成对侧）——此后所有对的两侧必须同云，防跨对混乱
        var refCloud = _registPairs.Count > 0 ? _registPairs[0].Ref.Cloud : null;
        if (refCloud is not null && cloudId != refCloud)
        {
            _ctx?.SetStatus($"参考云锁定为「{refCloud}」——请在同一参考云上拾取对应点（多实体逐个配准）");
            return;
        }
        _registPairs.Add((pending, (cloudId, index)));
        _registPending = null;
        RebuildRegistLayer();
        var pm = WorldOf(pending.Cloud, pending.Index);
        var pr = WorldOf(cloudId, index);
        if (pm is { } a && pr is { } b)
            _ctx?.SetStatus($"配对 {_registPairs.Count}：|Δ|={Vector3.Distance(a, b):F3}（≥3 对后右键/Enter 应用粗配准）");
        Draw();
    }

    /// <summary>应用点对配准：世界坐标收集 → Horn 刚体解 → 移动实体变换复合（M×旧）→ 状态栏报 RMS。
    /// D3c 收编（§五点 2）：变换直改改经 TransformEntityCmd（recordHistory:false=现行为非撤销路径）
    /// 供能——Changed(Transformed) → 映射表 ApplyTransform 渲染跟随 + 树刷新广播（原账本直写 +
    /// 渲染器 SetEntityTransform 直调 + CloudsChanged 手动触发三段摘除；D2a 期漏挂镜像的姊妹站点
    /// 随事件路径自然覆盖）。</summary>
    private void ApplyRegistPairs()
    {
        if (_registPairs.Count < 3)
        {
            _ctx?.SetStatus($"点对配准需要 ≥3 对对应点（当前 {_registPairs.Count}）——继续交替拾取，或 Esc 退出");
            return;
        }
        try
        {
            var mv = new float[_registPairs.Count * 3];
            var rf = new float[_registPairs.Count * 3];
            for (int i = 0; i < _registPairs.Count; i++)
            {
                var pm = WorldOf(_registPairs[i].Moving.Cloud, _registPairs[i].Moving.Index);
                var pr = WorldOf(_registPairs[i].Ref.Cloud, _registPairs[i].Ref.Index);
                if (pm is not { } a || pr is not { } b) throw new Exception("配对点已失效（实体被删或点数变化）");
                mv[i * 3] = a.X; mv[i * 3 + 1] = a.Y; mv[i * 3 + 2] = a.Z;
                rf[i * 3] = b.X; rf[i * 3 + 1] = b.Y; rf[i * 3 + 2] = b.Z;
            }
            var (m, rms) = CloudRegist.ComputeRigid(mv, rf);
            if (Document.Find(_registMovingCloud!) is not { } moving)
                throw new Exception("移动实体不存在");
            var nx = new double[16];
            for (int i = 0; i < 4; i++)
                for (int j = 0; j < 4; j++)
                {
                    double s = 0;
                    for (int k = 0; k < 4; k++) s += m[i * 4 + k] * moving.Transform[k * 4 + j];
                    nx[i * 4 + j] = s;
                }
            Document.Apply(new TransformEntityCmd(moving.Id, nx, $"点对粗配准「{moving.Id}」"), recordHistory: false);
            int pairs = _registPairs.Count;
            string movingName = moving.Id;
            EndRegistMode();
            Draw();
            _ctx?.SetStatus($"点对粗配准完成：{pairs} 对 → RMS {rms:F4}（「{movingName}」已移动）——可再跑 ⚙「手动配准(ICP)」精配");
        }
        catch (Exception ex)
        {
            _ctx?.SetStatus($"点对配准失败：{ex.Message}");
        }
    }

    private void RebuildRegistLayer()
    {
        _registLayer.Children.Clear();
        foreach (var _ in _registPairs)
            _registLayer.Children.Add(new Line { Stroke = RegistBrush, StrokeThickness = 1.5, IsVisible = false });
    }

    /// <summary>配对线每帧重投影（Draw 调用，洋红：移动点 → 参考点）。</summary>
    private void UpdateRegistLines()
    {
        var mvp = _renderer.LastMvp;
        for (int i = 0; i < _registPairs.Count; i++)
        {
            var line = (Line)_registLayer.Children[i];
            var pm = WorldOf(_registPairs[i].Moving.Cloud, _registPairs[i].Moving.Index);
            var pr = WorldOf(_registPairs[i].Ref.Cloud, _registPairs[i].Ref.Index);
            if (pm is not { } a || pr is not { } b)
            { line.IsVisible = false; continue; }
            float cw0 = mvp.M14 * a.X + mvp.M24 * a.Y + mvp.M34 * a.Z + mvp.M44;
            float cw1 = mvp.M14 * b.X + mvp.M24 * b.Y + mvp.M34 * b.Z + mvp.M44;
            if (cw0 <= 1e-6f || cw1 <= 1e-6f) { line.IsVisible = false; continue; }
            double ax = (mvp.M11 * a.X + mvp.M21 * a.Y + mvp.M31 * a.Z + mvp.M41) / cw0, ay = (mvp.M12 * a.X + mvp.M22 * a.Y + mvp.M32 * a.Z + mvp.M42) / cw0;
            double bx = (mvp.M11 * b.X + mvp.M21 * b.Y + mvp.M31 * b.Z + mvp.M41) / cw1, by = (mvp.M12 * b.X + mvp.M22 * b.Y + mvp.M32 * b.Z + mvp.M42) / cw1;
            ax = (ax + 1) * 0.5; ay = 0.5 - ay * 0.5; bx = (bx + 1) * 0.5; by = 0.5 - by * 0.5;
            if (ax < 0 || ax > 1 || ay < 0 || ay > 1 || bx < 0 || bx > 1 || by < 0 || by > 1)
            { line.IsVisible = false; continue; }
            line.IsVisible = true;
            line.StartPoint = new Point(ax * _vpW / _scaling, ay * _vpH / _scaling);
            line.EndPoint = new Point(bx * _vpW / _scaling, by * _vpH / _scaling);
        }
    }

    // ==================== 渲染呈现 ====================

    /// <summary>模式光标统一（任一拾取/量测/配准模式开 = Cross；退出恢复 Default）。</summary>
    private void UpdateModeCursor()
    {
        _viewArea.Cursor = (_measureMode || _polyMode || _registMode)
            ? new Cursor(StandardCursorType.Cross)
            : new Cursor(StandardCursorType.Arrow);
    }

    /// <summary>主题切换：GL 清屏色取自 ThemeService.Current.Theme，重绘画面使新色生效。</summary>
    public void OnThemeChanged(AppTheme theme)
    {
        Draw();
    }

    private void Draw()
    {
        if (!HasCloud || !_renderer.Ok || _vpW <= 0 || _vpH <= 0) return;
        if (_wb is null || _vpW != _wb.PixelSize.Width || _vpH != _wb.PixelSize.Height)
        {
            _wb?.Dispose();
            _wb = new WriteableBitmap(new PixelSize(_vpW, _vpH), new Vector(96 * _scaling, 96 * _scaling),
                PixelFormats.Bgra8888, AlphaFormat.Opaque);
            _image.Source = _wb;
        }

        bool isOrtho = _params.IsOrtho;   // 投影状态归 CloudParamsPanelController（B3 第二刀）
        // 屏显密度封顶：可见点数超过视口像素数（每像素至多 1 点）时按比例加大抽稀间隔
        long pixels = (long)_vpW * _vpH;
        long visible = _renderer.VisiblePoints;
        int densityStride = pixels > 0 && visible > pixels ? (int)Math.Ceiling(visible / (double)pixels) : 1;
        int baseStride = EffStride;
        int stride = Math.Max(baseStride, Math.Min(densityStride, 1000));
        _renderer.Draw(_vpW, _vpH, _orientation, (float)(_dist * _scaling), _target, isOrtho,
            stride, _frame, _farClip, (float)(_fitRadius * _scaling), (float)(_travel * _scaling));

        using var fb = _wb.Lock();
        nint dst = fb.Address;
        int rowBytes = _vpW * 4;
        // GL 回读自底向上、位图自顶向下：逐行倒序拷贝（否则显示垂直翻转）
        for (int y = 0; y < _vpH; y++)
            Marshal.Copy(_frame, (_vpH - 1 - y) * rowBytes, (nint)(dst + (long)y * fb.RowBytes), rowBytes);
        _image.InvalidateVisual();

        UpdatePickMark();
        UpdateTripod();
        UpdateMeasurements();
        UpdateRegistLines();
        UpdateModeCursor();
        UpdateEmptyState();

    }

    /// <summary>空态提示（无实体且 GL 正常时居中次级引导；有云即隐藏）。</summary>
    private void UpdateEmptyState()
    {
        _emptyState.IsVisible = !HasCloud && _renderer.Ok;
    }

    public void Dispose()
    {
        _busSub?.Dispose();
        _busSub = null;
        _busSubRemove?.Dispose();
        _busSubRemove = null;
        _toolRunner.Dispose();   // 算子工具 invoker（原生库句柄，B4 第三刀随工具体迁 runner）
        _renderer.Dispose();
        _wb?.Dispose();
        _wb = null;
    }
}
