using System.Diagnostics;
using Microsoft.UI.Xaml;
using Velopack;
using Velopack.Locators;

namespace SweetPotatoManager.Services;

public sealed partial class ManagerContext
{
    private CancellationTokenSource? _transfer;
    private ReleaseService? _source;
    private UpdateManager? _updater;
    private UpdateInfo? _offer;
    private bool _installing;
    public bool ManagerWorking => _transfer != null;
    public bool ManagerReady { get; private set; }
    public bool ApplyOnExit { get; set; }
    public bool InstallingManager => _installing;
    public string ManagerStatus { get; private set; } = "尚未检查";
    public int ManagerPercent { get; private set; }
    public event Action? ManagerChanged;
    public Func<Task<bool>>? BeforeManagerRestart { get; set; }
    private static string RecoveryDir => Path.Combine(VelopackLocator.Current.RootAppDir!, "SPCM-Recovery");

    private void ReportManager(string text, int progress = 0)
    {
        ManagerStatus = text;
        ManagerPercent = progress;
        ManagerChanged?.Invoke();
    }

    public void CancelManager() => _transfer?.Cancel();

    public void ResetManager()
    {
        _offer = null;
        ManagerReady = ApplyOnExit = false;
        State.Manager = new() { CurrentVersion = AppInfo.Version };
        ReportManager("尚未检查");
    }

    public async Task CheckManagerAsync(bool background = false)
    {
        if (ManagerWorking || _installing) return;
        var locator = VelopackLocator.Current;
        if (locator.CurrentlyInstalledVersion == null)
        {
            ReportManager("开发目录不支持自更新，请使用正式安装版或便携版。");
            return;
        }
        if (background && File.Exists(Path.Combine(RecoveryDir, "paused"))) return;
        using var token = _transfer = new CancellationTokenSource();
        var download = false;
        ReportManager("正在检查已签名的版本索引…");
        try
        {
            var source = await ReleaseService.Discover(ConfigStore.Current.PreviewManager, token.Token);
            var manager = new UpdateManager(source, new UpdateOptions { ExplicitChannel = "win-x64" });
            var offer = await manager.CheckForUpdatesAsync();
            if (offer != null && offer.DeltasToTarget.Length > 0 &&
                (source.DeltaBase == null || offer.BaseRelease?.Version.ToString() != source.DeltaBase))
                offer = new UpdateInfo(offer.TargetFullRelease, false, null, []);
            token.Token.ThrowIfCancellationRequested();
            var target = source.Latest;
            var available = offer != null && target.Version > manager.CurrentVersion;
            var ready = available && File.Exists(Path.Combine(locator.PackagesDir!, target.FileName));
            if (ready)
            {
                try { await Task.Run(() => source.VerifyStaged(Path.Combine(locator.PackagesDir!, target.FileName), token.Token)); }
                catch (InvalidDataException) { File.Delete(Path.Combine(locator.PackagesDir!, target.FileName)); ready = false; }
            }
            _source = source;
            _updater = manager;
            _offer = available ? offer : null;
            ManagerReady = ready;
            ApplyOnExit = false;
            State.Manager = new()
            {
                CurrentVersion = AppInfo.Version, LatestTag = source.Tag, UpdateAvailable = available,
                AssetName = target.FileName, Sha256 = target.SHA256, Body = target.NotesMarkdown ?? ""
            };
            var bytes = offer?.DeltasToTarget is { Length: > 0 } deltas ? deltas.Sum(x => x.Size) : target.Size;
            ReportManager(ready ? "更新已就绪" : available ? $"发现新版，预计 {bytes / 1048576d:F1} MiB" : "已是最新版本");
            download = background && ConfigStore.Current.AutoDownloadManager && available && !ready;
            if (available && !download) NotificationService.Show("管理器有新版本", source.Tag + " · 请打开更新和下载");
        }
        catch (OperationCanceledException) { ReportManager("已取消检查"); }
        catch (Exception ex) { ReportManager("检查失败：" + ex.Message); AddLog(ManagerStatus); }
        finally { _transfer = null; ManagerChanged?.Invoke(); }
        if (download) await DownloadManagerAsync();
    }

