using System.Net;

namespace SweetPotatoManager.Services;

public sealed partial class ManagerContext
{
    // 手动操作与自动申请/回收串行。持锁期间允许用户取消启动，不允许旧申请覆盖新的手动连接。
    private readonly SemaphoreSlim _proxyGate = new(1, 1);
    private sealed record ProxyLease(int Session, EmbeddedScaleAttempt? Embedded, string? Alias,
        string? Control, string? Address, bool PreviousEnabled, string NodeId = "");
    private ProxyLease? _launchProxy;
    internal bool OwnsLaunchProxy => _launchProxy != null;
    internal string? ManualProxyAlias { get; set; }

    internal async Task<bool> BeginManualProxyAsync()
    {
        await _proxyGate.WaitAsync();
        if (_launchProxy is not { } owned) return false;
        _launchProxy = null;
        if (owned.Embedded != null && ReferenceEquals(EmbeddedProxy, owned.Embedded))
            ManualProxyAlias = owned.Alias;
        AppendSessionLog("网络代理：已由玩家接管，退出游戏时保留");
        return true;
    }

    internal void EndManualProxy() => _proxyGate.Release();

    private async Task<bool> AcquireLaunchProxyAsync(CancellationToken ct)
    {
        await _proxyGate.WaitAsync(ct);
        try
        {
            return await AcquireProxyCoreAsync(ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppendSessionLog("网络代理自动启动失败：" + ex.Message);
            return false;
        }
        finally { _proxyGate.Release(); }
    }

    private async Task<bool> AcquireProxyCoreAsync(CancellationToken ct)
    {
        var session = _sessionId;
        var previous = EmbeddedProxy;
        var config = ConfigStore.Current;
        if (!config.ProxyOnGameLaunch) return true;
        var wasEnabled = config.ProxyEnabled;
        var control = config.ProxyLoginServer;
        if (previous is { HasExited: false })
        {
            AppendSessionLog("网络代理：复用已有内嵌客户端连接");
            return true;
        }
        var status = await Tailscale.GetStatusAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (status.Connected)
        {
            if (TailscaleService.IsSameLoginServer(status.ControlUrl, control) &&
                await ProxyConnectivity.WaitTcpAsync(AppInfo.ProxyCheckTarget, TimeSpan.FromSeconds(4), ct))
            {
                AppendSessionLog("网络代理：复用已有系统连接");
                return true;
            }
            if (!config.ProxyPreferEmbedded)
            {
                AppendSessionLog("已有系统连接不可用于目标服务器，未自动切换或断开。");
                return false;
            }
        }
        if (status.Installed && status.ServiceAvailable && !config.ProxyPreferEmbedded)
        {
            if (status.BackendState is not ("Stopped" or "NeedsLogin") || !string.IsNullOrEmpty(status.AuthUrl))
            {
                AppendSessionLog("系统客户端已有连接任务或状态不明，本次未接管。");
                return false;
            }
            AppendSessionLog("网络代理：正在通过系统 Tailscale 登录 Headscale…");
            var ready = false;
            using var login = Tailscale.StartLogin(control);
            try
            {
                var authId = await login.WaitForAuthIdAsync(TimeSpan.FromSeconds(40), ct);
                ct.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(authId))
                {
                    var result = await RegisterProxyAsync(authId);
                    if (!result.Ok) throw new IOException("系统 Tailscale 注册失败：" + result.Reason);
                }
                for (int i = 0; i < 45; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    status = await Tailscale.GetStatusAsync(ct);
                    if (status.Connected && TailscaleService.IsSameLoginServer(status.ControlUrl, control)) break;
                    await Task.Delay(1000, ct);
                }
                if (!status.Connected || !TailscaleService.IsSameLoginServer(status.ControlUrl, control) ||
                    !await ProxyConnectivity.WaitTcpAsync(AppInfo.ProxyCheckTarget, TimeSpan.FromSeconds(20), ct))
                    throw new IOException("系统连接未就绪或目标不可达。");
                ct.ThrowIfCancellationRequested();
                if (session != _sessionId || !ReferenceEquals(previous, EmbeddedProxy)) return false;
                ConfigStore.Update(c => c.ProxyEnabled = true);
                _launchProxy = new(session, null, null, control, status.FirstAddress, wasEnabled, status.NodeId);
                ready = true;
                AppendSessionLog("网络代理：已自动建立系统连接，退出时将释放");
                return true;
            }
            finally
            {
                if (!ready && session == _sessionId && ReferenceEquals(previous, EmbeddedProxy))
                {
                    var succeeded = await login.StopAndCheckSuccessAsync();
                    // The daemon can report Running slightly after a successful CLI exit.
                    for (int poll = 0; succeeded && !status.Connected && poll < 5; poll++)
                    {
                        if (poll > 0) await Task.Delay(250);
                        status = await Tailscale.GetStatusAsync(CancellationToken.None);
                    }
                    if (status.Connected && session == _sessionId && ReferenceEquals(previous, EmbeddedProxy))
                        await DisconnectOwnedSystemAsync(control, status.FirstAddress, status.NodeId);
                    else AppendSessionLog("已停止系统登录请求，未确认连接归属，保留系统客户端状态。");
                }
            }
        }
        if (!EmbeddedScaleService.Available) throw new IOException("缺少内嵌客户端。");
        var bindIp = string.IsNullOrWhiteSpace(config.ProxyEmbeddedBindIp) ? config.ProxyDnsIp : config.ProxyEmbeddedBindIp;
        if (!IPAddress.TryParse(bindIp, out var bindAddress)) throw new IOException("监听地址无效。");
        string? addedAlias = null;
        EmbeddedScaleAttempt? attempt = null;
        try
        {
            if (!IPAddress.IsLoopback(bindAddress))
            {
                var alias = await NetworkAliasService.EnsureAsync(bindIp, true);
                if (!alias.Applied) throw new IOException(alias.Message);
                if (alias.Created) addedAlias = bindIp;
            }
            ct.ThrowIfCancellationRequested();
            attempt = EmbeddedScale.Start(config.PlayerName, control, config.ProxyEmbeddedRelays, config.ProxyDnsIp, bindIp);
            var (authId, readyIp) = await attempt.WaitForStartAsync(TimeSpan.FromSeconds(45), ct);
            ct.ThrowIfCancellationRequested();
            if (authId != null)
            {
                var result = await RegisterProxyAsync(authId);
                if (!result.Ok) throw new IOException("Headscale 注册失败：" + result.Reason);
                readyIp = await attempt.WaitForReadyAsync(TimeSpan.FromSeconds(90), ct);
            }
            if (string.IsNullOrWhiteSpace(readyIp) || !await attempt.WaitForRelaysAsync(TimeSpan.FromSeconds(12), ct) ||
                !await attempt.WaitForProbeAsync(TimeSpan.FromSeconds(25), ct))
                throw new IOException("内嵌客户端未通过连接或目标探测。");
            ct.ThrowIfCancellationRequested();
            if (session != _sessionId || !ReferenceEquals(previous, EmbeddedProxy)) return false;
            ConfigStore.Update(c => c.ProxyEnabled = true);
            _launchProxy = new(session, attempt, addedAlias, null, null, wasEnabled);
            EmbeddedProxy = attempt;
            attempt = null;
            addedAlias = null;
            AppendSessionLog("网络代理：已自动连接内嵌客户端，退出时将释放");
            return true;
        }
        finally
        {
            attempt?.Dispose();
            if (addedAlias != null && ReferenceEquals(previous, EmbeddedProxy)) await RemoveAliasAsync(addedAlias);
        }
    }

