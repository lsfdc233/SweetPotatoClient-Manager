using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SweetPotatoManager.Services;
using SweetPotatoManager.Services.Updates;

namespace SweetPotatoManager.Views;

public sealed partial class OverviewPage : Page
{
    private readonly ManagerContext _context = AppServices.RequireContext();
    private HomeSettings _home = new();
    private HomeSettings? _original;
    private bool Editing => _original != null;
    private string Root => _context.State.ClientPath;
    private static string SettingsPath => Path.Combine(ConfigStore.ConfigDirectory, "home.json");
    private static string Asset(string name) => Path.Combine(AppContext.BaseDirectory, "Assets", name + ".png");
    private CancellationTokenSource? _work;
    private ClientSnapshot? _snapshot;
    private MinecraftVersion? _version;
    private string _instance = "", _avatar = "", _notesTarget = "";
    private HomeServer[] _servers = [];
    private readonly Dictionary<string, string> _status = [];
    private string _serverHint = "读取服务器列表…";
    private string[] _notes = [];
    private string _backup = "尚无备份";
    private bool _pendingWelcome;
    private bool _loaded;
    private static string Hello => DateTime.Now.Hour switch
    {
        < 5 => "夜深了",
        < 9 => "早上好",
        < 12 => "上午好",
        < 18 => "下午好",
        _ => "晚上好"
    };

    public OverviewPage()
    {
        InitializeComponent();
        try { _home = HomeSettings.Read(SettingsPath); }
        catch (Exception ex) { Warn("首页设置读取失败：" + ex.Message); }
        Mode.SelectedIndex = _home.Crashes ? 1 : 0;
        ActualThemeChanged += (_, _) => DrawTiles();
        Loaded += (_, _) =>
        {
            if (_loaded) return;
            _loaded = true;
            _context.StateChanged += Sync;
            _context.GameChanged += GameChanged;
            ApplyStyle();
            RefreshData();
            if (_pendingWelcome) WelcomeToday();
        };
        Unloaded += (_, _) =>
        {
            _loaded = false;
            _context.StateChanged -= Sync;
            _context.GameChanged -= GameChanged;
            StopWork();
            EndWelcome();
        };
    }

