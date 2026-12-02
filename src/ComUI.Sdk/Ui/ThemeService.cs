using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Avalonia.Media;

namespace ComUI.Sdk.Ui;

/// <summary>
/// 主题服务（宿主与插件共享 Sdk 单份加载，故状态全仓唯一）：
/// - 当前主题从 config/theme.json 读取，切换后写回；
/// - 维护每个语义 key 的单例 Brush，切换时原地改 Color —— 所有持有引用的控件自动刷新，
///   不需要重建 UI（重建会丢失画布/折叠/滚动等状态）。
///
/// 用法：
///   ThemeService.Current.Brush(ThemePalette.Panel)      // 控件 Background（跟随切换）
///   ThemeService.Current.Color(ThemePalette.Text)       // 需要 Color 值的场合
///   ThemeService.Current.ThemeChanged += ...            // 需要额外刷新时订阅
/// </summary>
public sealed class ThemeService
{
    private static readonly string ConfigPath = Path.Combine(AppPaths.ConfigDir, "theme.json");

    private readonly Dictionary<string, SolidColorBrush> _brushes = new();
    private AppTheme _theme;
    private bool _initialized;

    public static ThemeService Current { get; } = new();

    /// <summary>确保读取过配置；XAML 加载/静态字段可能在 App.Initialize 之前就使用本服务。</summary>
    private void EnsureInitialized()
    {
        if (!_initialized) Initialize();
    }

    /// <summary>主题变更事件（切换到新主题后触发）。</summary>
    public event Action<AppTheme>? ThemeChanged;

    public AppTheme Theme => _theme;

    /// <summary>取跟随主题的共享 Brush（同 key 全仓同一实例）。</summary>
    public SolidColorBrush Brush(string key)
    {
        EnsureInitialized();
        if (_brushes.TryGetValue(key, out var b)) return b;
        b = new SolidColorBrush(ThemePalette.Get(key, _theme));
        _brushes[key] = b;
        return b;
    }

    /// <summary>取当前主题的 Color 值（用于需要 Color 而非 Brush 的场合）。</summary>
    public Color Color(string key)
    {
        EnsureInitialized();
        return ThemePalette.Get(key, _theme);
    }

    /// <summary>
    /// 自适应颜色：传入的是"深色主题下的原色"。
    /// - Dark：原样返回；
    /// - Light：低饱和度的灰度色（背景/文字/边框）按亮度反相，彩色（强调/状态色）保持不变。
    /// 用于把历史硬编码的深色色值批量接入主题，无需逐处语义标注。
    /// </summary>
    public Color Adaptive(Color darkColor)
    {
        EnsureInitialized();
        if (_theme == AppTheme.Dark) return darkColor;
        double max = Math.Max(darkColor.R, Math.Max(darkColor.G, darkColor.B));
        double min = Math.Min(darkColor.R, Math.Min(darkColor.G, darkColor.B));
        double saturation = max < 1 ? 0 : (max - min) / max;
        if (saturation > 0.25) return darkColor;   // 彩色保持（强调蓝/状态红绿/算子色）
        // 灰度反相必须保留原始 alpha：半透明白/黑遮罩（如 #80FFFFFF）反相后仍是半透明，
        // 用 FromRgb 会把 alpha 置为 0xFF，遮罩变成不透明纯黑，覆盖底层内容。
        return Avalonia.Media.Color.FromArgb(
            darkColor.A,
            (byte)(255 - darkColor.R),
            (byte)(255 - darkColor.G),
            (byte)(255 - darkColor.B));
    }

    /// <summary>自适应 Brush：持有单例，主题切换时原地更新（含灰度反相）。</summary>
    public SolidColorBrush AdaptiveBrush(Color darkColor)
    {
        EnsureInitialized();
        var key = "auto:" + darkColor.ToString();
        if (_brushes.TryGetValue(key, out var b)) return b;
        b = new SolidColorBrush(Adaptive(darkColor));
        _brushes[key] = b;
        _adaptiveSources[key] = darkColor;
        return b;
    }

    private readonly Dictionary<string, Color> _adaptiveSources = new();

    /// <summary>启动时调用：读配置、初始化画刷。配置缺失/损坏默认 Dark。</summary>
    public void Initialize()
    {
        _theme = LoadTheme();
        _initialized = true;
        // XAML 加载/静态字段可能在 Initialize 之前就创建过 brush：必须原地改 Color 而不是替换实例，
        // 否则先前发出的引用不会跟随主题；同时把提前创建的 auto: brush 也按真实主题重算。
        ApplyThemeToBrushes(_theme);
        foreach (var key in ThemePalette.Keys)
            if (!_brushes.ContainsKey(key))
                _brushes[key] = new SolidColorBrush(ThemePalette.Get(key, _theme));
    }

    /// <summary>切换主题并持久化；同主题时不做任何事。</summary>
    public void Set(AppTheme theme)
    {
        if (_theme == theme) return;
        _theme = theme;
        _initialized = true;
        ApplyThemeToBrushes(theme);
        SaveTheme(theme);
        ThemeChanged?.Invoke(theme);
    }

    /// <summary>把所有已创建的 brush 原地更新到指定主题（语义 key 走色板，auto: key 按源色重新反相）。</summary>
    private void ApplyThemeToBrushes(AppTheme theme)
    {
        foreach (var kv in _brushes)
        {
            // 语义 key 走色板；auto: 前缀的自适应 brush 按新主题重新反相
            kv.Value.Color = kv.Key.StartsWith("auto:", StringComparison.Ordinal) && _adaptiveSources.TryGetValue(kv.Key, out var src)
                ? Adaptive(src)
                : ThemePalette.Get(kv.Key, theme);
        }
    }

    private static AppTheme LoadTheme()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return AppTheme.Dark;
            var json = File.ReadAllText(ConfigPath);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("Theme", out var v) &&
                v.ValueKind == JsonValueKind.String &&
                Enum.TryParse<AppTheme>(v.GetString(), ignoreCase: true, out var t))
                return t;
        }
        catch { }
        return AppTheme.Dark;
    }

    private static void SaveTheme(AppTheme theme)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.ConfigDir);
            File.WriteAllText(ConfigPath,
                JsonSerializer.Serialize(new { Theme = theme.ToString() },
                    new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}
