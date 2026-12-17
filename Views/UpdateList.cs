using SweetPotatoManager.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SweetPotatoManager.Services.Updates;
using System.ComponentModel;

namespace SweetPotatoManager.Views;

public sealed class ShowWhen : IValueConverter
{
    public object Convert(object value, Type type, object parameter, string language) =>
        value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type type, object parameter, string language) =>
        throw new NotSupportedException();
}

public sealed class UpdateTemplateSelector : DataTemplateSelector
{
    public DataTemplate Header { get; set; } = null!;
    public DataTemplate Item { get; set; } = null!;
    public DataTemplate Pair { get; set; } = null!;
    protected override DataTemplate SelectTemplateCore(object item) => item switch
    {
        ComponentGroup => Header, VersionPair => Pair, _ => Item
    };
    protected override DataTemplate SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}

public sealed record VersionPair(UpdateItem Add, UpdateItem Disable)
{
    public UpdateItem[] Actions => [Add, Disable];
    public bool CanApply => Add.CanCheck && Disable.CanCheck;
}

public sealed class ComponentGroup(string name, UpdateItem[] items, bool expanded, bool filtered, bool restoring) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Name { get; } = name;
    public UpdateItem[] Items { get; } = items;
    public bool Expanded { get; private set; } = expanded;
    public string Label => $"{Name} ({Items.Length})";
    public string Chevron => Expanded ? "\uE70E" : "\uE70D";
    public string ToggleName => (Expanded ? "折叠" : "展开") + Name;
    public bool HasBatch => Items.Any(x => x.Selected && x.CanCheck);
    public string BatchLabel => (restoring ? "恢复" : "应用") + (filtered ? "组内已选" : "本组已选") + $" ({Items.Count(x => x.Selected && x.CanCheck)})";
    public string Icon => Name switch
    {
        "推荐更新" => "\uEA18", "可能关联" => "\uE71B", "玩家自装" => "\uE77B",
        "已忽略" => "\uED1A", "需要确认" => "\uE946", "恢复" => "\uE81C",
        _ => "\uE8A9"
    };
    public string Caption => Name switch
    {
        "推荐更新" => "按整合包清单更新，变更前会备份原件",
        "可能关联" => "仅名称相似，新增和禁用可分别选择",
        "玩家自装" => "默认保留，禁用后可从历史中恢复",
        "需要确认" => "本地有改动或缺少原件，请逐项确认",
        "已忽略" => "在项目的更多操作中取消忽略",
        "恢复" => "选择要还原的文件，确认后才写入",
        _ => "配置、脚本和资源文件"
    };

    public void Toggle()
    {
        Expanded = !Expanded;
        PropertyChanged?.Invoke(this, new(nameof(Chevron)));
        PropertyChanged?.Invoke(this, new(nameof(ToggleName)));
    }

    public void RefreshBatch()
    {
        PropertyChanged?.Invoke(this, new(nameof(HasBatch)));
        PropertyChanged?.Invoke(this, new(nameof(BatchLabel)));
    }
}

public sealed partial class ClientPage
{
    private readonly Dictionary<string, bool> _expansion = [];
    private List<ComponentGroup> _sections = [];

    private readonly Dictionary<string, bool> _filteredExpansion = [];
    private bool _filtering;
    private Anchor? _unfiltered;
    private IEnumerable<UpdateItem> VisibleChoices => _sections.SelectMany(x => x.Items).Where(x => x.CanCheck);
    private Dictionary<string, bool> Expansion => _filtering ? _filteredExpansion : _expansion;
    private sealed record Filters(string Search, int File, int Action, int State);
    private Filters CurrentFilters => new(Search.Text, FileFilter.SelectedIndex, ActionFilter.SelectedIndex, StateFilter.SelectedIndex);
    private sealed record Anchor(double Offset, string? Key, int Index, Control? Control);
    private sealed record PageState(UpdatePlan? Plan, Filters Filters, Dictionary<string, bool> Groups,
        Dictionary<string, bool> Filtered, Anchor Position, Anchor? Unfiltered, Filters? BeforeSelected, PreviousFilter? BeforeView);
    private Filters? _beforeSelected;
    private sealed record PreviousFilter(Anchor Position, Dictionary<string, bool> Expanded);
    private PreviousFilter? _beforeSelectedView;
    private PageState? _returnTo;

    private string GroupFor(UpdateItem row) =>
        row.Ignore != "" ? "已忽略" : row.PairHint != "" ? "可能关联" :
        row.Personal ? "玩家自装" : row.Review || !row.Selectable ? "需要确认" :
        Restoring || row.Kind == Change.Restore ? "恢复" : "推荐更新";

