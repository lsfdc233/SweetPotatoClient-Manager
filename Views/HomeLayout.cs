using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SweetPotatoManager.Services;
using Windows.ApplicationModel.DataTransfer;

namespace SweetPotatoManager.Views;

public sealed partial class OverviewPage
{
    private static readonly Dictionary<string, (string Title, string Icon)> Names = new()
    {
        ["server"] = ("服务器状态", "\uE774"),
        ["updates"] = ("最近更新", "\uE895"),
        ["quick"] = ("快捷访问", "\uE718"),
        ["tasks"] = ("冒险计划", "\uE9D5"),
        ["backup"] = ("备份与恢复", "\uE81C"),
        ["version"] = ("版本信息", "\uE946")
    };
    private string? _drag;
    private int _cell;
    private Button? _layoutButton;

    private void BeginEdit()
    {
        _original = _home.Copy();
        Notice.IsOpen = false;
        DrawTiles();
    }

    private void FinishEdit(bool commit)
    {
        if (!commit) _home = _original!;
        _original = null;
        if (commit)
        {
            Save();
            if (_work != null && _home.Tiles.Any(t => t.Key == "server") && _status.Count == 0)
                Ping(_servers.Take(3), _work.Token);
        }
        Mode.SelectedIndex = _home.Crashes ? 1 : 0;
        ApplyStyle();
        _layoutButton?.Focus(FocusState.Programmatic);
    }

    private void DrawToolbar()
    {
        TileBar.Children.Clear();
        var title = Label("我的磁贴", 17, true);
        if (!Editing)
        {
            _layoutButton = Btn("编辑布局", BeginEdit, "\uE70F");
            TileBar.Children.Add(Pair(title, _layoutButton));
            return;
        }
        var save = Btn("保存布局", () => FinishEdit(true));
        save.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        var add = Btn("添加磁贴", Library, "\uE710");
        add.IsEnabled = _home.Tiles.Count < HomeSettings.Catalog.Length;
        var restore = Btn("恢复默认布局", () => { _home.Tiles = HomeSettings.Catalog[..4].ToList(); DrawTiles(); });
        var cancel = Btn("取消", () => FinishEdit(false));
        if (Surface.ActualWidth < 610)
        {
            TileBar.Children.Add(Pair(title, Row(cancel, save)));
            TileBar.Children.Add(Row(add, restore));
        }
        else TileBar.Children.Add(Pair(title, Row(add, restore, cancel, save)));
        TileBar.Children.Add(Wrapped("拖动磁贴排序，点击尺寸按钮调整列数、行数或位置。"));
    }

    private void MoveTile(string key, int destination)
    {
        var index = _home.Tiles.FindIndex(t => t.Key == key);
        if (index < 0 || destination < 0 || destination >= _home.Tiles.Count) return;
        var item = _home.Tiles[index];
        _home.Tiles.RemoveAt(index);
        _home.Tiles.Insert(destination, item);
        DrawTiles();
    }

    private async void Library()
    {
        var choices = new StackPanel { Spacing = 6, MinWidth = 230 };
        var dialog = Dialog("添加磁贴", choices);
        foreach (var tile in HomeSettings.Catalog)
        {
            bool added = _home.Tiles.Any(x => x.Key == tile.Key);
            var button = Btn(added ? "已添加" : "添加", () => { _home.Tiles.Add(tile); dialog.Hide(); DrawTiles(); });
            button.IsEnabled = !added;
            var (text, icon) = Names[tile.Key];
            choices.Children.Add(Pair(Row(new FontIcon { Glyph = icon, FontSize = 16 }, Label(text)), button));
        }
        await dialog.ShowAsync();
    }

    private async void TileMenu(string key)
    {
        var item = _home.Tiles.Single(t => t.Key == key);
        int i = _home.Tiles.IndexOf(item);
        var panel = new StackPanel { Spacing = 12 };
        var dialog = Dialog("编辑" + Names[key].Title, panel);
        panel.Children.Add(Caption("磁贴尺寸 · 列 × 行"));
        var sizes = new Grid { RowSpacing = 8, ColumnSpacing = 8 };
        for (int j = 0; j < 2; j++) { sizes.RowDefinitions.Add(new()); sizes.ColumnDefinitions.Add(new()); }
        foreach (var (w, h, text) in new[] { (1, 1, "小型"), (2, 1, "横向"), (1, 2, "纵向"), (2, 2, "大型") })
        {
            var btn = Btn("", () =>
            {
                _home.Tiles[i] = item with { Columns = w, Rows = h };
                dialog.Hide(); DrawTiles();
            });
            var picture = new Grid { RowSpacing = 2, ColumnSpacing = 2 };
            for (int j = 0; j < 2; j++) { picture.ColumnDefinitions.Add(new()); picture.RowDefinitions.Add(new()); }
            for (int k = 0; k < 4; k++)
            {
                var box = new Border
                {
                    CornerRadius = new CornerRadius(2),
                    Background = Color(0x438ddd),
                    Width = 10,
                    Height = 10,
                    Opacity = (k % 2 < w && k / 2 < h) ? 1 : .22
                };
                Grid.SetColumn(box, k % 2); Grid.SetRow(box, k / 2);
                picture.Children.Add(box);
            }
            btn.Content = Row(picture, Label($"{text} {w}×{h}", 13));
            btn.MinHeight = 60; btn.HorizontalAlignment = HorizontalAlignment.Stretch;
            if (item.Columns == w && item.Rows == h) btn.BorderBrush = Color(0x438ddd);
            Grid.SetRow(btn, h - 1); Grid.SetColumn(btn, w - 1); sizes.Children.Add(btn);
        }
        panel.Children.Add(sizes);
        var before = Btn("前移", () => { dialog.Hide(); MoveTile(key, i - 1); });
        var after = Btn("后移", () => { dialog.Hide(); MoveTile(key, i + 1); });
        before.IsEnabled = i > 0;
        after.IsEnabled = i < _home.Tiles.Count - 1;
        panel.Children.Add(Row(before, after, Btn("移除磁贴", () => { dialog.Hide(); _home.Tiles.RemoveAt(i); DrawTiles(); }, "\uE74D")));
        await dialog.ShowAsync();
    }

