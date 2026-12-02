using Avalonia.Controls;
using ComUI.Core;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using ComUI.Sdk.Ui;

namespace ComUI.Host.Views;

/// <summary>底部日志视图（紧凑行距，样式 logList 定义于 App.axaml）。</summary>
public sealed class LogView : UserControl, System.IDisposable
{
    // 日志字号初值接入分类样式（用户未设置时等价于原 12）。
    private readonly ListBox _list = new()
    {
        FontFamily = new FontFamily("Consolas, Menlo, monospace"),
        FontSize = UiStyleService.Current.FontSize(UiStyleCatalog.LogText, 12),
    };

    private static readonly Brush Dim = ThemeService.Current.AdaptiveBrush(Color.FromRgb(0x77, 0x77, 0x7C));

    public LogView()
    {
        _list.Classes.Add("logList");

        _list.ItemTemplate = BuildTemplate();

        Content = _list;

        // 用户改字号/时间戳颜色或全局缩放后即时刷新（长生命周期单例视图，Dispose 时退订）。
        UiStyleService.Current.StyleChanged += OnStyleChanged;
    }

    /// <summary>构造日志项模板；时间戳色接入 Log.Text 分类，其余语义色保持原样。</summary>
    private FuncDataTemplate<LogEntry> BuildTemplate()
    {
        var timeBrush = UiStyleService.Current.Foreground(UiStyleCatalog.LogText, Dim);
        return new FuncDataTemplate<LogEntry>((e, _) =>
        {
            if (e is null) return new Control();
            var tb = new TextBlock { TextWrapping = TextWrapping.NoWrap };
            tb.Inlines.Add(new Run { Text = e.TimeString + "  ", Foreground = timeBrush });
            tb.Inlines.Add(new Run { Text = e.LevelTag + "  ", Foreground = e.LevelBrush });
            tb.Inlines.Add(new Run { Text = e.Message });
            return tb;
        });
    }

    private void OnStyleChanged()
    {
        _list.FontSize = UiStyleService.Current.FontSize(UiStyleCatalog.LogText, 12);
        // 重新赋模板让 Avalonia 重建已生成的项容器（Run 的字色在模板里，改属性无法触达）。
        _list.ItemTemplate = BuildTemplate();
    }

    public void Dispose() => UiStyleService.Current.StyleChanged -= OnStyleChanged;

    public void Append(LogEntry e)
    {
        _list.Items.Add(e);
        if (_list.Items.Count > 1000)
            _list.Items.RemoveAt(0);
        _list.ScrollIntoView(_list.Items[^1]);
    }

    public void Clear() => _list.Items.Clear();
}
