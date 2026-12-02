using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ComUI.Sdk;
using ComUI.Plugin.Cloud3D.Workbench;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using ComUI.Sdk.Ui;

namespace ComUI.Plugin.Cloud3D;

/// <summary>
/// 工具条控制器（V3 第一刀，自 Cloud3DView 迁出）：分组渲染/组拖拽排序/组右键菜单/
/// tool_groups.json 持久化。共享状态经构造注入（View 单点传入，禁止 Controller 互引）：
/// 工厂字典与算子菜单入口属 View（接线工具处理器），模式 tint 经 onToolButtonCreated 回调由 View 处理。
/// 本类拥有的状态：组序/隐藏组/拖拽状态/算子按钮引用/tool_groups.json 路径。
/// B4 收敛：状态栏经 ICloudWorkbench 契约（workbench 重载为主构造；委托重载保留给既有行为测试）。
/// </summary>
public sealed class CloudToolbarController
{
    private readonly Action<string> _setStatus;
    private readonly Func<Dictionary<string, List<(string Icon, string Tip, Action Click)>>> _factories;
    private readonly Action _openOperatorMenu;
    private readonly Action<string, Button> _onToolButtonCreated;
    private readonly string? _orderPath;

    // 工具条分组：组可拖动重排（对齐算子库栏目头拖拽架构），tool_groups.json 持久化
    private readonly List<string> _groupOrder = new()
        { "视图", "选取", "量测", "配准", "处理", "文件", "算子" };
    private readonly HashSet<string> _hiddenGroups = new();   // 右键菜单隐藏的组
    private string? _dragGroup;                       // 拖拽中的组名
    private int _dragStartIndex = -1;                 // 拖拽起始组索引
    private StackPanel? toolbarSelf;                  // 工具条容器引用（组右键菜单重建用）
    private Button? _toolOpsBtn;                      // 算子菜单按钮（Q 键定位用）

    /// <summary>组合根构造（B4 收敛）：状态栏经 ICloudWorkbench 契约，其余 View 拥有接线经委托单点传入。</summary>
    public CloudToolbarController(
        ICloudWorkbench workbench,
        Func<Dictionary<string, List<(string Icon, string Tip, Action Click)>>> factories,
        Action openOperatorMenu,
        Action<string, Button> onToolButtonCreated,
        string? orderPath)
        : this(workbench.SetStatus, factories, openOperatorMenu, onToolButtonCreated, orderPath)
    {
    }

    /// <summary>委托构造（既有行为测试友好重载，V3 签名 1:1；组合根走 workbench 重载）。</summary>
    public CloudToolbarController(
        Action<string> setStatus,
        Func<Dictionary<string, List<(string Icon, string Tip, Action Click)>>> factories,
        Action openOperatorMenu,
        Action<string, Button> onToolButtonCreated,
        string? orderPath)
    {
        _setStatus = setStatus;
        _factories = factories;
        _openOperatorMenu = openOperatorMenu;
        _onToolButtonCreated = onToolButtonCreated;
        _orderPath = orderPath;
    }

    /// <summary>算子菜单按钮（Q 键定位用；BuildToolbar 重建后引用指向新控件）。</summary>
    public Button? ToolOpsButton => _toolOpsBtn;

    /// <summary>当前组序（测试/调试视图）。</summary>
    public IReadOnlyList<string> GroupOrderView => _groupOrder;

    /// <summary>当前隐藏组集合（测试/调试视图）。</summary>
    public IReadOnlyCollection<string> HiddenGroupsView => _hiddenGroups;

    private static readonly Dictionary<string, CloudAction> IconAction = new()
    {
        ["extract"] = CloudAction.ExtractInside,
        ["crop"] = CloudAction.ExtractOutside,
        ["boxcrop"] = CloudAction.BoxCrop,
        ["polygon"] = CloudAction.PolyToggle,
        ["measure"] = CloudAction.MeasureToggle,
        ["clear"] = CloudAction.SelectClear,
        ["copy"] = CloudAction.CopyMeasurements,
        ["regist"] = CloudAction.RegistToggle,
        ["random"] = CloudAction.RandomSample,
        ["outlier"] = CloudAction.OutlierFilter,
        ["clip"] = CloudAction.PlaneSplit,
        ["merge"] = CloudAction.Merge,
        ["transform"] = CloudAction.Transform,
        ["normal"] = CloudAction.Normals,
        ["heightmap"] = CloudAction.HeightMap,
        ["import"] = CloudAction.Import,
        ["export"] = CloudAction.Export,
        ["operator"] = CloudAction.OperatorMenu,
        ["focus"] = CloudAction.FocusEntity,
        ["lockpitch"] = CloudAction.LockPitchToggle,
    };