    private void ShowGroups(IEnumerable<UpdateItem> items, Anchor? anchor)
    {
        string[] order = ["推荐更新", "恢复", "可能关联", "需要确认", "玩家自装", "已忽略"];
        _sections = items.GroupBy(GroupFor).OrderBy(g => Array.IndexOf(order, g.Key))
            .Select(g => new ComponentGroup(g.Key, g.ToArray(),
                Expansion.GetValueOrDefault(g.Key, _filtering || g.Any(x => x.Selected) ||
                    g.Key is "推荐更新" or "可能关联" or "恢复"), _filtering, Restoring)).ToList();
        RenderGroups(anchor);
    }

    private static T? FindChild<T>(DependencyObject? node) where T : DependencyObject
    {
        if (node == null) return null;
        if (node is T match) return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (FindChild<T>(VisualTreeHelper.GetChild(node, i)) is { } found) return found;
        return null;
    }

    private static string? Key(object? row) => row switch
    {
        UpdateItem item => item.SelectionKey,
        VersionPair pair => pair.Add.SelectionKey,
        ComponentGroup group => group.Name,
        _ => null
    };

    private Anchor Position(Control? origin = null)
    {
        var control = origin ?? FocusManager.GetFocusedElement(XamlRoot) as Control;
        var key = Key(control?.DataContext);
        return new(FindChild<ScrollViewer>(Rows)?.VerticalOffset ?? 0, key,
            key == null ? -1 : Rows.Items.ToList().FindIndex(x => Key(x) == key), control);
    }

    private PageState CaptureState(Control? origin = null) => new(_plan, CurrentFilters, new(_expansion),
        new(_filteredExpansion), Position(origin), _unfiltered, _beforeSelected, _beforeSelectedView);

