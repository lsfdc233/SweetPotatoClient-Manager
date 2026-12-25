using System.Diagnostics;
using System.Net;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SweetPotatoManager.Services;

namespace SweetPotatoManager.Views;

public sealed partial class ToolsPage : Page
{
    private readonly ManagerContext _context;
    private bool _proxyBusy;
    private bool _proxyChecking;

    public ToolsPage()
    {
        InitializeComponent();
        _context = AppServices.RequireContext();
        Loaded += (_, _) =>
        {
            RefreshPage();
            _ = RefreshProxyAsync();
        };
    }

    private void RefreshPage()
    {
        var config = ConfigStore.Current;
        DeveloperBox.IsChecked = config.DeveloperMode;
        DeveloperHint.Text = config.DeveloperMode ? "已启用" : "未启用";
        var client = _context.State.Client;
        PclText.Text = string.IsNullOrWhiteSpace(client.Path)
            ? "没有客户端。"
            : $"PCL 配置：{Path.Combine(client.Path, "PCL", "config.v1.yml")}\n状态：" +
              (client.PclReadOnly ? "只读锁定" : client.PclExists ? "已解锁" : "不存在");
        RefreshLog();
    }

    private void RefreshLog()
    {
        try
        {
            LogBox.Text = File.Exists(AppEnvironment.LogPath)
                ? File.ReadAllText(AppEnvironment.LogPath)
                : "暂无日志。";
            if (LogBox.Text.Length > 60000) LogBox.Text = LogBox.Text[^60000..];
        }
        catch (Exception e)
        {
            LogBox.Text = e.Message;
        }
    }

    private void DeveloperChanged(object sender, RoutedEventArgs e)
    {
        var enabled = DeveloperBox.IsChecked == true;
        ConfigStore.Update(c => c.DeveloperMode = enabled);
        DeveloperHint.Text = enabled ? "已启用" : "未启用";
    }

    private void UnlockClicked(object sender, RoutedEventArgs e) => _context.TogglePcl(false);
    private void LockClicked(object sender, RoutedEventArgs e) => _context.TogglePcl(true);
    private void RefreshClicked(object sender, RoutedEventArgs e)
    {
        RefreshPage();
        _ = RefreshProxyAsync();
    }
    private void RefreshLogClicked(object sender, RoutedEventArgs e) => RefreshLog();

    private async Task RefreshProxyAsync()
    {
        if (_proxyChecking || _proxyBusy) return;
        _proxyChecking = true;
        try
        {
            var config = ConfigStore.Current;
            ProxyLoginText.Text = "Headscale：" + config.ProxyLoginServer;
            var status = await _context.Tailscale.GetStatusAsync();
            ApplyProxyStatus(status);
            if (_context.OwnsLaunchProxy) ProxyEnableButton.Content = "接管本次自动代理";
        }
        finally { _proxyChecking = false; }
    }

    private void ApplyProxyStatus(TailscaleStatus status)
    {
        var config = ConfigStore.Current;
        ProxyInstallButton.Visibility = status.Installed ? Visibility.Collapsed : Visibility.Visible;
        if (!status.Installed || !status.ServiceAvailable || config.ProxyPreferEmbedded)
        {
            var embedded = EmbeddedScaleService.Available;
            ProxyStateText.Text = embedded ? "内嵌轻量客户端" : "缺少内嵌客户端";
            ProxyDetailText.Text = embedded ? "使用内嵌 tsnet 客户端" : "缺少内嵌客户端 Assets/spcm-tsnet.exe";
            ProxyHeroText.Text = embedded ? "内嵌轻量 tsnet · 无需安装 Tailscale" : "缺少内嵌轻量客户端";
            ProxyEnableButton.Content = "开启内嵌客户端代理";
            ProxyEnableButton.IsEnabled = embedded && !_proxyBusy;
            ProxyDisableButton.IsEnabled = !_proxyBusy && (_context.EmbeddedProxy != null || config.ProxyEnabled);
            return;
        }
        var sameServer = TailscaleService.IsSameLoginServer(status.ControlUrl, config.ProxyLoginServer);
        if (status.Connected)
        {
            ProxyStateText.Text = config.ProxyEnabled ? "已开启" : "已连接";
            ProxyDetailText.Text = $"{status.HostName} · {status.FirstAddress}" +
                                   (sameServer ? " · 已连接" : " · 控制服务器不匹配");
            ProxyHeroText.Text = $"Tailscale {status.Version} · {status.BackendState}" +
                                 (sameServer ? " · Headscale 已连接" : "");
            ProxyEnableButton.Content = sameServer ? "重新检查并开启代理" : "切换到目标 Headscale";
            ProxyEnableButton.IsEnabled = !_proxyBusy;
            ProxyDisableButton.IsEnabled = !_proxyBusy;
            return;
        }
        ProxyStateText.Text = string.IsNullOrWhiteSpace(status.BackendState) ? "未连接" : status.BackendState;
        ProxyDetailText.Text = string.IsNullOrWhiteSpace(status.ControlUrl) ? "未连接" : status.ControlUrl;
        ProxyHeroText.Text = $"Tailscale {status.Version} · 当前未连接";
        ProxyEnableButton.Content = "开启客户端代理";
        ProxyEnableButton.IsEnabled = !_proxyBusy;
        ProxyDisableButton.IsEnabled = !_proxyBusy;
    }

