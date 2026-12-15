using SweetPotatoManager.Services.Updates;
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
        Loaded += (_, _) => RefreshPage();
    }

    private void RefreshPage()
    {
        var config = ConfigStore.Current;
        PlayerBox.Text = _context.State.PlayerName;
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
        LaunchButton.IsEnabled = _context.Game is not { HasExited: false };
    }

    private void RefreshClicked(object sender, RoutedEventArgs e) => RefreshPage();

    private async void SavePlayerClicked(object sender, RoutedEventArgs e)
    {
        var name = PlayerBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name)) return;
        await _context.SavePlayerAsync(name);
        PlayerText.Text = "玩家：" + name;
        PlayerAvatar.Source = UiHelpers.LoadBitmap(_context.AvatarPath);
        PlayerBox.Text = name;
        LaunchInfo.Severity = InfoBarSeverity.Success;
        LaunchInfo.Message = "玩家名已保存。";
        LaunchInfo.IsOpen = true;
    }

    private async void LaunchClicked(object sender, RoutedEventArgs e)
    {
        if (_context.StartingGame || _context.Game is { HasExited: false })
        {
            LaunchInfo.Severity = InfoBarSeverity.Warning;
            LaunchInfo.Message = "SweetPotatoClient 已经在运行。";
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

        var memory = (int)Math.Clamp(MemoryBox.Value, 512, 65536);
        ConfigStore.Update(c =>
        {
            c.PlayerName = player;
            c.LaunchVersion = version.Name;
            c.MemoryMb = memory;
        });
        _context.State.PlayerName = player;

        LaunchButton.IsEnabled = false;
        LaunchProgress.IsActive = true;
        LaunchProgress.Visibility = Visibility.Visible;
        LaunchInfo.Severity = InfoBarSeverity.Informational;
        LaunchInfo.Message = "正在启动 SweetPotatoClient...";
        LaunchInfo.IsOpen = true;
        LogBox.Text = "";
        var sw = Stopwatch.StartNew();

        try
        {
            _context.StartingGame = true;
            var root = version.Directory;
            var store = new UpdateStore(root);
            string? stateKey = null;
            LaunchInfo.Message = "正在记录启动前的 Mod 组合…";
            try
            {
                stateKey = await Task.Run(() => new UpdateEngine(root, new RepositoryService()).CaptureLaunchState(default));
            }
            catch (Exception ex) { _context.AddLog("未能记录启动前清单 " + ex.Message); }
            if (store.HasJournal)
                throw new IOException("上次更新中断，请先打开「更新和下载」恢复。");
            NotificationService.Show("开始启动游戏", version.Name);
            var process = await MinecraftLauncher.LaunchAsync(
                version,
                player,
                memory,
                message => DispatcherQueue.TryEnqueue(() => AppendLog(message)));
            _context.Game = process;
            var launch = new LaunchRecord(DateTimeOffset.Now, stateKey);
            void Record(LaunchRecord entry)
            {
                try { entry.Write(root); }
                catch (Exception ex) { _context.AddLog("未能保存运行记录 " + ex.Message); }
            }
            AppendLog("Java 已启动，PID=" + process.Id);
            LaunchInfo.Message = "SweetPotatoClient 已启动。";
            LaunchInfo.Severity = InfoBarSeverity.Success;

            _ = Task.Run(async () =>
            {
                Record(launch);
                await process.WaitForExitAsync();
                Record(launch with { End = DateTimeOffset.Now, Code = process.ExitCode });
                sw.Stop();
                DispatcherQueue.TryEnqueue(() =>
                {
                    AppendLog($"游戏进程退出：code={process.ExitCode}，运行 {sw.Elapsed.TotalSeconds:F1}s");
                    LaunchButton.IsEnabled = true;
                    LaunchProgress.IsActive = false;
                    LaunchProgress.Visibility = Visibility.Collapsed;
                    NotificationService.UpdateCompleted("游戏", $"进程已退出（{process.ExitCode}）");
                });
            });
        }
        catch (Exception ex)
        {
            AppendLog("启动失败：" + ex);
            LaunchInfo.Severity = InfoBarSeverity.Error;
            LaunchInfo.Message = ex.Message;
            LaunchButton.IsEnabled = true;
            LaunchProgress.IsActive = false;
            LaunchProgress.Visibility = Visibility.Collapsed;
            NotificationService.UpdateFailed("游戏", ex.Message);
        }
        finally { _context.StartingGame = false; }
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
}
