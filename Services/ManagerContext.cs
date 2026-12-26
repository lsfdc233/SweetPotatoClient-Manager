using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace SweetPotatoManager.Services;

public sealed partial class ManagerContext
{
    private readonly DispatcherQueue _dispatcher;
    private readonly ClientService _clientService = new();

    public ManagerState State { get; } = new();
    public Process? Game { get; private set; }
    public bool StartingGame { get; private set; }
    public string? AvatarPath { get; private set; }
    public ServerLinkService ServerLink { get; } = new();
    public TailscaleService Tailscale { get; } = new();
    public EmbeddedScaleService EmbeddedScale { get; } = new();
    public EmbeddedScaleAttempt? EmbeddedProxy { get; set; }


    public ManagerContext(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        State.PropertyChanged += (_, _) => StateChanged?.Invoke();
    }

    public event Action? StateChanged;

    public void AddLog(string message)
    {
        AppEnvironment.Log(message);
        if (_dispatcher.HasThreadAccess)
        {
            State.AddLog(message);
        }
        else
        {
            _dispatcher.TryEnqueue(() => State.AddLog(message));
        }
    }

    public async Task InitializeAsync(string? explicitClient)
    {
        var config = await Task.Run(() => ConfigStore.Current);
        State.PlayerName = config.PlayerName;
        var configClient = config.ClientPath;
        var client = AppEnvironment.ResolveClient(explicitClient ?? configClient);
        if (!string.IsNullOrWhiteSpace(client))
        {
            await Task.Run(() => LegacyMigrator.MigrateClient(client));
            AppEnvironment.SaveClientPath(client);
        }
        State.ClientPath = client ?? "";

        _ = LoadAvatarAsync();
        await RefreshClientAsync();
        AddLog("配置文件：" + ConfigStore.ConfigFile);
        AddLog("客户端：" + (string.IsNullOrWhiteSpace(client) ? "未找到" : client));
        if (!string.IsNullOrWhiteSpace(client))
        {
            AddLog("version.txt：" + AppEnvironment.ReadVersion(client));
        }
    }

    public async Task LoadAvatarAsync()
    {
        var name = State.PlayerName;
        var path = await PlayerService.LoadAvatarAsync(name);
        if (State.PlayerName != name) return;
        AvatarPath = path ?? PlayerService.FallbackAvatar();
        StateChanged?.Invoke();
    }