    private async Task RemoveAliasAsync(string address)
    {
        var result = await NetworkAliasService.EnsureAsync(address, false);
        if (!result.Applied) AppendSessionLog("回环地址清理失败：" + result.Message);
    }

    private async Task DisconnectOwnedSystemAsync(string control, string address, string nodeId)
    {
        var current = await Tailscale.GetStatusAsync(CancellationToken.None);
        if (current.Connected && TailscaleService.IsSameLoginServer(current.ControlUrl, control) &&
            address.Length > 0 && address == current.FirstAddress && current.NodeId == nodeId)
            await Tailscale.DisconnectAsync();
    }

    internal Task ReleaseAutoProxyAsync() => ReleaseAutoProxyAsync(_sessionId);

    private async Task ReleaseAutoProxyAsync(int session)
    {
        await _proxyGate.WaitAsync();
        try
        {
            if (_launchProxy is not { } owned || owned.Session != session) return;
            _launchProxy = null;
            if (owned.Embedded != null)
            {
                if (!ReferenceEquals(EmbeddedProxy, owned.Embedded)) return;
                EmbeddedProxy = null;
                owned.Embedded.Dispose();
                if (owned.Alias != null) await RemoveAliasAsync(owned.Alias);
            }
            else if (owned.Control != null && owned.Address != null) await DisconnectOwnedSystemAsync(owned.Control, owned.Address, owned.NodeId);
            ConfigStore.Update(c => c.ProxyEnabled = owned.PreviousEnabled);
            AppendSessionLog("网络代理：已释放本次自动连接");
        }
        catch (Exception ex) { AppendSessionLog("自动代理清理失败：" + ex.Message); }
        finally { _proxyGate.Release(); }
    }
}