    public async Task DownloadManagerAsync()
    {
        if (_offer == null || _updater == null || ManagerWorking || _installing || ManagerReady) return;
        using var token = _transfer = new CancellationTokenSource();
        ReportManager("开始下载…");
        try
        {
            var offer = _offer;
            await _updater.DownloadUpdatesAsync(offer, p => _dispatcher.TryEnqueue(() =>
            {
                if (_transfer == token && !ManagerReady) ReportManager($"正在下载和校验 {p}%", p);
            }), token.Token);
            var asset = offer.TargetFullRelease;
            var path = Path.Combine(VelopackLocator.Current.PackagesDir!, asset.FileName);
            var source = _source!;
            try { await Task.Run(() => source.VerifyStaged(path, token.Token)); }
            catch (InvalidDataException)
            {
                File.Delete(path);
                ReportManager("校验失败，重新获取完整包…");
                await _updater.DownloadUpdatesAsync(new UpdateInfo(asset, false, null, []), null, token.Token);
                await ReleaseService.Verify(path, asset, token.Token);
            }
            ManagerReady = true;
            ReportManager("已验证，等待安装", 100);
            NotificationService.Show("管理器更新已就绪", "可在游戏结束后重启安装。");
        }
        catch (OperationCanceledException) { ReportManager("已取消下载"); }
        catch (Exception ex) { ReportManager("下载失败：" + ex.Message); AddLog(ManagerStatus); }
        finally { _transfer = null; ManagerChanged?.Invoke(); }
    }

    public static void ConfirmStartup()
    {
        if (VelopackLocator.Current.CurrentlyInstalledVersion == null) return;
        try
        {
            var pending = Path.Combine(RecoveryDir, "pending");
            if (File.Exists(pending) && File.ReadAllText(pending) == AppInfo.Version)
            {
                File.Delete(pending);
                File.Delete(Path.Combine(RecoveryDir, "paused"));
                AppEnvironment.Log("管理器升级启动成功 " + AppInfo.Version);
            }
        }
        catch (Exception ex) { AppEnvironment.Log("无法确认启动：" + ex.Message); }
    }

    private static void BackupProgram()
    {
        var active = AppContext.BaseDirectory;
        if (!Directory.GetParent(Path.TrimEndingDirectorySeparator(active))!.FullName.Equals(
            Path.TrimEndingDirectorySeparator(VelopackLocator.Current.RootAppDir!), StringComparison.OrdinalIgnoreCase))
            throw new IOException("程序目录与更新根目录不匹配。");
        var previous = Path.Combine(RecoveryDir, "previous");
        var stage = Path.Combine(RecoveryDir, "stage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            foreach (var file in Directory.EnumerateFiles(active, "*", new EnumerationOptions
                { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false }))
            {
                var target = Path.Combine(stage, Path.GetRelativePath(active, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
            File.Copy(Path.Combine(stage, "Recovery.exe"), Path.Combine(RecoveryDir, "Recovery.exe"), true);
            if (Directory.Exists(previous)) Directory.Delete(previous, true);
            Directory.Move(stage, previous);
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
    }

    public async Task InstallManagerAsync(bool restart)
    {
        if (_installing || ManagerWorking || !ManagerReady || _offer == null || _updater == null) return;
        if (SessionActive || State.Busy) { ReportManager("请等待游戏和当前任务结束。"); return; }
        _installing = true;
        ApplyOnExit = false;
        var exiting = false;
        var reserved = false;
        try
        {
            if (BeforeManagerRestart != null && !await BeforeManagerRestart()) return;
            if (SessionActive || State.Busy) { ReportManager("游戏或任务已经启动，请稍后安装。"); return; }
            State.Busy = reserved = true;
            ReportManager("正在验证更新并备份当前版本…");
            var asset = _offer.TargetFullRelease;
            var path = Path.Combine(VelopackLocator.Current.PackagesDir!, asset.FileName);
            await Task.Run(() => _source!.VerifyStaged(path, default));
            await Task.Run(BackupProgram);
            if (SessionActive) throw new InvalidOperationException("游戏仍在运行。");
            var pending = Path.Combine(RecoveryDir, "pending");
            File.WriteAllText(pending, State.Manager.LatestTag);
            _updater.WaitExitThenApplyUpdates(asset, false, restart);
            exiting = true;
            if (restart)
            {
                try { Process.Start(Path.Combine(RecoveryDir, "Recovery.exe"), "--watch"); }
                catch (Exception ex) { AddLog(ex.Message); }
            }
            Application.Current.Exit();
        }
        catch (Exception ex) { ReportManager("安装未完成：" + ex.Message); AddLog(ManagerStatus); }
        finally
        {
            if (!exiting)
            {
                if (reserved) State.Busy = false;
                _installing = false;
                ManagerChanged?.Invoke();
            }
        }
    }
}