    private void RestorePosition(Anchor position)
    {
        var source = Rows.ItemsSource;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (Rows.ItemsSource != source || !IsLoaded) return;
            Rows.UpdateLayout();
            var scroller = FindChild<ScrollViewer>(Rows);
            scroller?.ChangeView(null, position.Offset, null, true);
            Rows.UpdateLayout();
            int restoreIndex = -1;
            if (position.Key != null)
            {
                var index = Rows.Items.ToList().FindIndex(x => Key(x) == position.Key);
                if (index < 0 && position.Index >= 0) index = Math.Min(position.Index, Rows.Items.Count - 1);
                if (index >= 0)
                {
                    restoreIndex = index;
                    if (Rows.ContainerFromIndex(index) == null)
                    {
                        Rows.ScrollIntoView(Rows.Items[index]);
                        Rows.UpdateLayout();
                    }
                    var container = Rows.ContainerFromIndex(index);
                    var control = position.Control is CheckBox ? (Control?)FindChild<CheckBox>(container) : FindChild<Button>(container);
                    (control ?? container as Control)?.Focus(FocusState.Programmatic);
                }
                else (AppServices.MainWindow as MainWindow)?.FocusWindowSearch();
            }
            else if (position.Control is { IsLoaded: true, IsEnabled: true, Visibility: Visibility.Visible } target)
                target.Focus(FocusState.Programmatic);
            else if (position.Control != null)
                (AppServices.MainWindow as MainWindow)?.FocusWindowSearch();
            // Focus and virtualization both schedule a bring-into-view during layout.
            // Apply the saved offset after that layout instead of racing it.
            if (scroller == null || position.Offset <= 0) return;
            var root = XamlRoot.Content;
            var settle = DispatcherQueue.CreateTimer();
            settle.IsRepeating = false;
            settle.Interval = TimeSpan.FromMilliseconds(220);
            var corrections = 0;
            PointerEventHandler? inputHandler = null;
            KeyEventHandler? keyHandler = null;
            inputHandler = OnInput;
            keyHandler = OnKey;
            void Finish()
            {
                settle.Stop();
                scroller.ViewChanged -= OnChange;
                root.RemoveHandler(PointerWheelChangedEvent, inputHandler);
                root.RemoveHandler(PointerPressedEvent, inputHandler);
                root.RemoveHandler(KeyDownEvent, keyHandler);
            }
            void OnInput(object sender, PointerRoutedEventArgs args) => Finish();
            void OnKey(object sender, KeyRoutedEventArgs args) => Finish();
            void OnChange(object? sender, ScrollViewerViewChangedEventArgs args)
            {
                if (args.IsIntermediate || Rows.ItemsSource != source) Finish();
                else settle.Start();
            }
            settle.Tick += (_, _) =>
            {
                // Variable-height items may be measured in several batches. A later
                // batch can adjust the offset again after the initial ChangeView.
                var offset = Math.Min(position.Offset, scroller.ScrollableHeight);
                if (Rows.ItemsSource != source || !IsLoaded || Math.Abs(scroller.VerticalOffset - offset) < 1 ||
                    ++corrections > 3)
                {
                    Finish();
                    // A variable-height row may have been recycled during the scroll correction.
                    if (Rows.ItemsSource == source && IsLoaded && restoreIndex >= 0 &&
                        position.Control is CheckBox && Rows.ContainerFromIndex(restoreIndex) is FrameworkElement row &&
                        FindChild<CheckBox>(row) is { IsEnabled: true } checkbox)
                    {
                        var y = checkbox.TransformToVisual(Rows).TransformPoint(new(0, 0)).Y;
                        if (y >= 0 && y + checkbox.ActualHeight <= Rows.ActualHeight)
                            checkbox.Focus(FocusState.Programmatic);
                    }
                    return;
                }
                scroller.ChangeView(null, offset, null, true);
                settle.Start();
            };
            root.AddHandler(PointerWheelChangedEvent, inputHandler, true);
            root.AddHandler(PointerPressedEvent, inputHandler, true);
            root.AddHandler(KeyDownEvent, keyHandler, true);
            scroller.ViewChanged += OnChange;
            settle.Start();
        });
    }

    private void RenderGroups(Anchor? position)
    {
        var entries = new List<object>();
        foreach (var section in _sections)
        {
            entries.Add(section);
            if (!section.Expanded) continue;
            var members = section.Items.ToHashSet();
            foreach (var item in section.Items)
            {
                if (item.Counterpart is not { } other || !members.Contains(other)) entries.Add(item);
                else if (item.Kind == Change.Add) entries.Add(new VersionPair(item, other));
            }
        }
        Rows.ItemsSource = entries;
        if (position != null) RestorePosition(position);
    }

    private void ToggleGroup(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ComponentGroup group } button) return;
        var anchor = Position(button);
        group.Toggle();
        Expansion[group.Name] = group.Expanded;
        RenderGroups(anchor);
        Summarize();
    }

    private async void ApplyGroup(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ComponentGroup { HasBatch: true } group } button)
            await ConfirmAsync(group.Items.Where(x => x.Selected), group.Name + (_filtering ? " · 仅本组筛选结果" : " · 仅本组已选"), button);
    }

    private async void PairClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: VersionPair pair } button)
            await ConfirmAsync(pair.Actions, "仅此 Mod · 新增与禁用", button);
    }

    private void PageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        PageGrid.Padding = ListLayout.Padding(width);
        Details.OpenPaneLength = Math.Min(418, width);
        Grid.SetColumnSpan(Totals, width < 560 ? 3 : 1);
        foreach (var control in new Control[] { ViewChosen, RetryButton, ApplyButton })
            Grid.SetRow(control, width < 560 ? 1 : 0);
        FilterLabel.Visibility = Visible(width >= 380);
    }

    private void RowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var grid = (Grid)sender;
        var size = e.NewSize.Width;
        var compact = size < 570;
        var narrow = size < 465;
        grid.ColumnSpacing = compact ? 5 : 10;
        grid.ColumnDefinitions[2].Width = compact ? new GridLength(0) : new GridLength(1.1, GridUnitType.Star);
        grid.ColumnDefinitions[3].Width = narrow ? new GridLength(0) : new GridLength(1.6, GridUnitType.Star);
        foreach (var child in grid.Children)
        {
            if (child is Button action && Grid.GetColumn(action) == 4)
                action.Width = size switch { < 540 => 72, < 760 => 86, _ => 106 };
            if (child is StackPanel { Tag: "Status" } status)
            {
                Grid.SetRow(status, narrow ? 1 : 0);
                Grid.SetColumn(status, narrow ? 1 : 3);
                Grid.SetColumnSpan(status, narrow ? 5 : 1);
                status.Margin = narrow ? new Thickness(54, 3, 0, 0) : new Thickness(0);
            }
        }
    }

    private void SetFilters(Filters filters)
    {
        _batch = true;
        Search.Text = filters.Search;
        FileFilter.SelectedIndex = filters.File;
        ActionFilter.SelectedIndex = filters.Action;
        StateFilter.SelectedIndex = filters.State;
        _batch = false;
    }

    private void ShowChips()
    {
        var filters = new List<(string, Action)>();
        foreach (var filter in new[] { FileFilter, ActionFilter, StateFilter })
            if (filter.SelectedIndex > 0) filters.Add((filter.SelectedItem.ToString()!, () => filter.SelectedIndex = 0));
        ListLayout.Conditions(Chips, FilterLabel, filters, () => ClearFilters(this, new()));
    }

    private void FilterRows(Anchor? anchor = null)
    {
        if (_batch || _plan == null) return;
        var f = CurrentFilters;
        var filtering = f.Search.Length != 0 || f.File > 0 || f.Action > 0 || f.State > 0;
        if (!_filtering && filtering) _unfiltered = Position();
        if (_filtering && !filtering) anchor ??= _unfiltered;
        _filtering = filtering;
        var list = _plan.Items.Where(x =>
            (x.Title.Contains(f.Search, StringComparison.OrdinalIgnoreCase) ||
             x.VersionText.Contains(f.Search, StringComparison.OrdinalIgnoreCase) ||
             x.Name.Contains(f.Search, StringComparison.OrdinalIgnoreCase) ||
             x.Description.Contains(f.Search, StringComparison.OrdinalIgnoreCase)) &&
            (f.File <= 0 || x.Category == FileFilter.SelectedItem.ToString()) &&
            (f.Action <= 0 || x.Action == ActionFilter.SelectedItem.ToString() || f.Action == 3 && x.Counterpart != null) &&
            (f.State switch
            {
                1 => x.Selected && x.CanCheck, 2 => !x.Selected && x.CanCheck, 3 => x.Review || !x.Selectable,
                4 => x.Personal, 5 => x.Ignore != "", 6 => x.PairHint != "", _ => true
            })).ToList();
        ShowChips();
        ShowGroups(list, anchor);
        ResetResults.Visibility = Visible(list.Count == 0 && _plan.Items.Count > 0 && _filtering);
        Empty.Text = list.Count > 0 ? "" : _plan.Items.Count == 0 ? "未发现差异" : "当前筛选下没有项目";
        Subtitle.Text = _filtering ? $"显示 {list.Count} / {_plan.Items.Count} 项" :
            _plan.Items.Count == 0 ? "没有需要处理的变更" :
            Restoring ? $"预览 {list.Count} 项差异，确认后才会修改文件" :
            $"{list.Count} 项差异   ·   推荐 {list.Count(x => x.Default && x.CanCheck)} 项   ·   玩家自装 {list.Count(x => x.Personal)} 项默认保留";
        Summarize();
    }

    private void ChangeSelection(Action change)
    {
        if (Busy || _plan == null) return;
        _batch = true;
        change();
        _batch = false;
        ClearRetry();
        if (StateFilter.SelectedIndex is 1 or 2) FilterRows(Position());
        else Summarize();
    }

    private void ToggleResults(object sender, RoutedEventArgs e) => ChangeSelection(() =>
    {
        // A mixed set always becomes all selected, independent of CheckBox's native three-state cycle.
        var rows = VisibleChoices.ToArray();
        var select = rows.Any(x => !x.Selected);
        foreach (var row in rows) row.Selected = select;
    });

    private void ResetClicked(object sender, RoutedEventArgs e) => ChangeSelection(() => _plan!.ResetChoices());
    private void ClearClicked(object sender, RoutedEventArgs e) =>
        ChangeSelection(() => { foreach (var row in _plan!.Items) row.Selected = false; });

    private void ViewChosenClicked(object sender, RoutedEventArgs e)
    {
        Anchor? position = null;
        if (_beforeSelected != null)
        {
            SetFilters(_beforeSelected);
            _beforeSelected = null;
            if (_beforeSelectedView is { } view)
            {
                position = view.Position;
                _filteredExpansion.Clear();
                foreach (var (key, open) in view.Expanded) _filteredExpansion[key] = open;
                _beforeSelectedView = null;
            }
        }
        else
        {
            _beforeSelectedView = new(Position(), new(_filteredExpansion));
            _beforeSelected = CurrentFilters;
            SetFilters(new("", 0, 0, 1));
            _filteredExpansion.Clear();
        }
        FilterRows(position);
    }

    private void ClearFilters(object sender, RoutedEventArgs e) => ResetFilters(Search.Text);
    private void ResetResultsClicked(object sender, RoutedEventArgs e) => ResetFilters("");

    private void ResetFilters(string query)
    {
        _beforeSelected = null;
        _beforeSelectedView = null;
        SetFilters(new(query, 0, 0, 0));
        FilterRows();
    }

    private void FiltersEdited()
    {
        if (_batch || _plan == null) return;
        if (_beforeSelected != null && CurrentFilters != new Filters("", 0, 0, 1))
        {
            _beforeSelected = null;
            _beforeSelectedView = null;
        }
        _filteredExpansion.Clear();
        FilterRows();
    }

    private void FilterChanged(object sender, SelectionChangedEventArgs e) => FiltersEdited();
}
