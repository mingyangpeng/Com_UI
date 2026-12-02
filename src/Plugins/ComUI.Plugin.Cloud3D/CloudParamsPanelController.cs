using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using ComUI.Sdk;
using ComUI.Plugin.Cloud3D.Workbench;
using ComUI.Sdk.Ui;

namespace ComUI.Plugin.Cloud3D;

/// <summary>
/// 参数面板控制器（B3 第二刀，自 Cloud3DView 迁出）：右侧属性面板全套——
/// 数据源/视角控制/高度切片/选区/实体统计/量测/拾取历史/点云分段构建与刷新、
/// 切片带与色带域提交、视图设置捕获/回填、投影切换、量测与拾取历史 CSV 导出。
/// B4 收敛：构造收敛为 ICloudWorkbenchView 过渡面（= ICloudWorkbench 过渡期最小扩展，
/// 22 委托长参消除）——状态栏/重绘经工作台契约（SetStatus/RequestDraw），渲染器操作与
/// View 拥有状态（选区/量测/拾取历史/源主题/抽稀/截断/锁俯仰）经过渡面读写；
/// D2/D3 数据层接管后随接口收缩为 ICloudWorkbench。被键盘/工具/树面板共用的分段文本
/// （选区/点云/拾取/量测 TextBlock）所有权留 View，BuildParams 参数传入。
/// 本类拥有的状态：面板控件（投影/预设/抽稀/截断/切片/色带/数据源/光照）与「实体统计」分段文本。
/// 方法名与 Cloud3DView 时代锚点 1:1（grep 可追溯）。
/// </summary>
public sealed class CloudParamsPanelController
{
    private static readonly Brush Dim = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x9D, 0x9D, 0x9D));

    private readonly Control _owner;                      // TopLevel/Clipboard 定位（复制历史/导出用）
    private readonly IBus _bus;                           // 数据源下拉重填（RefreshSourceTopics）
    private readonly Action<string> _setStatus;
    private readonly Action _draw;
    private readonly Action _saveViewSettings;
    private readonly Action<int> _setStride;              // 抽稀间隔提交（_stride 归 View：渲染 EffStride 共用）
    private readonly Func<int> _getStride;
    private readonly Action<float> _setFarClip;           // 截断距离提交（_farClip 归 View：Draw 共用）
    private readonly Func<float> _getFarClip;
    private readonly Action<bool> _setLockPitch;          // 视图设置回填（_lockPitch 归 View：键盘锁俯仰共用）
    private readonly Action<int> _applyPreset;            // 视角预设（键盘 Preset1-7 共用入口在 View）
    private readonly Action _resetView;
    private readonly Action _clearSelection;              // 清空选区（含拾取标记复位，选区数据归 View）
    private readonly Func<EntityView?> _workingEntity;   // 工作实体（树面板 SetWorkingEntity 联动优先；D3c=文档实体）
    private readonly Func<string, int> _revealedPoints;  // 上传游标读数（已揭示点数；统计"已上传"行，D3c）
    private readonly Action<int, float?, float?> _setZClip;                // 渲染器切片带（View 单点委托）
    private readonly Action<string, float?, float?> _setEntityColorRange;  // 渲染器色带域（View 单点委托）
    private readonly Action<float> _setLightStrength;                      // 渲染器光照强度（View 单点委托）
    private readonly Func<int> _measureCount;             // 量测条数（导出前置守卫；_measurements 数据归 View）
    private readonly Func<double[][]> _measurePolylines;  // 量测折线世界坐标（导出数据源；WorldOf 归 View）
    private readonly Func<IReadOnlyList<(double X, double Y, double Z)>> _pickHistory;   // 拾取历史（数据归 View）
    private readonly Func<string> _getSourceTopic;        // 当前数据源主题（_sourceTopic 归 View：总线订阅共用）
    private readonly Action<string> _switchSource;        // 切换数据源（退订/清空/重订在 View）

    // 面板控件（自 Cloud3DView 字段迁入）
    private readonly ComboBox _projCombo = new() { Classes = { "input" }, MinWidth = 96 };
    private readonly ComboBox _presetCombo = new() { Classes = { "input" }, MinWidth = 96 };
    private readonly TextBox _strideBox = new() { Classes = { "input" }, MinWidth = 56, Text = "1" };
    /// <summary>切片带（轴可选）：上/下限 TextBox 空文本=关闭切片。</summary>
    private readonly TextBox _clipLoBox = new() { Classes = { "input" }, MinWidth = 56 };
    private readonly TextBox _clipHiBox = new() { Classes = { "input" }, MinWidth = 56 };
    private readonly TextBox _rangeLoBox = new() { Classes = { "input" }, MinWidth = 56 };
    private readonly TextBox _rangeHiBox = new() { Classes = { "input" }, MinWidth = 56 };
    private readonly Slider _lightSlider = new()
    {
        Minimum = 0.2, Maximum = 1.0, Value = 1.0, TickFrequency = 0.05, MinWidth = 96,
    };
    private readonly ComboBox _clipAxisCombo = new() { Classes = { "input" }, MinWidth = 56 };   // 0=X 1=Y(高度) 2=Z
    /// <summary>远裁剪（截断）距离：0=自动（dist*100），正数=固定 far，放大时可避免远处点云被截掉。</summary>
    private readonly TextBox _farClipBox = new() { Classes = { "input" }, MinWidth = 56, Text = "0" };
    /// <summary>「实体统计」分段文本（工作实体 count/loaded/selCount/包围盒），事件驱动刷新（UpdateStatsText）。</summary>
    private readonly TextBlock _statsInfo = new() { FontSize = 12, Foreground = Dim, TextWrapping = TextWrapping.Wrap, Text = "未选中点云实体", FontFamily = new Avalonia.Media.FontFamily("Cascadia Mono, Consolas, monospace") };
    private readonly ComboBox _sourceCombo = new() { Classes = { "input" }, MinWidth = 150 };
    private bool _refreshingSource;                       // 下拉重填期间的选中噪声抑制

    private readonly Button _resetBtn = new() { Classes = { "ghost" }, Content = "重置视角", MinWidth = 76 };
    private readonly Button _clearBtn = new() { Classes = { "ghost" }, Content = "清空选区", MinWidth = 76 };
    private readonly Button _clearRangeBtn = new() { Classes = { "ghost" }, Content = "清除色带域", MinWidth = 76 };
    private readonly Button _clearClipBtn = new() { Classes = { "ghost" }, Content = "清除切片", MinWidth = 76 };

    /// <summary>internal 构造（仅 Cloud3DView 组合根装配，B4 收敛：22 委托长参 → ICloudWorkbenchView 过渡面 +
    /// 宿主环境两项）：委托字段赋值自工作台过渡面（既有方法体零改动）；行为单测走公开静态纯函数
    /// （ParsePair/ParseOptionalNumber）。</summary>
    internal CloudParamsPanelController(Control owner, IBus bus, ICloudWorkbenchView workbench)
    {
        _owner = owner;
        _bus = bus;
        _setStatus = workbench.SetStatus;
        _draw = workbench.RequestDraw;
        _saveViewSettings = workbench.SaveViewSettings;
        _setStride = v => workbench.Stride = v;
        _getStride = () => workbench.Stride;
        _setFarClip = v => workbench.FarClip = v;
        _getFarClip = () => workbench.FarClip;
        _setLockPitch = workbench.SetLockPitch;
        _applyPreset = workbench.ApplyPreset;
        _resetView = workbench.ResetView;
        _clearSelection = workbench.ClearSelection;
        _workingEntity = () => workbench.WorkingEntity;
        _revealedPoints = workbench.RevealedPoints;
        _setZClip = workbench.SetZClip;
        _setEntityColorRange = workbench.SetEntityColorRange;
        _setLightStrength = workbench.SetLightStrength;
        _measureCount = () => workbench.MeasureCount;
        _measurePolylines = workbench.MeasurePolylines;
        _pickHistory = () => workbench.PickHistory;
        _getSourceTopic = () => workbench.SourceTopic;
        _switchSource = workbench.SwitchSource;

        InitProjCombo();
        InitPresetCombo();
        InitStrideBox();
        InitFarClipBox();
        InitClearButtons();
        InitClipControls();
    }

    // ==================== 面板控件初始化（自 Cloud3DView 构造块迁入，赋值顺序 1:1） ====================

    private void InitProjCombo()
    {
        _projCombo.Items.Add("透视投影");
        _projCombo.Items.Add("正交投影");
        _projCombo.SelectedIndex = 0;
        _projCombo.SelectionChanged += (_, _) =>
        {
            _saveViewSettings();   // 投影直改（含组合框）同步持久化（_settingsPath 为空时 View 内部早退）
            _draw();
        };
    }

    private void InitPresetCombo()
    {
        foreach (var name in new[] { "等轴", "前", "后", "左", "右", "上", "下" })
            _presetCombo.Items.Add(name);
        _presetCombo.SelectedIndex = 0;
        _presetCombo.SelectionChanged += (_, _) => _applyPreset(_presetCombo.SelectedIndex);
    }

    private void InitStrideBox()
    {
        HookCommit(_strideBox,
            v =>
            {
                int n = (int)Math.Round(v);
                if (n < 1 || n > 1000) return false;
                _setStride(n);
                _draw();
                _saveViewSettings();
                return true;
            },
            () => _getStride().ToString());
    }

    private void InitFarClipBox()
    {
        HookCommit(_farClipBox,
            v =>
            {
                if (v < 0 || v > 1e9) return false;
                _setFarClip((float)v);
                _saveViewSettings();
                _draw();
                return true;
            },
            () => _getFarClip().ToString("0.##"));
    }

    private void InitClearButtons()
    {
        _resetBtn.Click += (_, _) => _resetView();
        _clearBtn.Click += (_, _) => _clearSelection();
        _clearRangeBtn.Click += (_, _) =>
        {
            _rangeLoBox.Text = "";
            _rangeHiBox.Text = "";
            ApplyColorRange();
        };
        _clearClipBtn.Click += (_, _) =>
        {
            _clipLoBox.Text = "";
            _clipHiBox.Text = "";
            _setZClip(ClipAxis, null, null);
            _draw();
        };
    }

    private void InitClipControls()
    {
        HookCommit(_rangeLoBox, v => { ApplyColorRange(); return true; }, () => _rangeLoBox.Text ?? "");
        HookCommit(_rangeHiBox, v => { ApplyColorRange(); return true; }, () => _rangeHiBox.Text ?? "");
        _clipAxisCombo.Items.Add("X");
        _clipAxisCombo.Items.Add("Y (高度)");
        _clipAxisCombo.Items.Add("Z");
        _clipAxisCombo.SelectedIndex = 1;   // 默认高度轴
        _lightSlider.ValueChanged += (_, e) => { _setLightStrength((float)e.NewValue); _draw(); };
        _clipAxisCombo.SelectionChanged += (_, _) => ApplyZClip();   // 轴切换即按新轴重应用切片带
        HookCommit(_clipLoBox, v => { ApplyZClip(); return true; }, () => _clipLoBox.Text ?? "");
        HookCommit(_clipHiBox, v => { ApplyZClip(); return true; }, () => _clipHiBox.Text ?? "");
    }

    // ==================== 属性面板参数区 ====================

    /// <summary>属性面板构建（锚点 1:1）：分段顺序=数据源/视角控制/高度切片/选区/实体统计/量测/拾取历史/点云。
    /// 共享分段文本（选区/点云/拾取/量测）所有权留 View（被键盘/工具/树面板共写），参数传入挂载。</summary>
    public StackPanel BuildParams(bool showDataSource,
        TextBlock selInfo, TextBlock cloudInfo, TextBlock pickInfo, TextBlock measureInfo, TextBlock pickHistoryInfo)
    {
        var panel = new StackPanel { Margin = new Thickness(14, 4, 10, 0), Spacing = 2 };
        // 数据源切换（从顶部工具栏迁来）：列出总线上有数据的 cloud/* 主题（cloud/removed 为控制主题不列出）
        if (showDataSource)
        {
            ToolTip.SetTip(_sourceCombo, "切换工作台订阅的点云主题（切换时未锁定的点云会被清空，锁定的保留）");
            _sourceCombo.DropDownOpened += (_, _) => RefreshSourceTopics();
            _sourceCombo.SelectionChanged += OnSourceSelected;
            RefreshSourceTopics();
            panel.Children.Add(Section("数据源"));
            panel.Children.Add(Row("主题", _sourceCombo));
        }
        panel.Children.Add(Section("视角控制"));
        panel.Children.Add(Row("投影", _projCombo));
        panel.Children.Add(Row("抽稀间隔", _strideBox));
        panel.Children.Add(Row("截断距离", _farClipBox));
        panel.Children.Add(Row("视角预设", _presetCombo));
        panel.Children.Add(Row("视角", _resetBtn));
        panel.Children.Add(Section("高度切片"));
        panel.Children.Add(RowText(new TextBlock
        {
            Text = "按数据 Y（高度）坐标过滤显示，GPU 侧过滤实时生效；两端都填才启用",
            FontSize = 11, Foreground = Dim, TextWrapping = TextWrapping.Wrap,
        }));
        panel.Children.Add(Row("切片轴", _clipAxisCombo));
        panel.Children.Add(Row("切片下限", _clipLoBox));
        panel.Children.Add(Row("切片上限", _clipHiBox));
        panel.Children.Add(Row("清除", _clearClipBtn));
        panel.Children.Add(Section("选区"));
        panel.Children.Add(RowText(selInfo));
        panel.Children.Add(Row("清空", _clearBtn));
        panel.Children.Add(Section("实体统计"));
        panel.Children.Add(RowText(_statsInfo));
        panel.Children.Add(Section("量测"));
        panel.Children.Add(RowText(measureInfo));
        var exportCsvBtn = new Button { Classes = { "ghost" }, Content = "导出 CSV", MinWidth = 76 };
        exportCsvBtn.Click += (_, _) => ExportMeasurementsCsv();
        panel.Children.Add(Row("导出", exportCsvBtn));
        panel.Children.Add(Section("拾取历史"));
        panel.Children.Add(RowText(pickHistoryInfo));
        var copyHistBtn = new Button { Classes = { "ghost" }, Content = "复制历史", MinWidth = 76 };
        copyHistBtn.Click += (_, _) =>
        {
            var history = _pickHistory();
            if (history.Count == 0) { _setStatus("拾取历史为空"); return; }
            var lines = history.Select(p => FormattableString.Invariant($"{p.X:F4},{p.Y:F4},{p.Z:F4}"));
            var top = TopLevel.GetTopLevel(_owner);
            _ = top?.Clipboard?.SetTextAsync(string.Join(Environment.NewLine, lines));
            _setStatus($"拾取历史已复制（{history.Count} 点，x,y,z 每行一坐标）");
        };
        panel.Children.Add(Row("复制", copyHistBtn));
        var exportHistBtn = new Button { Classes = { "ghost" }, Content = "导出 CSV", MinWidth = 76 };
        exportHistBtn.Click += (_, _) => ExportPickHistoryCsv();
        panel.Children.Add(Row("导出", exportHistBtn));
        panel.Children.Add(Section("点云"));
        panel.Children.Add(RowText(cloudInfo));
        panel.Children.Add(RowText(pickInfo));
        panel.Children.Add(Row("光照强度", _lightSlider));
        panel.Children.Add(RowText(new TextBlock
        {
            Text = "伪彩色带域（作用于当前工作实体；留空=包围盒域）",
            FontSize = 11, Foreground = Dim, TextWrapping = TextWrapping.Wrap,
        }));
        panel.Children.Add(Row("色带下限", _rangeLoBox));
        panel.Children.Add(Row("色带上限", _rangeHiBox));
        panel.Children.Add(Row("清除域", _clearRangeBtn));
        panel.Children.Add(RowText(new TextBlock
        {
            Text = "颜色/点大小/变换矩阵在左侧点云树详情区按实体设置",
            FontSize = 11.5, Foreground = Dim, TextWrapping = TextWrapping.Wrap,
        }));
        return panel;
    }

    // ==================== 数据源切换（下拉重填；退订/重订在 View.SwitchSource） ====================

    /// <summary>重填数据源下拉：总线上最新载荷为点云的主题（排除 cloud/removed 控制主题），当前源必在列。</summary>
    private void RefreshSourceTopics()
    {
        _refreshingSource = true;
        try
        {
            _sourceCombo.Items.Clear();
            var topics = _bus.GetTopics()
                .Where(t => t.LatestType == nameof(CloudPayload) && t.Topic != CloudPayload.TopicRemoved)
                .Select(t => t.Topic)
                .Distinct()
                .ToList();
            if (!topics.Contains(_getSourceTopic())) topics.Insert(0, _getSourceTopic());
            if (!topics.Contains(CloudPayload.TopicMerged)) topics.Insert(0, CloudPayload.TopicMerged);
            foreach (var t in topics) _sourceCombo.Items.Add(t);
            _sourceCombo.SelectedItem = _getSourceTopic();
        }
        finally { _refreshingSource = false; }
    }

    private void OnSourceSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_refreshingSource) return;
        if (_sourceCombo.SelectedItem is not string topic || topic == _getSourceTopic()) return;
        _switchSource(topic);
    }

    // ==================== 刷新/提交（锚点方法名 1:1） ====================

    /// <summary>「实体统计」分段刷新：工作实体经注入委托取（树面板 SetWorkingEntity 联动优先），
    /// 数值/格式化全在 CloudStats 纯函数（D3c：来源=EntityView 帧/选区 + RevealedPoints 上传游标）。
    /// 事件驱动：实体增删/上传完成/变换/提取剔除走 CloudsChanged 订阅，
    /// 选区变更在选区应用点直呼；无实体（含全部未加载）显示占位文案。禁止每帧重算。</summary>
    public void UpdateStatsText()
    {
        var e = _workingEntity();
        if (e is null) { _statsInfo.Text = "未选中点云实体"; return; }
        _statsInfo.Text = string.Join("\n", CloudStats.BuildLines(
            e.Frame.Count, _revealedPoints(e.Id), e.Selection?.Count ?? 0,
            e.Frame.Bounds.Min, e.Frame.Bounds.Max)
            .Select(l => $"{l.Label}  {l.Value}"));
    }

    /// <summary>投影切换（透视 ↔ 正交；键盘 ProjToggle 入口）。</summary>
    public void ToggleProj()
    {
        _projCombo.SelectedIndex = _projCombo.SelectedIndex == 1 ? 0 : 1;
        _saveViewSettings();
        _setStatus(_projCombo.SelectedIndex == 1 ? "正交投影" : "透视投影");
    }

    /// <summary>Draw 正交投影判定（渲染管线读面板投影状态的单点）。</summary>
    public bool IsOrtho => _projCombo.SelectedIndex == 1;

    /// <summary>伪彩色带域提交：作用于工作实体（选区优先）；任一端留空=回退包围盒域。
    /// D3c：色带域=渲染器实体持久状态（跨 BeginUpload 保留，原账本 ColorMin/Max 副本字段退役）。</summary>
    private void ApplyColorRange()
    {
        var src = _workingEntity();
        if (src is null) { _setStatus("色带域需要先有加载完成的点云实体"); return; }
        var band = ParsePair(_rangeLoBox.Text, _rangeHiBox.Text);
        if (band.LoOk && band.HiOk)
        {
            float lo = (float)band.Min, hi = (float)band.Max;
            _setEntityColorRange(src.Id, lo, hi);
            _setStatus($"色带域已设：{src.Id} [{lo:F3}, {hi:F3}]（高度伪彩对比度拉满）");
        }
        else
        {
            _setEntityColorRange(src.Id, null, null);
            if (band.LoOk || band.HiOk) _setStatus("色带域需要上下限都填（或清除）——已回退包围盒域");
        }
        _saveViewSettings();
        _draw();
    }

    /// <summary>切片上/下限提交：两端都有有效数值才启用（单端不启用），否则关闭切片。</summary>
    private void ApplyZClip()
    {
        var band = ParsePair(_clipLoBox.Text, _clipHiBox.Text);
        if (band.LoOk && band.HiOk)
        {
            _setZClip(ClipAxis, (float)band.Min, (float)band.Max);   // 用户填反自动纠正（ParsePair 互换语义）
            _setStatus($"切片启用：[{band.Min:F3}, {band.Max:F3}]（{ClipAxisName} 坐标）");
        }
        else
        {
            _setZClip(ClipAxis, null, null);
            if (band.LoOk || band.HiOk) _setStatus("切片需要上下限都填（或清除）");
        }
        _saveViewSettings();
        _draw();
    }

    private int ClipAxis => Math.Max(0, _clipAxisCombo.SelectedIndex);
    private string ClipAxisName => ClipAxis switch { 0 => "X", 1 => "Y", _ => "Z" };

    // ==================== 视图设置捕获/回填（面板域单点） ====================

    /// <summary>面板域视图设置捕获（切片/色带/投影自面板控件读取；抽稀/截断/锁俯仰为 View 状态由调用方填充）。</summary>
    public void CaptureViewSettings(CloudViewSettings vs)
    {
        vs.ClipAxis = ClipAxis;
        vs.ClipLo = ParseOptionalNumber(_clipLoBox.Text);
        vs.ClipHi = ParseOptionalNumber(_clipHiBox.Text);
        vs.ColorMin = ParseOptionalNumber(_rangeLoBox.Text);
        vs.ColorMax = ParseOptionalNumber(_rangeHiBox.Text);
        vs.Projection = _projCombo.SelectedIndex;
    }

    /// <summary>视图设置回填（自 Cloud3DView 构造加载块迁入）：抽稀/截断盒文本、切片轴/带（含渲染器直设）、
    /// 色带域、锁俯仰、投影逐一回填——赋值顺序与原实现 1:1（轴切换/投影切换照常触发 Save/Draw 事件链）。</summary>
    public void ApplyLoadedSettings(CloudViewSettings vs)
    {
        _farClipBox.Text = vs.FarClip.ToString("F1", CultureInfo.InvariantCulture);
        _strideBox.Text = vs.Stride.ToString(CultureInfo.InvariantCulture);
        _clipAxisCombo.SelectedIndex = vs.ClipAxis;
        if (vs.ClipLo is not null && vs.ClipHi is not null)
        {
            _clipLoBox.Text = vs.ClipLo.Value.ToString("F3", CultureInfo.InvariantCulture);
            _clipHiBox.Text = vs.ClipHi.Value.ToString("F3", CultureInfo.InvariantCulture);
            _setZClip(vs.ClipAxis, (float)vs.ClipLo, (float)vs.ClipHi);
        }
        if (vs.ColorMin is not null && vs.ColorMax is not null)
        {
            _rangeLoBox.Text = vs.ColorMin.Value.ToString("F3", CultureInfo.InvariantCulture);
            _rangeHiBox.Text = vs.ColorMax.Value.ToString("F3", CultureInfo.InvariantCulture);
        }
        _setLockPitch(vs.LockPitch);
        _projCombo.SelectedIndex = vs.Projection;
    }

    // ==================== 导出（面板按钮专用入口） ====================

    /// <summary>量测清单 CSV 导出（CloudMeasurements.ToCsv 纯函数；折线世界坐标经 View 委托）。</summary>
    private async void ExportMeasurementsCsv()
    {
        if (_measureCount() == 0) { _setStatus("无量测可导出"); return; }
        var top = TopLevel.GetTopLevel(_owner);
        if (top is null) return;
        var file = await top.StorageProvider.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
        {
            Title = "导出量测清单 CSV",
            SuggestedFileName = $"量测清单_{DateTime.Now:yyyyMMdd_HHmmss}",
            DefaultExtension = "csv",
            FileTypeChoices = new[] { new Avalonia.Platform.Storage.FilePickerFileType("CSV 文本") { Patterns = new[] { "*.csv" } } },
        });
        if (file is null) return;
        var path = file.Path.LocalPath;
        try
        {
            var polylines = _measurePolylines();
            var csv = await System.Threading.Tasks.Task.Run(() => CloudMeasurements.ToCsv(polylines));
            await System.IO.File.WriteAllTextAsync(path, csv);
            _setStatus($"量测清单 CSV 已导出：{System.IO.Path.GetFileName(path)}");
        }
        catch (Exception ex) { _setStatus($"导出失败：{ex.Message}"); }
    }

    /// <summary>拾取历史 CSV 导出（CloudMeasurements.HistoryToCsv 纯函数；历史数据经 View 委托）。</summary>
    private async void ExportPickHistoryCsv()
    {
        if (_pickHistory().Count == 0) { _setStatus("拾取历史为空"); return; }
        var top = TopLevel.GetTopLevel(_owner);
        if (top is null) return;
        var file = await top.StorageProvider.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
        {
            Title = "导出拾取历史 CSV",
            SuggestedFileName = $"拾取历史_{DateTime.Now:yyyyMMdd_HHmmss}",
            DefaultExtension = "csv",
            FileTypeChoices = new[] { new Avalonia.Platform.Storage.FilePickerFileType("CSV 文本") { Patterns = new[] { "*.csv" } } },
        });
        if (file is null) return;
        var path = file.Path.LocalPath;
        try
        {
            var csv = await System.Threading.Tasks.Task.Run(() => CloudMeasurements.HistoryToCsv(_pickHistory()));
            await System.IO.File.WriteAllTextAsync(path, csv);
            _setStatus($"拾取历史 CSV 已导出：{System.IO.Path.GetFileName(path)}（{_pickHistory().Count} 点）");
        }
        catch (Exception ex) { _setStatus($"导出失败：{ex.Message}"); }
    }

    // ==================== 面板行构建辅助（自 Cloud3DView 迁出） ====================

    private static Control Section(string title) => new TextBlock
    {
        Text = title,
        FontWeight = FontWeight.SemiBold,
        FontSize = 12,
        Foreground = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0xE8, 0xE8, 0xEC)),
        Margin = new Thickness(0, 10, 0, 4),
    };

    private static Control Row(string label, Control editor)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("64,*"), Margin = new Thickness(0, 2) };
        grid.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = Dim, VerticalAlignment = VerticalAlignment.Center });
        editor.SetValue(Grid.ColumnProperty, 1);
        editor.Margin = new Thickness(6, 2, 0, 2);
        grid.Children.Add(editor);
        return grid;
    }

    private static Control RowText(TextBlock info) => new Border { Margin = new Thickness(2, 2, 0, 2), Child = info };

    private void HookCommit(TextBox box, Func<double, bool> apply, Func<string> currentText)
    {
        void Commit()
        {
            if (double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && apply(v))
            {
                return;
            }
            box.Text = currentText();
            box.CaretIndex = box.Text?.Length ?? 0;
        }
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(); e.Handled = true; } };
        box.LostFocus += (_, _) => Commit();
    }

    // ==================== 纯解析函数（单测锁定语义；自 View 私有逻辑提纯） ====================

    /// <summary>成对数值解析（切片带/色带域共用提交语义）：两端都解析成功 → LoOk/HiOk=true 且 Min/Max 为
    /// 互换纠正后的带域（用户填反自动纠正）；任一端失败（含空文本）→ 对应端 false。解析锁
    /// NumberStyles.Float + InvariantCulture（与渲染/持久化同语义）。纯函数。</summary>
    public static (bool LoOk, bool HiOk, double Min, double Max) ParsePair(string? loText, string? hiText)
    {
        bool loOk = double.TryParse(loText, NumberStyles.Float, CultureInfo.InvariantCulture, out var lo);
        bool hiOk = double.TryParse(hiText, NumberStyles.Float, CultureInfo.InvariantCulture, out var hi);
        return loOk && hiOk ? (true, true, Math.Min(lo, hi), Math.Max(lo, hi)) : (loOk, hiOk, 0, 0);
    }

    /// <summary>可选数值解析（视图设置捕获语义）：空文本/解析失败 → null；否则数值。纯函数。</summary>
    public static double? ParseOptionalNumber(string? text)
        => text is { Length: > 0 } s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
}
