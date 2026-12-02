namespace ComUI.Sdk.Ui;

/// <summary>
/// 需要显式响应主题变更的视图（如 GL 渲染面：控件 Brush 自动跟随，但 OpenGL clear color 需手动设置）。
/// 由 MainWindow.OnThemeChanged 遍历面板视图调用。
/// </summary>
public interface IThemeAware
{
    void OnThemeChanged(AppTheme theme);
}