    private void SetProxyInfo(InfoBarSeverity severity, string message)
    {
        ToolsInfo.Severity = severity;
        ToolsInfo.Message = message;
        ToolsInfo.IsOpen = true;
    }

    private async void ProxyEnableClicked(object sender, RoutedEventArgs e)
    {
        if (_proxyBusy) return;
        _proxyBusy = true;
        ProxyEnableButton.IsEnabled = false;
        ProxyDisableButton.IsEnabled = false;
        TailscaleLoginAttempt? attempt = null;
        var tookOver = await _context.BeginManualProxyAsync();
        try
        {
            if (tookOver)
            {
                SetProxyInfo(InfoBarSeverity.Success, "已接管自动连接，退出游戏时将保持连接。");
                return;
            }
            var config = ConfigStore.Current;
            SetProxyInfo(InfoBarSeverity.Informational, "正在检查本机 Tailscale 客户端…");
            var status = await _context.Tailscale.GetStatusAsync();
            if (!status.Installed || !status.ServiceAvailable || config.ProxyPreferEmbedded)
            {
                await EnableEmbeddedProxyAsync();
                return;
            }

            if (!(status.Connected && TailscaleService.IsSameLoginServer(status.ControlUrl, config.ProxyLoginServer)))
            {
                SetProxyInfo(InfoBarSeverity.Informational, "正在通过官方 Tailscale 客户端发起 Headscale 登录…");
                attempt = _context.Tailscale.StartLogin(config.ProxyLoginServer);
                var authId = await attempt.WaitForAuthIdAsync(TimeSpan.FromSeconds(40));
                if (string.IsNullOrWhiteSpace(authId))
                {
                    status = await _context.Tailscale.GetStatusAsync();
                    if (!(status.Connected && TailscaleService.IsSameLoginServer(status.ControlUrl, config.ProxyLoginServer)))
                    {
                        var output = attempt.Output.Trim();
                        if (output.Length > 600) output = output[^600..];
                        SetProxyInfo(InfoBarSeverity.Error, "Tailscale 未返回注册 auth-id。" +
                                                          (string.IsNullOrWhiteSpace(output) ? "" : " 输出：" + output));
                        return;
                    }
                }
                else
                {
                    SetProxyInfo(InfoBarSeverity.Informational, "已取得设备注册请求，正在由登录服务器核验 Cookie 并调用 Headscale…");
                    var result = await _context.RegisterProxyAsync(authId);
                    if (!result.Ok && (result.Status == "cookie_expired" || result.ReloginRequired))
                    {
                        SetProxyInfo(InfoBarSeverity.Warning, "登录 Cookie 已过期，正在重新登录后重试设备注册…");
                        if (AppServices.MainWindow is MainWindow window) await window.ReconnectServerAsync();
                        result = await _context.RegisterProxyAsync(authId);
                    }
                    if (!result.Ok)
                    {
                        SetProxyInfo(InfoBarSeverity.Error, "Headscale 注册失败：" +
                                                             (string.IsNullOrWhiteSpace(result.Message) ? result.Reason : result.Message));
                        return;
                    }
                    SetProxyInfo(InfoBarSeverity.Informational,
                        $"Headscale 已注册用户 {result.UserName}" + (result.UserCreated ? "（新建）" : "（已存在）") + "，等待 Tailscale 连接完成…");
                }
            }

            for (var i = 0; i < 45; i++)
            {
                status = await _context.Tailscale.GetStatusAsync();
                if (status.Connected && TailscaleService.IsSameLoginServer(status.ControlUrl, config.ProxyLoginServer)) break;
                await Task.Delay(1000);
            }
            if (!status.Connected)
            {
                SetProxyInfo(InfoBarSeverity.Warning, "Tailscale 尚未完成连接，请查看 Tailscale 窗口或稍后刷新状态。");
                return;
            }
            if (!TailscaleService.IsSameLoginServer(status.ControlUrl, config.ProxyLoginServer))
            {
                SetProxyInfo(InfoBarSeverity.Warning, "Tailscale 已连接，但控制服务器不是 " + config.ProxyLoginServer + "。");
                return;
            }

            _context.EmbeddedProxy?.Dispose();
            _context.EmbeddedProxy = null;
            SetProxyInfo(InfoBarSeverity.Informational, $"Tailscale 已连接，正在验证 {AppInfo.ProxyCheckTarget} 可连接…");
            if (!await ProxyConnectivity.WaitTcpAsync(AppInfo.ProxyCheckTarget, TimeSpan.FromSeconds(20)))
            {
                SetProxyInfo(InfoBarSeverity.Error, $"Tailscale 已连接，但 {AppInfo.ProxyCheckTarget} 不可连接。");
                return;
            }
            ConfigStore.Update(c => c.ProxyEnabled = true);
            var final = await _context.Tailscale.GetStatusAsync();
            SetProxyInfo(InfoBarSeverity.Success,
                $"客户端代理已开启：{final.HostName} · {final.FirstAddress} · {AppInfo.ProxyCheckTarget} 可连接");
            _context.AddLog($"客户端代理已开启：{final.HostName} / {final.FirstAddress} / Headscale={config.ProxyLoginServer}");
        }
        catch (Exception ex)
        {
            SetProxyInfo(InfoBarSeverity.Error, "客户端代理失败：" + ex.Message);
            _context.AddLog("客户端代理失败：" + ex.Message);
        }
        finally
        {
            attempt?.Dispose();
            _context.EndManualProxy();
            _proxyBusy = false;
            await RefreshProxyAsync();
        }
    }

