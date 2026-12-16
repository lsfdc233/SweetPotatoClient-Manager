using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SweetPotatoManager.Services;
using SweetPotatoManager.Services.Updates;

namespace SweetPotatoManager.Views;

public sealed partial class HistoryPage : Page
{
    internal PageSearch Search { get; } = new("搜索历史、Mod 名称、ID 或文件名", "搜索历史");
    private readonly ManagerContext _context = AppServices.RequireContext();
    private readonly HashSet<string> _expanded = [];
    private readonly Dictionary<string, int> _displayed = [];
    private HistoryFilter? _shown;
    private Location? _unfiltered;
    private UpdateEngine? _engine;
    private CancellationTokenSource? _cancel;
    private bool Busy => _cancel != null;
    private HistoryTimeline? _timeline;
    private string Root => _context.State.ClientPath;
    private bool _setting;
    private int _render;
    private string? _incoming;
    private bool _createBackup;
    private readonly Stack<Location> _previous = [];
    private Location? _return;
    private sealed record Location(HistoryFilter Filter, string? Key, double Y, double Offset, bool Focus, string? FilePath = null);
    private static readonly int[] Days = [0, 1, 7, 30];

    public HistoryPage()
    {
        InitializeComponent();
        Search.Edited += FilterChanged;
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        // Direct input takes precedence over delayed virtualized-list positioning.
        AddHandler(PointerWheelChangedEvent, new PointerEventHandler((_, _) => _render++), true);
        AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => _render++), true);
        AddHandler(KeyDownEvent, new KeyEventHandler((_, _) => _render++), true);
        Loaded += async (_, _) =>
        {
            if (!_context.State.Client.Exists || !Directory.Exists(Root))
            {
                Current.Text = "";
                Empty.Text = "请先在安装页选择游戏实例。";
                Search.Enabled = Body.IsHitTestVisible = false;
                BackupButton.IsEnabled = RefreshButton.IsEnabled = FilterButton.IsEnabled = CollapseAll.IsEnabled = false;
                return;
            }
            _engine ??= new(Root, new RepositoryService());
            if (_incoming is { } path)
            {
                _incoming = null;
                _return = null;
                _previous.Clear();
                SetFilter(new(path, EventType.Version));
            }
            await Refresh(_return);
            if (_createBackup && IsLoaded && BackupButton.IsEnabled)
            {
                _createBackup = false;
                BackupClicked(BackupButton, new RoutedEventArgs());
            }
            _return = null;
        };
    }

    protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _incoming = e.Parameter as string;
        _createBackup = e.Parameter is true;
    }

    protected override void OnNavigatingFrom(Microsoft.UI.Xaml.Navigation.NavigatingCancelEventArgs e)
    {
        _return ??= Capture();
        base.OnNavigatingFrom(e);
    }

    private static TextBlock Paragraph(string text, int size = 14) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, FontSize = size, IsTextSelectionEnabled = true
    };

    private async Task Work(string title, Func<Action<Transfer>, CancellationToken, Task> work)
    {
        if (Busy || _context.State.Busy || _engine == null) return;
        using var cancel = new CancellationTokenSource();
        _cancel = cancel;
        _context.State.Busy = true;
        List.IsEnabled = Tools.IsHitTestVisible = Search.Enabled = ResetResults.IsEnabled = false;
        BackupButton.IsEnabled = RefreshButton.IsEnabled = CollapseAll.IsEnabled = FilterButton.IsEnabled = false;
        Error.Visibility = Success.Visibility = Visibility.Collapsed;
        Activity.Start(title, cancel);
        try
        {
            IProgress<Transfer> progress = new Progress<Transfer>(t =>
            {
                if (cancel == _cancel) Activity.Report(t);
            });
            await work(progress.Report, cancel.Token);
        }
        catch (Exception ex)
        {
            Error.Text = ex is OperationCanceledException ? "已取消，可点击刷新。" : "操作未完成 · " + ex.Message;
            Error.Visibility = Visibility.Visible;
            Footer.Text = "";
        }
        finally
        {
            _cancel = null;
            _context.State.Busy = false;
            Activity.Finish();
            List.IsEnabled = Tools.IsHitTestVisible = Search.Enabled = ResetResults.IsEnabled = true;
            BackupButton.IsEnabled = RefreshButton.IsEnabled = FilterButton.IsEnabled = true;
            UpdateCollapse();
        }
    }

    private async Task Refresh(Location? resume = null)
    {
        await Work("正在核对 Mod 组合与历史原件…", async (_, ct) =>
        {
            var timeline = await Task.Run(() => _engine!.Timeline(ct), ct);
            _timeline = timeline;
            Current.Text = timeline.Current is { } point ? $"当前组合 · {point.Count} 个 Mod 文件" : "当前组合待核对";
            Locate.Visibility = timeline.Current == null ? Visibility.Collapsed : Visibility.Visible;
            var good = timeline.Scan.Runs.FirstOrDefault(x => x.Result == RunResult.Success);
            LastGood.Visibility = good == null ? Visibility.Collapsed : Visibility.Visible;
            LastGood.Content = good == null ? "" : $"最近启动成功  {good.End.LocalDateTime:MM-dd HH:mm}";
            if (timeline.Scan.Skipped.Count > 0)
            {
                Error.Visibility = Visibility.Visible;
                Error.Text = $"有 {timeline.Scan.Skipped.Count} 项无法读取 · " + string.Join("、", timeline.Scan.Skipped.Take(3));
            }
        });
        if (_timeline != null) Render(resume);
    }

    private HistoryFilter Filter => new(Search.Text.Trim(), (EventType)Math.Max(0, Kinds.SelectedIndex),
        ErrorsOnly.IsChecked == true, CanRestore.IsChecked == true, LocalOnly.IsChecked == true, Days[Math.Max(0, Period.SelectedIndex)]);

    private void SetFilter(HistoryFilter filter)
    {
        _setting = true;
        Search.Text = filter.Search;
        Kinds.SelectedIndex = (int)filter.Type;
        ErrorsOnly.IsChecked = filter.Errors;
        CanRestore.IsChecked = filter.Restorable;
        LocalOnly.IsChecked = filter.Offline;
        Period.SelectedIndex = Array.IndexOf(Days, filter.Days);
        _setting = false;
    }

    private static string DateLabel(DateTime date)
    {
        var prefix = (DateTime.Today - date).Days switch { 0 => "今天 · ", 1 => "昨天 · ", _ => "" };
        return prefix + date.ToString(date.Year == DateTime.Today.Year ? "M 月 d 日" : "yyyy 年 M 月 d 日");
    }

    private void Render(Location? resume = null)
    {
        if (_timeline == null || _setting || Busy) return;
        var filter = Filter;
        if (_shown == new HistoryFilter() && filter != _shown)
            _unfiltered = Capture() with { Filter = _shown };
        if (filter == new HistoryFilter() && _shown != filter) resume ??= _unfiltered;
        _shown = filter;
        var groups = _timeline.Filter(filter);
        var rows = new List<HistoryRow>();
        for (var i = 0; i < groups.Count; i++)
        {
            var date = groups[i].Events[0].Time.LocalDateTime.Date;
            var day = i == 0 || groups[i - 1].Events[0].Time.LocalDateTime.Date != date ? DateLabel(date) : "";
            var last = i == groups.Count - 1 || groups[i + 1].Events[0].Time.LocalDateTime.Date != date;
            rows.Add(new(this, groups[i], day, Last: last));
        }
        Previous.Visibility = _previous.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        var active = new List<(string, Action)>();
        foreach (var menu in new[] { Kinds, Period })
            if (menu.SelectedIndex > 0) active.Add((menu.SelectedItem.ToString()!, () => menu.SelectedIndex = 0));
        foreach (var box in new[] { ErrorsOnly, CanRestore, LocalOnly })
            if (box.IsChecked == true) active.Add((box.Content.ToString()!, () => { box.IsChecked = false; FilterChanged(); }));
        ListLayout.Conditions(Chips, FilterCount, active, () => ClearClicked(this, new()));
        ResetResults.Visibility = rows.Count == 0 && filter != new HistoryFilter() ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = rows.Count == 0 ? "没有符合条件的历史记录" : "";
        CountLabel.Text = $"{groups.Sum(g => g.Events.Count)} 条记录";
        Footer.Text = rows.Count == 0 ? "" : filter.Type == EventType.Version
            ? "时间为记录版本的时间，恢复前会重新核对。" : "仅在本机分析。时间相邻不代表因果关系。";
        List.ItemsSource = rows;
        UpdateCollapse();
        var version = ++_render;
        if (resume == null) Scroller?.ChangeView(null, 0, null, true);
        else Restore(resume, version);
    }

    internal static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private ScrollViewer? Scroller => Descendants<ScrollViewer>(List).FirstOrDefault();
    private double Y(FrameworkElement node) => node.TransformToVisual(List).TransformPoint(new(0, 0)).Y;
    private static Button? FileButton(TimelineNode node, string? path) => path == null ? null :
        Descendants<Button>(node).FirstOrDefault(b => b.Tag as string == path);

    private Location Capture(string? key = null, string? path = null)
    {
        var nodes = Descendants<TimelineNode>(List).Where(x => x.Row != null && x.ActualHeight > 0);
        var node = key == null ? nodes.Where(x => Y(x) >= 0 && Y(x) < List.ActualHeight).MinBy(Y) :
            nodes.FirstOrDefault(x => x.Row!.Key == key);
        FrameworkElement? anchor = node == null ? null : FileButton(node, path) ?? (FrameworkElement)node;
        return new(Filter, node?.Row?.Key, anchor == null ? 0 : Y(anchor), Scroller?.VerticalOffset ?? 0, key != null, path);
    }

    private async void Restore(Location location, int version)
    {
        // Layout and virtualized containers may settle on different dispatcher turns.
        await Task.Yield();
        if (!IsLoaded || _render != version || Scroller is not { } scroll) return;
        List.UpdateLayout();
        var row = List.Items.OfType<HistoryRow>().FirstOrDefault(x => x.Key == location.Key ||
            x.Group.Events.Any(item => item.Id == location.Key));
        if (row == null) { scroll.ChangeView(null, location.Offset, null, true); return; }
        List.ScrollIntoView(row, ScrollIntoViewAlignment.Leading);
        // Nested WinUI expanders can still be animating after the first layout pass.
        foreach (var wait in new[] { 35, 240, 220 })
        {
            await Task.Delay(wait);
            if (!IsLoaded || _render != version) return;
            List.UpdateLayout();
            var node = Descendants<TimelineNode>(List).FirstOrDefault(x => x.Row?.Key == location.Key);
            if (node == null) continue;
            var button = FileButton(node, location.FilePath);
            if (location.Focus && wait == 35)
            {
                if (button != null) button.Focus(FocusState.Programmatic);
                else node.FocusHeader();
            }
            scroll.ChangeView(null, Math.Max(0, scroll.VerticalOffset + Y(button ?? (FrameworkElement)node) - location.Y), null, true);
        }
    }

    internal bool IsOpen(string key) => _expanded.Contains(key);
    internal int Displayed(string key) => _displayed.GetValueOrDefault(key);
    internal void RememberCount(string key, int count) => _displayed[key] = count;

    internal async void Toggle(TimelineNode node, string key, bool open)
    {
        if (open) _expanded.Add(key);
        else _expanded.Remove(key);
        UpdateCollapse();
        var version = ++_render;
        var top = Y(node);
        if (top < 0 || top >= List.ActualHeight || Scroller is not { } scroll) return;
        var offset = scroll.VerticalOffset;
        await Task.Delay(35);
        if (!IsLoaded || _render != version || node.Row?.Key != key || !node.IsLoaded) return;
        var delta = Y(node) - top;
        if (Math.Abs(delta) > 1 && Math.Abs(scroll.VerticalOffset - offset) > 1)
            scroll.ChangeView(null, Math.Max(0, scroll.VerticalOffset + delta), null, true);
    }

    private void Jump(string? id, string? origin = null)
    {
        if (id == null || Busy || _timeline == null) return;
        var group = _timeline.Groups.FirstOrDefault(x => x.Events.Any(item => item.Id == id));
        if (group == null) return;
        _previous.Push(Capture(origin));
        SetFilter(new());
        if (group.Multiple)
        {
            _expanded.Add(group.Id);
            var index = group.Events.FindIndex(x => x.Id == id);
            RememberCount(group.Id, Math.Max(Displayed(group.Id), index + 1));
        }
        _expanded.Add(id);
        Render(new(Filter, id, 4, 0, true));
    }

    private void LocateClicked(object sender, RoutedEventArgs e) => Jump(_timeline?.Groups.SelectMany(g => g.Events)
        .FirstOrDefault(x => x.Type == EventType.Combination && x.Target?.Current == true)?.Id);

    private void LocateGood(DateTimeOffset before, string? origin = null) => Jump(_timeline?.Groups.SelectMany(g => g.Events)
        .FirstOrDefault(x => x.Time < before && x.Run?.Result == RunResult.Success)?.Id, origin);
    private void LastGoodClicked(object sender, RoutedEventArgs e) => LocateGood(DateTimeOffset.MaxValue);

    private void PreviousClicked(object sender, RoutedEventArgs e)
    {
        if (Busy || !_previous.TryPop(out var previous)) return;
        SetFilter(previous.Filter);
        Render(previous);
    }

    private void ShowVersions(string path, string key)
    {
        _previous.Push(Capture(key, path));
        SetFilter(new(path, EventType.Version));
        Render();
    }

    private void Preview(HistoryEntry entry, string key)
    {
        if (!entry.CanPreview || Busy || AppServices.MainWindow is not MainWindow window) return;
        _return = Capture(key);
        window.PreviewRestore(entry with { Enable = entry.CanEnable });
    }

    private void BodySizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < 570;
        Body.Padding = ListLayout.Padding(e.NewSize.Width);
        Grid.SetRow(LastGood, narrow ? 1 : 0);
        Grid.SetColumn(LastGood, narrow ? 0 : 1);
        Grid.SetColumnSpan(LastGood, narrow ? 2 : 1);
    }

    private void UpdateCollapse() =>
        CollapseAll.IsEnabled = !Busy && List.Items.OfType<HistoryRow>().Any(row => IsOpen(row.Key));

    private void ResetResultsClicked(object sender, RoutedEventArgs e)
    {
        SetFilter(new());
        Render();
    }

    private void CollapseClicked(object sender, RoutedEventArgs e)
    {
        var resume = Capture();
        _expanded.Clear();
        _displayed.Clear();
        Render(resume);
    }

    private void ClearClicked(object sender, RoutedEventArgs e)
    {
        FilterMenu.Hide();
        SetFilter(new(Search.Text));
        Render();
    }

    private void FilterChanged()
    {
        if (!_setting && _timeline != null && _shown != Filter) Render();
    }

    private void FilterClicked(object sender, RoutedEventArgs e) => FilterChanged();
    private void KindChanged(object sender, SelectionChangedEventArgs e) => FilterChanged();
    private async void RefreshClicked(object sender, RoutedEventArgs e)
    {
        if (!Busy) await Refresh(Capture());
    }
}