    public async Task RefreshClientAsync()
    {
        var path = State.ClientPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            State.Client = new ClientSnapshot { Path = "", Loading = false, Error = "没有客户端" };
            return;
        }
        State.Busy = true;
        State.Phase = "读取客户端";
        try
        {
            var previous = State.Client;
            var snapshot = await Task.Run(() => _clientService.Snapshot(path));
            if (string.Equals(previous.Path, path, StringComparison.OrdinalIgnoreCase))
            {
                snapshot = new ClientSnapshot
                {
                    Path = snapshot.Path,
                    Exists = snapshot.Exists,
                    LocalVersion = snapshot.LocalVersion,
                    LatestVersion = previous.LatestVersion,
                    Pending = previous.Pending,
                    PclExists = snapshot.PclExists,
                    PclReadOnly = snapshot.PclReadOnly,
                    Error = snapshot.Error,
                };
            }
            State.Client = snapshot;
            if (!string.IsNullOrWhiteSpace(snapshot.Error)) AddLog(snapshot.Error);
        }
        finally
        {
            State.Busy = false;
            State.Phase = "就绪";
        }
    }

    public void PublishClientStatus(string path, string applied, string latest, int pending)
    {
        if (State.ClientPath != path) return;
        State.Client = new ClientSnapshot
        {
            Path = path, Exists = true, LocalVersion = applied, LatestVersion = latest,
            Pending = pending, PclExists = State.Client.PclExists, PclReadOnly = State.Client.PclReadOnly
        };
    }

    public async Task CheckReleaseAsync()
    {
        var path = State.ClientPath;
        if (!State.Client.Exists || string.IsNullOrWhiteSpace(path)) return;
        var previous = State.Client;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var latest = await new RepositoryService().LatestAsync(timeout.Token);
            if (State.Client != previous || State.ClientPath != path || State.Busy) return;
            PublishClientStatus(path, previous.LocalVersion, latest, previous.Pending);
            if (!latest.Equals(previous.LocalVersion, StringComparison.OrdinalIgnoreCase))
                NotificationService.Show("整合包有新发布", $"目标 {latest[..8]}，打开「更新和下载」查看文件差异。");
        }
        catch (Exception ex) { AddLog("检查上游版本失败 " + ex.Message); }
    }

    public void Progress(int value, string phase)
    {
        if (_dispatcher.HasThreadAccess)
        {
            State.Progress = value;
            State.Phase = phase;
        }
        else
        {
            _dispatcher.TryEnqueue(() =>
            {
                State.Progress = value;
                State.Phase = phase;
            });
        }
    }

    public async Task CheckManagerAsync()
    {
        State.Busy = true;
        State.Phase = "检查 Manager 更新";
        try
        {
            var snapshot = await ReleaseService.FetchLatestAsync();
            State.Manager = snapshot;
            if (!string.IsNullOrWhiteSpace(snapshot.Error)) AddLog(snapshot.Error);
            else
            {
                AddLog($"Manager：当前 {snapshot.CurrentVersion}，云端 {snapshot.LatestTag}");
                if (snapshot.UpdateAvailable)
                {
                    NotificationService.Show("发现 Manager 更新", $"{snapshot.CurrentVersion} → {snapshot.LatestTag}");
                }
            }
        }
        finally
        {
            State.Busy = false;
            State.Phase = "就绪";
        }
    }

    public async Task<bool> ApplyManagerUpdateAsync()
    {
        var snapshot = State.Manager;
        if (!snapshot.UpdateAvailable) return false;
        if (!snapshot.AssetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            AddLog("当前 Release 没有 WinUI 目录 zip，无法自动更新。");
            return false;
        }
        State.Busy = true;
        State.Phase = "下载 Manager";
        NotificationService.Show("开始下载 Manager", snapshot.LatestTag);
        try
        {
            var progress = new Progress<(long Done, long Total)>(p =>
            {
                var percent = p.Total > 0 ? (int)(p.Done * 100 / p.Total) : 0;
                Progress(percent, "下载 Manager");
            });
            var ok = await ReleaseService.ApplyFolderUpdateAsync(snapshot, progress);
            AddLog("更新助手已启动，Manager 即将退出。");
            NotificationService.DownloadCompleted("Manager", snapshot.LatestTag);
            await Task.Delay(700);
            Application.Current.Exit();
            return ok;
        }
        catch (Exception e)
        {
            AddLog("Manager 更新失败：" + e.Message);
            NotificationService.UpdateFailed("Manager", e.Message);
            return false;
        }
        finally
        {
            State.Busy = false;
        }
    }

    internal Func<Task<bool>>? BeforeClientChange { get; set; }

    public async Task<bool> InstallAsync(string target)
    {
        if (SessionActive || State.Busy || BeforeClientChange != null && !await BeforeClientChange()) return false;
        State.Busy = true;
        State.Phase = "安装客户端";
        State.Progress = 0;
        NotificationService.Show("开始安装客户端", target);
        var ok = false;
        try
        {
            ok = await _clientService.InstallAsync(target, AddLog, Progress);
            if (ok)
            {
                State.ClientPath = target;
                await RefreshClientAsync();
                NotificationService.UpdateCompleted("首版本客户端", "安装完成");
            }
            else
            {
                NotificationService.UpdateFailed("首版本客户端", "安装失败，请查看运行日志。");
            }
            return ok;
        }
        finally
        {
            State.Busy = false;
            State.Progress = ok ? 100 : 0;
            State.Phase = "就绪";
        }
    }

    public async Task<bool> SelectAsync(string target)
    {
        if (SessionActive || State.Busy || BeforeClientChange != null && !await BeforeClientChange()) return false;
        State.Busy = true;
        try
        {
            if (!await Task.Run(() => _clientService.Select(target, AddLog))) return false;
            State.ClientPath = target;
            await RefreshClientAsync();
            return true;
        }
        finally { State.Busy = false; }
    }

    public async Task<bool> SavePlayerAsync(string name)
    {
        try
        {
            var previous = ConfigStore.Current.PlayerName;
            PlayerService.SavePlayerName(name);
            if (!string.Equals(previous?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                ConfigStore.Update(c =>
                {
                    c.ServerCookie = "";
                    c.ServerCookieExpiresAt = "";
                });
            }
            State.PlayerName = name.Trim();
            await LoadAvatarAsync();
            AddLog("玩家名已保存：" + State.PlayerName);
            return true;
        }
        catch (Exception e)
        {
            AddLog("保存玩家名失败：" + e.Message);
            return false;
        }
    }

    public void TogglePcl(bool lockConfig)
    {
        if (string.IsNullOrWhiteSpace(State.ClientPath)) return;
        try
        {
            var pcl = new PclService(State.ClientPath);
            if (lockConfig) pcl.Relock(); else pcl.Unlock();
            _ = RefreshClientAsync();
            AddLog(lockConfig ? "PCL 配置已回锁。" : "PCL 配置已解锁。");
        }
        catch (Exception e)
        {
            AddLog("修改 PCL 配置失败：" + e.Message);
        }
    }

    public string ServerDeviceJson()
    {
        var config = ConfigStore.Current;
        if (string.IsNullOrWhiteSpace(config.DeviceId))
        {
            ConfigStore.Update(c => c.DeviceId = Guid.NewGuid().ToString("N"));
            config = ConfigStore.Current;
        }
        return JsonSerializer.Serialize(new
        {
            deviceId = config.DeviceId,
            machineName = Environment.MachineName,
            os = RuntimeInformation.OSDescription,
            osArchitecture = RuntimeInformation.OSArchitecture.ToString(),
            processArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
            appVersion = AppInfo.Version,
            clientVersion = State.Client.LocalVersion ?? "",
        });
    }

    public async Task<ServerLinkResult> ReportServerBootAsync()
    {
        var result = await ServerLink.BootReportAsync(ServerDeviceJson());
        LogServerResult("启动上报", result);
        return result;
    }

    public async Task<ServerLinkResult> LoginServerAsync(string password)
    {
        var result = await ServerLink.LoginAsync(password, ServerDeviceJson());
        LogServerResult("AuthMe 登录", result);
        return result;
    }

    public async Task<ServerLinkResult> RegisterServerAsync(string password, string confirm)
    {
        var result = await ServerLink.RegisterAsync(password, confirm, ServerDeviceJson());
        LogServerResult("AuthMe 注册", result);
        return result;
    }

    public async Task<ServerLinkResult> CheckServerSessionAsync()
    {
        var result = await ServerLink.SessionAsync(ServerDeviceJson());
        LogServerResult("Cookie 校验", result);
        return result;
    }

    public async Task<ServerLinkResult> RegisterProxyAsync(string authId)
    {
        var result = await ServerLink.RegisterProxyAsync(authId, ServerDeviceJson());
        LogServerResult("客户端代理注册", result);
        if (result.Ok && !string.IsNullOrWhiteSpace(result.UserName))
            AddLog($"Headscale 用户：{result.UserName}" + (result.UserCreated ? "（新建）" : "（已存在）"));
        return result;
    }

    private void LogServerResult(string action, ServerLinkResult result)
    {
        var detail = $"{action}：{result.Status}";
        if (!string.IsNullOrWhiteSpace(result.Reason)) detail += " / " + result.Reason;
        if (result.ReportNumber > 0) detail += $" / report={result.ReportNumber}";
        if (result.LoginNumber > 0) detail += $" / login={result.LoginNumber}";
        if (!string.IsNullOrWhiteSpace(result.Message) && result.Status is not "ok") detail += " / " + result.Message;
        AddLog(detail);
    }

    public void OpenClientDirectory()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(State.ClientPath) && Directory.Exists(State.ClientPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", State.ClientPath) { UseShellExecute = true });
            }
        }
        catch
        {
            // 忽略
        }
    }
}
