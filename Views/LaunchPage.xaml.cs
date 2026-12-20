using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SweetPotatoManager.Services;

namespace SweetPotatoManager.Views;

public sealed partial class LaunchPage : Page
{
    private readonly ManagerContext _context;
    private MinecraftVersion? _version;

    public LaunchPage()
    {
        InitializeComponent();
        _context = AppServices.RequireContext();
        Loaded += (_, _) =>
        {
            _context.GameChanged += SyncLaunch;
            RefreshPage();
            SyncLaunch();
        };
        Unloaded += (_, _) => _context.GameChanged -= SyncLaunch;
    }

    private void RefreshPage()
    {
        var config = ConfigStore.Current;
        PlayerBox.Text = string.IsNullOrWhiteSpace(config.GamePlayerName) ? _context.State.PlayerName : config.GamePlayerName;
        MemoryBox.Value = config.MemoryMb <= 0 ? 4096 : config.MemoryMb;
        PlayerAvatar.Source = UiHelpers.LoadBitmap(_context.AvatarPath);
        PlayerText.Text = "玩家：" + (string.IsNullOrWhiteSpace(_context.State.PlayerName) ? "未设置" : _context.State.PlayerName);
        MemoryText.Text = "内存：" + (int)MemoryBox.Value + " MB";

        _version = MinecraftLauncher.GetClientVersion(_context.State.ClientPath);
        if (_version == null)
        {
            ClientNameText.Text = "未找到 SweetPotatoClient";
            ClientIdText.Text = "客户端目录缺少 SweetPotatoClient.json 标识文件。";
            SelectedVersionText.Text = "无法启动";
            VersionTypeText.Text = "请先在“安装”页安装整合包";
            JavaText.Text = "-";
            GameDirText.Text = "-";
            LaunchButton.IsEnabled = false;
            return;
        }

        ClientNameText.Text = _version.Name;
        ClientIdText.Text = _version.JsonId;
        SelectedVersionText.Text = _version.Name;
        VersionTypeText.Text = _version.JsonId;
        JavaText.Text = string.IsNullOrWhiteSpace(_version.JavaPath) ? "未找到 Java" : _version.JavaPath;
        GameDirText.Text = _version.Directory;
        LaunchButton.IsEnabled = !_context.StartingGame && !_context.IsGameRunning;
    }

    private void RefreshClicked(object sender, RoutedEventArgs e) => RefreshPage();

    private async void SavePlayerClicked(object sender, RoutedEventArgs e)
    {
        var name = PlayerBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name)) return;
        ConfigStore.Update(c => c.GamePlayerName = name);
        PlayerText.Text = "玩家：" + name;
        PlayerAvatar.Source = UiHelpers.LoadBitmap(_context.AvatarPath);
        PlayerBox.Text = name;
        LaunchInfo.Severity = InfoBarSeverity.Success;
        LaunchInfo.Message = "游戏身份已保存；管理器登录身份不受影响。";
        LaunchInfo.IsOpen = true;
    }

    private async void LaunchClicked(object sender, RoutedEventArgs e)
    {
        if (_context.StartingGame)
        {
            _context.CancelGameLaunch();
            return;
        }
        if (_context.IsGameRunning)
        {
            LaunchInfo.Severity = InfoBarSeverity.Warning;
            LaunchInfo.Message = _context.ActivateGameWindow() ? "已切换到游戏窗口。" : "游戏正在运行，但暂未找到游戏窗口。";
            LaunchInfo.IsOpen = true;
            return;
        }
        var version = _version;
        if (version == null)
        {
            LaunchInfo.Severity = InfoBarSeverity.Warning;
            LaunchInfo.Message = "没有找到 SweetPotatoClient 整合包。";
            LaunchInfo.IsOpen = true;
            return;
        }

        var player = PlayerBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(player))
        {
            LaunchInfo.Severity = InfoBarSeverity.Warning;
            LaunchInfo.Message = "请先填写玩家名。";
            LaunchInfo.IsOpen = true;
            return;
        }
        ConfigStore.Update(c => c.GamePlayerName = player);

        LogBox.Text = "";
        LaunchInfo.Severity = InfoBarSeverity.Informational;
        LaunchInfo.Message = "正在记录启动前的 Mod 组合…";
        LaunchInfo.IsOpen = true;
        try
        {
            await _context.StartAsync(version, player, (int)MemoryBox.Value, AppendLog);
            LaunchInfo.Message = "SweetPotatoClient 已启动。";
            LaunchInfo.Severity = InfoBarSeverity.Success;
        }
        catch (Exception ex)
        {
            AppendLog("启动失败：" + ex);
            LaunchInfo.Severity = InfoBarSeverity.Error;
            LaunchInfo.Message = ex.Message;
        }
        finally { SyncLaunch(); }
    }

    private void SyncLaunch()
    {
        LaunchButton.IsEnabled = _version != null && !_context.StartingGame && !_context.IsGameRunning;
        var locked = _context.StartingGame || _context.IsGameRunning;
        PlayerBox.IsEnabled = !locked;
        MemoryBox.IsEnabled = !locked;
        SaveIdentityButton.IsEnabled = !locked;
        LaunchProgress.IsActive = _context.StartingGame;
        LaunchProgress.Visibility = _context.StartingGame ? Visibility.Visible : Visibility.Collapsed;
        if (LaunchInfo.Severity != InfoBarSeverity.Error && !_context.StartingGame && _context.LastGameMessage.Length > 0)
        {
            LaunchInfo.Message = _context.LastGameMessage;
            LaunchInfo.Severity = InfoBarSeverity.Informational;
        }
    }

    private void AppendLog(string message)
    {
        AppEnvironment.Log(message);
        LogBox.Text += (LogBox.Text.Length == 0 ? "" : Environment.NewLine) + message;
        if (LogBox.Text.Length > 30000) LogBox.Text = LogBox.Text[^30000..];
        LogBox.SelectionStart = LogBox.Text.Length;
    }

    private void OpenFolderClicked(object sender, RoutedEventArgs e)
    {
        var path = _context.State.ClientPath;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
        }
        catch
        {
            // 忽略资源管理器启动失败
        }
    }

    private void InstallClicked(object sender, RoutedEventArgs e) => AppServices.Navigate("install");
}
