using System;
using System.Collections.Generic;
using Avalonia.Media;

namespace ComUI.Sdk.Ui;

/// <summary>
/// 界面主题：深色 / 浅色。配置持久化见 ThemeService（config/theme.json）。
/// </summary>
public enum AppTheme { Dark, Light }

/// <summary>
/// 语义色板：界面颜色按用途（而非具体色值）命名，Dark/Light 各一套。
/// 新增颜色时同时给两套取值，禁止在控件里写死色值——否则主题切换会断裂。
/// </summary>
public static class ThemePalette
{
    public const string Bg = "Bg";                    // 窗口/主背景
    public const string Panel = "Panel";              // 面板底（侧边栏、属性）
    public const string PanelAlt = "PanelAlt";        // 次级面板底（分组头、卡片）
    public const string PanelDeep = "PanelDeep";      // 更深的底（对话框、输入框）
    public const string Border = "Border";            // 分隔线/描边
    public const string Text = "Text";                // 主文字
    public const string TextDim = "TextDim";          // 次要文字
    public const string TextHint = "TextHint";        // 提示/禁用文字
    public const string Accent = "Accent";            // 强调蓝
    public const string AccentHover = "AccentHover";
    public const string Hover = "Hover";              // 悬停底
    public const string Selected = "Selected";        // 选中底
    public const string GridLine = "GridLine";        // 网格线/分隔条
    public const string GhostBg = "GhostBg";          // 次级按钮底
    public const string GhostHover = "GhostHover";    // 次级按钮悬停
    public const string PrimaryHover = "PrimaryHover";
    public const string PrimaryPressed = "PrimaryPressed";
    public const string Danger = "Danger";            // 危险按钮红
    public const string DangerHover = "DangerHover";
    public const string DangerPressed = "DangerPressed";
    public const string Disabled = "Disabled";        // 禁用控件底

    private static readonly Dictionary<string, (Color Dark, Color Light)> Colors = new()
    {
        [Bg]         = (C(0x1E, 0x1E, 0x1E), C(0xF5, 0xF5, 0xF7)),
        [Panel]      = (C(0x25, 0x25, 0x26), C(0xFF, 0xFF, 0xFF)),
        [PanelAlt]   = (C(0x2A, 0x2A, 0x2E), C(0xEE, 0xEE, 0xF2)),
        [PanelDeep]  = (C(0x23, 0x23, 0x26), C(0xE3, 0xE3, 0xE8)),
        [Border]     = (C(0x3F, 0x3F, 0x44), C(0xD0, 0xD0, 0xD6)),
        [Text]       = (C(0xE6, 0xE6, 0xEA), C(0x1C, 0x1C, 0x1E)),
        [TextDim]    = (C(0x9D, 0x9D, 0x9D), C(0x5A, 0x5A, 0x62)),
        [TextHint]   = (C(0x77, 0x77, 0x7C), C(0x8A, 0x8A, 0x92)),
        [Accent]     = (C(0x0A, 0x84, 0xFF), C(0x0A, 0x84, 0xFF)),
        [AccentHover]= (C(0x2B, 0x95, 0xFF), C(0x2B, 0x95, 0xFF)),
        [Hover]      = (C(0x2E, 0x2E, 0x33), C(0xE4, 0xE4, 0xEA)),
        [Selected]   = (C(0x0A, 0x84, 0xFF), C(0x0A, 0x84, 0xFF)),
        [GridLine]   = (C(0x33, 0x33, 0x37), C(0xC8, 0xC8, 0xD0)),
        [GhostBg]    = (C(0x3A, 0x3A, 0x3E), C(0xE9, 0xE9, 0xEE)),
        [GhostHover] = (C(0x46, 0x46, 0x4A), C(0xDC, 0xDC, 0xE4)),
        [PrimaryHover]   = (C(0x2B, 0x95, 0xFF), C(0x2B, 0x95, 0xFF)),
        [PrimaryPressed] = (C(0x0A, 0x6C, 0xD6), C(0x0A, 0x6C, 0xD6)),
        [Danger]       = (C(0xD9, 0x3A, 0x3A), C(0xD9, 0x3A, 0x3A)),
        [DangerHover]  = (C(0xE8, 0x50, 0x50), C(0xE8, 0x50, 0x50)),
        [DangerPressed]= (C(0xBF, 0x2E, 0x2E), C(0xBF, 0x2E, 0x2E)),
        [Disabled]     = (C(0x31, 0x34, 0x37), C(0xE0, 0xE0, 0xE5)),
    };

    public static Color Get(string key, AppTheme theme)
    {
        if (!Colors.TryGetValue(key, out var pair))
            throw new ArgumentException($"未知主题色 key: {key}", nameof(key));
        return theme == AppTheme.Dark ? pair.Dark : pair.Light;
    }

    public static IEnumerable<string> Keys => Colors.Keys;

    /// <summary>GL 清屏色（0~1 float）：深色 #1E1E20 / 浅色 #E8E8EC。供 3D/2D 渲染器使用。</summary>
    public static (float R, float G, float B) ClearColor(AppTheme theme) => theme == AppTheme.Dark
        ? (0x1E / 255f, 0x1E / 255f, 0x20 / 255f)
        : (0xE8 / 255f, 0xE8 / 255f, 0xEC / 255f);

    private static Color C(byte r, byte g, byte b) => Color.FromRgb(r, g, b);
}
