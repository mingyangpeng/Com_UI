using System;
using ComUI.Core;
using System.IO;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using ComUI.Host.Shell;
using ComUI.Sdk.Ui;
namespace ComUI.Host;

public partial class App : Application
{
    public const string HostVersion = ComUI.Core.HostConfig.HostVersion;   // 单一事实来源在 Core

    /// <summary>UI 日志服务（MainWindow 构造时注入）：全局异常除写 error.log 外同步送日志面板。</summary>
    public static LogService? UiLog { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        ThemeService.Current.Initialize();
        InjectThemeResources();
        ApplyThemeVariant(ThemeService.Current.Theme);
        ThemeService.Current.ThemeChanged += t =>
        {
            ApplyThemeVariant(t);
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                (desktop.MainWindow as Shell.MainWindow)?.OnThemeChanged();
        };
    }

    /// <summary>
    /// 把 App.axaml 里同名的 SolidColorBrush 资源替换为 ThemeService 单例 Brush，
    /// 使所有 {DynamicResource Key} 在主题切换时原地刷新（无需重建控件）。
    /// </summary>
    private static void InjectThemeResources()
    {
        var res = Application.Current?.Resources;
        if (res is null) return;
        foreach (var key in ThemePalette.Keys)
        {
            var brush = ThemeService.Current.Brush(key);
            res[key] = brush;
        }
    }

    /// <summary>标准控件（TextBox/ComboBox/按钮等）随 FluentTheme 主题变体切换。</summary>
    private void ApplyThemeVariant(AppTheme theme)
    {
        RequestedThemeVariant = theme == AppTheme.Dark
            ? Avalonia.Styling.ThemeVariant.Dark
            : Avalonia.Styling.ThemeVariant.Light;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            WriteErrorLog(e.Exception);
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                WriteErrorLog(ex);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            WriteErrorLog(e.Exception);
            e.SetObserved();
        };

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static void WriteErrorLog(Exception ex)
    {
        try { UiLog?.Error($"未处理异常: {ex.GetType().Name} — {ex.Message}（详见 output/error.log）"); }
        catch { /* 日志面板失败不影响兜底 */ }
        try
        {
            var path = AppPaths.ErrorLogFile;
            File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\r\n\r\n");
        }
        catch { /* 日志失败时忽略 */ }
    }
}
