using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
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
    protected override DataTemplate SelectTemplateCore(object item) => item is ComponentGroup ? Header : Item;
    protected override DataTemplate SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}

public sealed class ComponentGroup(string name, UpdateItem[] items, bool expanded) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Name { get; } = name;
    public UpdateItem[] Items { get; } = items;
    public bool Expanded { get; private set; } = expanded;
    public string Label => $"{Name} ({Items.Length})";
    public string Chevron => Expanded ? "\uE70E" : "\uE70D";
    public string ToggleName => (Expanded ? "折叠" : "展开") + Name;
    public bool HasBatch => Name == "推荐更新" && Items.Any(x => x.Selected && x.CanCheck);
    public string BatchLabel => Items.All(x => x.Selected) ? "全部应用" : $"应用已选 ({Items.Count(x => x.Selected)})";
    public string Icon => Name switch
    {
        "推荐更新" => "\uEA18", "可能关联" => "\uE71B", "玩家自装" => "\uE77B",
        "已忽略" => "\uED1A", "需要确认" => "\uE946", "恢复" => "\uE81C",
        "已完成" => "\uE73E", _ => "\uE8A9"
    };
    public string Caption => Name switch
    {
        "推荐更新" => "按整合包清单更新，变更前会备份原件",
        "可能关联" => "文件名相似，可分别勾选新增和禁用",
        "玩家自装" => "默认保留，禁用后可从历史中恢复",
        "需要确认" => "本地有改动或缺少原件，请逐项确认",
        "已忽略" => "在项目的更多操作中取消忽略",
        "已完成" => "已保存恢复点，可从历史中撤回",
        "恢复" => "选择需要恢复的内容",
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
    private bool _filtering;
    private IEnumerable<UpdateItem> VisibleChoices => _sections.Where(x => x.Name != "已忽略")
        .SelectMany(x => x.Items);

    private static string GroupFor(UpdateItem row) => row.Status == "已完成" ? "已完成" :
        row.Ignore != "" ? "已忽略" : row.PairHint != "" ? "可能关联" :
        row.Personal ? "玩家自装" : row.Review || !row.Selectable ? "需要确认" :
        row.Kind == Change.Restore ? "恢复" : "推荐更新";

    private void ShowGroups(IEnumerable<UpdateItem> items)
    {
        string[] order = ["推荐更新", "恢复", "可能关联", "需要确认", "玩家自装", "已忽略"];
        _sections = items.GroupBy(GroupFor).OrderBy(g => Array.IndexOf(order, g.Key))
            .Select(g => new ComponentGroup(g.Key, g.ToArray(),
                _expansion.GetValueOrDefault(g.Key, _filtering || g.Any(x => x.Selected) ||
                    g.Key is "推荐更新" or "可能关联" or "恢复" or "已完成"))).ToList();
        RenderGroups();
    }

    // One virtualized list keeps the same scroll surface for headers, notes and rows.
    private void RenderGroups()
    {
        var entries = new List<object>();
        foreach (var section in _sections)
        {
            entries.Add(section);
            if (section.Expanded) entries.AddRange(section.Items);
        }
        Rows.ItemsSource = entries;
    }

    private void ToggleGroup(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ComponentGroup group }) return;
        group.Toggle();
        _expansion[group.Name] = group.Expanded;
        RenderGroups();
        Rows.ScrollIntoView(group);
    }

    private async void ApplyGroup(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ComponentGroup { HasBatch: true } group })
            await ApplySubsetAsync(group.Items.Where(x => x.Selected && x.CanCheck).ToHashSet());
    }

    private void PageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var gutter = e.NewSize.Width switch { < 640 => 10, < 950 => 22, _ => 36 };
        PageGrid.Padding = new Thickness(gutter, 10, gutter, 12);
    }

    private void RowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var grid = (Grid)sender;
        var size = e.NewSize.Width;
        var compact = size < 570;
        grid.ColumnSpacing = compact ? 5 : 10;
        grid.ColumnDefinitions[3].Width = compact ? new GridLength(0) : new GridLength(1.65, GridUnitType.Star);
        grid.ColumnDefinitions[4].Width = size < 455 ? new GridLength(0) : new GridLength(1.8, GridUnitType.Star);
        foreach (var child in grid.Children)
        {
            if (child is Button action && Grid.GetColumn(action) == 5)
                action.Width = size switch { < 540 => 70, < 760 => 90, _ => 120 };
        }
    }

    private void RowMenuClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: UpdateItem row } button || Busy) return;
        var menu = new MenuFlyout();
        void Add(string title, RoutedEventHandler onClick)
        {
            var entry = new MenuFlyoutItem { Text = title };
            entry.Click += onClick;
            menu.Items.Add(entry);
        }
        Add("查看详情", (_, _) => DetailsClicked(button, e));
        if (row.HasNotes) Add("版本说明", (_, _) => ReadNotesClicked(button, e));
        if (_plan is { Mode: PlanMode.Update } plan && row.Selectable)
        {
            if (row.Ignore != "") Add("取消忽略", async (_, _) => await RememberAsync(row, ""));
            else
            {
                Add("忽略此次发布", async (_, _) => await RememberAsync(row, plan.Target));
                Add("持续忽略此操作", async (_, _) => await RememberAsync(row, "*"));
            }
        }
        Add("历史与恢复", HistoryClicked);
        menu.ShowAt(button);
    }

    private async Task RememberAsync(UpdateItem item, string rule)
    {
        if (_plan == null || Busy) return;
        var previous = item.Ignore;
        item.Ignore = rule;
        try
        {
            _engine!.SaveRules(_plan);
            if (item.Ignore != "") item.Selected = false;
            FilterRows();
        }
        catch (Exception ex) { item.Ignore = previous; await UiHelpers.ShowAsync(XamlRoot, "保存失败", ex.Message); }
    }

    private async void ReadNotesClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: UpdateItem item } || Busy) return;
        var content = new StackPanel { Spacing = 10, MaxWidth = 450 };
        foreach (var note in item.Notes)
        {
            content.Children.Add(Paragraph(note.Message));
            content.Children.Add(new HyperlinkButton { Content = "打开提交 " + note.Sha[..8], NavigateUri = note.Link });
        }
        await new ContentDialog { XamlRoot = XamlRoot, Title = item.Title + " · 版本说明", CloseButtonText = "关闭",
            Content = new ScrollViewer { Content = content, MaxHeight = 430 } }.ShowAsync();
    }
}
