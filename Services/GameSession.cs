using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using SweetPotatoManager.Services.Diagnostics;
using SweetPotatoManager.Services.Updates;

namespace SweetPotatoManager.Services;

public enum GameRunPhase { Idle, Preparing, Launching, Running, Cancelling }

internal enum ProxyFailureChoice { Retry, Normal, Cancel }

public enum GameExitOutcome { None, Normal, Cancelled, LaunchFailed, Crashed }

public sealed partial class ManagerContext
{
    internal event Action? GameChanged;
    internal Func<Task<ProxyFailureChoice>>? AskProxyFailureAsync { get; set; }
    internal Func<int, Task<bool>>? ConfirmMemoryAsync { get; set; }
    private readonly object _logSync = new();
    private readonly Queue<string> _sessionLogs = new(512);
    private readonly List<string> _stageTimes = [];
    public string SessionSummary => string.Join(Environment.NewLine, _stageTimes.Append(PhaseText));
    private CancellationTokenSource? _launchCts;
    private int _sessionId;
    private int _sessionLogVersion;
    public bool SessionActive => Phase != GameRunPhase.Idle;

    public GameRunPhase Phase { get; private set; } = GameRunPhase.Idle;
    public string PhaseText { get; private set; } = "就绪";
    public string LastGameMessage { get; private set; } = "";
    public GameExitOutcome LastGameOutcome { get; private set; } = GameExitOutcome.None;
    public DateTimeOffset? GameStartedAt { get; private set; }
    public int SessionLogVersion => Volatile.Read(ref _sessionLogVersion);
    internal string? ActiveServer { get; private set; }
    public bool IsGameRunning => Phase == GameRunPhase.Running && Game is { HasExited: false };

    public string[] SessionLogSnapshot(bool detailed = false)
    {
        lock (_logSync) return detailed ? _sessionLogs.ToArray() : _sessionLogs.TakeLast(32).ToArray();
    }