    private void DrawTiles()
    {
        if (!_loaded || _drag != null) return;
        var width = Surface.ActualWidth - Surface.Padding.Left - Surface.Padding.Right;
        if (width <= 0) return;
        var (columns, unit) = HomeSettings.GridSize(width);
        _cell = unit;
        DrawToolbar();
        Board.Children.Clear();
        Board.ColumnDefinitions.Clear();
        Board.RowDefinitions.Clear();
        for (int i = 0; i < columns; i++) Board.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(unit) });
        var slots = _home.Layout(columns).OrderBy(t => t.Row).ThenBy(t => t.Column).ToArray();
        int rows = slots.Length == 0 ? 1 : slots.Max(t => t.Row + t.Tile.Rows);
        for (int i = 0; i < rows; i++) Board.RowDefinitions.Add(new RowDefinition { Height = new GridLength(unit) });
        var occupied = new HashSet<(int, int)>();
        foreach (var (tile, col, row) in slots)
        {
            var view = TileView(tile);
            Grid.SetColumn(view, col); Grid.SetRow(view, row);
            Grid.SetColumnSpan(view, tile.Columns); Grid.SetRowSpan(view, tile.Rows);
            Board.Children.Add(view);
            for (int j = 0; j < tile.Columns; j++) for (int k = 0; k < tile.Rows; k++) occupied.Add((col + j, row + k));
        }
        if (slots.Length == 0 && !Editing)
        {
            var add = Btn("添加第一张磁贴", () => { BeginEdit(); Library(); }, "\uE710");
            Grid.SetColumnSpan(add, columns);
            Board.Children.Add(add);
        }
        if (!Editing || slots.Length == HomeSettings.Catalog.Length) return;
        for (int r = 0; r < rows; r++) for (int c = 0; c < columns; c++)
        {
            if (occupied.Contains((c, r))) continue;
            var add = Btn("", Library, "\uE710", hint: "添加磁贴");
            add.HorizontalAlignment = HorizontalAlignment.Stretch; add.VerticalAlignment = VerticalAlignment.Stretch;
            add.Opacity = .65;
            Grid.SetColumn(add, c); Grid.SetRow(add, r); Board.Children.Add(add);
        }
    }

    private Border TileView(HomeTile tile)
    {
        bool small = tile.Columns == 1;
        var (title, glyph) = Names[tile.Key];
        var panel = new Grid { RowSpacing = 4 };
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition());
        var label = Label(title, small ? 13 : 15, true);
        FrameworkElement heading = small ? label : Row(new FontIcon
        {
            Glyph = glyph,
            FontSize = 16,
            Foreground = ActualTheme == ElementTheme.Dark ? Color(0x83c4ff) : Color(0x075fb8)
        }, label);
        var extra = Editing ? Btn($"{tile.Columns}×{tile.Rows}", () => TileMenu(tile.Key), hint: "编辑" + title + "尺寸与位置") : TileAction(tile);
        if (extra is Button size && Editing) { size.Padding = new Thickness(5, 2, 5, 2); size.FontSize = 13; }
        var header = extra == null ? heading : Pair(heading, extra);
        header.MinHeight = 32;
        panel.Children.Add(header);
        var content = TileContent(tile);
        content.IsHitTestVisible = !Editing;
        content.IsEnabled = !Editing;
        Grid.SetRow(content, 1); panel.Children.Add(content);
        var pad = small ? 8 : tile.Rows == 1 ? 12 : 16;
        var card = new Border
        {
            Child = panel,
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Background = ActualTheme == ElementTheme.Dark ? Color(0xffffff, 15) : Color(0xffffff, 205),
            BorderBrush = Editing ? Color(0x569ee7) : ActualTheme == ElementTheme.Dark ? Color(0xffffff, 26) : Color(0x181e28, 26),
            Padding = new Thickness(pad, tile.Rows == 1 ? 6 : 12, pad, tile.Rows == 1 ? 6 : 12)
        };
        if (Editing)
        {
            card.CanDrag = true; card.AllowDrop = true;
            card.DragStarting += (_, args) => { _drag = tile.Key; args.Data.RequestedOperation = DataPackageOperation.Move; args.Data.SetText(tile.Key); };
            card.DragOver += (_, args) => { if (_drag != null) { args.AcceptedOperation = DataPackageOperation.Move; card.Opacity = .65; } };
            card.DragLeave += (_, _) => card.Opacity = 1;
            card.Drop += (_, args) =>
            {
                if (_drag is not { } key) return;
                args.AcceptedOperation = DataPackageOperation.Move;
                _drag = null;
                DispatcherQueue.TryEnqueue(() => MoveTile(key, _home.Tiles.IndexOf(tile)));
            };
            card.DropCompleted += (_, _) => { _drag = null; card.Opacity = 1; };
        }
        return card;
    }
}
