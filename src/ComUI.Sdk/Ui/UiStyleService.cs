using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Avalonia.Media;

namespace ComUI.Sdk.Ui;

/// <summary>可被用户覆盖的样式维度。</summary>
public enum UiStyleTarget { FontSize, Foreground, Background }

/// <summary>样式项元数据：一个样式项 = 一组可独立覆盖的字号 / 文字色 / 背景色。</summary>
public sealed class UiStyleItem
{
    public UiStyleItem(string key, string label, double defaultFontSize, string? note = null)
    {
        Key = key;
        Label = label;
        DefaultFontSize = defaultFontSize;
        Note = note;
    }

    public string Key { get; }
    public string Label { get; }
    public double DefaultFontSize { get; }
    public string? Note { get; }
}

/// <summary>样式分类（模块）。设置面板按此折叠展示。</summary>
public sealed class UiStyleGroup
{
    public UiStyleGroup(string module, string icon, IReadOnlyList<UiStyleItem> items)
    {
        Module = module;
        Icon = icon;
        Items = items;
    }

    public string Module { get; }
    public string Icon { get; }
    public IReadOnlyList<UiStyleItem> Items { get; }
}

/// <summary>
/// 分类样式目录：单一事实来源。新增样式项 = 在此登记 + 在对应视图用 UiStyle.Current 读取。
/// </summary>
public static class UiStyleCatalog
{
    public const string LibrarySearch  = "Library.Search";
    public const string LibraryTab     = "Library.Tab";
    public const string LibraryGroup   = "Library.Group";
    public const string LibrarySub     = "Library.Sub";
    public const string LibraryCard    = "Library.Card";
    public const string LogText        = "Log.Text";
    public const string PropertiesTitle = "Properties.Title";
    public const string PropertiesBody  = "Properties.Body";
    public const string NodeTitle      = "Node.Title";
    public const string NodePort       = "Node.Port";
    public const string NodeToolbarIcon = "Node.ToolbarIcon";
    public const string ShellMenu      = "Shell.Menu";
    public const string ShellStatus    = "Shell.Status";
    public const string ShellSidebar   = "Shell.Sidebar";
    public const string BusTitle       = "Bus.Title";
    public const string BusHeader      = "Bus.Header";
    public const string BusRow         = "Bus.Row";
    public const string BusDetail      = "Bus.Detail";

    public static readonly IReadOnlyList<UiStyleGroup> Groups = new[]
    {
        new UiStyleGroup("算子库", "🧩", new[]
        {
            new UiStyleItem(LibrarySearch, "搜索框", 12, "顶部算子搜索输入框"),
            new UiStyleItem(LibraryTab,    "大类标签", 11, "全部 / 2D / 3D / 流程 / 其它"),
            new UiStyleItem(LibraryGroup,  "一级分组头", 12, "IO / 数据源 / 发布输出 等栏目名"),
            new UiStyleItem(LibrarySub,    "二级子模块", 10.5, "分组内的子模块标题"),
            new UiStyleItem(LibraryCard,   "算子卡片", 9, "图标卡片名称与底色（截图中两列小卡片）"),
        }),
        new UiStyleGroup("日志", "🧾", new[]
        {
            new UiStyleItem(LogText, "日志文字", 12, "底部输出日志（等宽字体）"),
        }),
        new UiStyleGroup("属性面板", "🎛", new[]
        {
            new UiStyleItem(PropertiesTitle, "标题", 15, "属性卡片标题"),
            new UiStyleItem(PropertiesBody,  "正文", 11.5, "属性键值与说明文字"),
        }),
        new UiStyleGroup("节点图", "🔗", new[]
        {
            new UiStyleItem(NodeTitle, "节点标题", 12, "流水线节点标题栏"),
            new UiStyleItem(NodePort,  "端口/标签", 11, "节点端口名与小标签"),
            new UiStyleItem(NodeToolbarIcon, "工具栏图标", 13, "算法流水线工具栏图标（字号即图标尺寸）"),
        }),
        new UiStyleGroup("外壳", "🖥", new[]
        {
            new UiStyleItem(ShellMenu,    "菜单文字", 12, "顶部 文件/视图/帮助"),
            new UiStyleItem(ShellStatus,  "状态栏", 12, "底部状态与插件计数"),
            new UiStyleItem(ShellSidebar, "侧栏条目", 12.5, "左侧面板列表条目"),
        }),
        new UiStyleGroup("总线监视", "📡", new[]
        {
            new UiStyleItem(BusTitle,  "面板标题", 13, "📡 总线监视"),
            new UiStyleItem(BusHeader, "表头", 12, "主题 / 最新帧类型 / 帧数 / 频率 / 最后发布"),
            new UiStyleItem(BusRow,    "主题行", 12, "主题名与统计（等宽字体）"),
            new UiStyleItem(BusDetail, "详情/历史", 11.5, "选中主题的字段与发布历史"),
        }),
    };

    private static readonly Dictionary<string, UiStyleItem> ByKey =
        Groups.SelectMany(g => g.Items).ToDictionary(i => i.Key, StringComparer.Ordinal);