    public static string RedactLog(string text) => SessionLogFilter.Clean(text);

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
                if (_sessionLogs.Count == 512) _sessionLogs.Dequeue();
                _sessionLogs.Enqueue(line);
                Interlocked.Increment(ref _sessionLogVersion);
            }
        }
    }

    internal async Task StartAsync(MinecraftVersion version, string player, int memory, HomeServer? server = null, string? world = null)
    {
        if (SessionActive || StartingGame || IsGameRunning) throw new InvalidOperationException("游戏已在运行。");
        if (State.Busy) throw new InvalidOperationException("请等待当前任务结束。");
        var config = ConfigStore.Current;
        var javaPath = config.GameJavaPath;
        var options = config.LaunchOptions();
        var account = PlayerAccountService.Current;
        var gameIdentity = account.LoggedIn ? account.Name : player.Trim();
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
        lock (_logSync) { _sessionLogs.Clear(); Interlocked.Increment(ref _sessionLogVersion); }
        // 摘要仅包含阶段、耗时和运行环境数字。不要拼接游戏输出、身份或路径。
        _stageTimes.Clear();
        var sw = Stopwatch.StartNew();
        void Stage(string text)
        {
            ct.ThrowIfCancellationRequested();
            var stage = $"[{sw.Elapsed.TotalSeconds:F1}s] {text}";
            _stageTimes.Add(stage);
            AppendSessionLog(stage);
            if (_dispatcher.HasThreadAccess)
            {
                PhaseText = text;
                GameChanged?.Invoke();
            }
            else _dispatcher.TryEnqueue(() => { if (session == _sessionId) { PhaseText = text; GameChanged?.Invoke(); } });
        }

        var startedAt = DateTimeOffset.Now;
        OnUi(() =>
        {
            StartingGame = true;
            Phase = GameRunPhase.Preparing;
            PhaseText = "检查客户端文件";
            LastGameMessage = "";
            LastGameOutcome = GameExitOutcome.None;
            GameStartedAt = startedAt;
            ActiveServer = server?.Name ?? world;
            GameChanged?.Invoke();
        });
        async Task<LaunchPrecheckException> FailPrecheckAsync(LaunchDiagnostics diagnostics, string? key, DateTimeOffset at)
        {
            try { new LaunchRecord(at, key, at, null, diagnostics).Write(root); }
            catch (Exception ex) { AppendSessionLog("未能保存启动诊断：" + ex.Message); }
            var message = diagnostics.FailureLabel ?? "启动失败";
            try
            {
                // 失败记录写入后按同一规则重算历史，得到“与上次成功运行相比”的摘要。
                var scan = await Task.Run(() => RunHistory.Scan(new UpdateStore(root), CancellationToken.None),
                    CancellationToken.None);
                var run = scan.Runs.FirstOrDefault(x => x.LaunchId == at.UtcTicks.ToString(CultureInfo.InvariantCulture));
                if (run != null)
                {
                    message = run.Summary;
                    if (run.Comparison is { } comparison) AppendSessionLog("对比上次成功运行：" + comparison.Describe());
                }
            }
            catch (Exception ex) { AppendSessionLog("未能生成启动失败对比：" + ex.Message); }
            return new LaunchPrecheckException(diagnostics, message);
        }
        try
        {
            var store = new UpdateStore(root);
            if (store.HasJournal) throw new IOException("上次更新中断，请先在「更新和下载」恢复更新。");
            Stage("检查客户端文件");
            if (!SameClient() || State.Busy) throw new InvalidOperationException("实例已切换或正在处理其他任务，请稍后重试。");
            Stage("检查身份、Java 与内存");
            memory = Math.Clamp(memory, 512, 65536);
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            if (ConfirmMemoryAsync != null && !await ConfirmMemoryAsync(memory))
                throw new OperationCanceledException(ct);
            ct.ThrowIfCancellationRequested();
            Stage("记录启动前清单");
            string? stateKey = null;
            try
            {
                stateKey = await Task.Run(() => new UpdateEngine(root, new RepositoryService()).CaptureLaunchState(ct), ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { AppendSessionLog("未能记录启动前清单：" + ex.Message); }
            if (store.HasJournal) throw new IOException("上次更新中断，请先在「更新和下载」恢复更新。");
            if (!SameClient() || State.Busy) throw new InvalidOperationException("实例已切换或正在处理其他任务，请稍后重试。");
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);

            // 先按 PCL-CE 的启动前规则刷新/校验登录凭据（Microsoft 用 refresh_token，第三方 validate→refresh）。
            // 缺少必要字段的账号会生成缺字段快照，由下列预检给出阻断性诊断。
            Stage("准备玩家登录身份");
            LaunchAccount launchAccount;
            if (account.LoggedIn)
            {
                launchAccount = await PlayerAccountService.PrepareLaunchAccountAsync(ct);
                if (!string.Equals(launchAccount.Name, gameIdentity, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("游戏身份在准备期间已更改，请确认后重新启动。");
            }
            else
            {
                launchAccount = LaunchAccount.Offline(gameIdentity);
            }
            var identityMode = launchAccount.Mode switch
            {
                LaunchAccountModes.Microsoft => "正版",
                LaunchAccountModes.ThirdParty => "第三方",
                _ => "离线",
            };
            AppendSessionLog("玩家身份：" + identityMode + " · " + launchAccount.Name);
            if (launchAccount.IsThirdParty)
                AppendSessionLog("验证服务器：" + LaunchAccountRules.NormalizeServer(launchAccount.Server));

            // 预检只读取文件/探测 Java/（第三方）准备 authlib-injector，不创建 Java 进程；只在全部通过后才获取进程对象。
            Stage(launchAccount.IsThirdParty ? "检查 Java、依赖与 authlib-injector" : "检查 Java、依赖与启动参数");
            var plan = await MinecraftLauncher.PrepareAsync(version, launchAccount, memory, javaPath,
                server?.Address, ct, world, options);
            ct.ThrowIfCancellationRequested();
            foreach (var issue in plan.Diagnostics.Issues)
                AppendSessionLog((issue.Blocking ? "预检失败：" : "预检提醒：") + issue.Message);
            if (plan.Diagnostics.Java is { } selectedJava)
            {
                _stageTimes.Add($"Java {selectedJava.MajorVersion} · 最大内存 {memory} MB");
                AppendSessionLog($"Java：{selectedJava.Describe()} · 来源：{selectedJava.Source} · 理由：{selectedJava.Reason}");
            }
            if (!plan.Success)
                throw await FailPrecheckAsync(plan.Diagnostics, stateKey, startedAt);

            Stage("准备网络代理");
            while (!await AcquireLaunchProxyAsync(ct))
            {
                ct.ThrowIfCancellationRequested();
                if (server == null) { AppendSessionLog("代理不可用，继续普通启动。"); break; }
                var choice = AskProxyFailureAsync == null ? ProxyFailureChoice.Cancel : await AskProxyFailureAsync();
                if (choice == ProxyFailureChoice.Cancel) throw new OperationCanceledException(ct);
                if (choice == ProxyFailureChoice.Retry) continue;
                server = null;
                ActiveServer = null;
                // 重建普通启动方案，避免残留服务器参数或错误的诊断快照。
                plan = await MinecraftLauncher.PrepareAsync(version, launchAccount, memory, javaPath, null, ct, options: options);
                if (!plan.Success) throw await FailPrecheckAsync(plan.Diagnostics, stateKey, startedAt);
                break;
            }
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            if (!SameClient() || State.Busy || store.HasJournal)
                throw new InvalidOperationException("实例或更新状态已变化，请重新检查后启动。");
            ConfigStore.Update(c => c.LaunchVersion = version.Name);
            NotificationService.Show("开始启动游戏", version.Name);
            Process process;
            try
            {
                process = MinecraftLauncher.Start(plan, text => AppendSessionLog(text));
            }
            catch (LaunchPrecheckException)
            {
                // Process.Start 失败时诊断已被标为未创建 Java，并带有失败分类。
                throw await FailPrecheckAsync(plan.Diagnostics, stateKey, startedAt);
            }
            _stageTimes.Add($"[{sw.Elapsed.TotalSeconds:F1}s] Java 进程已创建");
            var launch = new LaunchRecord(DateTimeOffset.Now, stateKey, Launch: plan.Diagnostics, ProcessId: process.Id);
            OnUi(() =>
            {
                if (session != _sessionId) return;
                Game = process;
                if (ct.IsCancellationRequested)
                {
                    try { if (!process.HasExited) process.Kill(true); }
                    catch (Exception ex) { AppendSessionLog("结束本次启动进程失败：" + ex.Message); }
                    return;
                }
                Phase = GameRunPhase.Launching;
                PhaseText = "等待游戏窗口";
                GameChanged?.Invoke();
            });
            _ = MonitorSessionAsync(session, process, launch, root, server?.Address, ct, sw);
        }
        catch (Exception ex) when (ex is OperationCanceledException || ct.IsCancellationRequested)
        {
            await ReleaseAutoProxyAsync(session);
            try { new LaunchRecord(startedAt, End: DateTimeOffset.Now, Cancelled: true).Write(root); }
            catch (Exception error) { AppendSessionLog("未能保存取消记录：" + error.Message); }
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
            await ReleaseAutoProxyAsync(session);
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
        if (Phase == GameRunPhase.Launching && Game is { HasExited: true }) return;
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
        string? serverAddress, CancellationToken ct, Stopwatch sw)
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
                launch = launch with { WindowShown = DateTimeOffset.Now };
                Record(launch);
                var elapsed = sw.Elapsed;
                _stageTimes.Add($"[{elapsed.TotalSeconds:F1}s] 游戏窗口已出现");
                AppendSessionLog($"游戏窗口已出现（{elapsed.TotalSeconds:F1}s）");
                OnUi(() =>
                {
                    if (session != _sessionId || ct.IsCancellationRequested || Phase != GameRunPhase.Launching) return;
                    Phase = GameRunPhase.Running;
                    if (serverAddress != null)
                    {
                        try { ConfigStore.Update(c => c.LastQuickServer = serverAddress); }
                        catch (Exception ex) { AppendSessionLog("未能记录直连目标：" + ex.Message); }
                    }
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
        _stageTimes.Add($"[{sw.Elapsed.TotalSeconds:F1}s] 进程退出，退出码 {code}");
        var cancelled = ct.IsCancellationRequested;
        Record(launch with { End = end, Code = code, Cancelled = cancelled });
        var outcome = cancelled ? GameExitOutcome.Cancelled :
            !running ? GameExitOutcome.LaunchFailed :
            code == 0 ? GameExitOutcome.Normal : GameExitOutcome.Crashed;
        var message = cancelled ? "已取消本次启动。" :
            running && code == 0 ? "游戏已正常退出。" :
            running ? $"游戏异常退出（code={code}）。" :
            code == 0 ? "游戏进程在窗口出现前退出，证据不足。" : $"游戏启动失败（code={code}）。";
        if (!cancelled && outcome is GameExitOutcome.LaunchFailed or GameExitOutcome.Crashed)
        {
            try
            {
                // 退出后按同一套证据规则重算：失败分类 + 与最近一次成功证据运行的 Mod/Java/参数对比。
                var scan = await Task.Run(() => RunHistory.Scan(new UpdateStore(root), CancellationToken.None),
                    CancellationToken.None);
                var run = scan.Runs.FirstOrDefault(x => x.LaunchId == launch.Start.UtcTicks.ToString(CultureInfo.InvariantCulture));
                if (run is { Result: RunResult.Failure })
                {
                    message = run.Summary;
                    if (run.Failure is { } failure) AppendSessionLog($"失败分类：{failure.Code} · {failure.Label}");
                    if (run.Comparison is { } comparison) AppendSessionLog("对比上次成功运行：" + comparison.Describe());
                }
            }
            catch (Exception ex) { AppendSessionLog("未能生成失败分析：" + ex.Message); }
        }
        // 完成资源回收后再允许下次启动，防止旧会话释放新连接。
        await ReleaseAutoProxyAsync(session);
        AppendSessionLog(message + $" 运行 {(end - launch.Start).TotalSeconds:F1}s");
        OnUi(() =>
        {
            if (session != _sessionId) return;
            Phase = GameRunPhase.Idle;
            StartingGame = false;
            ActiveServer = null;
            LastGameOutcome = outcome;
            LastGameMessage = message;
            PhaseText = outcome switch { GameExitOutcome.Normal => "游戏已退出", GameExitOutcome.Cancelled => "已取消启动", GameExitOutcome.Crashed => "游戏异常退出", _ => "启动失败" };
            GameChanged?.Invoke();
            NotificationService.UpdateCompleted("游戏", message);
        });
    }

    public bool ActivateGameWindow()
    {
        if (!IsGameRunning || Game == null) return false;
        var window = FindGameWindow(Game);
        if (window == IntPtr.Zero) return false;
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
            if (ValidWindow(handle, process.Id)) return handle;
            // MainWindowHandle 可能仍是辅助窗口。只枚举本进程的无所有者可见顶层窗口。
            var selected = IntPtr.Zero;
            EnumWindows((candidate, _) =>
            {
                if (!ValidWindow(candidate, process.Id)) return true;
                selected = candidate;
                return false;
            }, IntPtr.Zero);
            return selected;
        }
        catch { }
        return IntPtr.Zero;
    }

    private static bool ValidWindow(IntPtr handle, int pid)
    {
        if (handle == IntPtr.Zero || !IsWindow(handle) || !IsWindowVisible(handle) ||
            GetWindowThreadProcessId(handle, out var owner) == 0 || owner != pid || GetWindow(handle, 4) != IntPtr.Zero)
            return false;
        var name = new System.Text.StringBuilder(128);
        if (GetClassName(handle, name, name.Capacity) == 0) return false;
        return name.ToString() is not ("ConsoleWindowClass" or "PseudoConsoleWindow" or "SunAwtToolkit" or "tooltips_class32" or "#32770");
    }

    private delegate bool WindowCallback(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, System.Text.StringBuilder name, int capacity);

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
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
}
