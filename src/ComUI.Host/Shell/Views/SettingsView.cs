using System;
using System.Collections.Generic;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using ComUI.Sdk;
using ComUI.Sdk.Ui;

namespace ComUI.Host.Views;

/// <summary>
/// 设置面板：外观主题 + 预设模板 + 分类字体/颜色 + 配置入口。
/// 布局：顶部主题卡片 → 模板条（一键切换/保存/导出）→ 分类样式表格 → 配置入口。
/// </summary>
public sealed class SettingsView : UserControl, IDisposable
{
    private readonly StackPanel _root = new() { Margin = new Thickness(14, 12), Spacing = 2 };
    private Border _darkCard = null!;
    private Border _lightCard = null!;
    private TextBlock _themeHint = null!;
    private TextBlock _scaleText = null!;
    private Slider _scaleSlider = null!;
    private readonly WrapPanel _presetWrap = new() { Orientation = Orientation.Horizontal };
    private readonly WrapPanel _categoryTabs = new() { Orientation = Orientation.Horizontal };
    private readonly StackPanel _styleTable = new() { Spacing = 4 };
    private readonly TextBox _presetNameBox = new() { Watermark = "模板名称", Width = 116, FontSize = 11, Height = 26, Padding = new Thickness(6, 2) };
    private readonly List<Action> _styleRefreshers = new();
    private string _activeCategory = UiStyleCatalog.Groups[0].Module;
    private bool _configExpanded;
    private StackPanel _configBody = null!;
    private TextBlock _configArrow = null!;

    private static readonly (string Name, string Hex)[] Presets =
    {
        ("默认", ""), ("白", "#FFFFFF"), ("浅灰", "#BDBDBD"), ("灰", "#9D9D9D"),
        ("深灰", "#5A5A5A"), ("黑", "#1C1C1E"), ("蓝", "#0A84FF"), ("青", "#30D5C8"),
        ("绿", "#30D158"), ("黄", "#FFD60A"), ("橙", "#FF9F0A"), ("红", "#FF453A"),
    };

    public SettingsView()
    {
        Background = ThemeService.Current.Brush(ThemePalette.Panel);
        Content = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _root,
        };

        BuildAppearance();
        BuildPresetSection();
        BuildStyleSection();
        BuildConfigSection();

