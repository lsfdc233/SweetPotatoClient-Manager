using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SweetPotatoManager.Services;
using SweetPotatoManager.Services.Updates;

namespace SweetPotatoManager.Views;

public sealed record HistoryRow(string Title, string Summary, string When, string Icon, bool Warning = false,
    TimelineGroup? Group = null, TimelineEvent? Event = null, HistoryEntry? Entry = null,
    bool Child = false, bool Open = false)
{
    public string Chevron => Group == null ? "\uE76C" : Open ? "\uE70E" : "\uE70D";
    public Visibility Alert => Warning ? Visibility.Visible : Visibility.Collapsed;
    public Visibility Normal => Warning ? Visibility.Collapsed : Visibility.Visible;
    public Thickness Indent => new(Child ? 24 : 0, 0, 0, 0);
}

public sealed partial class HistoryPage : Page
{
    private readonly ManagerContext _context = AppServices.RequireContext();
    private readonly HashSet<long> _expanded = [];
    private readonly double[] _offsets = new double[4];
    private UpdateEngine? _engine;
    private CancellationTokenSource? _cancel;
    private bool Busy => _cancel != null;
    private int _tab;
    private HistoryTimeline? _timeline;
    private List<HistoryRow> _records = [];
    private HistoryEntry? _target;
    private string Root => _context.State.ClientPath;

    public HistoryPage()
    {
        InitializeComponent();
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        Loaded += async (_, _) =>
        {
            if (!_context.State.Client.Exists || !Directory.Exists(Root))
            {
                Empty.Text = "请先在安装页选择游戏实例。";
                Body.IsHitTestVisible = false;
                return;
            }
            _engine ??= new(Root, new RepositoryService());
            await ShowTab(_tab);
        };
        Unloaded += (_, _) => SavePosition();
    }

