using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SweetPotatoManager.Services;
using SweetPotatoManager.Services.Updates;
using System.Diagnostics;

namespace SweetPotatoManager.Views;

public sealed partial class OverviewPage
{
    private static readonly Dictionary<string, (string Glyph, string Folder)> Links = new()
    {
        ["游戏目录"] = ("\uE8B7", ""),
        ["我的截图"] = ("\uE91B", "screenshots"),
        ["模组目录"] = ("\uE74C", "mods"),
        ["光影包"] = ("\uE706", "shaderpacks"),
        ["资源包"] = ("\uE7B8", "resourcepacks"),
        ["本地存档"] = ("\uE74E", "saves"),
        ["崩溃报告"] = ("\uE9D9", "crash-reports"),
        ["游戏日志"] = ("\uE9F9", "logs")
    };
    private static string Symbol(string label) => Links.TryGetValue(label, out var entry) ? entry.Glyph : label switch
    {
        "服务器 Wiki" => "\uE774",
        "进入存档" or "最近存档" => "\uE8B7",
        "最近服务器" => "\uE774",
        "启动设置" => "\uE713",
        "历史与恢复" => "\uE81C",
        "备份配置" => "\uE8F1",
        "玩家名" => "\uE77B",
        "刷新客户端" => "\uE72C",
        _ => "\uE895"
    };