    public static UiStyleItem? Find(string key) => ByKey.TryGetValue(key, out var i) ? i : null;
}

/// <summary>
/// 分类样式服务（宿主与插件共享 Sdk 单份加载，状态全仓唯一）。
/// - 每个样式项可覆盖 字号 / 文字色 / 背景色；未覆盖 = null = 跟随现有主题，零副作用。
/// - 配置持久化在 config/ui_style.json；Scale 为全局字号缩放（作用于所有已接入的 FontSize）。
/// - 变更后触发 StyleChanged，各视图订阅后即时刷新（无需重建整个 UI）。
/// </summary>
public sealed class UiStyleService
{
    private sealed class Override
    {
        public string? FontSize { get; set; }
        public string? Foreground { get; set; }
        public string? Background { get; set; }
    }

    private sealed class Config
    {
        public double Scale { get; set; } = 1.0;
        public Dictionary<string, Override> Items { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class PresetsFile
    {
        public List<UiStylePreset> Presets { get; set; } = new();
    }

    private static readonly string PresetsPath = Path.Combine(AppPaths.ConfigDir, "ui_style_presets.json");

    private static readonly string ConfigPath = Path.Combine(AppPaths.ConfigDir, "ui_style.json");
    private readonly Dictionary<string, Override> _items = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SolidColorBrush> _brushCache = new(StringComparer.Ordinal);
    private bool _loaded;
    private double _scale = 1.0;

    public static UiStyleService Current { get; } = new();

    /// <summary>任一样式项变化（含全局缩放）后触发。</summary>
    public event Action? StyleChanged;

    /// <summary>全局字号缩放（0.6 ~ 2.0）。</summary>
    public double Scale
    {
        get { EnsureLoaded(); return _scale; }
        set
        {
            EnsureLoaded();
            var v = Math.Max(0.6, Math.Min(2.0, value));
            if (Math.Abs(v - _scale) < 0.001) return;
            _scale = v;
            SaveAndNotify();
        }
    }

    private void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (!File.Exists(ConfigPath)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath));
            var root = doc.RootElement;
            if (root.TryGetProperty("Scale", out var s) && s.ValueKind == JsonValueKind.Number)
                _scale = Math.Max(0.6, Math.Min(2.0, s.GetDouble()));
            if (root.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in items.EnumerateObject())
                {
                    var o = new Override();
                    if (p.Value.ValueKind == JsonValueKind.Object)
                    {
                        if (p.Value.TryGetProperty("FontSize", out var f) && f.ValueKind == JsonValueKind.String)
                            o.FontSize = f.GetString();
                        if (p.Value.TryGetProperty("Foreground", out var fg) && fg.ValueKind == JsonValueKind.String)
                            o.Foreground = fg.GetString();
                        if (p.Value.TryGetProperty("Background", out var bg) && bg.ValueKind == JsonValueKind.String)
                            o.Background = bg.GetString();
                    }
                    _items[p.Name] = o;
                }
            }
        }
        catch { /* 配置损坏则回退默认，不阻断启动 */ }
    }

    /// <summary>取原始覆盖值（null = 未覆盖）。</summary>
    public string? Get(string key, UiStyleTarget target)
    {
        EnsureLoaded();
        if (!_items.TryGetValue(key, out var o)) return null;
        return target switch
        {
            UiStyleTarget.FontSize => o.FontSize,
            UiStyleTarget.Foreground => o.Foreground,
            UiStyleTarget.Background => o.Background,
            _ => null,
        };
    }

    /// <summary>设置覆盖值；value 为 null/空白 = 清除该维度（回到跟随主题）。</summary>
    public void Set(string key, UiStyleTarget target, string? value)
    {
        EnsureLoaded();
        if (!_items.TryGetValue(key, out var o))
            _items[key] = o = new Override();
        var v = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        switch (target)
        {
            case UiStyleTarget.FontSize: o.FontSize = v; break;
            case UiStyleTarget.Foreground: o.Foreground = v; break;
            case UiStyleTarget.Background: o.Background = v; break;
        }
        if (o.FontSize is null && o.Foreground is null && o.Background is null)
            _items.Remove(key);
        SaveAndNotify();
    }

    /// <summary>重置单个样式项的全部覆盖。</summary>
    public void Reset(string key)
    {
        EnsureLoaded();
        if (_items.Remove(key)) SaveAndNotify();
    }

    /// <summary>恢复全部默认（含全局缩放）。</summary>
    public void ResetAll()
    {
        EnsureLoaded();
        _items.Clear();
        _scale = 1.0;
        _brushCache.Clear();
        SaveAndNotify();
    }

    /// <summary>字号：用户覆盖优先，否则用视图默认值；统一乘全局缩放。</summary>
    public double FontSize(string key, double fallback)
    {
        EnsureLoaded();
        var raw = Get(key, UiStyleTarget.FontSize);
        var size = double.TryParse(raw, out var v) && v > 0 ? v : fallback;
        return Math.Max(6, Math.Min(48, size * _scale));
    }

    /// <summary>文字色：用户设置了 hex 则返回该色，否则返回传入的主题默认 Brush。</summary>
    public IBrush Foreground(string key, IBrush themeDefault)
    {
        EnsureLoaded();
        var hex = Get(key, UiStyleTarget.Foreground);
        return string.IsNullOrEmpty(hex) ? themeDefault : BrushFor(hex, themeDefault);
    }

    /// <summary>背景色：用户设置了 hex 则返回该色，否则返回传入的主题默认 Brush。</summary>
    public IBrush Background(string key, IBrush themeDefault)
    {
        EnsureLoaded();
        var hex = Get(key, UiStyleTarget.Background);
        return string.IsNullOrEmpty(hex) ? themeDefault : BrushFor(hex, themeDefault);
    }

    private IBrush BrushFor(string hex, IBrush fallback)
    {
        if (!hex.StartsWith('#')) hex = "#" + hex;
        if (!Color.TryParse(hex, out var color)) return fallback;
        if (_brushCache.TryGetValue(hex, out var b)) return b;
        b = new SolidColorBrush(color);
        _brushCache[hex] = b;
        return b;
    }

    private void SaveAndNotify()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.ConfigDir);
            var cfg = new Config { Scale = _scale, Items = _items };
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* 配置写入失败不影响本次会话的即时生效 */ }
        StyleChanged?.Invoke();
    }

    // ——— 模板 ———

    /// <summary>全部模板：内置 + 用户自定义（持久化在 config/ui_style_presets.json）。</summary>
    public IReadOnlyList<UiStylePreset> Presets
    {
        get
        {
            var list = BuiltInPresets.All.ToList();
            list.AddRange(LoadCustomPresets());
            return list;
        }
    }

    private static List<UiStylePreset> LoadCustomPresets()
    {
        try
        {
            if (!File.Exists(PresetsPath)) return new();
            var file = JsonSerializer.Deserialize<PresetsFile>(File.ReadAllText(PresetsPath));
            return file?.Presets?.Where(p => !p.BuiltIn && !string.IsNullOrWhiteSpace(p.Name)).ToList() ?? new();
        }
        catch { return new(); }
    }

    private static void SaveCustomPresets(List<UiStylePreset> presets)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.ConfigDir);
            File.WriteAllText(PresetsPath, JsonSerializer.Serialize(
                new PresetsFile { Presets = presets }, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    /// <summary>应用模板：替换全部样式覆盖 + 主题 + 缩放，并持久化即时生效。</summary>
    public void ApplyPreset(UiStylePreset preset)
    {
        EnsureLoaded();
        _items.Clear();
        foreach (var kv in preset.Items)
        {
            var v = kv.Value;
            if (v.FontSize is null && v.Foreground is null && v.Background is null) continue;
            _items[kv.Key] = new Override { FontSize = v.FontSize, Foreground = v.Foreground, Background = v.Background };
        }
        _scale = Math.Max(0.6, Math.Min(2.0, preset.Scale));
        ThemeService.Current.Set(preset.Theme);   // 会触发 ThemeChanged（含 GL 重绘），主题一致时早退
        SaveAndNotify();                          // 触发 StyleChanged（视图刷新）
    }

    /// <summary>把当前全部样式覆盖保存为自定义模板（同名覆盖）。</summary>
    public void SavePreset(string name, string icon = "★", string? description = null)
    {
        EnsureLoaded();
        if (string.IsNullOrWhiteSpace(name)) return;
        var presets = LoadCustomPresets();
        presets.RemoveAll(p => p.Name == name);
        var preset = new UiStylePreset
        {
            Name = name.Trim(), Icon = icon, Description = description, BuiltIn = false,
            Theme = ThemeService.Current.Theme, Scale = _scale,
        };
        foreach (var kv in _items)
            preset.Items[kv.Key] = new UiStyleValues
            {
                FontSize = kv.Value.FontSize, Foreground = kv.Value.Foreground, Background = kv.Value.Background,
            };
        presets.Add(preset);
        SaveCustomPresets(presets);
    }

    /// <summary>删除自定义模板（内置模板不可删）。</summary>
    public void DeletePreset(string name)
    {
        var presets = LoadCustomPresets();
        if (presets.RemoveAll(p => p.Name == name) > 0) SaveCustomPresets(presets);
    }

    /// <summary>导出当前样式配置为 JSON 文本（主题 + 缩放 + 各样式项）。</summary>
    public string ExportCurrentJson()
    {
        EnsureLoaded();
        var preset = new UiStylePreset
        {
            Name = "导出配置", Icon = "📤", Theme = ThemeService.Current.Theme, Scale = _scale,
        };
        foreach (var kv in _items)
            preset.Items[kv.Key] = new UiStyleValues
            {
                FontSize = kv.Value.FontSize, Foreground = kv.Value.Foreground, Background = kv.Value.Background,
            };
        return JsonSerializer.Serialize(preset, new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>导入样式配置 JSON（可通过 ApplyPreset 应用返回值）。</summary>
    public UiStylePreset? ImportJson(string json)
    {
        try { return JsonSerializer.Deserialize<UiStylePreset>(json); }
        catch { return null; }
    }
}