    private static SolidColorBrush Color(uint rgb, byte alpha = 255) =>
        new(Windows.UI.Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
    private static TextBlock Label(string text, double size = 14, bool bold = false)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = size,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        if (bold) label.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        return label;
    }
    private static TextBlock Caption(string text)
    {
        var label = Label(text, 12);
        label.Opacity = .78;
        return label;
    }
    private static StackPanel Row(params UIElement[] children)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }
    private static Grid Pair(FrameworkElement left, FrameworkElement right)
    {
        var grid = new Grid { ColumnSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(left);
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        return grid;
    }
    private static void Hint(DependencyObject control, string name)
    {
        AutomationProperties.SetName(control, name);
        ToolTipService.SetToolTip(control, name);
    }
    private Button Btn(string label, Action action, string glyph = "", bool subtle = false, string? hint = null)
    {
        var button = new Button { MinWidth = 32, MinHeight = 32, Padding = new Thickness(label.Length == 0 ? 6 : 10, 4, label.Length == 0 ? 6 : 10, 4) };
        if (subtle) button.Style = (Style)Application.Current.Resources["SubtleButtonStyle"];
        if (glyph.Length == 0) button.Content = label;
        else
        {
            var icon = new FontIcon { Glyph = glyph, FontSize = 15 };
            button.Content = label.Length == 0 ? icon : Row(icon, Label(label, 13));
        }
        if (hint != null) Hint(button, hint);
        button.Click += (_, _) => action();
        return button;
    }

    private void Warn(string message)
    {
        Notice.ActionButton = null;
        Notice.Severity = InfoBarSeverity.Warning;
        Notice.Message = message;
        Notice.IsOpen = true;
    }

    private bool Save()
    {
        if (Editing) return true;
        try { UpdateStore.Save(SettingsPath, _home); return true; }
        catch (Exception ex) { Warn("首页设置仅本次有效：" + ex.Message); return false; }
    }

    private void StopWork()
    {
        _work?.Cancel();
        _work?.Dispose();
        _work = null;
    }

    private void Sync()
    {
        if (!_loaded) return;
        var state = _context.State;
        var player = state.PlayerName;
        Greeting.Text = string.IsNullOrWhiteSpace(player) ? "设置玩家名" :
            _home.Style == 2 ? player : $"{Hello}，{player}";
        var avatar = _context.AvatarPath ?? Asset("HomeAvatar");
        if (avatar != _avatar)
        {
            _avatar = avatar;
            PlayerAvatar.Source = UiHelpers.LoadBitmap(avatar) ?? UiHelpers.LoadBitmap(Asset("HomeAvatar"));
        }
        UpdateActions();
        if (_snapshot == state.Client && (_work == null || _instance == Root)) return;
        _snapshot = state.Client;
        if (_work != null && (_instance != Root || !state.Client.Exists || _version == null && !_loadingVersion)) RefreshData();
        else if (_work != null) { FetchNotes(_work.Token); DrawTiles(); }
    }

    private bool Running => _context.Game is { HasExited: false };
    private bool Launchable => !_context.State.Busy && !_context.StartingGame && !Running &&
        _context.State.Client.Exists && _version != null && !string.IsNullOrEmpty(_version.JavaPath) &&
        !string.IsNullOrWhiteSpace(_context.State.PlayerName);

    private void UpdateActions()
    {
        var state = _context.State;
        var client = state.Client;
        var name = _context.ActiveServer;
        var (title, action) = _context.StartingGame ? ("正在准备游戏…", "正在启动") :
            Running ? (name == null ? "游戏运行中" : $"正在运行 · {name}", "查看启动页") :
            state.Busy ? (state.Phase, "请稍候") :
            !client.Exists ? (string.IsNullOrEmpty(Root) ? "尚未安装客户端" : "客户端不可用", "安装或选择") :
            _loadingVersion ? ("正在读取启动配置", "请稍候") :
            _version == null ? ("未找到版本文件", "选择客户端") :
            string.IsNullOrWhiteSpace(state.PlayerName) ? ("请先设置玩家名", "设置玩家名") :
            string.IsNullOrEmpty(_version.JavaPath) ? ("没有找到 Java", "查看启动页") : ("已就绪", "启动游戏");
        Status.Text = title;
        Light.Fill = Color(Launchable || Running ? 0x72efbdU : 0xffd585U);
        PlayText.Text = action;
        Play.IsEnabled = !_context.StartingGame && !state.Busy && !_loadingVersion;
        Updates.Content = client.Pending > 0 ? $"查看 {client.Pending} 项更新" :
            client.LatestVersion.Length > 0 && !client.LatestVersion.Equals(client.LocalVersion, StringComparison.OrdinalIgnoreCase)
            ? "查看新发布" : "检查更新";
        Updates.IsEnabled = !state.Busy && !_context.StartingGame && !Running;
    }

    private void PlayClicked(object sender, RoutedEventArgs e)
    {
        if (Running) AppServices.Navigate("launch");
        else if (!_context.State.Client.Exists || _version == null) AppServices.Navigate("install");
        else if (string.IsNullOrWhiteSpace(_context.State.PlayerName)) PlayerCardTapped(sender, e);
        else if (string.IsNullOrEmpty(_version.JavaPath)) AppServices.Navigate("launch");
        else Start(null);
    }

    private async void Start(HomeServer? server)
    {
        if (!Launchable || _version == null) { Warn("请先检查玩家名、客户端和 Java，或等待当前任务完成。"); return; }
        try
        {
            await _context.StartAsync(_version, _context.State.PlayerName, ConfigStore.Current.MemoryMb, _context.AddLog, server);
        }
        catch (Exception ex) { Warn("启动失败：" + ex.Message); }
    }

    private void UpdatesClicked(object sender, RoutedEventArgs e) => AppServices.Navigate("client");
    private void GameChanged()
    {
        UpdateActions();
        DrawTiles();
        if (!_context.StartingGame && !Running) RefreshData();
    }

    private bool _loadingVersion;
    private async void RefreshData()
    {
        StopWork();
        var ct = (_work = new CancellationTokenSource()).Token;
        var path = Root;
        if (path != _instance)
        {
            _days = []; _notes = []; _servers = []; _status.Clear();
            _backup = "尚无备份"; _serverHint = "读取服务器列表…";
        }
        _instance = path;
        _notesTarget = "";
        _version = null;
        _loadingVersion = _context.State.Client.Exists;
        UpdateActions();
        DrawCalendar();
        DrawTiles();
        if (!_loadingVersion) { _serverHint = "请选择客户端"; DrawTiles(); return; }
        FetchNotes(ct);
        try
        {
            var version = await Task.Run(() => MinecraftLauncher.GetClientVersion(path), ct);
            if (ct.IsCancellationRequested) return;
            _version = version;
            _loadingVersion = false;
            UpdateActions();
            DrawTiles();
            var store = new UpdateStore(path);
            LoadServers(store, ct);
            var data = await Task.Run(() =>
            {
                var scan = RunHistory.Scan(store, ct);
                var days = HomeDay.Build(scan.Runs, DateTimeOffset.Now);
                var latest = store.Snapshots().FirstOrDefault();
                return (days, scan.Skipped.Count, latest);
            }, ct);
            if (ct.IsCancellationRequested) return;
            _days = data.days;
            _backup = data.latest == null ? "尚无恢复点" : File.GetLastWriteTime(data.latest).ToString("yyyy-MM-dd HH:mm");
            _skipped = data.Count;
            DrawCalendar();
            DrawTiles();
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            _loadingVersion = false;
            UpdateActions();
            if (_days.Length == 0) Duration.Text = "读取失败";
            Warn("读取首页数据失败：" + ex.Message);
        }
    }

    private async void FetchNotes(CancellationToken ct)
    {
        var client = _context.State.Client;
        var id = client.LatestVersion;
        if (!UpdateStore.IsOid(id) || _notesTarget == id) return;
        _notesTarget = id;
        _notes = [];
        try
        {
            var notes = await new RepositoryService().NotesAsync(client.LocalVersion, id, ct);
            if (ct.IsCancellationRequested || _notesTarget != id) return;
            _notes = notes.Take(3).Select(note => note.Title).ToArray();
            DrawTiles();
        }
        catch (Exception ex) { if (!ct.IsCancellationRequested) _context.AddLog("首页更新摘要不可用：" + ex.Message); }
    }

    private async void LoadServers(UpdateStore store, CancellationToken ct)
    {
        try
        {
            var list = await Task.Run(() => HomeServer.Read(store), ct);
            if (ct.IsCancellationRequested) return;
            _servers = list;
            _serverHint = "暂无服务器";
            _status.Clear();
            DrawTiles();
            if (_home.Tiles.Any(t => t.Key == "server")) Ping(list.Take(3), ct);
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            _serverHint = "无法读取服务器列表";
            _servers = [];
            _context.AddLog(ex.Message);
            DrawTiles();
        }
    }

    private async void Ping(IEnumerable<HomeServer> list, CancellationToken ct)
    {
        var dispatcher = DispatcherQueue;
        await Parallel.ForEachAsync(list, new ParallelOptions { MaxDegreeOfParallelism = 3 }, async (server, _) =>
        {
            if (server.Maintenance || ct.IsCancellationRequested) return;
            string value;
            try { value = await server.StatusAsync(ct); }
            catch { value = "未能获取状态"; }
            if (!ct.IsCancellationRequested) dispatcher.TryEnqueue(() =>
            {
                if (ct.IsCancellationRequested) return;
                _status[server.Address] = value;
                if (!Editing) DrawTiles();
            });
        });
    }
}