    /// <summary>按组序渲染工具条：快照固定首位不参与分组拖动 + 各组 Border（左缘拖拽把手 grip）+ 组间 hairline 分隔。
    /// 算子组的按钮用下拉菜单（View 的算子菜单入口）。</summary>
    public void BuildToolbar(StackPanel toolbar)
    {
        // 保留快照按钮（固定首位不参与分组拖动）；清掉旧组 Border 与分隔线
        var keep = toolbar.Children.Where(c => c is Button).ToList();
        toolbar.Children.Clear();
        foreach (var k in keep) toolbar.Children.Add(k);
        if (keep.Count > 0) toolbar.Children.Add(BuildToolSeparator());
        var factories = _factories();
        var groups = _groupOrder.Where(factories.ContainsKey).Where(g => !_hiddenGroups.Contains(g)).ToList();

        for (int gi = 0; gi < groups.Count; gi++)
        {
            var name = groups[gi];
            if (gi > 0) toolbar.Children.Add(BuildToolSeparator());

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            var panel = new Border
            {
                Child = row,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(2, 1),
                Tag = name,
            };
            panel.ContextMenu = BuildGroupContextMenu(name);

            // 拖拽把手（组头竖点 ⋮⋮）：拖动排序入口；ToolTip 带组名
            var grip = new Border
            {
                Width = 7,
                Margin = new Thickness(0, 2, 2, 2),
                Background = ThemeService.Current.AdaptiveBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)),
                CornerRadius = new CornerRadius(2),
                Cursor = new Cursor(StandardCursorType.SizeAll),
            };
            ToolTip.SetTip(grip, $"「{name}」组——按住拖动可整组排序");
            grip.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
                _dragGroup = name;
                _dragStartIndex = _groupOrder.IndexOf(name);
                e.Pointer.Capture(toolbar);
                e.Handled = true;
            };
            row.Children.Add(grip);

            foreach (var (icon, tip, click) in factories[name])
            {
                if (icon == "operator")
                {
                    var b = new Button
                    {
                        Classes = { "toolBtn" },
                        Content = ToolIcons.Make("operator", 14),
                        Width = 28, Height = 26, Padding = new Thickness(0),
                        HorizontalContentAlignment = HorizontalAlignment.Center,
                        VerticalContentAlignment = VerticalAlignment.Center,
                        Opacity = 0.82,
                        Cursor = new Cursor(StandardCursorType.Hand),
                    };
                    b.PointerEntered += (_, _) => b.Opacity = 1.0;
                    b.PointerExited += (_, _) => b.Opacity = 0.82;
                    ToolTip.SetTip(b, tip);
                    b.Click += (_, _) => _openOperatorMenu();
                    _toolOpsBtn = b;
                    row.Children.Add(b);
                    continue;
                }

                // ToolTip 追加快捷键标注（从 CloudHotkeys.Bindings 反查键位文本）
                var btnTip = tip;
                if (IconAction.TryGetValue(icon, out var act))
                {
                    var kb = Array.Find(CloudHotkeys.Bindings, b => b.Action == act);
                    if (kb.Keys is not null && tip.IndexOf('(') < 0) btnTip = $"{tip}（{kb.Keys}）";
                }
                var btn = BuildToolButton(icon, btnTip, click);
                // toggle 按钮重建后按当前模式恢复激活态底色（字段刷新与 tint 属 View 状态，经回调处理）
                _onToolButtonCreated(icon, btn);
                row.Children.Add(btn);
            }
            toolbar.Children.Add(panel);
        }
        toolbarSelf = toolbar;
    }

    // ===== 组拖拽状态机（容器级：grip 启动 → 移动>5px 拖组 → 实时重排预览 → 松手持久化） =====

    public void AttachToolbarDragHandlers(StackPanel toolbar)
    {
        toolbar.PointerMoved += (_, e) =>
        {
            if (_dragGroup is null) return;
            var pos = e.GetPosition(toolbar);
            // 实时重排预览：按指针 x 找落点组索引，把拖组 Border 挪过去
            var borders = toolbar.Children.OfType<Border>().Where(b => b.Tag is string).ToList();
            int from = borders.FindIndex(b => (string)b.Tag! == _dragGroup);
            if (from < 0) return;
            int to = from;
            for (int i = 0; i < borders.Count; i++)
            {
                if (i == from) continue;
                var c = borders[i].Bounds.Center.X;
                if (pos.X < c) { to = i; break; }
                to = i + (pos.X > c ? 1 : 0);
            }
            to = Math.Clamp(to, 0, borders.Count - 1);
            if (to != from)
            {
                var fromCtrl = borders[from];
                toolbar.Children.Remove(fromCtrl);
                // Remove 后重查目标 Border 的实际索引（分隔线穿插 filtered 与 Children 索引不一致）
                int idxTo = toolbar.Children.IndexOf(borders[to]);
                toolbar.Children.Insert(idxTo, fromCtrl);
            }
            e.Handled = true;
        };

        toolbar.PointerReleased += (_, e) =>
        {
            if (_dragGroup is null) return;
            // 视觉顺序 → 组序持久化
            var visual = toolbar.Children.OfType<Border>()
                          .Where(b => b.Tag is string).Select(b => (string)b.Tag!).ToList();
            _groupOrder.Clear();
            _groupOrder.AddRange(visual);
            SaveToolOrder();
            _dragGroup = null;
            _dragStartIndex = -1;
            _setStatus($"工具条顺序已保存（{_groupOrder.Count} 组）——「{string.Join(" · ", _groupOrder)}」");
            e.Handled = true;
        };

        toolbar.PointerCaptureLost += (_, _) => { _dragGroup = null; };
    }

    public void LoadToolOrder()
    {
        if (_orderPath is null || !File.Exists(_orderPath)) return;   // 豁免：路径未解析=非宿主环境；文件不存在=首次运行无配置（W4 审计）
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(_orderPath));
            if (doc.RootElement.TryGetProperty("Order", out var arr) && arr.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                var saved = arr.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList();
                // 已保存序在前（交集保持），未登记组按默认序续后
                var merged = saved.Where(_groupOrder.Contains).ToList();
                foreach (var g in _groupOrder)
                    if (!merged.Contains(g)) merged.Add(g);
                _groupOrder.Clear();
                _groupOrder.AddRange(merged);
            }
            if (doc.RootElement.TryGetProperty("Hidden", out var hid) && hid.ValueKind == System.Text.Json.JsonValueKind.Array)
                foreach (var h in hid.EnumerateArray())
                    if (h.GetString() is { Length: > 0 } hg) _hiddenGroups.Add(hg);
        }
        catch (Exception ex) { _setStatus($"工具条顺序解析失败：{ex.Message}"); }
    }

    public void SaveToolOrder()
    {
        if (_orderPath is null) return;   // 豁免：路径未解析=非宿主环境（W4 审计）
        try
        {
            // 原子写（temp+rename）：建目录与写盘并入 CloudConfigStore.Save；载荷与 JSON 格式零变化（V4）
            CloudConfigStore.Save(_orderPath, new Dictionary<string, object?>
            {
                ["Order"] = _groupOrder,
                ["Hidden"] = _hiddenGroups.ToList(),
            });
        }
        catch (Exception ex) { _setStatus($"工具条顺序保存失败：{ex.Message}"); }
    }

    /// <summary>组 Border 右键菜单：隐藏本组 / 显示隐藏组（子菜单逐组恢复+全部显示）/
    /// 上移 / 下移 / 重置默认顺序（显示全部+清 Hidden）。恢复=从 _hiddenGroups 移除，SaveToolOrder 写回 Hidden 字段。</summary>
    private ContextMenu BuildGroupContextMenu(string name)
    {
        var menu = new ContextMenu();
        var hide = new MenuItem { Header = $"隐藏「{name}」" };
        hide.Click += (_, _) =>
        {
            _hiddenGroups.Add(name);
            SaveToolOrder();
            BuildToolbar(toolbarSelf!);
            _setStatus($"已隐藏「{name}」组——右键其他组 → 显示隐藏组 可逐组恢复");
        };
        menu.Items.Add(hide);

        // 显示隐藏组：_hiddenGroups 非空时子菜单逐组列出（点击=移除+持久化+重建），空则禁用
        var showHidden = new MenuItem { Header = "显示隐藏组", IsEnabled = _hiddenGroups.Count > 0 };
        foreach (var g in _hiddenGroups.ToList())   // 快照：Click 回调晚于菜单构建，避免迭代中集合被改
        {
            var hidden = g;
            var item = new MenuItem { Header = hidden };
            item.Click += (_, _) =>
            {
                _hiddenGroups.Remove(hidden);
                SaveToolOrder();
                BuildToolbar(toolbarSelf!);
                _setStatus($"已恢复「{hidden}」组显示");
            };
            showHidden.Items.Add(item);
        }
        if (_hiddenGroups.Count > 0)
        {
            var showAll = new MenuItem { Header = "全部显示" };
            showAll.Click += (_, _) =>
            {
                _hiddenGroups.Clear();
                SaveToolOrder();
                BuildToolbar(toolbarSelf!);
                _setStatus($"已显示全部 {_groupOrder.Count} 组");
            };
            showHidden.Items.Add(showAll);
        }
        menu.Items.Add(showHidden);
        var moveUp = new MenuItem { Header = "上移", IsEnabled = _groupOrder.IndexOf(name) > 0 };
        moveUp.Click += (_, _) =>
        {
            int i = _groupOrder.IndexOf(name);
            if (i <= 0) return;
            (_groupOrder[i - 1], _groupOrder[i]) = (_groupOrder[i], _groupOrder[i - 1]);
            SaveToolOrder();
            BuildToolbar(toolbarSelf!);
        };
        var moveDown = new MenuItem { Header = "下移", IsEnabled = _groupOrder.IndexOf(name) < _groupOrder.Count - 1 };
        moveDown.Click += (_, _) =>
        {
            int i = _groupOrder.IndexOf(name);
            if (i < 0 || i >= _groupOrder.Count - 1) return;
            (_groupOrder[i + 1], _groupOrder[i]) = (_groupOrder[i], _groupOrder[i + 1]);
            SaveToolOrder();
            BuildToolbar(toolbarSelf!);
        };
        menu.Items.Add(moveUp);
        menu.Items.Add(moveDown);
        var reset = new MenuItem { Header = "重置默认顺序并显示全部" };
        reset.Click += (_, _) =>
        {
            _hiddenGroups.Clear();
            _groupOrder.Clear();
            _groupOrder.AddRange(new[] { "视图", "选取", "量测", "配准", "处理", "文件", "算子" });
            SaveToolOrder();
            BuildToolbar(toolbarSelf!);
            _setStatus("工具条已重置为默认分组顺序（全部显示）");
        };
        menu.Items.Add(reset);
        return menu;
    }

    /// <summary>工具按钮（Apple 底座）：矢量线条图标 + 透明底座 + hover 高亮（伪类样式在 ctor 注册）。</summary>
    private Button BuildToolButton(string iconKey, string tip, Action click)
    {
        var b = new Button
        {
            Classes = { "ghost" },
            Content = ToolIcons.Make(iconKey, 14),
            Width = 28, Height = 26, Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        b.Opacity = 0.82;   // Apple 手感：默认微暗、hover 变亮（图标独立 Opacity，不与激活态底色冲突）
        b.PointerEntered += (_, _) => b.Opacity = 1.0;
        b.PointerExited += (_, _) => b.Opacity = 0.82;
        ToolTip.SetTip(b, tip);
        b.Click += (_, _) => click();
        return b;
    }

    private static Border BuildToolSeparator() => new()
    {
        Width = 1, Height = 16, Margin = new Thickness(5, 0),
        Background = ThemeService.Current.AdaptiveBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)),
        VerticalAlignment = VerticalAlignment.Center,
    };
}
