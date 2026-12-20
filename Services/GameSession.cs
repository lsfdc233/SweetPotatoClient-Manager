using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.UI.Windowing;
using SweetPotatoManager.Services.Updates;

namespace SweetPotatoManager.Services;

public enum GameRunPhase { Idle, Preparing, Launching, Running, Cancelling }

public enum GameExitOutcome { None, Normal, Cancelled, LaunchFailed, Crashed }

public sealed partial class ManagerContext
{
    internal event Action? GameChanged;
    internal event Action? GameLogChanged;
    private readonly object _logSync = new();
    private readonly List<string> _sessionLogs = [];
    private CancellationTokenSource? _launchCts;
    private int _sessionId;
    private IntPtr _gameWindow;
    private static readonly Regex SecretPattern = new(
        @"(?i)(cookie|password|passwd|authorization|token|auth[_-]?key|auth[_-]?id|hskey-[a-z]+-[A-Za-z0-9_-]+)(\s*[:=]\s*|\s+)([^\s,;]+)",
        RegexOptions.Compiled);

    public GameRunPhase Phase { get; private set; } = GameRunPhase.Idle;
    public string PhaseText { get; private set; } = "就绪";
    public string LastGameMessage { get; private set; } = "";
    public GameExitOutcome LastGameOutcome { get; private set; } = GameExitOutcome.None;
    public DateTimeOffset? GameStartedAt { get; private set; }
    public int SessionLogVersion { get; private set; }
    internal string? ActiveServer { get; private set; }
    public bool IsGameRunning => Phase == GameRunPhase.Running && Game is { HasExited: false };

    public string[] SessionLogSnapshot()
    {
        lock (_logSync) return _sessionLogs.ToArray();
    }

    public static string RedactLog(string text)
    {
        var clean = SecretPattern.Replace(text ?? "", m => m.Groups[1].Value + m.Groups[2].Value + "***");
        clean = Regex.Replace(clean, @"(?i)(--accessToken\s+)\S+", "$1***");
        clean = Regex.Replace(clean, @"(?i)(--session\s+)\S+", "$1***");
        return clean;
    }

    public void AppendSessionLog(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        foreach (var raw in message.Replace("\r\n", "\n").Split('\n'))
        {
            var line = RedactLog(raw.TrimEnd());
            if (line.Length == 0) continue;
            if (line.Length > 600) line = line[..600] + "…";
            AppEnvironment.Log(line);
            lock (_logSync)
            {
                _sessionLogs.Add(line);
                while (_sessionLogs.Count > 32) _sessionLogs.RemoveAt(0);
                SessionLogVersion++;
            }
            _dispatcher.TryEnqueue(() => State.AddLog(line));
            GameLogChanged?.Invoke();
        }
    }

    internal async Task StartAsync(MinecraftVersion version, string player, int memory, Action<string> log, HomeServer? server = null)
    {
        if (StartingGame || IsGameRunning) throw new InvalidOperationException("游戏已在运行。");
        if (State.Busy) throw new InvalidOperationException("请等待当前任务结束。");
        var config = ConfigStore.Current;
        var account = PlayerAccountService.Current;
        var gameIdentity = account.LoggedIn ? account.Name : string.IsNullOrWhiteSpace(config.GamePlayerName) ? player : config.GamePlayerName.Trim();
        if (string.IsNullOrWhiteSpace(gameIdentity)) throw new InvalidOperationException("请先设置游戏身份。");
        if (server?.Maintenance == true) throw new InvalidOperationException("服务器维护中。");
        string root = version.Directory;
        bool SameClient() => !string.IsNullOrWhiteSpace(State.ClientPath) &&
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(State.ClientPath)).Equals(
                Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase);
        if (!SameClient()) throw new InvalidOperationException("实例已切换，请重新选择。");

        _launchCts?.Dispose();
        var cts = new CancellationTokenSource();
        _launchCts = cts;
        var ct = cts.Token;
        var session = ++_sessionId;
        lock (_logSync) { _sessionLogs.Clear(); SessionLogVersion++; }
        var sw = Stopwatch.StartNew();
        void Stage(string text)
        {
            AppendSessionLog(text);
            if (_dispatcher.HasThreadAccess)
            {
                PhaseText = text;
                GameChanged?.Invoke();
            }
            else _dispatcher.TryEnqueue(() => { if (session == _sessionId) { PhaseText = text; GameChanged?.Invoke(); } });
        }

