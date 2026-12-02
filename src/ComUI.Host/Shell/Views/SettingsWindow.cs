using Avalonia;
using Avalonia.Controls;
using ComUI.Sdk.Ui;

namespace ComUI.Host.Views;

/// <summary>
/// 设置弹窗：由「文件 → 设置」菜单打开，独立窗口（非侧边栏）。
/// 内容复用 SettingsView；主题切换即时生效，窗口色由 ThemeService 共享 Brush 自动跟随。
/// </summary>
public sealed class SettingsWindow : Window
{
    private readonly SettingsView _settingsView = new();

    public SettingsWindow()
    {
        Title = "设置";
        Width = 560;
        Height = 760;
        MinWidth = 440;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        CanResize = true;
        Classes.Add("dialog");

        // SettingsView 自带 Panel 背景；用 Border 兜底窗口底色，主题切换由共享 Brush 自动刷新
        Content = new Border
        {
            Background = ThemeService.Current.Brush(ThemePalette.Panel),
            Child = _settingsView,
        };
        // 关闭时退订主题/样式事件，避免历史弹窗实例被长期持有反复刷新
        Closing += (_, _) => _settingsView.Dispose();
    }
}
