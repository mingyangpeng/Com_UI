using System;
using System.Collections.Generic;
using System.Linq;

namespace ComUI.Sdk.Ui;

/// <summary>一个样式项在模板中的取值（null = 跟随默认）。</summary>
public sealed class UiStyleValues
{
    public string? FontSize { get; set; }
    public string? Foreground { get; set; }
    public string? Background { get; set; }
}

/// <summary>样式模板：主题 + 全局缩放 + 各样式项覆盖值。</summary>
public sealed class UiStylePreset
{
    public string Name { get; set; } = "";
    public string Icon { get; set; } = "🎨";
    public string? Description { get; set; }
    public bool BuiltIn { get; set; }
    public AppTheme Theme { get; set; } = AppTheme.Dark;
    public double Scale { get; set; } = 1.0;
    public Dictionary<string, UiStyleValues> Items { get; set; } = new(StringComparer.Ordinal);

    public UiStylePreset Clone()
    {
        var c = new UiStylePreset
        {
            Name = Name, Icon = Icon, Description = Description, BuiltIn = BuiltIn,
            Theme = Theme, Scale = Scale,
        };
        foreach (var kv in Items)
            c.Items[kv.Key] = new UiStyleValues
            {
                FontSize = kv.Value.FontSize, Foreground = kv.Value.Foreground, Background = kv.Value.Background,
            };
        return c;
    }
}

/// <summary>内置预设模板（代码定义，不可删除）。模板只写"与默认不同"的项，其余跟随主题。</summary>
public static class BuiltInPresets
{
    private static UiStyleValues V(string? f = null, string? fg = null, string? bg = null) =>
        new() { FontSize = f, Foreground = fg, Background = bg };

    public static readonly IReadOnlyList<UiStylePreset> All = new[]
    {
        new UiStylePreset
        {
            Name = "默认", Icon = "⚙", BuiltIn = true,
            Description = "跟随主题的系统默认样式",
            Theme = AppTheme.Dark, Scale = 1.0,
        },
        new UiStylePreset
        {
            Name = "护眼大字体", Icon = "👁", BuiltIn = true,
            Description = "全局放大 1.25×，柔和暖白字，适合长时间阅读",
            Theme = AppTheme.Dark, Scale = 1.25,
            Items =
            {
                [UiStyleCatalog.LibrarySearch] = V(fg: "#E8E4D8"),
                [UiStyleCatalog.LibraryTab]    = V(fg: "#D8D2C0"),
                [UiStyleCatalog.LibraryGroup]  = V(fg: "#F0E6C8"),
                [UiStyleCatalog.LibrarySub]    = V(fg: "#C8C0A8"),
                [UiStyleCatalog.LibraryCard]   = V(fg: "#E0D8C4"),
                [UiStyleCatalog.LogText]       = V(fg: "#C8C4B4"),
                [UiStyleCatalog.PropertiesBody]= V(fg: "#D0C8B8"),
                [UiStyleCatalog.ShellStatus]   = V(fg: "#B8B4A4"),
            },
        },
        new UiStylePreset
        {
            Name = "高对比", Icon = "◐", BuiltIn = true,
            Description = "纯白文字 + 纯黑背景，最大对比度",
            Theme = AppTheme.Dark, Scale = 1.1,
            Items =
            {
                [UiStyleCatalog.LibrarySearch] = V(fg: "#FFFFFF", bg: "#000000"),
                [UiStyleCatalog.LibraryTab]    = V(fg: "#FFFFFF"),
                [UiStyleCatalog.LibraryGroup]  = V(fg: "#FFFFFF", bg: "#000000"),
                [UiStyleCatalog.LibrarySub]    = V(fg: "#FFFFFF"),
                [UiStyleCatalog.LibraryCard]   = V(fg: "#FFFFFF", bg: "#000000"),
                [UiStyleCatalog.LogText]       = V(fg: "#FFFFFF", bg: "#000000"),
                [UiStyleCatalog.PropertiesTitle]= V(fg: "#FFFFFF"),
                [UiStyleCatalog.PropertiesBody]= V(fg: "#FFFFFF"),
                [UiStyleCatalog.ShellMenu]     = V(fg: "#FFFFFF"),
                [UiStyleCatalog.ShellStatus]   = V(fg: "#FFFFFF"),
            },
        },
        new UiStylePreset
        {
            Name = "紧凑清晰", Icon = "▦", BuiltIn = true,
            Description = "全局缩小 0.85×，一屏显示更多算子",
            Theme = AppTheme.Dark, Scale = 0.85,
        },
        new UiStylePreset
        {
            Name = "浅色护眼", Icon = "☀", BuiltIn = true,
            Description = "浅色主题 + 稍大字号，适合明亮环境",
            Theme = AppTheme.Light, Scale = 1.1,
            Items =
            {
                [UiStyleCatalog.LibraryCard] = V(fg: "#2A2A30"),
                [UiStyleCatalog.LogText]     = V(fg: "#3A3A42"),
            },
        },
    };
}