    private void OpenPath(string folder, bool select = false)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(Root)) throw new IOException("请先选择游戏实例。");
            var path = folder == "" ? Root : new UpdateStore(Root).Resolve(folder);
            if (select ? !File.Exists(path) : !Directory.Exists(path)) throw new IOException("尚未生成 " + folder);
            var info = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            if (select) info.Arguments = $"/select,\"{path}\"";
            else info.ArgumentList.Add(path);
            Process.Start(info);
        }
        catch (Exception ex) { Warn("无法打开：" + ex.Message); }
    }

    private static bool IsTarget(string label) => label is "进入存档" or "最近存档" or "最近服务器";

    private async Task StartWorldAsync(bool recent)
    {
        if (!Launchable) { Warn("请先确认客户端、身份和 Java 设置。"); return; }
        var root = Root;
        try
        {
            var worlds = await Task.Run(() => GameContentSaves.List(root).Where(x => x.HasLevel).ToList());
            if (!_loaded || root != Root || !Launchable) return;
            if (worlds.Count == 0) { Warn("当前实例未找到可进入的存档。"); return; }
            var target = worlds[0];
            if (!recent)
            {
                var choices = new ListView { ItemsSource = worlds, DisplayMemberPath = "DisplayName", SelectedIndex = 0, MaxHeight = 420, MinWidth = 300 };
                var dialog = Dialog("选择存档", choices, "进入存档");
                if (await dialog.ShowAsync() != ContentDialogResult.Primary || choices.SelectedItem is not GameSaveInfo selected) return;
                target = selected;
            }
            if (_loaded && root == Root && Launchable) Start(null, target.FolderName);
        }
        catch (Exception ex) { Warn("无法读取存档：" + ex.Message); }
    }

    private async void Jump(string label)
    {
        if (Links.TryGetValue(label, out var entry)) { OpenPath(entry.Folder); return; }
        switch (label)
        {
            case "服务器 Wiki": await OpenWiki(); break;
            case "启动设置": AppServices.Navigate("launch"); break;
            case "进入存档": await StartWorldAsync(false); break;
            case "最近存档": await StartWorldAsync(true); break;
            case "最近服务器":
                var last = _servers.FirstOrDefault(x => string.Equals(x.Address, ConfigStore.Current.LastQuickServer, StringComparison.OrdinalIgnoreCase));
                if (last == null || last.Maintenance) Warn("最近的直连服务器不存在或正在维护。");
                else Start(last);
                break;
            case "检查更新": AppServices.Navigate("client"); break;
            case "历史与恢复": AppServices.Navigate("history"); break;
            case "备份配置":
                if (AppServices.MainWindow is MainWindow window) window.CreateHomeBackup();
                break;
            case "管理器更新": CheckManagerClicked(this, new RoutedEventArgs()); break;
            case "玩家名": PlayerCardTapped(this, new RoutedEventArgs()); break;
            case "刷新客户端":
                if (!_context.State.Busy && !Running && !_context.StartingGame)
                {
                    await _context.RefreshClientAsync();
                    if (IsLoaded) RefreshData();
                }
                break;
        }
    }

    private async Task OpenWiki()
    {
        var panel = new StackPanel { Spacing = 6 };
        var dialog = Dialog("服务器 Wiki", panel);
        var pages = _servers.Where(s => s.WikiPage != null).DistinctBy(s => s.WikiPage).ToArray();
        if (pages.Length == 0)
            panel.Children.Add(Wrapped("当前整合包未提供 Wiki 地址。可在 home-servers.json 中为服务器设置 wiki。"));
        Uri? selected = null;
        foreach (var server in pages)
        {
            var page = server.WikiPage!;
            var button = Btn("", () => { selected = page; dialog.Hide(); }, hint: page.AbsoluteUri);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            button.Content = new StackPanel { Children = { Label(server.Name, 14, true), Wrapped(page.AbsoluteUri) } };
            panel.Children.Add(button);
        }
        await dialog.ShowAsync();
        if (selected == null) return;
        try
        {
            if (!await Windows.System.Launcher.LaunchUriAsync(selected)) Warn("无法启动浏览器。");
        }
        catch (Exception ex) { Warn("打开 Wiki 失败：" + ex.Message); }
    }

    private FrameworkElement? TileAction(HomeTile tile)
    {
        if (tile is { Columns: 1, Rows: 1 }) return null;
        switch (tile.Key)
        {
            case "server":
                return tile.Columns == 1 ? Btn("", ServerList, "\uE712", true, "全部服务器") :
                    Btn("全部", ServerList, "\uE76C", true, "全部服务器与刷新");
            case "updates":
                return tile.Columns == 1 ? Btn("", () => Jump("检查更新"), "\uE72A", true, "查看更新") :
                    Btn("查看更新", () => Jump("检查更新"), "\uE72A", true);
            case "quick": return Btn("", EditPins, "\uE70F", true, "编辑快捷访问");
            case "tasks":
                var progress = $"{_home.Tasks.Count(t => t.Done)} / {_home.Tasks.Count}";
                if (tile.Columns == 1) return Btn("", AllTasks, "\uE712", true, "全部计划");
                var menu = Btn("", AllTasks, subtle: true, hint: "全部计划");
                menu.Content = Row(Label(progress, 12), new FontIcon { Glyph = "\uE76C", FontSize = 11 });
                var group = new ContentControl { Content = Row(menu, Btn("", AddTask, "\uE710", true, "添加计划")) };
                return group;
            default: return null;
        }
    }

    private Control TileContent(HomeTile tile)
    {
        var single = tile.Columns == 1 && tile.Rows == 1;
        var compact = tile.Rows == 1;
        var small = tile.Columns == 1;
        var list = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        Button SummaryButton(string title, string text, Action action)
        {
            var btn = Btn("", action, subtle: true);
            btn.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            btn.HorizontalAlignment = HorizontalAlignment.Stretch;
            btn.Padding = new Thickness(2);
            btn.Content = new StackPanel { Spacing = 5, Children = { Label(title, small ? 17 : 20, true), Caption(text + "  ›") } };
            Hint(btn, title + " · " + text);
            return btn;
        }
        switch (tile.Key)
        {
            case "server":
                if (single || _servers.Length == 0)
                    return SummaryButton($"{_servers.Length} 台", _servers.Length == 0 ? _serverHint : "查看服务器", ServerList);
                if (compact)
                {
                    list.Children.Add(Caption($"共 {_servers.Length} 台服务器"));
                    list.Children.Add(ServerRow(_servers[0], false));
                }
                else
                {
                    if (!small)
                    {
                        int online = _servers.Count(v => _status.TryGetValue(v.Address, out var m) && m != "未能获取状态");
                        list.Children.Add(Caption(online > 0 ? $"{_servers.Length} 台服务器 · {online} 台已确认在线" : $"共 {_servers.Length} 台服务器"));
                    }
                    list.Spacing = Math.Clamp((_cell * 2 - 224) / 4, 6, 24);
                    foreach (var server in _servers.Take(3)) list.Children.Add(ServerRow(server, small));
                }
                break;
            case "updates":
                var client = _context.State.Client;
                if (single) return SummaryButton(client.Pending > 0 ? $"{client.Pending} 项" : "更新中心", Updates.Content.ToString()!, () => Jump("检查更新"));
                if (_notes.Length == 0)
                {
                    list.Children.Add(Wrapped(Updates.Content.Equals("查看新发布") ? "整合包有新发布" :
                        client.LatestVersion == "" ? "尚未获取上游版本" : client.Pending > 0 ? $"有 {client.Pending} 项可选更新" : "未发现新提交"));
                    list.Children.Add(Caption("打开更新和下载核对文件差异"));
                }
                else foreach (var note in _notes)
                {
                    var text = Label("·  " + note, 13);
                    ToolTipService.SetToolTip(text, note);
                    list.Children.Add(text);
                }
                break;
            case "quick":
                if (single) return SummaryButton($"{_home.Pins.Count} 个", "快捷访问", AllPins);
                return new ContentControl
                {
                    Content = Shortcuts(tile),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    VerticalContentAlignment = VerticalAlignment.Stretch
                };
            case "tasks":
                if (single) return SummaryButton($"{_home.Tasks.Count(t => t.Done)} / {_home.Tasks.Count}", "全部计划", AllTasks);
                list.Spacing = 1;
                if (_home.Tasks.Count == 0) list.Children.Add(Caption("还没有计划，点击 + 添加"));
                int max = compact ? (_cell >= 136 ? 3 : 2) : 5;
                for (int i = 0; i < Math.Min(max, _home.Tasks.Count); i++)
                {
                    int index = i;
                    var check = TaskCheck(_home.Tasks[i], i);
                    if (small) { list.Children.Add(check); continue; }
                    var remove = Btn("", () => RemoveTask(index), "\uE74D", true, "删除计划");
                    remove.MinHeight = remove.Height = 28;
                    var item = Pair(check, remove);
                    list.Children.Add(item);
                }
                if (small) list.Children.Add(Btn("添加计划", AddTask, "\uE710", true));
                break;
            case "backup": return SummaryButton("历史与恢复", _backup, () => Jump("历史与恢复"));
            default:
                var version = _context.State.Client.LocalVersion;
                return SummaryButton(version.Length == 0 ? "未记录" : version[..Math.Min(version.Length, 8)], "管理器 " + AppInfo.Version, VersionInfo);
        }
        return new ContentControl { Content = list, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center };
    }

    private async void VersionInfo()
    {
        var client = _context.State.Client;
        var dialog = Dialog("版本信息", Wrapped($"实例：{Root}\n本地：{client.LocalVersion}\n上游：{client.LatestVersion}\nPCL：{(client.PclReadOnly ? "只读" : "未锁定")}\n管理器：{AppInfo.Version}"), "检查管理器更新");
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) Jump("管理器更新");
    }

    private Button ServerRow(HomeServer server, bool thin)
    {
        var btn = Btn("", () => Start(server), subtle: true, hint: server.Name + " · " + server.Address);
        btn.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        btn.HorizontalAlignment = HorizontalAlignment.Stretch;
        btn.Padding = new Thickness(2, 4, 2, 4);
        var status = server.Maintenance ? "维护中" : _status.GetValueOrDefault(server.Address, "查询中…");
        var info = new StackPanel { Spacing = 3, Children = { Label(server.Name, 14, true), Caption(status) } };
        var action = Label("▷ 进入", 13);
        action.Foreground = ActualTheme == ElementTheme.Dark ? Color(0x8cc4ff) : Color(0x075fb8);
        if (!thin)
        {
            var row = server.Maintenance ? (FrameworkElement)info : Pair(info, action);
            var icon = new Border
            {
                CornerRadius = new CornerRadius(8),
                Width = 36,
                Height = 36,
                Background = Color(server.Maintenance ? 0x526178U : Array.IndexOf(_servers, server) % 2 == 0 ? 0x2665a9U : 0x19726fU),
                Child = new FontIcon { Glyph = "\uE774", Foreground = Color(0xffffff), FontSize = 18 }
            };
            var grid = new Grid { ColumnSpacing = 10 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new());
            grid.Children.Add(icon); Grid.SetColumn(row, 1); grid.Children.Add(row);
            btn.Content = grid;
        }
        else btn.Content = info;
        btn.IsEnabled = !server.Maintenance && !Running && !_context.StartingGame;
        return btn;
    }

    private async void ServerList()
    {
        var panel = new StackPanel { Spacing = 6, MinWidth = 236 };
        var dialog = Dialog("服务器", panel, "刷新");
        HomeServer? selected = null;
        if (_servers.Length == 0) panel.Children.Add(Wrapped(_serverHint + "。可在游戏中保存服务器，或在实例目录配置 home-servers.json。"));
        foreach (var server in _servers)
        {
            var btn = Btn("", () => { selected = server; dialog.Hide(); }, subtle: true);
            btn.HorizontalAlignment = btn.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            btn.Content = Pair(new StackPanel { Children = { Label(server.Name, 14, true), Caption(server.Address) } },
                Caption(server.Maintenance ? "维护中" : _status.GetValueOrDefault(server.Address, "进入")));
            btn.IsEnabled = !server.Maintenance && !Running && !_context.StartingGame;
            panel.Children.Add(btn);
        }
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) RefreshData();
        else if (selected != null) Start(selected);
    }

    private Grid Shortcuts(HomeTile tile)
    {
        int columns = tile.Columns == 1 ? 2 : tile.Rows == 1 ? 4 : 3;
        int rows = tile.Rows == 1 ? 2 : tile.Columns == 1 ? 4 : 3;
        var grid = new Grid { ColumnSpacing = 4, RowSpacing = 4 };
        for (int i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new());
        for (int i = 0; i < rows; i++) grid.RowDefinitions.Add(new());
        for (int i = 0; i < Math.Min(columns * rows, _home.Pins.Count + 1); i++)
        {
            bool add = i == _home.Pins.Count;
            bool more = !add && i == columns * rows - 1 && _home.Pins.Count > columns * rows;
            var label = add ? "添加" : more ? "更多" : _home.Pins[i];
            var btn = Btn("", () => { if (add) EditPins(); else if (more) AllPins(); else Jump(label); }, subtle: tile.Rows == 1, hint: label);
            if (IsTarget(label)) btn.IsEnabled = !_context.SessionActive;
            btn.Padding = new Thickness(0);
            btn.HorizontalAlignment = HorizontalAlignment.Stretch; btn.VerticalAlignment = VerticalAlignment.Stretch;
            var text = Label(label, tile.Columns == 1 ? 11 : 12);
            text.HorizontalAlignment = HorizontalAlignment.Center;
            if (tile.Rows == 2)
            {
                btn.Background = ActualTheme == ElementTheme.Dark ? Color(0xffffff, 14) : Color(0xf2f6fb);
                btn.BorderThickness = new Thickness(0);
                btn.CornerRadius = new CornerRadius(8);
            }
            btn.Content = new StackPanel
            {
                Spacing = 2,
                Children ={
                new FontIcon{Glyph=add?"\uE710":more?"\uE712":Symbol(label),FontSize=tile.Rows==1?16:21,
                Foreground=ActualTheme==ElementTheme.Dark?Color(0x83c4ff):Color(0x075fb8)},text}
            };
            if (add && i % columns != 0) Grid.SetColumnSpan(btn, columns - i % columns);
            Grid.SetColumn(btn, i % columns); Grid.SetRow(btn, i / columns); grid.Children.Add(btn);
        }
        return grid;
    }

    private async void AllPins()
    {
        var panel = new StackPanel { Spacing = 4 };
        var dialog = Dialog("快捷访问", panel, "编辑");
        string? selected = null;
        foreach (var pin in _home.Pins)
        {
            var button = Btn(pin, () => { selected = pin; dialog.Hide(); }, Symbol(pin), true);
            button.IsEnabled = !IsTarget(pin) || !_context.SessionActive;
            panel.Children.Add(button);
        }
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) EditPins();
        else if (selected != null) Jump(selected);
    }

    private async void EditPins()
    {
        var panel = new StackPanel();
        var available = HomeSettings.Shortcuts.Where(label => label != "服务器 Wiki" ||
            _home.Pins.Contains(label) || _servers.Any(server => server.WikiPage != null));
        var choices = available.Select(label => new CheckBox { Content = label, IsChecked = _home.Pins.Contains(label) }).ToList();
        foreach (var check in choices) panel.Children.Add(check);
        if (await Dialog("编辑快捷访问", panel, "保存").ShowAsync() != ContentDialogResult.Primary) return;
        _home.Pins = choices.Where(c => c.IsChecked == true).Select(c => (string)c.Content).ToList();
        Save(); DrawTiles();
    }

    private CheckBox TaskCheck(HomeTask task, int index)
    {
        var label = Label(task.Text, 13);
        if (task.Done) { label.TextDecorations = Windows.UI.Text.TextDecorations.Strikethrough; label.Opacity = .72; }
        var box = new CheckBox { Content = label, MinWidth = 0, MinHeight = 28, Height = _cell >= 144 ? 30 : 28, Padding = new Thickness(6, 0, 0, 0), IsChecked = task.Done };
        Hint(box, task.Text);
        box.Click += (_, _) => { _home.Tasks[index] = task with { Done = box.IsChecked == true }; Save(); DrawTiles(); };
        return box;
    }

    private async void AddTask()
    {
        var field = new TextBox { MaxLength = 60, PlaceholderText = "下一次冒险想做什么？", MinWidth = 220 };
        if (await Dialog("添加冒险计划", field, "添加").ShowAsync() != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(field.Text)) return;
        _home.Tasks.Insert(0, new HomeTask(field.Text.Trim()));
        Save(); DrawTiles();
    }

    private async void AllTasks()
    {
        var panel = new StackPanel { Spacing = 4 };
        var dialog = Dialog("冒险计划", panel, "添加计划");
        int removed = -1;
        for (int i = 0; i < _home.Tasks.Count; i++)
        {
            int index = i;
            var task = _home.Tasks[i];
            panel.Children.Add(Pair(TaskCheck(task, i), Btn("", () => { removed = index; dialog.Hide(); }, "\uE74D", true, "删除计划")));
        }
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) { AddTask(); return; }
        if (removed >= 0) RemoveTask(removed);
    }

    private void RemoveTask(int removed)
    {
        var record = _home.Tasks[removed];
        _home.Tasks.RemoveAt(removed);
        DrawTiles();
        if (!Save()) return;
        Notice.Message = "已删除计划：" + record.Text;
        Notice.Severity = InfoBarSeverity.Informational;
        Notice.ActionButton = Btn("撤销", () =>
        {
            Notice.IsOpen = false;
            _home.Tasks.Insert(Math.Min(removed, _home.Tasks.Count), record);
            Save(); DrawTiles();
        });
        Notice.IsOpen = true;
    }
}
