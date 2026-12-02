using System;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using ComUI.Sdk;
using ComUI.Sdk.Ui;

namespace ComUI.Host.Views;

/// <summary>
/// 设置面板：统一管理 ComUI 的外观与配置入口。
/// - 外观：深色/浅色主题切换（ThemeService 单例，切换即时生效并持久化到 config/theme.json）。
/// - 配置归类：把散落在 config/ 下的配置文件按用途列出，提供"打开配置目录"入口，
///   避免面板直接改写带注释的 JSONC（如 host.json）导致注释丢失。
/// </summary>
public sealed class SettingsView : UserControl
{
    private readonly StackPanel _root = new() { Margin = new Thickness(10, 12), Spacing = 4 };
    private readonly Border _darkCard;
    private readonly Border _lightCard;
    private readonly TextBlock _themeHint;

    public SettingsView()
    {
        Background = ThemeService.Current.Brush(ThemePalette.Panel);
        Content = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            // 主题卡片改为自适应列宽后内容不会溢出；禁用横向滚动避免 235px 侧栏出现横向条
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _root,
        };

        _root.Children.Add(SectionTitle("外观"));
        _root.Children.Add(new TextBlock
        {
            Text = "界面主题",
            FontSize = 12,
            Foreground = ThemeService.Current.Brush(ThemePalette.TextDim),
            Margin = new Thickness(2, 6, 2, 6),
        });

        (_darkCard, _lightCard) = BuildThemeCards();
        var themeRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*") };
        _darkCard.SetValue(Grid.ColumnProperty, 0);
        _lightCard.SetValue(Grid.ColumnProperty, 1);
        themeRow.Children.Add(_darkCard);
        themeRow.Children.Add(_lightCard);
        _root.Children.Add(themeRow);

        _themeHint = new TextBlock
        {
            Text = "",
            FontSize = 10.5,
            Foreground = ThemeService.Current.Brush(ThemePalette.TextHint),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2, 8, 2, 2),
        };
        _root.Children.Add(_themeHint);
        UpdateThemeVisual(ThemeService.Current.Theme);
        ThemeService.Current.ThemeChanged += UpdateThemeVisual;

        _root.Children.Add(SectionTitle("配置"));
        _root.Children.Add(new TextBlock
        {
            Text = " ComUI 的设置分散在 config/ 下，按用途归类如下。\n 直接编辑配置文件后重启生效。",
            FontSize = 11,
            Foreground = ThemeService.Current.Brush(ThemePalette.TextDim),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2, 4, 2, 8),
        });
        foreach (var (file, desc) in ConfigEntries())
            _root.Children.Add(ConfigRow(file, desc));

        var openDir = new Button
        {
            Content = "打开配置目录",
            Classes = { "ghost" },
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(2, 12, 2, 2),
        };
        openDir.Click += (_, _) => OpenConfigDir();
        _root.Children.Add(openDir);
    }

    private (Border dark, Border light) BuildThemeCards()
    {
        // 卡片自身即点击目标：RadioButton 默认项目符号会挤占 235px 侧栏的宝贵宽度，
        // 这里用纯 Border + Tapped，选中态由边框/背景高亮表达（见 UpdateThemeVisual）。
        var darkCard = CardWrap(ThemeCard("深色", "#1E1E1E", isDark: true));
        var lightCard = CardWrap(ThemeCard("浅色", "#F5F5F7", isDark: false));
        darkCard.Cursor = new Cursor(StandardCursorType.Hand);
        lightCard.Cursor = new Cursor(StandardCursorType.Hand);
        // 用 PointerPressed 而非 Tapped：Border 无 GestureRecognizers 时 Tapped 在某些控件上不稳定
        darkCard.PointerPressed += (_, _) => ThemeService.Current.Set(AppTheme.Dark);
        lightCard.PointerPressed += (_, _) => ThemeService.Current.Set(AppTheme.Light);
        return (darkCard, lightCard);
    }

    private static Border CardWrap(Control child) => new()
    {
        Child = child,
        Background = ThemeService.Current.Brush(ThemePalette.PanelAlt),
        BorderBrush = ThemeService.Current.Brush(ThemePalette.Border),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8),
    };

    private static StackPanel ThemeCard(string title, string swatch, bool isDark)
    {
        var textColor = isDark ? Colors.White : Color.FromRgb(0x1C, 0x1C, 0x1E);
        return new StackPanel
        {
            // 不设固定宽度：由外层 Grid 的 * 列决定，避免 235px 侧栏下两张卡+项目符号溢出
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Spacing = 6,
            Children =
            {
                new Border
                {
                    Height = 36,
                    Background = new SolidColorBrush(Color.Parse(swatch)),
                    BorderBrush = ThemeService.Current.Brush(ThemePalette.Border),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(5),
                    Child = new TextBlock
                    {
                        Text = "Aa",
                        FontSize = 15,
                        Foreground = new SolidColorBrush(textColor),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                },
                new TextBlock
                {
                    Text = title,
                    FontSize = 11.5,
                    Foreground = ThemeService.Current.Brush(ThemePalette.Text),
                    HorizontalAlignment = HorizontalAlignment.Center,
                },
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
        _themeHint.Text = dark
            ? "当前：深色主题。"
            : "当前：浅色主题（部分 3D 视图配色为算法语义色，不随主题变化）。";
    }

    private static Border SectionTitle(string text) => new()
    {
        Child = new TextBlock
        {
            Text = text,
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeService.Current.Brush(ThemePalette.Text),
        },
        BorderBrush = ThemeService.Current.Brush(ThemePalette.Border),
        BorderThickness = new Thickness(0, 0, 0, 1),
        Padding = new Thickness(2, 2, 2, 6),
        Margin = new Thickness(0, 2, 0, 4),
    };

    private static (string, string)[] ConfigEntries() => new[]
    {
        ("theme.json",        "界面主题（深色/浅色）—— 由外观卡片切换后生成，默认深色"),
        ("host.json",         "插件目录、启动自动打开插件、官方必需插件"),
        ("cloud3d_view.json", "3D 视图：抽稀/远裁剪/切片/色带/投影/锁定轴"),
        ("op_order.json",     "算子库：分组顺序、折叠状态、当前大类"),
        ("panel_order.json",  "面板栏目显示顺序"),
        ("session.json",      "窗口几何、标签页与分屏会话"),
        ("tool_groups.json",  "3D 工具分组配置"),
        ("algorithms/",       "算法配方流水线与参数（t1 / show1 等）"),
    };

    private static Border ConfigRow(string file, string desc)
    {
        var name = new TextBlock
        {
            Text = file,
            FontSize = 11,
            Foreground = ThemeService.Current.Brush(ThemePalette.Text),
            Margin = new Thickness(2, 0, 0, 0),
        };
        var detail = new TextBlock
        {
            Text = desc,
            FontSize = 10,
            Foreground = ThemeService.Current.Brush(ThemePalette.TextHint),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2, 1, 2, 0),
        };
        return new Border
        {
            Child = new StackPanel { Children = { name, detail } },
            Background = ThemeService.Current.Brush(ThemePalette.PanelAlt),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 5),
            Margin = new Thickness(2, 2),
        };
    }

    private static void OpenConfigDir()
    {
        try
        {
            var dir = AppPaths.ConfigDir;
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true,
            });
        }
        catch { }
    }
}