        OnUi(() =>
        {
            StartingGame = true;
            Phase = GameRunPhase.Preparing;
            PhaseText = "检查客户端文件";
            LastGameMessage = "";
            LastGameOutcome = GameExitOutcome.None;
            GameStartedAt = DateTimeOffset.Now;
            ActiveServer = server?.Name;
            _gameWindow = IntPtr.Zero;
            GameChanged?.Invoke();
        });
        try
        {
            var store = new UpdateStore(root);
            if (store.HasJournal) throw new IOException("上次更新中断，请先在「更新和下载」恢复更新。");
            Stage("检查客户端文件");
            if (!File.Exists(version.JsonPath)) throw new FileNotFoundException("找不到版本 JSON", version.JsonPath);
            if (!SameClient() || State.Busy) throw new InvalidOperationException("实例已切换或正在处理其他任务，请稍后重试。");
            Stage("检查身份、Java 与内存");
            memory = Math.Clamp(memory, 512, 65536);
            var launchVersion = version;
            if (!string.IsNullOrWhiteSpace(config.GameJavaPath))
            {
                if (!File.Exists(config.GameJavaPath)) throw new FileNotFoundException("所选 Java 不存在，请重新选择。", config.GameJavaPath);
                launchVersion = new MinecraftVersion
                {
                    Name = version.Name, Directory = version.Directory, Root = version.Root,
                    JsonPath = version.JsonPath, JsonId = version.JsonId, JavaPath = config.GameJavaPath,
                };
            }
            if (string.IsNullOrWhiteSpace(launchVersion.JavaPath) || !File.Exists(launchVersion.JavaPath))
                throw new FileNotFoundException("找不到 Java，请检查客户端 jdk 目录或 JAVA_HOME");
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            Stage("记录启动前清单");
            string? stateKey = null;
            try
            {
                stateKey = await Task.Run(() => new UpdateEngine(root, new RepositoryService()).CaptureLaunchState(default), ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { AppendSessionLog("未能记录启动前清单：" + ex.Message); }
            if (store.HasJournal) throw new IOException("上次更新中断，请先在「更新和下载」恢复更新。");
            if (!SameClient() || State.Busy) throw new InvalidOperationException("实例已切换或正在处理其他任务，请稍后重试。");
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);

            Stage("生成启动参数");
            Stage("准备网络代理");
            await AcquireLaunchProxyAsync(ct);
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            ConfigStore.Update(c => { c.LaunchVersion = version.Name; c.MemoryMb = memory; });
            NotificationService.Show("开始启动游戏", version.Name);
            var process = await MinecraftLauncher.LaunchAsync(launchVersion, gameIdentity, memory,
                text => AppendSessionLog(text), server: server?.Address);
            if (ct.IsCancellationRequested)
            {
                try { if (!process.HasExited) process.Kill(true); } catch { }
                throw new OperationCanceledException(ct);
            }
            var launch = new LaunchRecord(DateTimeOffset.Now, stateKey);
            OnUi(() =>
            {
                if (session != _sessionId) return;
                Game = process;
                Phase = GameRunPhase.Launching;
                PhaseText = "等待游戏窗口";
                GameChanged?.Invoke();
            });
            _ = MonitorSessionAsync(session, process, launch, root, server?.Name, ct, sw);
        }
        catch (OperationCanceledException)
        {
            await ReleaseAutoProxyAsync();
            AppendSessionLog("启动已取消");
            OnUi(() =>
            {
                if (session != _sessionId) return;
                StartingGame = false;
                Phase = GameRunPhase.Idle;
                PhaseText = "已取消启动";
                LastGameOutcome = GameExitOutcome.Cancelled;
                LastGameMessage = "已取消本次启动。";
                ActiveServer = null;
                GameChanged?.Invoke();
            });
        }
        catch (Exception ex)
        {
            await ReleaseAutoProxyAsync();
            AppendSessionLog("启动失败：" + ex.Message);
            OnUi(() =>
            {
                if (session != _sessionId) return;
                StartingGame = false;
                Phase = GameRunPhase.Idle;
                PhaseText = "启动失败";
                LastGameOutcome = GameExitOutcome.LaunchFailed;
                LastGameMessage = ex.Message;
                ActiveServer = null;
                Game = null;
                GameChanged?.Invoke();
            });
            NotificationService.UpdateFailed("游戏", ex.Message);
            throw;
        }
    }

    public void CancelGameLaunch()
    {
        if (Phase is not (GameRunPhase.Preparing or GameRunPhase.Launching)) return;
        Phase = GameRunPhase.Cancelling;
        PhaseText = "正在取消";
        AppendSessionLog("正在取消启动…");
        try { _launchCts?.Cancel(); } catch { }
        try
        {
            if (Game is { HasExited: false } process) process.Kill(true);
        }
        catch (Exception ex) { AppendSessionLog("结束本次启动进程失败：" + ex.Message); }
        GameChanged?.Invoke();
    }