    private async Task EnableEmbeddedProxyAsync()
    {
        if (!EmbeddedScaleService.Available)
        {
            SetProxyInfo(InfoBarSeverity.Warning, "Manager 安装目录缺少内嵌轻量客户端 Assets/spcm-tsnet.exe，请重新安装 Manager。");
            return;
        }
        var config = ConfigStore.Current;
        var expected = EmbeddedScaleService.ExpectedRelays(config.ProxyEmbeddedRelays);
        if (expected <= 0)
        {
            SetProxyInfo(InfoBarSeverity.Warning, "代理转发端口配置无效：" + config.ProxyEmbeddedRelays);
            return;
        }
        if (string.IsNullOrWhiteSpace(config.PlayerName))
        {
            SetProxyInfo(InfoBarSeverity.Warning, "请先设置玩家名。");
            return;
        }
        var bindIp = string.IsNullOrWhiteSpace(config.ProxyEmbeddedBindIp) ? config.ProxyDnsIp : config.ProxyEmbeddedBindIp;
        if (!IPAddress.TryParse(bindIp, out var bindAddress))
        {
            SetProxyInfo(InfoBarSeverity.Warning, "内嵌代理监听地址无效：" + bindIp);
            return;
        }
        var aliasNeeded = !IPAddress.IsLoopback(bindAddress);
        var aliasAdded = false;
        var keepAlias = false;
        _context.EmbeddedProxy?.Dispose();
        _context.EmbeddedProxy = null;
        EmbeddedScaleAttempt? attempt = null;
        try
        {
            if (aliasNeeded)
            {
                SetProxyInfo(InfoBarSeverity.Informational, $"正在为内嵌隧道添加本地回环地址 {bindIp}（可能弹出 UAC）…");
                var alias = await NetworkAliasService.EnsureAsync(bindIp, true);
                if (alias.Created) _context.ManualProxyAlias = bindIp;
                if (!alias.Applied)
                {
                    SetProxyInfo(InfoBarSeverity.Error, "无法建立本机 " + bindIp + "：" + alias.Message);
                    return;
                }
                aliasAdded = alias.Created;
            }
            SetProxyInfo(InfoBarSeverity.Informational, "正在启动内嵌轻量 tsnet 用户态客户端…");
            attempt = _context.EmbeddedScale.Start(config.PlayerName, config.ProxyLoginServer,
                config.ProxyEmbeddedRelays, config.ProxyDnsIp, bindIp);
            var (authId, readyIp) = await attempt.WaitForStartAsync(TimeSpan.FromSeconds(45));
            if (authId == null && readyIp == null)
            {
                var output = attempt.Output.Trim();
                if (output.Length > 700) output = output[^700..];
                SetProxyInfo(InfoBarSeverity.Error, "内嵌客户端未返回登录请求或就绪状态。" + (output.Length > 0 ? " " + output : ""));
                return;
            }
            if (authId != null)
            {
                SetProxyInfo(InfoBarSeverity.Informational, "内嵌客户端已取得设备注册请求，正在由登录服务器核验 Cookie 并调用 Headscale…");
                var result = await _context.RegisterProxyAsync(authId);
                if (!result.Ok && (result.Status == "cookie_expired" || result.ReloginRequired))
                {
                    SetProxyInfo(InfoBarSeverity.Warning, "登录 Cookie 已过期，正在重新登录后重试设备注册…");
                    if (AppServices.MainWindow is MainWindow window) await window.ReconnectServerAsync();
                    result = await _context.RegisterProxyAsync(authId);
                }
                if (!result.Ok)
                {
                    SetProxyInfo(InfoBarSeverity.Error, "Headscale 注册失败：" +
                                                         (string.IsNullOrWhiteSpace(result.Message) ? result.Reason : result.Message));
                    return;
                }
                SetProxyInfo(InfoBarSeverity.Informational,
                    $"Headscale 已注册用户 {result.UserName}" + (result.UserCreated ? "（新建）" : "（已存在）") + "，等待内嵌客户端连接…");
                readyIp = await attempt.WaitForReadyAsync(TimeSpan.FromSeconds(90));
            }
            if (string.IsNullOrWhiteSpace(readyIp))
            {
                SetProxyInfo(InfoBarSeverity.Error, "内嵌客户端尚未连接 Headscale。");
                return;
            }
            if (!await attempt.WaitForRelaysAsync(TimeSpan.FromSeconds(12)))
            {
                SetProxyInfo(InfoBarSeverity.Error,
                    $"内嵌客户端已连接，但本地转发端口未全部就绪（需要 {expected} 个，{attempt.RelaySnapshot}）。请检查端口占用或 proxyEmbeddedRelays。");
                return;
            }

            var current = ConfigStore.Current;
            SetProxyInfo(InfoBarSeverity.Informational, $"内嵌客户端已连接，正在验证 {AppInfo.ProxyCheckTarget} 可连接…");
            if (!await attempt.WaitForProbeAsync(TimeSpan.FromSeconds(25)))
            {
                var detail = string.IsNullOrWhiteSpace(attempt.ProbeError) ? "" : "（" + attempt.ProbeError + "）";
                SetProxyInfo(InfoBarSeverity.Error,
                    $"内嵌客户端已连接，但 {AppInfo.ProxyCheckTarget} 不可连接{detail}。");
                return;
            }
            _context.EmbeddedProxy = attempt;
            attempt = null;
            keepAlias = true;
            ConfigStore.Update(c => c.ProxyEnabled = true);
            SetProxyInfo(InfoBarSeverity.Success,
                $"内嵌客户端代理已开启：{readyIp} · 本机 {AppInfo.ProxyCheckTarget} 可连接 · 转发 {current.ProxyEmbeddedRelays}");
            _context.AddLog($"内嵌客户端代理已开启：{readyIp} / Headscale={current.ProxyLoginServer} / relays={current.ProxyEmbeddedRelays}");
        }
        finally
        {
            attempt?.Dispose();
            if (aliasAdded && !keepAlias && (await NetworkAliasService.EnsureAsync(bindIp, false)).Applied)
                _context.ManualProxyAlias = null;
        }
    }

