using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SweetPotatoManager.Services;

namespace SweetPotatoManager.Views;

public sealed partial class GameSettingsPage
{
    private readonly ObservableCollection<ConfigListItem> _directory = [];
    private ScrollViewer? _directoryScroll;
    private ConfigListItem? _activeOwner;
    private bool _locating;

    // 归属不可靠的配置仍可单独打开，不把整个 config 目录一次解析成 Minecraft 的字段。
    private static string SectionKey(ConfigFileEntry entry) =>
        entry.IsModOwner ? "mod:" + entry.OwnerId : "file:" + entry.FullPath;

    private static ConfigFileEntry[] FilesFor(ConfigWorkspace workspace, ConfigFileEntry selected) =>
        workspace.Files.Where(f => SectionKey(f).Equals(SectionKey(selected), StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray();

    private void BuildDirectory(ConfigWorkspace workspace)
    {
        _activeOwner = null;
        _directory.Clear();
        var groups = workspace.Files.GroupBy(SectionKey, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.First().Format == ConfigFileFormat.Options ? 0 : g.First().IsModOwner ? 1 : 2)
            .ThenBy(g => g.First().OwnerName, StringComparer.CurrentCultureIgnoreCase);
        foreach (var group in groups)
        {
            var first = group.OrderBy(x => x.RelativePath, StringComparer.OrdinalIgnoreCase).First();
            var minecraft = first.Format == ConfigFileFormat.Options;
            _directory.Add(new ConfigListItem
            {
                Entry = first,
                Title = minecraft ? "Minecraft" : first.IsModOwner ? first.OwnerName : RelativeTitle(first),
                Badge = minecraft ? "本体" : first.IsModOwner ? $"{group.Count()} 文件" : "未归属",
            });
        }
    }

    private void ShowFileList()
    {
        if (_workspace == null) return;
        FileList.ItemsSource = _directory;
        var owner = _selected == null ? null : _directory.FirstOrDefault(x => x.Anchor == null &&
            x.Entry != null && SectionKey(x.Entry).Equals(SectionKey(_selected), StringComparison.OrdinalIgnoreCase));
        var oldOffset = RowOffset(owner);
        for (int i = _directory.Count - 1; i >= 0; i--)
            if (_directory[i].Anchor != null) _directory.RemoveAt(i);
        _activeOwner = owner;
        if (owner != null)
        {
            var at = _directory.IndexOf(owner) + 1;
            foreach (var doc in _documents)
            {
                var multi = _headers.TryGetValue(doc.Entry, out var header);
                if (multi)
                    _directory.Insert(at++, new ConfigListItem { Entry = doc.Entry, Title = "　" + doc.Entry.FileName,
                        Badge = doc.Entry.FormatLabel, Anchor = header });
                foreach (var group in _groupViews.Where(g => g.Document == doc && g.Group.Path.Length != 0))
                    _directory.Insert(at++, new ConfigListItem { Entry = doc.Entry, Title = "　" + group.Group.Title,
                        Badge = group.Group.Fields.Count.ToString(), Anchor = group.Expander });
            }
            FileList.SelectedItem = owner;
            FileList.UpdateLayout();
            if (oldOffset != null && RowOffset(owner) is double current && _directoryScroll != null)
                _directoryScroll.ChangeView(null, _directoryScroll.VerticalOffset + current - oldOffset.Value, null, true);
            else FileList.ScrollIntoView(owner);
        }
        ListSummary.Text = _workspace.Files.Count == 0 ? _workspace.Warnings.FirstOrDefault() ?? "未发现配置文件" :
            $"{_workspace.Files.Where(f => f.IsModOwner).Select(f => f.OwnerId).Distinct().Count()} 个 Mod · {_workspace.Files.Count} 个文件";
        ToolTipService.SetToolTip(ListSummary, string.Join(Environment.NewLine, _workspace.Warnings));
        RefreshFades();
    }

    private double? RowOffset(ConfigListItem? row) =>
        row != null && FileList.ContainerFromItem(row) is FrameworkElement item
            ? item.TransformToVisual(FileList).TransformPoint(default).Y : null;

    private async void DirectoryClick(object sender, ItemClickEventArgs e)
    {
        if (_saving || e.ClickedItem is not ConfigListItem { Entry: { } entry } item) return;
        if (FileList.ItemsSource != _directory) { JumpToSearchHit(item); return; }
        ShowDirectory(false);
        if (item.Anchor is { } anchor)
        {
            if (anchor is Expander group) group.IsExpanded = true;
            FieldsHost.UpdateLayout();
            ScrollTo(anchor);
            return;
        }
        if (_activeOwner == item && _document != null)
        {
            FieldsScroll.ChangeView(null, 0, null);
            return;
        }
        await OpenEntryAsync(entry, null);
    }

    private void ScrollTo(FrameworkElement anchor)
    {
        if (!FieldsHost.Children.Contains(anchor)) return;
        var offset = anchor.TransformToVisual(FieldsHost).TransformPoint(default).Y;
        _locating = true;
        if (!FieldsScroll.ChangeView(null, Math.Min(offset, FieldsScroll.ScrollableHeight), null,
                !new Windows.UI.ViewManagement.UISettings().AnimationsEnabled))
            _locating = false;
    }

    private void FieldsViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!e.IsIntermediate) _locating = false;
        if (_locating || _activeOwner == null || _document == null || FileList.ItemsSource != _directory) return;
        var current = _activeOwner;
        foreach (var row in _directory)
        {
            if (row.Anchor == null) continue;
            if (row.Anchor.TransformToVisual(FieldsHost).TransformPoint(default).Y > FieldsScroll.VerticalOffset + 6) break;
            current = row;
        }
        if (ReferenceEquals(FileList.SelectedItem, current)) return;
        FileList.SelectedItem = current;
        FileList.ScrollIntoView(current);
    }

    private void DirectoryLoaded(object sender, object e)
    {
        static ScrollViewer? Locate(DependencyObject element)
        {
            if (element is ScrollViewer scroll) return scroll;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
                if (Locate(VisualTreeHelper.GetChild(element, i)) is { } result) return result;
            return null;
        }
        if (_directoryScroll == null && Locate(FileList) is { } list)
        {
            _directoryScroll = list;
            list.ViewChanged += (_, _) => RefreshFades();
            list.SizeChanged += (_, _) => RefreshFades();
            list.RegisterPropertyChangedCallback(ScrollViewer.ScrollableHeightProperty, (_, _) => RefreshFades());
        }
        RefreshFades();
    }

    private void RefreshFades()
    {
        if (_directoryScroll is not { } list) return;
        TopFade.Visibility = list.VerticalOffset > 1 ? Visibility.Visible : Visibility.Collapsed;
        BottomFade.Visibility = list.ScrollableHeight - list.VerticalOffset > 1 ? Visibility.Visible : Visibility.Collapsed;
    }
}