    private async Task MonitorSessionAsync(int session, Process process, LaunchRecord launch, string root,
        string? serverName, CancellationToken ct, Stopwatch sw)
    {
        void Record(LaunchRecord record)
        {
            try { record.Write(root); }
            catch (Exception ex) { AppendSessionLog("未能保存运行记录：" + ex.Message); }
        }
        Record(launch);
        var window = IntPtr.Zero;
        var running = false;
        try
        {
            while (!process.HasExited && !ct.IsCancellationRequested)
            {
                window = FindGameWindow(process);
                if (window != IntPtr.Zero) { running = true; break; }
                await Task.Delay(350, CancellationToken.None);
            }
            if (running && !ct.IsCancellationRequested)
            {
                var elapsed = sw.Elapsed;
                AppendSessionLog($"游戏窗口已出现（{elapsed.TotalSeconds:F1}s）");
                OnUi(() =>
                {
                    if (session != _sessionId) return;
                    _gameWindow = window;
                    Phase = GameRunPhase.Running;
                    PhaseText = "游戏运行中";
                    StartingGame = false;
                    GameChanged?.Invoke();
                    if (ConfigStore.Current.MinimizeOnLaunch) MinimizeManager();
                });
                await process.WaitForExitAsync();
            }
            else
            {
                await process.WaitForExitAsync();
            }
        }
        catch (Exception ex) { AppendSessionLog("监视游戏进程失败：" + ex.Message); }

        var end = DateTimeOffset.Now;
        var code = 0;
        try { code = process.ExitCode; } catch { }
        Record(launch with { End = end, Code = code });
        var cancelled = ct.IsCancellationRequested;
        var outcome = cancelled ? GameExitOutcome.Cancelled :
            !running && code != 0 ? GameExitOutcome.LaunchFailed :
            !running ? GameExitOutcome.LaunchFailed :
            code == 0 ? GameExitOutcome.Normal : GameExitOutcome.Crashed;
        var message = cancelled ? "已取消本次启动。" :
            running && code == 0 ? "游戏已正常退出。" :
            running ? $"游戏异常退出（code={code}）。" :
            code == 0 ? "游戏进程在窗口出现前退出，证据不足。" : $"游戏启动失败（code={code}）。";
        AppendSessionLog(message + $" 运行 {(end - launch.Start).TotalSeconds:F1}s");
        OnUi(() =>
        {
            if (session != _sessionId) return;
            Phase = GameRunPhase.Idle;
            StartingGame = false;
            _gameWindow = IntPtr.Zero;
            ActiveServer = null;
            LastGameOutcome = outcome;
            LastGameMessage = message;
            PhaseText = outcome switch { GameExitOutcome.Normal => "游戏已退出", GameExitOutcome.Cancelled => "已取消启动", GameExitOutcome.Crashed => "游戏异常退出", _ => "启动失败" };
            if (Game == process) { /* keep exited process for ExitCode display */ }
            GameChanged?.Invoke();
            NotificationService.UpdateCompleted("游戏", message);
        });
        await ReleaseAutoProxyAsync();
    }

    public bool ActivateGameWindow()
    {
        if (!IsGameRunning || Game == null) return false;
        var window = _gameWindow != IntPtr.Zero && IsWindow(_gameWindow) ? _gameWindow : FindGameWindow(Game);
        if (window == IntPtr.Zero) return false;
        _gameWindow = window;
        if (IsIconic(window)) ShowWindow(window, SW_RESTORE);
        else ShowWindow(window, SW_SHOW);
        var ok = SetForegroundWindow(window);
        if (!ok) { ShowWindowAsync(window, SW_SHOW); ok = SetForegroundWindow(window); }
        return ok;
    }

    private static IntPtr FindGameWindow(Process process)
    {
        try
        {
            process.Refresh();
            var handle = process.MainWindowHandle;
            if (handle != IntPtr.Zero && IsWindowVisible(handle)) return handle;
        }
        catch { }
        return IntPtr.Zero;
    }

    private static void MinimizeManager()
    {
        try
        {
            if (SweetPotatoManager.AppServices.MainWindow is SweetPotatoManager.MainWindow window &&
                window.AppWindow.Presenter is OverlappedPresenter presenter)
                presenter.Minimize();
        }
        catch { }
    }

    private void OnUi(Action action)
    {
        if (_dispatcher.HasThreadAccess) action();
        else _dispatcher.TryEnqueue(() => action());
    }

    private const int SW_SHOW = 5;
    private const int SW_RESTORE = 9;
    private const int SW_SHOWASYNC = 9;
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
}
