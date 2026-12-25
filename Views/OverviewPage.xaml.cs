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
    private bool _hasJournal;
    private bool _leftPlay, _showCancel;
    private int _shownLogVersion = -1;
    private readonly DispatcherTimer _logTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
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
        _logTimer.Tick += (_, _) => UpdateLogView();
        Play.PointerExited += (_, _) => SetPlayHover(false);
        Play.PointerEntered += (_, _) => SetPlayHover(true);
        Play.AddHandler(KeyDownEvent, new Microsoft.UI.Xaml.Input.KeyEventHandler((_, e) =>
        {
            if (_context.StartingGame && e.Key is Windows.System.VirtualKey.Escape or Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space)
            {
                e.Handled = true;
                _context.CancelGameLaunch();
            }
        }), true);
        InitializeQuickSettings();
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
            if (AppServices.MainWindow is MainWindow window) window.WindowActivityChanged += SyncLogTimer;
            _leftPlay = _context.StartingGame;
            _showCancel = false;
            SyncLogTimer();
            ApplyStyle();
            RefreshData();
            if (_pendingWelcome) WelcomeToday();
        };
        Unloaded += (_, _) =>
        {
            _loaded = false;
            _context.StateChanged -= Sync;
            _context.GameChanged -= GameChanged;
            if (AppServices.MainWindow is MainWindow window) window.WindowActivityChanged -= SyncLogTimer;
            _logTimer.Stop();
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

    private bool Running => _context.IsGameRunning;
    private static string GameIdentity => PlayerAccountService.Current.Name;

    private bool Launchable => !_context.State.Busy && !_context.SessionActive && !_hasJournal &&
        _context.State.Client.Exists && _version != null &&
        File.Exists(string.IsNullOrWhiteSpace(ConfigStore.Current.GameJavaPath) ? _version.JavaPath : ConfigStore.Current.GameJavaPath)
        && !string.IsNullOrWhiteSpace(GameIdentity);

    private void UpdateActions()
    {
        var state = _context.State;
        var client = state.Client;
        var name = _context.ActiveServer;
        var config = ConfigStore.Current;
        var java = string.IsNullOrWhiteSpace(config.GameJavaPath) ? _version?.JavaPath ?? "" : config.GameJavaPath;
        string title, action, icon;
        if (_context.StartingGame)
        {
            var cancelling = _context.Phase == GameRunPhase.Cancelling;
            title = _context.PhaseText;
            action = cancelling ? "正在取消" : _showCancel ? "取消启动" : title;
            icon = cancelling || !_showCancel ? "\uE769" : "\uE711";
        }
        else if (Running)
        {
            title = name == null ? "游戏运行中" : $"游戏运行中 · {name}";
            action = "返回游戏";
            icon = "\uE72C";
        }
        else if (state.Busy) { title = state.Phase; action = "请稍候"; icon = "\uE769"; }
        else if (!client.Exists) { title = string.IsNullOrEmpty(Root) ? "尚未安装客户端" : "客户端不可用"; action = "安装客户端"; icon = "\uE896"; }
        else if (_loadingVersion) { title = "正在读取启动配置"; action = "请稍候"; icon = "\uE769"; }
        else if (_hasJournal) { title = "上次更新中断"; action = "恢复更新"; icon = "\uE777"; }
        else if (_version == null) { title = "启动环境不完整"; action = "修复启动环境"; icon = "\uE90F"; }
        else if (string.IsNullOrWhiteSpace(GameIdentity)) { title = "请先设置游戏身份"; action = "设置游戏身份"; icon = "\uE77B"; }
        else if (string.IsNullOrEmpty(java) || !File.Exists(java)) { title = "没有找到 Java"; action = "配置 Java"; icon = "\uE713"; }
        else { title = "就绪"; action = "启动游戏"; icon = "\uE768"; }
        if (!_context.StartingGame) _leftPlay = _showCancel = false;
        AutomationProperties.SetName(Play, _context.StartingGame ? $"{action}，按 Esc 取消启动" : action);
        Status.Text = title;
        Light.Fill = Color(Launchable || Running ? 0x72efbdU : 0xffd585U);
        PlayText.Text = action;
        PlayIcon.Glyph = icon;
        Play.IsEnabled = _context.StartingGame ? _context.Phase != GameRunPhase.Cancelling : !state.Busy && !_loadingVersion;
        GearButton.IsEnabled = !_context.StartingGame && !Running && !state.Busy;
        SessionDetails.Visibility = _context.GameStartedAt.HasValue ? Visibility.Visible : Visibility.Collapsed;
        SessionMessage.Text = _context.LastGameMessage;
        SessionMessage.Visibility = !_context.StartingGame && !Running && _context.LastGameMessage.Length > 0
            ? Visibility.Visible : Visibility.Collapsed;
        Updates.Content = client.Pending > 0 ? $"查看 {client.Pending} 项更新" :
            client.LatestVersion.Length > 0 && !client.LatestVersion.Equals(client.LocalVersion, StringComparison.OrdinalIgnoreCase)
            ? "查看新发布" : "检查更新";
        Updates.IsEnabled = !state.Busy && !_context.StartingGame && !Running;
    }

    private void SessionDetailsClicked(object sender, RoutedEventArgs e) => AppServices.Navigate("session");

    private void SetPlayHover(bool inside)
    {
        if (!_context.StartingGame) return;
        if (!inside) _leftPlay = true;
        _showCancel = inside && _leftPlay;
        UpdateActions();
    }

    private void PlayClicked(object sender, RoutedEventArgs e)
    {
        if (_context.StartingGame)
        {
            if (_showCancel) _context.CancelGameLaunch();
            UpdateActions();
            return;
        }
        if (Running)
        {
            if (!_context.ActivateGameWindow())
                Warn("暂未找到本次游戏窗口，请从任务栏切换回游戏。");
            return;
        }
        if (!_context.State.Client.Exists) { AppServices.Navigate("install"); return; }
        if (_hasJournal) { AppServices.Navigate("client"); return; }
        if (_version == null) { AppServices.Navigate("install"); return; }
        if (string.IsNullOrWhiteSpace(GameIdentity)) { _quickFlyout?.ShowAt(GearButton); return; }
        var config = ConfigStore.Current;
        var java = string.IsNullOrWhiteSpace(config.GameJavaPath) ? _version.JavaPath : config.GameJavaPath;
        if (string.IsNullOrEmpty(java) || !File.Exists(java)) { AppServices.Navigate("java"); return; }
        Start(null);
    }

    private async void Start(HomeServer? server, string? world = null)
    {
        if (_quickFlyout?.IsOpen == true || _identityPending) SaveQuickIdentity();
        if (_identityPending) { _quickFlyout?.ShowAt(GearButton); Warn("请先确认并保存游戏身份。"); return; }
        if (_memorySaveFailed) { _quickFlyout?.ShowAt(GearButton); Warn("请先确认并保存最大内存。"); return; }
        _leftPlay = server != null || world != null;
        _showCancel = false;
        if (!Launchable || _version == null) { Warn("请先检查玩家名、客户端和 Java，或等待当前任务完成。"); return; }
        try
        {
            await _context.StartAsync(_version, GameIdentity, ConfigStore.Current.MemoryMb, server, world);
        }
        catch (Exception ex) { Warn("启动失败：" + ex.Message); }
    }

    private void UpdatesClicked(object sender, RoutedEventArgs e) => AppServices.Navigate("client");
    private void GameChanged()
    {
        UpdateActions();
        DrawTiles();
        SyncLogTimer();
        if (!_context.StartingGame && !Running) RefreshData();
    }

    private void SyncLogTimer()
    {
        if (!_loaded || AppServices.MainWindow is not MainWindow { IsWindowActive: true })
        {
            _logTimer.Stop();
            return;
        }
        if (_context.SessionActive) _logTimer.Start();
        else _logTimer.Stop();
        UpdateLogView();
    }

    private void UpdateLogView()
    {
        if (!_loaded) return;
        var showLogs = _context.StartingGame || Running;
        WelcomeStack.Visibility = showLogs ? Visibility.Collapsed : Visibility.Visible;
        LogPanel.Visibility = showLogs ? Visibility.Visible : Visibility.Collapsed;
        if (!showLogs) { _shownLogVersion = -1; return; }
        if (AppServices.MainWindow is not MainWindow window || !window.IsWindowActive) return;
        if (_shownLogVersion == _context.SessionLogVersion) return;
        _shownLogVersion = _context.SessionLogVersion;
        var lines = _context.SessionLogSnapshot().TakeLast(4).ToArray();
        var boxes = new[] { LogLine0, LogLine1, LogLine2, LogLine3 };
        for (int i = 0; i < boxes.Length; i++)
            boxes[i].Text = i < lines.Length ? lines[i] : "";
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
        _hasJournal = false;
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
            _hasJournal = new UpdateStore(path).HasJournal;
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
