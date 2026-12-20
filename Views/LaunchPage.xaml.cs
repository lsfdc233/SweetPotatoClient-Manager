using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SweetPotatoManager.Services;

namespace SweetPotatoManager.Views;

public sealed partial class LaunchPage : Page
{
    private readonly ManagerContext _context;
    private MinecraftVersion? _version;
    private bool _identityBuilt;
    private bool _perfBuilt;

    public LaunchPage()
    {
        InitializeComponent();
        _context = AppServices.RequireContext();
        Loaded += (_, _) =>
        {
            _context.GameChanged += SyncLaunch;
            if (!_identityBuilt) { BuildIdentity(); _identityBuilt = true; }
            if (!_perfBuilt) { BuildPerformance(); _perfBuilt = true; }
            RefreshPage();
            SyncLaunch();
            StartPerformance();
        };
        Unloaded += (_, _) => { _context.GameChanged -= SyncLaunch; StopPerformance(); };
    }

    private void RefreshPage()
    {
        var config = ConfigStore.Current;
        var account = PlayerAccountService.Current;
        PlayerAvatar.Source = UiHelpers.LoadBitmap(_context.AvatarPath);
        PlayerText.Text = "玩家：" + (account.LoggedIn ? account.Name : "未登录");
        MemoryText.Text = "内存：" + config.MemoryMb + " MB";
        _version = MinecraftLauncher.GetClientVersion(_context.State.ClientPath);
        if (_version == null)
        {
            ClientNameText.Text = "未找到 SweetPotatoClient";
            ClientIdText.Text = "客户端目录缺少 SweetPotatoClient.json 标识文件。";
            SelectedVersionText.Text = "无法启动";
            VersionTypeText.Text = "请先在「启动设置」安装整合包";
        }
        else
        {
            ClientNameText.Text = _version.Name;
            ClientIdText.Text = _version.JsonId;
            SelectedVersionText.Text = _version.Name;
            VersionTypeText.Text = _version.JsonId;
        }
        ApplyPackIcon();
        UpdateIdentity();
    }

    private void RefreshClicked(object sender, RoutedEventArgs e) => RefreshPage();

    private async void LaunchClicked(object sender, RoutedEventArgs e)
    {
        if (_context.StartingGame) { _context.CancelGameLaunch(); SyncLaunch(); return; }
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
        if (!PlayerAccountService.Current.LoggedIn)
        {
            LaunchInfo.Severity = InfoBarSeverity.Warning;
            LaunchInfo.Message = "请先登录玩家身份。";
            LaunchInfo.IsOpen = true;
            return;
        }
        LogBox.Text = "";
        LaunchInfo.Severity = InfoBarSeverity.Informational;
        LaunchInfo.Message = "正在准备启动…";
        LaunchInfo.IsOpen = true;
        try
        {
            await _context.StartAsync(version, PlayerAccountService.Current.Name, ConfigStore.Current.MemoryMb, AppendLog);
            LaunchInfo.Message = "SweetPotatoClient 已启动。";
            LaunchInfo.Severity = InfoBarSeverity.Success;
        }
        catch (Exception ex)
        {
            AppendLog("启动失败：" + ex.Message);
            LaunchInfo.Severity = InfoBarSeverity.Error;
            LaunchInfo.Message = ex.Message;
        }
        finally { SyncLaunch(); }
    }

    private void SyncLaunch()
    {
        LaunchButton.IsEnabled = _version != null && !_context.IsGameRunning || _context.StartingGame;
        LaunchProgress.IsActive = _context.StartingGame;
        LaunchProgress.Visibility = _context.StartingGame ? Visibility.Visible : Visibility.Collapsed;
        if (_context.StartingGame) { LaunchInfo.Severity = InfoBarSeverity.Informational; LaunchInfo.Message = _context.PhaseText; LaunchInfo.IsOpen = true; }
        else if (LaunchInfo.Severity != InfoBarSeverity.Error && _context.LastGameMessage.Length > 0)
        {
            LaunchInfo.Message = _context.LastGameMessage;
            LaunchInfo.Severity = InfoBarSeverity.Informational;
            LaunchInfo.IsOpen = true;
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
        try { Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true }); }
        catch { }
    }

    private void InstallClicked(object sender, RoutedEventArgs e) => AppServices.Navigate("install");
}