    private static TextBlock Paragraph(string text, int size = 14) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, FontSize = size, IsTextSelectionEnabled = true
    };

    private async Task Work(Func<Action<Transfer>, CancellationToken, Task> work)
    {
        if (Busy || _context.State.Busy || _engine == null) return;
        using var cancel = new CancellationTokenSource();
        _cancel = cancel;
        _context.State.Busy = true;
        foreach (var button in Tabs.Children.OfType<ToggleButton>()) button.IsEnabled = false;
        List.IsEnabled = false;
        Error.Visibility = Visibility.Collapsed;
        Bar.Visibility = Cancel.Visibility = Visibility.Visible;
        try
        {
            IProgress<Transfer> progress = new Progress<Transfer>(t =>
            {
                if (cancel == _cancel) Footer.Text = $"{t.Phase}  {t.Index} / {t.Count}";
            });
            await work(progress.Report, cancel.Token);
        }
        catch (Exception ex)
        {
            Error.Text = ex is OperationCanceledException ? "读取已取消，可点击刷新。" : "操作未完成 · " + ex.Message;
            Error.Visibility = Visibility.Visible;
            Footer.Text = "";
        }
        finally
        {
            _cancel = null;
            _context.State.Busy = false;
            foreach (var button in Tabs.Children.OfType<ToggleButton>()) button.IsEnabled = true;
            List.IsEnabled = true;
            Bar.Visibility = Cancel.Visibility = Visibility.Collapsed;
        }
    }

    private static ScrollViewer? Scroller(DependencyObject node)
    {
        if (node is ScrollViewer viewer) return viewer;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (Scroller(VisualTreeHelper.GetChild(node, i)) is { } child) return child;
        return null;
    }

    private void SavePosition()
    {
        if (Scroller(List) is { } scroll) _offsets[_tab] = scroll.VerticalOffset;
    }

    private Task ShowTab(int tab) => Work(async (_, ct) =>
    {
        _tab = tab;
        foreach (var button in Tabs.Children.OfType<ToggleButton>())
            button.IsChecked = (string)button.Tag == tab.ToString();
        Search.Visibility = tab == 2 ? Visibility.Visible : Visibility.Collapsed;
        Description.Text = tab switch
        {
            0 => "运行与操作按时间排列。展开连续记录，选择单次运行查看依据。",
            1 => "相同的 Mod 组合只列一次。要撤销单次操作，请从时间线选择记录。",
            2 => "相同内容只列一次。选择版本可查看文件并预览单项恢复。",
            _ => "每次备份单独保留，可在更新中心选择要还原的配置文件。"
        };
        Details.IsPaneOpen = false;
        List.ItemsSource = null;
        Empty.Text = "";
        Footer.Text = tab == 0 ? "正在读取本实例的运行记录…" : "正在核对历史原件…";
        if (tab == 0)
        {
            _timeline = await Task.Run(() => _engine!.Timeline(ct), ct);
            RenderTimeline();
        }
        else
        {
            _records = await Task.Run(() =>
            {
                var view = tab switch { 1 => HistoryView.Combinations, 2 => HistoryView.Versions, _ => HistoryView.Configurations };
                var entries = _engine!.History(view: view, ct: ct);
                return entries.Select(PointRow).ToList();
            }, ct);
            RenderRecords();
        }
        RestorePosition(_offsets[_tab]);
    });

    private void RestorePosition(double offset)
    {
        List.UpdateLayout();
        Scroller(List)?.ChangeView(null, offset, null, true);
    }

    private static HistoryRow PointRow(HistoryEntry entry)
    {
        var when = entry.Time.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss");
        if (entry.OnlyPath is { } path && entry.File is { } file)
        {
            var info = ComponentDetails.FromName(path, file);
            return new(info.Title, $"{info.Version} · {entry.Availability} · {file.Blob[..8]}" +
                (Planner.Disabled(path) ? " · 禁用路径" : ""), when, "\uE8F1", entry.Missing > 0, Entry: entry);
        }
        var name = entry.Complete ? "Mod 组合" : entry.Name == "配置备份" ? "配置备份" : "局部回退";
        return new($"{name} · {entry.Count} 个文件", entry.Availability, when,
            entry.Complete ? "\uE81C" : "\uE74E", entry.Missing > 0, Entry: entry);
    }

    private void RenderRecords()
    {
        var query = Search.Text.Trim();
        var rows = _records.Where(x => _tab != 2 || query.Length == 0 ||
            $"{x.Title} {x.Summary} {x.Entry?.OnlyPath} {x.Entry?.File?.Blob}".Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        List.ItemsSource = rows;
        Empty.Text = rows.Count > 0 ? "" : _tab == 2 && query != "" ? "没有匹配的版本" : "暂无记录";
        Footer.Text = $"{rows.Count} 项 · 仅预览差异，确认恢复后才会修改游戏文件。";
    }

    private static string Stamp(TimelineEvent item) => (item.Run?.Estimated == true ? "约 " : "") +
        item.Time.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss");

    private static HistoryRow EventRow(TimelineEvent item, bool nested = false) => new(item.Title, item.Summary,
        Stamp(item), item.Run == null ? item.Title.Contains("备份") ? "\uE74E" : "\uE895" :
        item.Run.Result == RunResult.Success ? "\uE73E" : "\uE9CE", item.Warning, Event: item, Child: nested);

    private void RenderTimeline()
    {
        if (_timeline == null) return;
        var rows = new List<HistoryRow>();
        foreach (var group in _timeline.Groups)
        {
            var first = group.Events[0];
            if (!group.Multiple) { rows.Add(EventRow(first)); continue; }
            var open = _expanded.Contains(first.Time.UtcTicks);
            var oldest = group.Events[^1];
            var start = oldest.Run!.Start.LocalDateTime;
            var span = (oldest.Run.Estimated ? "约 " : "") + $"{start:yyyy-MM-dd HH:mm:ss} – " + (start.Date == first.Time.LocalDateTime.Date
                ? first.Time.LocalDateTime.ToString("HH:mm:ss") : Stamp(first));
            rows.Add(new(group.Title, group.Summary, span, "\uE73E", first.Warning, Group: group, Open: open));
            if (open) rows.AddRange(group.Events.Select(x => EventRow(x, true)));
        }
        List.ItemsSource = rows;
        Empty.Text = rows.Count > 0 ? "" : "暂无可识别的运行或操作记录";
        var scan = _timeline.Scan;
        Footer.Text = $"本实例 · {scan.Runs.Count} 次运行 · 仅在本机分析。时间相邻不代表因果关系。";
        if (scan.Skipped.Count > 0)
        {
            Error.Visibility = Visibility.Visible;
            Error.Text = $"有 {scan.Skipped.Count} 项无法读取 · " + string.Join("、", scan.Skipped.Take(3));
        }
    }

    private void RowClicked(object sender, ItemClickEventArgs e) => Open((HistoryRow)e.ClickedItem);

    private void Open(HistoryRow row)
    {
        if (row.Group is { } group)
        {
            var key = group.Events[0].Time.UtcTicks;
            SavePosition();
            if (!_expanded.Add(key)) _expanded.Remove(key);
            RenderTimeline();
            RestorePosition(_offsets[0]);
            return;
        }
        _target = row.Entry ?? row.Event?.Target;
        DetailTitle.Text = row.Title;
        var body = DetailBody.Children;
        body.Clear();
        body.Add(Paragraph(row.When, 13));
        body.Add(Paragraph(row.Summary, 15));
        if (row.Event?.Run is { } run)
        {
            body.Add(Paragraph($"记录范围  {run.Start.LocalDateTime:MM-dd HH:mm:ss} – {run.End.LocalDateTime:MM-dd HH:mm:ss}" +
                (run.Estimated ? " · 日期按文件时间估算" : ""), 13));
            body.Add(Paragraph(_target == null ? "未确认当时的 Mod 组合，无法据此指定恢复点。" :
                "已记录管理器启动前的 Mod 组合。此记录不能证明该组合在其他场景中可用。"));
            if (row.Event.Changes.Length > 0)
            {
                body.Add(Paragraph("此前操作 · 仅供核对时间", 16));
                body.Add(Paragraph(string.Join("\n", row.Event.Changes), 13));
            }
            body.Add(Paragraph("判断依据", 16));
            var preview = run.Evidence.Take(2).ToList();
            body.Add(Paragraph(preview.Count == 0 ? "未找到明确的状态标记。" : string.Join("\n\n", preview), 13));
            if (run.Evidence.Length > 2)
                body.Add(new Expander { Header = $"更多原文（{run.Evidence.Length - 2} 条）",
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Content = Paragraph(string.Join("\n\n", run.Evidence.Skip(2)), 12) });
            body.Add(Paragraph("日志来源", 16));
            foreach (var source in run.Sources)
            {
                if (source == "管理器启动记录") { body.Add(Paragraph(source, 13)); continue; }
                var link = new HyperlinkButton { Content = Paragraph(source, 12), Padding = new Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
                ((TextBlock)link.Content).IsTextSelectionEnabled = false;
                ToolTipService.SetToolTip(link, "在文件夹中定位原始日志");
                link.Click += async (_, _) =>
                {
                    try
                    {
                        var path = new UpdateStore(Root).Resolve(source);
                        if (!File.Exists(path)) throw new IOException("日志已轮转，请刷新记录。");
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe",
                            $"/select,\"{path}\"") { UseShellExecute = true });
                    }
                    catch (Exception ex) { await UiHelpers.ShowAsync(XamlRoot, "无法定位日志", ex.Message); }
                };
                body.Add(link);
            }
        }
        else if (row.Event is { } operation)
        {
            body.Add(Paragraph("涉及文件", 16));
            body.Add(Paragraph(string.Join("\n", operation.Changes), 13));
        }
        else if (row.Entry is { } point)
        {
            body.Add(Paragraph("来源 · " + point.Name, 13));
            if (point.File != null)
                body.Add(Paragraph($"{point.OnlyPath}\n\nGit Blob\n{point.File.Blob}", 13));
            else if (point.StateKey != null)
                body.Add(Paragraph("组合标识  " + point.StateKey[..12], 13));
        }
        Preview.Visibility = _target?.CanPreview == true ? Visibility.Visible : Visibility.Collapsed;
        Preview.Content = _target?.CanEnable == true ? "预览重新启用" : row.Event is { Run: null, Title: not "配置备份" } ? "预览回退" : "在更新中心预览恢复";
        DetailScroll.ChangeView(null, 0, null, true);
        Details.IsPaneOpen = true;
    }

    private void PreviewClicked(object sender, RoutedEventArgs e)
    {
        if (_target?.CanPreview != true || Busy || AppServices.MainWindow is not MainWindow window) return;
        Details.IsPaneOpen = false;
        SavePosition();
        window.PreviewRestore(_target with { Enable = _target.CanEnable });
    }

    private void BodySizeChanged(object sender, SizeChangedEventArgs e)
    {
        Body.Padding = new Thickness(e.NewSize.Width < 520 ? 12 : 26, 20, e.NewSize.Width < 520 ? 12 : 26, 12);
        Tabs.Width = Math.Max(0, e.NewSize.Width - Body.Padding.Left * 2);
        Details.OpenPaneLength = Math.Min(440, e.NewSize.Width);
    }
    private void CloseClicked(object sender, RoutedEventArgs e) => Details.IsPaneOpen = false;
    private void CancelClicked(object sender, RoutedEventArgs e) => _cancel?.Cancel();
    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (_tab == 2 && !Busy) { _offsets[2] = 0; RenderRecords(); }
    }
    private async void RefreshClicked(object sender, RoutedEventArgs e)
    {
        if (Busy) return;
        SavePosition();
        await ShowTab(_tab);
    }
    private async void TabClicked(object sender, RoutedEventArgs e)
    {
        if (Busy) return;
        SavePosition();
        await ShowTab(int.Parse((string)((ToggleButton)sender).Tag));
    }
}
