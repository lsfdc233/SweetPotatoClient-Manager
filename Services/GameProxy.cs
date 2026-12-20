using System.Net;

namespace SweetPotatoManager.Services;

public sealed partial class ManagerContext
{
    private EmbeddedScaleAttempt? _autoOwnedEmbedded;

    /// <summary>
    /// 随游戏启动网络代理。默认关闭；只复用已有连接或自动建立内嵌 tsnet 连接。
    /// 自动建立的连接由本次启动会话拥有，退出/取消/失败时仅释放自己拥有的连接。
    /// </summary>
    private async Task AcquireLaunchProxyAsync(CancellationToken ct)
    {
        var config = ConfigStore.Current;
        if (!config.ProxyOnGameLaunch)
        {
            AppendSessionLog("网络代理：未启用随游戏启动");
            return;
        }
        AppendSessionLog("网络代理：检查连接");
        try
        {
            if (EmbeddedProxy is { HasExited: false })
            {
                AppendSessionLog("网络代理：复用已有内嵌客户端连接");
                return;
            }
            var status = await Tailscale.GetStatusAsync(ct);
            if (status.Connected && TailscaleService.IsSameLoginServer(status.ControlUrl, config.ProxyLoginServer) &&
                await ProxyConnectivity.WaitTcpAsync(AppInfo.ProxyCheckTarget, TimeSpan.FromSeconds(4), ct))
            {
                AppendSessionLog("网络代理：复用已有系统 Tailscale 连接");
                return;
            }
            if (status.Installed && status.ServiceAvailable && !config.ProxyPreferEmbedded)
            {
                AppendSessionLog("网络代理：正在通过系统 Tailscale 登录 Headscale…");
                TailscaleLoginAttempt? login = null;
                try
                {
                    login = Tailscale.StartLogin(config.ProxyLoginServer);
                    var authId = await login.WaitForAuthIdAsync(TimeSpan.FromSeconds(40), ct);
                    if (!string.IsNullOrWhiteSpace(authId))
                    {
                        var registered = await RegisterProxyAsync(authId);
                        if (!registered.Ok)
                        {
                            AppendSessionLog("网络代理：系统 Tailscale 注册失败：" + (string.IsNullOrWhiteSpace(registered.Message) ? registered.Reason : registered.Message) + "；普通启动继续。");
                            return;
                        }
                    }
                    for (int i = 0; i < 45 && !ct.IsCancellationRequested; i++)
                    {
                        status = await Tailscale.GetStatusAsync(ct);
                        if (status.Connected && TailscaleService.IsSameLoginServer(status.ControlUrl, config.ProxyLoginServer)) break;
                        await Task.Delay(1000, ct);
                    }
                    if (!status.Connected || !TailscaleService.IsSameLoginServer(status.ControlUrl, config.ProxyLoginServer))
                    {
                        AppendSessionLog("网络代理：系统 Tailscale 尚未完成连接；普通启动继续。");
                        return;
                    }
                    if (!await ProxyConnectivity.WaitTcpAsync(AppInfo.ProxyCheckTarget, TimeSpan.FromSeconds(20), ct))
                    {
                        AppendSessionLog("网络代理：系统 Tailscale 已连接，但目标不可达；普通启动继续。");
                        return;
                    }
                    ConfigStore.Update(c => c.ProxyEnabled = true);
                    AppendSessionLog("网络代理：已自动建立系统 Tailscale 连接 " + status.FirstAddress);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { AppendSessionLog("网络代理自动启动失败：" + ex.Message + "；普通启动继续。"); }
                finally { login?.Dispose(); }
                return;
            }
            if (!EmbeddedScaleService.Available)
            {
                AppendSessionLog("网络代理：缺少内嵌客户端，普通启动继续。");
                return;
            }
            var bindIp = string.IsNullOrWhiteSpace(config.ProxyEmbeddedBindIp) ? config.ProxyDnsIp : config.ProxyEmbeddedBindIp;
            if (!IPAddress.TryParse(bindIp, out var bindAddress))
            {
                AppendSessionLog("网络代理：监听地址无效，普通启动继续。");
                return;
            }
            var aliasAdded = false;
            if (!IPAddress.IsLoopback(bindAddress))
            {
                var alias = await NetworkAliasService.EnsureAsync(bindIp, true);
                if (!alias.Applied)
                {
                    AppendSessionLog("网络代理自动启动失败：" + alias.Message + "；普通启动继续。");
                    return;
                }
                aliasAdded = true;
            }
            EmbeddedScaleAttempt? attempt = null;
            try
            {
                attempt = EmbeddedScale.Start(config.PlayerName, config.ProxyLoginServer,
                    config.ProxyEmbeddedRelays, config.ProxyDnsIp, bindIp);
                var (authId, readyIp) = await attempt.WaitForStartAsync(TimeSpan.FromSeconds(45), ct);
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                if (authId == null && readyIp == null)
                {
                    AppendSessionLog("网络代理：内嵌客户端未返回登录请求；普通启动继续。");
                    attempt.Dispose();
                    if (aliasAdded) await NetworkAliasService.EnsureAsync(bindIp, false);
                    return;
                }
                if (authId != null)
                {
                    var result = await RegisterProxyAsync(authId);
                    if (!result.Ok)
                    {
                        AppendSessionLog("网络代理：Headscale 注册失败（" + (string.IsNullOrWhiteSpace(result.Message) ? result.Reason : result.Message) + "）；普通启动继续。");
                        attempt.Dispose();
                        if (aliasAdded) await NetworkAliasService.EnsureAsync(bindIp, false);
                        return;
                    }
                    readyIp = await attempt.WaitForReadyAsync(TimeSpan.FromSeconds(90), ct);
                }
                if (string.IsNullOrWhiteSpace(readyIp) || !await attempt.WaitForRelaysAsync(TimeSpan.FromSeconds(12), ct) ||
                    !await attempt.WaitForProbeAsync(TimeSpan.FromSeconds(25), ct))
                {
                    AppendSessionLog("网络代理：内嵌客户端未通过连接/端口/目标探测；普通启动继续。");
                    attempt.Dispose();
                    if (aliasAdded) await NetworkAliasService.EnsureAsync(bindIp, false);
                    return;
                }
                EmbeddedProxy?.Dispose();
                EmbeddedProxy = attempt;
                _autoOwnedEmbedded = attempt;
                ConfigStore.Update(c => c.ProxyEnabled = true);
                attempt = null;
                AppendSessionLog("网络代理：已自动连接内嵌客户端 " + readyIp + "，退出时将自动释放");
            }
            finally
            {
                attempt?.Dispose();
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppendSessionLog("网络代理自动启动失败：" + ex.Message + "；普通启动继续。");
        }
    }

    private async Task ReleaseAutoProxyAsync()
    {
        var owned = _autoOwnedEmbedded;
        if (owned == null) return;
        _autoOwnedEmbedded = null;
        if (ReferenceEquals(EmbeddedProxy, owned))
        {
            EmbeddedProxy = null;
            owned.Dispose();
            ConfigStore.Update(c => c.ProxyEnabled = false);
            var config = ConfigStore.Current;
            var bindIp = string.IsNullOrWhiteSpace(config.ProxyEmbeddedBindIp) ? config.ProxyDnsIp : config.ProxyEmbeddedBindIp;
            if (NetworkAliasService.IsLoopbackAssigned(bindIp))
                await NetworkAliasService.EnsureAsync(bindIp, false);
            AppendSessionLog("网络代理：已释放随本次游戏启动自动建立的连接");
        }
        else
        {
            AppendSessionLog("网络代理：连接已由玩家手动接管，退出后保留");
        }
    }
}