    private async void ProxyDisableClicked(object sender, RoutedEventArgs e)
    {
        if (_proxyBusy) return;
        _proxyBusy = true;
        await _context.BeginManualProxyAsync();
        try
        {
            var hadEmbedded = _context.EmbeddedProxy != null;
            _context.EmbeddedProxy?.Dispose();
            _context.EmbeddedProxy = null;
            ConfigStore.Update(c => c.ProxyEnabled = false);
            var aliasMessage = "";
            if (_context.ManualProxyAlias is { } ownedAlias && NetworkAliasService.IsLoopbackAssigned(ownedAlias))
            {
                var alias = await NetworkAliasService.EnsureAsync(ownedAlias, false);
                if (alias.Applied) _context.ManualProxyAlias = null;
                if (!alias.Applied) aliasMessage = "；" + alias.Message;
            }
            SetProxyInfo(aliasMessage.Length == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                hadEmbedded ? "内嵌客户端已停止，隧道已关闭。" + aliasMessage : "客户端代理已关闭，Tailscale 连接保持不变。");
            _context.AddLog("客户端代理关闭：" + (hadEmbedded ? "内嵌客户端" : "系统 Tailscale"));
        }
        catch (Exception ex)
        {
            SetProxyInfo(InfoBarSeverity.Error, ex.Message);
        }
        finally
        {
            _context.EndManualProxy();
            _proxyBusy = false;
            await RefreshProxyAsync();
        }
    }

    private void ProxyInstallClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(TailscaleService.DownloadUrl.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetProxyInfo(InfoBarSeverity.Warning, "无法打开 Tailscale 下载页：" + ex.Message);
        }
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
            // 忽略
        }
    }
}