        ThemeService.Current.ThemeChanged += UpdateThemeVisual;
        UiStyleService.Current.StyleChanged += OnStyleChanged;
        UpdateThemeVisual(ThemeService.Current.Theme);
    }

    // ——— 外观 ———
    private void BuildAppearance()
    {
        _root.Children.Add(SectionTitle("外观", "颜色模式"));
        (_darkCard, _lightCard) = BuildThemeCards();
        var themeRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), Margin = new Thickness(0, 4, 0, 0) };
        _darkCard.SetValue(Grid.ColumnProperty, 0);
        _lightCard.SetValue(Grid.ColumnProperty, 1);
        themeRow.Children.Add(_darkCard);
        themeRow.Children.Add(_lightCard);
        _root.Children.Add(themeRow);

        _themeHint = new TextBlock
        {
            Text = "", FontSize = 10.5,
            Foreground = ThemeService.Current.Brush(ThemePalette.TextHint),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 6, 2, 2),
        };
        _root.Children.Add(_themeHint);
    }

    // ——— 模板 ———
    private void BuildPresetSection()
    {
        _root.Children.Add(SectionTitle("预设模板", "一键切换整套样式"));
        _presetWrap.Margin = new Thickness(0, 6, 0, 2);
        RebuildPresetCards();
        _root.Children.Add(_presetWrap);

        // 保存自定义 + 导出/导入
        var saveBtn = new Button { Content = "保存当前为模板", Classes = { "ghost" }, FontSize = 11, Height = 28, Padding = new Thickness(10, 3) };
        saveBtn.Click += (_, _) =>
        {
            var name = _presetNameBox.Text?.Trim();
            if (string.IsNullOrEmpty(name)) { _presetNameBox.Text = "我的样式 " + DateTime.Now.ToString("HHmm"); name = _presetNameBox.Text; }
            UiStyleService.Current.SavePreset(name!, "★", "用户自定义");
            RebuildPresetCards();
        };
        var exportBtn = new Button { Content = "导出配置", Classes = { "ghost" }, FontSize = 11, Height = 28, Padding = new Thickness(10, 3), Margin = new Thickness(6, 0, 0, 0) };
        exportBtn.Click += async (_, _) => await ExportConfig();
        var importBtn = new Button { Content = "导入配置", Classes = { "ghost" }, FontSize = 11, Height = 28, Padding = new Thickness(10, 3), Margin = new Thickness(6, 0, 0, 0) };
        importBtn.Click += async (_, _) => await ImportConfig();

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        row.Children.Add(_presetNameBox);
        row.Children.Add(saveBtn);
        row.Children.Add(exportBtn);
        row.Children.Add(importBtn);
        _root.Children.Add(row);
    }

    private void RebuildPresetCards()
    {
        _presetWrap.Children.Clear();
        foreach (var preset in UiStyleService.Current.Presets)
        {
            var card = new Border
            {
                Background = ThemeService.Current.Brush(ThemePalette.PanelAlt),
                BorderBrush = ThemeService.Current.Brush(ThemePalette.Border),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 6),
                Margin = new Thickness(0, 0, 8, 8),
                Cursor = new Cursor(StandardCursorType.Hand),
                Tag = preset,
            };
            var inner = new StackPanel { Spacing = 2, Width = 108 };
            inner.Children.Add(new TextBlock { Text = preset.Icon + "  " + preset.Name, FontSize = 11.5, FontWeight = FontWeight.SemiBold, Foreground = ThemeService.Current.Brush(ThemePalette.Text) });
            inner.Children.Add(new TextBlock { Text = preset.Description ?? "", FontSize = 9, Foreground = ThemeService.Current.Brush(ThemePalette.TextHint), TextWrapping = TextWrapping.Wrap, MaxHeight = 26 });
            card.Child = inner;
            ToolTip.SetTip(card, preset.Description ?? "");
            card.PointerPressed += (_, e) =>
            {
                if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                    UiStyleService.Current.ApplyPreset(preset);
            };
            // 自定义模板右键删除
            if (!preset.BuiltIn)
                card.PointerPressed += (_, e) =>
                {
                    if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
                    {
                        UiStyleService.Current.DeletePreset(preset.Name);
                        RebuildPresetCards();
                    }
                };
            _presetWrap.Children.Add(card);
        }
    }

    private async System.Threading.Tasks.Task ExportConfig()
    {
        try
        {
            var dlg = new SaveFileDialog
            {
                Title = "导出样式配置",
                InitialFileName = "comui_style.json",
                Filters = { new FileDialogFilter { Name = "JSON", Extensions = { "json" } } },
            };
            var window = TopLevel.GetTopLevel(this) as Window;
            if (window is null) return;
            var path = await dlg.ShowAsync(window);
            if (path is null) return;
            await File.WriteAllTextAsync(path, UiStyleService.Current.ExportCurrentJson());
        }
        catch { }
    }

    private async System.Threading.Tasks.Task ImportConfig()
    {
        try
        {
            var dlg = new OpenFileDialog
            {
                Title = "导入样式配置",
                AllowMultiple = false,
                Filters = { new FileDialogFilter { Name = "JSON", Extensions = { "json" } } },
            };
            var window = TopLevel.GetTopLevel(this) as Window;
            if (window is null) return;
            var paths = await dlg.ShowAsync(window);
            if (paths is null || paths.Length == 0) return;
            var json = await File.ReadAllTextAsync(paths[0]);
            var preset = UiStyleService.Current.ImportJson(json);
            if (preset is not null) UiStyleService.Current.ApplyPreset(preset);
        }
        catch { }
    }

    // ——— 分类样式表格 ———
    private void BuildStyleSection()
    {
        _root.Children.Add(SectionTitle("字体与样式", "按模块分类控制字号 / 文字色 / 背景色"));

        // 全局缩放
        _scaleText = new TextBlock { Text = "", FontSize = 11, Foreground = ThemeService.Current.Brush(ThemePalette.TextDim), VerticalAlignment = VerticalAlignment.Center, MinWidth = 96 };
        _scaleSlider = new Slider { Minimum = 0.6, Maximum = 2.0, TickFrequency = 0.1, Value = UiStyleService.Current.Scale, VerticalAlignment = VerticalAlignment.Center };
        _scaleSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property == Slider.ValueProperty)
            {
                var v = Math.Round(_scaleSlider.Value * 10) / 10;
                if (Math.Abs(v - UiStyleService.Current.Scale) > 0.001) UiStyleService.Current.Scale = v;
            }
        };
        var scaleRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(0, 4, 0, 8) };
        scaleRow.Children.Add(_scaleText);
        var sliderHost = new Border { Child = _scaleSlider, Margin = new Thickness(10, 0, 0, 0) };
        sliderHost.SetValue(Grid.ColumnProperty, 1);
        scaleRow.Children.Add(sliderHost);
        _root.Children.Add(scaleRow);
        UpdateScaleVisual();

        // 分类 Tabs（横向自动换行，点击切换右侧表格）
        _categoryTabs.Margin = new Thickness(0, 2, 0, 6);
        foreach (var group in UiStyleCatalog.Groups)
            _categoryTabs.Children.Add(CategoryTab(group.Module, group.Icon));
        _root.Children.Add(_categoryTabs);

        // 表格容器（占满宽度）
        _root.Children.Add(new Border
        {
            Child = _styleTable,
            Background = ThemeService.Current.Brush(ThemePalette.PanelAlt),
            BorderBrush = ThemeService.Current.Brush(ThemePalette.Border),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10),
        });
        RebuildStyleTable();

        var resetAll = new Button { Content = "恢复默认样式", Classes = { "ghost" }, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 8, 0, 0) };
        resetAll.Click += (_, _) => UiStyleService.Current.ResetAll();
        _root.Children.Add(resetAll);
    }

    private Control CategoryTab(string module, string icon)
    {
        var tb = new TextBlock { Text = $"{icon} {module}", FontSize = 11.5, Foreground = ThemeService.Current.Brush(ThemePalette.TextDim) };
        var border = new Border
        {
            Child = tb, Padding = new Thickness(10, 5), CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 0, 6, 6),
            Background = ThemeService.Current.Brush(ThemePalette.PanelAlt),
            BorderBrush = ThemeService.Current.Brush(ThemePalette.Border), BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.Hand), Tag = module,
        };
        border.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                _activeCategory = module;
                UpdateCategoryTabs();
                RebuildStyleTable();
            }
        };
        return border;
    }

    private void UpdateCategoryTabs()
    {
        foreach (var c in _categoryTabs.Children)
        {
            if (c is not Border b) continue;
            bool active = (string?)b.Tag == _activeCategory;
            b.Background = ThemeService.Current.Brush(active ? ThemePalette.Selected : ThemePalette.PanelAlt);
            b.BorderBrush = ThemeService.Current.Brush(active ? ThemePalette.Accent : ThemePalette.Border);
            if (b.Child is TextBlock t) t.Foreground = ThemeService.Current.Brush(active ? ThemePalette.Text : ThemePalette.TextDim);
        }
    }

    /// <summary>重建当前分类的样式表格（每行紧凑横排：名称+说明 | 字号 | 字色 | 底色 | 重置）。</summary>
    private void RebuildStyleTable()
    {
        _styleTable.Children.Clear();
        _styleRefreshers.Clear();
        var group = UiStyleCatalog.Groups.First(g => g.Module == _activeCategory);

        // 表头
        _styleTable.Children.Add(new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,52,96,96,Auto"),
            Children =
            {
                new TextBlock { Text = "样式项", FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = ThemeService.Current.Brush(ThemePalette.TextHint) },
                Col(new TextBlock { Text = "字号", FontSize = 10, Foreground = ThemeService.Current.Brush(ThemePalette.TextHint) }, 1),
                Col(new TextBlock { Text = "文字色", FontSize = 10, Foreground = ThemeService.Current.Brush(ThemePalette.TextHint) }, 2),
                Col(new TextBlock { Text = "背景色", FontSize = 10, Foreground = ThemeService.Current.Brush(ThemePalette.TextHint) }, 3),
            },
        });
        _styleTable.Children.Add(new Border { Height = 1, Background = ThemeService.Current.Brush(ThemePalette.Border), Margin = new Thickness(0, 3) });

        foreach (var item in group.Items)
            _styleTable.Children.Add(BuildStyleRow(item));

        UpdateCategoryTabs();
    }

    private static Control Col(Control c, int column)
    {
        c.SetValue(Grid.ColumnProperty, column);
        return c;
    }

    private Border BuildStyleRow(UiStyleItem item)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,52,96,96,Auto"), Margin = new Thickness(0, 3) };

        var namePanel = new StackPanel { Spacing = 1 };
        namePanel.Children.Add(new TextBlock { Text = item.Label, FontSize = 11.5, Foreground = ThemeService.Current.Brush(ThemePalette.Text) });
        namePanel.Children.Add(new TextBlock { Text = item.Note ?? "", FontSize = 9, Foreground = ThemeService.Current.Brush(ThemePalette.TextHint), TextWrapping = TextWrapping.Wrap });
        row.Children.Add(namePanel);

        // 字号
        var sizeBox = new TextBox
        {
            Text = UiStyleService.Current.Get(item.Key, UiStyleTarget.FontSize) ?? "",
            Watermark = item.DefaultFontSize.ToString("0.#"), FontSize = 11, Height = 26, Padding = new Thickness(4, 3),
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        row.Children.Add(Col(sizeBox, 1));
        void ApplySize()
        {
            var raw = sizeBox.Text?.Trim() ?? "";
            if (raw.Length > 0 && (!double.TryParse(raw, out var n) || n <= 0)) { sizeBox.Text = ""; raw = ""; }
            UiStyleService.Current.Set(item.Key, UiStyleTarget.FontSize, raw);
        }
        sizeBox.LostFocus += (_, _) => ApplySize();
        sizeBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) ApplySize(); };

        var fg = BuildColorCell(item, UiStyleTarget.Foreground, ThemeService.Current.Brush(ThemePalette.Text));
        row.Children.Add(Col(fg.cell, 2));
        var bg = BuildColorCell(item, UiStyleTarget.Background, ThemeService.Current.Brush(ThemePalette.TextDim));
        row.Children.Add(Col(bg.cell, 3));
        _styleRefreshers.Add(fg.refresh);
        _styleRefreshers.Add(bg.refresh);

        var reset = new Button { Content = "重置", Classes = { "ghost" }, FontSize = 10, Padding = new Thickness(6, 2), Height = 26, Margin = new Thickness(6, 0, 0, 0) };
        reset.Click += (_, _) =>
        {
            UiStyleService.Current.Reset(item.Key);
            sizeBox.Text = "";
            foreach (var r in _styleRefreshers) r();
        };
        row.Children.Add(Col(reset, 4));

        return new Border { Child = row, Margin = new Thickness(0, 1), Padding = new Thickness(2) };
    }

    private (Control cell, Action refresh) BuildColorCell(UiStyleItem item, UiStyleTarget target, IBrush themeDefault)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,24") };
        var hex = new TextBox
        {
            Text = UiStyleService.Current.Get(item.Key, target) ?? "",
            Watermark = "默认", FontSize = 10.5, Height = 26, Padding = new Thickness(4, 3),
        };
        grid.Children.Add(hex);
        var swatch = new Border
        {
            Width = 16, Height = 16, CornerRadius = new CornerRadius(4), Margin = new Thickness(4, 0, 0, 0),
            BorderBrush = ThemeService.Current.Brush(ThemePalette.Border), BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center, Cursor = new Cursor(StandardCursorType.Hand),
        };
        swatch.SetValue(Grid.ColumnProperty, 1);
        grid.Children.Add(swatch);

        void Apply(string? v)
        {
            UiStyleService.Current.Set(item.Key, target, v);
            hex.Text = UiStyleService.Current.Get(item.Key, target) ?? "";
            Refresh();
        }
        void Refresh()
        {
            var h = UiStyleService.Current.Get(item.Key, target);
            swatch.Background = string.IsNullOrEmpty(h) ? themeDefault
                : (Avalonia.Media.Color.TryParse(h!.StartsWith('#') ? h : "#" + h, out var c) ? new SolidColorBrush(c) : themeDefault);
        }
        Refresh();
        void ApplyHex()
        {
            var raw = hex.Text?.Trim() ?? "";
            if (raw.Length > 0 && !Avalonia.Media.Color.TryParse(raw.StartsWith('#') ? raw : "#" + raw, out _)) { hex.Text = ""; raw = ""; }
            Apply(raw);
        }
        hex.LostFocus += (_, _) => ApplyHex();
        hex.KeyDown += (_, e) => { if (e.Key == Key.Enter) ApplyHex(); };

        var popup = BuildColorPalettePopup(Apply, () => UiStyleService.Current.Get(item.Key, target), themeDefault);
        grid.Children.Add(popup);
        swatch.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                popup.IsOpen = !popup.IsOpen;
        };
        return (grid, Refresh);
    }

    // 取色面板：常用色 + 大色板（约 80 色）+ HEX 手动输入
    private Popup BuildColorPalettePopup(Action<string?> apply, Func<string?> current, IBrush themeDefault)
    {
        var panel = new StackPanel { Width = 282 };
        var input = new TextBox
        {
            Text = current() ?? "", Watermark = "#RRGGBB 或 #AARRGGBB",
            FontSize = 11, Height = 26, Padding = new Thickness(5, 3),
        };
        var preview = new Border
        {
            Width = 22, Height = 22, CornerRadius = new CornerRadius(3),
            BorderBrush = ThemeService.Current.Brush(ThemePalette.Border), BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var applyBtn = new Button { Content = "应用", Classes = { "ghost" }, FontSize = 10, Height = 26, Padding = new Thickness(8, 2) };
        var inputRow = new Grid { ColumnDefinitions = new ColumnDefinitions("22,*,Auto"), Margin = new Thickness(2, 2, 2, 4) };
        inputRow.Children.Add(preview);
        inputRow.Children.Add(input);
        inputRow.Children.Add(applyBtn);
        Grid.SetColumn(input, 1);
        Grid.SetColumn(applyBtn, 2);
        panel.Children.Add(inputRow);

        void UpdatePreview()
        {
            var raw = input.Text?.Trim() ?? "";
            preview.Background = raw.Length > 0 && Avalonia.Media.Color.TryParse(raw.StartsWith('#') ? raw : "#" + raw, out var c)
                ? new SolidColorBrush(c) : themeDefault;
        }
        void ApplyInput()
        {
            var raw = input.Text?.Trim() ?? "";
            if (raw.Length > 0 && !Avalonia.Media.Color.TryParse(raw.StartsWith('#') ? raw : "#" + raw, out _))
            {
                input.Text = ""; raw = "";
            }
            input.Text = raw;
            UpdatePreview();
            apply(raw);
        }
        input.TextChanged += (_, _) => UpdatePreview();
        input.KeyDown += (_, e) => { if (e.Key == Key.Enter) ApplyInput(); };
        applyBtn.Click += (_, _) => ApplyInput();
        UpdatePreview();

        var grid = new WrapPanel { ItemWidth = 20, ItemHeight = 20 };
        void AddSwatch(string hex, string tip)
        {
            var b = new Border
            {
                Width = 18, Height = 18, CornerRadius = new CornerRadius(3), Margin = new Thickness(1),
                BorderBrush = ThemeService.Current.Brush(ThemePalette.Border), BorderThickness = new Thickness(1),
                Cursor = new Cursor(StandardCursorType.Hand), Tag = hex,
            };
            if (Avalonia.Media.Color.TryParse(hex, out var c)) b.Background = new SolidColorBrush(c);
            ToolTip.SetTip(b, tip);
            b.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
                input.Text = hex;
                UpdatePreview();
                apply(hex);
            };
            grid.Children.Add(b);
        }
        AddSwatch("", "恢复默认（跟随主题）");
        foreach (var (_, color) in Presets)
            if (color.Length > 0) AddSwatch(color, color);
        foreach (var color in PaletteColors()) AddSwatch(color, color);
        panel.Children.Add(new TextBlock { Text = "色板", FontSize = 9, Foreground = ThemeService.Current.Brush(ThemePalette.TextHint), Margin = new Thickness(2, 2) });
        panel.Children.Add(grid);

        return new Popup
        {
            Placement = PlacementMode.Bottom,
            Child = new Border
            {
                Child = panel, Background = ThemeService.Current.Brush(ThemePalette.PanelDeep),
                BorderBrush = ThemeService.Current.Brush(ThemePalette.Border), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6), Padding = new Thickness(6),
            },
        };
    }

    private static List<string> PaletteColors()
    {
        var colors = new List<string>
        {
            "#FFFFFF", "#F5F5F5", "#E0E0E0", "#BDBDBD", "#9E9E9E", "#757575", "#424242", "#212121", "#000000",
        };
        int[] hues = { 0, 30, 60, 90, 120, 150, 180, 210, 240, 270, 300, 330 };
        (int s, int l)[] tones = { (35, 92), (65, 80), (85, 65), (90, 50), (85, 35) };
        foreach (var h in hues)
            foreach (var (s, l) in tones)
                colors.Add(HslToHex(h, s, l));
        return colors;
    }

    private static string HslToHex(int h, int s, int l)
    {
        double ss = s / 100.0, ll = l / 100.0;
        double c = (1 - Math.Abs(2 * ll - 1)) * ss;
        double x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
        double m = ll - c / 2;
        double r = 0, g = 0, b = 0;
        switch ((h / 60) % 6)
        {
            case 0: r = c; g = x; break;
            case 1: r = x; g = c; break;
            case 2: g = c; b = x; break;
            case 3: g = x; b = c; break;
            case 4: r = x; b = c; break;
            default: r = c; b = x; break;
        }
        int R = (int)Math.Round((r + m) * 255), G = (int)Math.Round((g + m) * 255), B = (int)Math.Round((b + m) * 255);
        return $"#{R:X2}{G:X2}{B:X2}";
    }

    private void UpdateScaleVisual() => _scaleText.Text = $"全局字号 {UiStyleService.Current.Scale:0.0}×";

    private void OnStyleChanged()
    {
        UpdateScaleVisual();
        if (Math.Abs(_scaleSlider.Value - UiStyleService.Current.Scale) > 0.001)
            _scaleSlider.Value = UiStyleService.Current.Scale;
        foreach (var r in _styleRefreshers) r();
    }

    // ——— 主题卡片 ———
    private (Border dark, Border light) BuildThemeCards()
    {
        var darkCard = CardWrap(ThemeCard("深色", "#1E1E1E", isDark: true));
        var lightCard = CardWrap(ThemeCard("浅色", "#F5F5F7", isDark: false));
        darkCard.Cursor = new Cursor(StandardCursorType.Hand);
        lightCard.Cursor = new Cursor(StandardCursorType.Hand);
        darkCard.PointerPressed += (_, _) => ThemeService.Current.Set(AppTheme.Dark);
        lightCard.PointerPressed += (_, _) => ThemeService.Current.Set(AppTheme.Light);
        return (darkCard, lightCard);
    }

    private static Border CardWrap(Control child) => new()
    {
        Child = child, Background = ThemeService.Current.Brush(ThemePalette.PanelAlt),
        BorderBrush = ThemeService.Current.Brush(ThemePalette.Border),
        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
    };

    private static StackPanel ThemeCard(string title, string swatch, bool isDark)
    {
        var textColor = isDark ? Colors.White : Color.FromRgb(0x1C, 0x1C, 0x1E);
        return new StackPanel
        {
            Spacing = 4, Margin = new Thickness(6),
            Children =
            {
                new Border
                {
                    Height = 40, Background = new SolidColorBrush(Color.Parse(swatch)),
                    BorderBrush = ThemeService.Current.Brush(ThemePalette.Border), BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(5),
                    Child = new TextBlock { Text = "Aa", FontSize = 16, Foreground = new SolidColorBrush(textColor), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
                },
                new TextBlock { Text = title, FontSize = 11.5, Foreground = ThemeService.Current.Brush(ThemePalette.Text), HorizontalAlignment = HorizontalAlignment.Center },
            },
        };
    }

    private void UpdateThemeVisual(AppTheme theme)
    {
        bool dark = theme == AppTheme.Dark;
        _darkCard.BorderBrush = ThemeService.Current.Brush(dark ? ThemePalette.Accent : ThemePalette.Border);
        _lightCard.BorderBrush = ThemeService.Current.Brush(!dark ? ThemePalette.Accent : ThemePalette.Border);
        _darkCard.BorderThickness = new Thickness(dark ? 2 : 1);
        _lightCard.BorderThickness = new Thickness(!dark ? 2 : 1);
        _darkCard.Background = ThemeService.Current.Brush(dark ? ThemePalette.Selected : ThemePalette.PanelAlt);
        _lightCard.Background = ThemeService.Current.Brush(!dark ? ThemePalette.Selected : ThemePalette.PanelAlt);
        _themeHint.Text = dark ? "当前：深色主题。" : "当前：浅色主题（部分 3D 视图配色为算法语义色，不随主题变化）。";
    }

    private static Border SectionTitle(string title, string? sub = null)
    {
        var sp = new StackPanel { Spacing = 1 };
        sp.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = ThemeService.Current.Brush(ThemePalette.Text) });
        if (sub is not null)
            sp.Children.Add(new TextBlock { Text = sub, FontSize = 9.5, Foreground = ThemeService.Current.Brush(ThemePalette.TextHint) });
        return new Border
        {
            Child = sp, BorderBrush = ThemeService.Current.Brush(ThemePalette.Border),
            BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(2, 4, 2, 6),
            Margin = new Thickness(0, 12, 0, 4),
        };
    }

    // ——— 配置（默认折叠）———
    private void BuildConfigSection()
    {
        var headText = new StackPanel { Spacing = 1 };
        headText.Children.Add(new TextBlock { Text = "配置", FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = ThemeService.Current.Brush(ThemePalette.Text) });
        headText.Children.Add(new TextBlock { Text = "config/ 目录下的配置文件（展开后点击条目可直接打开）", FontSize = 9.5, Foreground = ThemeService.Current.Brush(ThemePalette.TextHint) });
        _configArrow = new TextBlock { Text = "▸", FontSize = 12, Foreground = ThemeService.Current.Brush(ThemePalette.TextHint), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 2, 0) };
        var headGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        headGrid.Children.Add(headText);
        headGrid.Children.Add(_configArrow);
        Grid.SetColumn(_configArrow, 1);
        var header = new Border
        {
            Child = headGrid,
            BorderBrush = ThemeService.Current.Brush(ThemePalette.Border),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(2, 4, 2, 6),
            Margin = new Thickness(0, 12, 0, 4),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        header.PointerEntered += (_, _) => header.Background = ThemeService.Current.Brush(ThemePalette.PanelAlt);
        header.PointerExited += (_, _) => header.Background = Brushes.Transparent;
        header.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                _configExpanded = !_configExpanded;
                _configBody.IsVisible = _configExpanded;
                _configArrow.Text = _configExpanded ? "▾" : "▸";
            }
        };
        _root.Children.Add(header);

        _configBody = new StackPanel { Spacing = 2, IsVisible = false };
        foreach (var (file, desc) in ConfigEntries())
        {
            var name = new TextBlock { Text = file, FontSize = 10.5, Foreground = ThemeService.Current.Brush(ThemePalette.Text), Margin = new Thickness(2, 2, 0, 0) };
            var detail = new TextBlock { Text = desc, FontSize = 9.5, Foreground = ThemeService.Current.Brush(ThemePalette.TextHint), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 4, 2) };
            var cell = new StackPanel { Children = { name, detail } };
            var arrow = new TextBlock { Text = "▸", FontSize = 11, Foreground = ThemeService.Current.Brush(ThemePalette.TextHint), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 2, 0) };
            var inner = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            inner.Children.Add(cell);
            inner.Children.Add(arrow);
            Grid.SetColumn(arrow, 1);

            var row = new Border
            {
                Child = inner,
                Padding = new Thickness(4, 3),
                CornerRadius = new CornerRadius(4),
                Cursor = new Cursor(StandardCursorType.Hand),
                Tag = file,
            };
            row.PointerEntered += (_, _) => row.Background = ThemeService.Current.Brush(ThemePalette.PanelAlt);
            row.PointerExited += (_, _) => row.Background = Brushes.Transparent;
            row.PointerPressed += (_, e) =>
            {
                if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                    OpenConfigEntry(file);
            };
            ToolTip.SetTip(row, $"打开 {file}");
            _configBody.Children.Add(row);
        }

        var openDir = new Button { Content = "打开配置目录", Classes = { "ghost" }, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 8, 0, 0) };
        openDir.Click += (_, _) => OpenConfigDir();
        _configBody.Children.Add(openDir);
        _root.Children.Add(_configBody);
    }

    private static void OpenConfigEntry(string entry)
    {
        try
        {
            var dir = AppPaths.ConfigDir;
            var full = Path.Combine(dir, entry.TrimEnd('/', '\\'));
            var target = File.Exists(full) || Directory.Exists(full) ? full : dir;
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = target, UseShellExecute = true });
        }
        catch { }
    }

    private static (string, string)[] ConfigEntries() => new[]
    {
        ("theme.json", "界面主题（深色/浅色）"),
        ("ui_style.json", "当前分类字体/字色/背景覆盖"),
        ("ui_style_presets.json", "自定义样式模板"),
        ("host.json", "插件目录与启动项"),
        ("cloud3d_view.json", "3D 视图显示设置"),
        ("op_order.json", "算子库分组顺序与折叠状态"),
        ("panel_order.json", "面板栏目顺序"),
        ("session.json", "窗口几何与会话"),
        ("tool_groups.json", "3D 工具分组"),
        ("algorithms/", "算法配方流水线与参数"),
    };

    private static void OpenConfigDir()
    {
        try
        {
            var dir = AppPaths.ConfigDir;
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch { }
    }

    public void Dispose()
    {
        ThemeService.Current.ThemeChanged -= UpdateThemeVisual;
        UiStyleService.Current.StyleChanged -= OnStyleChanged;
    }
}
