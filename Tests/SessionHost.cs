// The application session, history, proxy orchestration, and account stores are linked
// unchanged. Only OS network operations, UI dispatch, and notifications are replaced.
using System.Diagnostics;
using SweetPotatoManager.Services;

namespace Microsoft.UI.Windowing
{
    internal sealed class OverlappedPresenter { public void Minimize() { } }
}
namespace SweetPotatoManager
{
    internal static class AppServices { public static object? MainWindow => null; }
    internal sealed class MainWindow { public MainWindow AppWindow => this; public object? Presenter => null; }
}
namespace SweetPotatoManager.Services
{
    internal static class NotificationService
    {
        public static void Show(string a, string b) { }
        public static void UpdateFailed(string a, string b) { }
        public static void UpdateCompleted(string a, string b) { }
    }
    internal sealed class TestDispatcher
    {
        public int Count;
        public bool HasThreadAccess => true;
        public void TryEnqueue(Action callback) { Count++; callback(); }
    }
    public sealed partial class ManagerContext
    {
        internal readonly TestDispatcher _dispatcher = new();
        public ManagerState State { get; } = new();
        public Process? Game { get; private set; }
        public bool StartingGame { get; private set; }
        internal TestSystem Tailscale { get; } = new();
        internal EmbeddedScaleService EmbeddedScale { get; } = new();
        internal EmbeddedScaleAttempt? EmbeddedProxy { get; set; }
        private Task<TestRegistration> RegisterProxyAsync(string id) => Task.FromResult(new TestRegistration());
        internal Task<bool> Connect(int session, CancellationToken ct = default) { _sessionId = session; return AcquireLaunchProxyAsync(ct); }
        internal Task Release(int session) => ReleaseAutoProxyAsync(session);
        internal Task Observe(Process process, string root)
        {
            Game = process;
            Phase = GameRunPhase.Launching;
            StartingGame = true;
            _launchCts = new CancellationTokenSource();
            return MonitorSessionAsync(++_sessionId, process, new(DateTimeOffset.Now), root, null, _launchCts.Token, Stopwatch.StartNew());
        }
        internal static IntPtr Find(Process p) => FindGameWindow(p);
    }
    internal record TestRegistration(bool Ok = true, string Reason = "");
    internal static class NetworkAliasService
    {
        internal static bool Assigned;
        internal record Result(bool Applied, bool Created, string Message = "");
        internal static Task<Result> EnsureAsync(string ip, bool enable)
        {
            var created = !Assigned && enable;
            Assigned = enable;
            return Task.FromResult(new Result(true, created));
        }
    }
    internal sealed class EmbeddedScaleService
    {
        public static bool Available => true;
        public EmbeddedScaleAttempt Next = new();
        public EmbeddedScaleAttempt Start(params string[] args) => Next;
    }
    internal sealed class EmbeddedScaleAttempt : IDisposable
    {
        public bool HasExited { get; private set; }
        public Action? OnReady;
        public Task<(string?,string?)> WaitForStartAsync(TimeSpan timeout, CancellationToken ct)
        {
            OnReady?.Invoke();
            return Task.FromResult<(string?,string?)>((null,"test"));
        }
        public Task<string> WaitForReadyAsync(TimeSpan timeout, CancellationToken ct) => Task.FromResult("test");
        public Task<bool> WaitForRelaysAsync(TimeSpan timeout, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> WaitForProbeAsync(TimeSpan timeout, CancellationToken ct) => Task.FromResult(true);
        public void Dispose() => HasExited = true;
    }
    internal static class ProxyConnectivity
    {
        public static Task<bool> WaitTcpAsync(string host, TimeSpan timeout, CancellationToken ct) => Task.FromResult(true);
    }
    internal record TailscaleStatus(bool Installed = false, bool Connected = false, string NodeId = "1")
    {
        public bool ServiceAvailable => Installed;
        public string BackendState => "Stopped";
        public string AuthUrl => "";
        public string ControlUrl => ConfigStore.Current.ProxyLoginServer;
        public string FirstAddress => "test";
    }
    internal static class TailscaleService { public static bool IsSameLoginServer(string a, string b) => a == b; }
    internal sealed class TestSystem : IDisposable
    {
        public TailscaleStatus Status = new();
        public Action? LoginStarted;
        public int DelayedStatus;
        public Task<TailscaleStatus> GetStatusAsync(CancellationToken ct = default) =>
            Task.FromResult(Status.Connected && DelayedStatus-- > 0 ? Status with { Connected = false } : Status);
        public TestSystem StartLogin(string server) { Status = Status with { Connected = true }; return this; }
        public Task<string?> WaitForAuthIdAsync(TimeSpan timeout, CancellationToken ct)
        {
            LoginStarted?.Invoke();
            return Task.FromResult<string?>(null);
        }
        public Task<bool> StopAndCheckSuccessAsync() => Task.FromResult(Status.Connected);
        public Task DisconnectAsync() { Status = Status with { Connected = false }; return Task.CompletedTask; }
        public void Dispose() { }
    }
}
