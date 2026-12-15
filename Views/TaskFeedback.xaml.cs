using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using SweetPotatoManager.Services.Updates;

namespace SweetPotatoManager.Views;

public sealed partial class TaskFeedback : UserControl
{
    private CancellationTokenSource? _source;
    public TaskFeedback() => InitializeComponent();

    internal void Start(string title, CancellationTokenSource source)
    {
        _source = source;
        Status.Text = title;
        FileName.Visibility = Visibility.Collapsed;
        Cancel.IsEnabled = true;
        Bar.IsIndeterminate = true;
        Visibility = Cancel.Visibility = Visibility.Visible;
    }

    internal void Report(Transfer t, bool showFile = true)
    {
        if (_source == null || _source.IsCancellationRequested) return;
        var index = t.Phase is "下载" or "校验" or "正在重试" ? t.Index + 1 : t.Index;
        Status.Text = t.Count > 0 ? $"{t.Phase}  ·  {index} / {t.Count}" : t.Phase;
        Bar.IsIndeterminate = t.Count == 0;
        Bar.Value = t.Percent;
        FileName.Text = t.File;
        FileName.Visibility = showFile && t.File.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (t.Phase is "应用" or "核验实际组合" or "已完成" or "保存备份") LockCancellation();
    }

    internal void LockCancellation() => Cancel.Visibility = Visibility.Collapsed;

    private void CancelClicked(object sender, RoutedEventArgs e)
    {
        Cancel.IsEnabled = false;
        Status.Text = "正在取消…";
        _source?.Cancel();
    }

    internal void Finish()
    {
        _source = null;
        Visibility = Visibility.Collapsed;
        Bar.IsIndeterminate = false;
    }
}

internal static class ListLayout
{
    internal static Thickness Padding(double width)
    {
        var gutter = width switch { < 640 => 12, < 950 => 22, _ => 36 };
        return new Thickness(gutter, 14, gutter, 12);
    }

    internal static void Conditions(TextBlock summary, TextBlock label, List<(string Text, Action Clear)> filters, Action clear)
    {
        summary.Inlines.Clear();
        summary.Visibility = filters.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        label.Text = filters.Count == 0 ? "筛选" : $"筛选 {filters.Count}";
        void Link(string text, Action action)
        {
            if (summary.Inlines.Count > 0) summary.Inlines.Add(new Run { Text = "     " });
            var link = new Hyperlink { UnderlineStyle = UnderlineStyle.None };
            link.Inlines.Add(new Run { Text = text });
            link.Click += (_, _) => action();
            summary.Inlines.Add(link);
        }
        foreach (var filter in filters) Link(filter.Text + " ×", filter.Clear);
        if (filters.Count > 1) Link("清除筛选", clear);
    }
}
