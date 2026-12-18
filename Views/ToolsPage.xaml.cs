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
        DeveloperHint.Text = config.DeveloperMode
            ? "已启用：配置写入 Config/config.yaml，详细日志已开启。"
            : "未启用：普通用户模式。";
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
        DeveloperHint.Text = enabled
            ? "已启用：配置写入 Config/config.yaml，详细日志已开启。"
            : "未启用：普通用户模式。";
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
            ProxyDetailText.Text = embedded
                ? "未检测到可用的系统 Tailscale；开启时将启动 Manager 内嵌的 tsnet 用户态客户端（无需安装、无需管理员）。"
                : "未检测到系统 Tailscale，且安装目录缺少 Assets/spcm-tsnet.exe。请重新安装完整 Manager。";
            ProxyDnsText.Text = $"DNS 覆盖：{config.ProxyDnsHost} → {AppInfo.ProxyEmbeddedHostsIp}（用户态本地转发）" +
                                (HostsOverrideService.HasOverride(config.ProxyDnsHost) ? "（已写入）" : "（未写入）");
            ProxyHeroText.Text = embedded ? "内嵌轻量 tsnet · 无需安装 Tailscale" : "缺少内嵌轻量客户端";
            ProxyEnableButton.Content = "开启内嵌客户端代理";
            ProxyEnableButton.IsEnabled = embedded && !_proxyBusy;
            ProxyDisableButton.IsEnabled = !_proxyBusy && (_context.EmbeddedProxy != null || config.ProxyEnabled);
            return;
        }
        ProxyDnsText.Text = $"DNS 覆盖：{config.ProxyDnsHost} → {config.ProxyDnsIp}" +
                            (HostsOverrideService.HasOverride(config.ProxyDnsHost) ? "（已写入）" : "（未写入）");
        var sameServer = TailscaleService.IsSameLoginServer(status.ControlUrl, config.ProxyLoginServer);
        if (status.Connected)
        {
            ProxyStateText.Text = config.ProxyEnabled ? "已开启" : "已连接";
            ProxyDetailText.Text = $"本机：{status.HostName} · {status.FirstAddress}" +
                                   (sameServer ? " · 已连接目标 Headscale" : " · 当前控制服务器不是目标 Headscale");
            ProxyHeroText.Text = $"Tailscale {status.Version} · {status.BackendState}" +
                                 (sameServer ? " · Headscale 已连接" : "");
            ProxyEnableButton.Content = sameServer ? "重新检查并开启代理" : "切换到目标 Headscale";
            ProxyEnableButton.IsEnabled = !_proxyBusy;
            ProxyDisableButton.IsEnabled = !_proxyBusy;
            return;
        }
        ProxyStateText.Text = string.IsNullOrWhiteSpace(status.BackendState) ? "未连接" : status.BackendState;
        ProxyDetailText.Text = $"当前尚未连接到 Headscale。控制服务器：{(string.IsNullOrWhiteSpace(status.ControlUrl) ? "未设置" : status.ControlUrl)}";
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
        try
        {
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
            if (config.ProxyAutoDns)
            {
                SetProxyInfo(InfoBarSeverity.Informational, "已连接到 Headscale，正在写入本机 hosts 覆盖（可能弹出 UAC）…");
                var hosts = await HostsOverrideService.SetAsync(config.ProxyDnsHost, config.ProxyDnsIp, true);
                if (!hosts.Applied)
                {
                    ConfigStore.Update(c => c.ProxyEnabled = true);
                    SetProxyInfo(InfoBarSeverity.Warning, "Tailscale 已连接，但 DNS 覆盖失败：" + hosts.Message);
                    RefreshPage();
                    return;
                }
            }
            ConfigStore.Update(c => c.ProxyEnabled = true);
            var final = await _context.Tailscale.GetStatusAsync();
            SetProxyInfo(InfoBarSeverity.Success,
                $"客户端代理已开启：{final.HostName} · {final.FirstAddress} · {config.ProxyDnsHost} → {config.ProxyDnsIp}");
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
        _context.EmbeddedProxy?.Dispose();
        _context.EmbeddedProxy = null;
        EmbeddedScaleAttempt? attempt = null;
        try
        {
            SetProxyInfo(InfoBarSeverity.Informational, "正在启动内嵌轻量 tsnet 用户态客户端…");
            attempt = _context.EmbeddedScale.Start(config.PlayerName, config.ProxyLoginServer,
                config.ProxyEmbeddedRelays, config.ProxyDnsIp);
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
            if (current.ProxyAutoDns)
            {
                SetProxyInfo(InfoBarSeverity.Informational, "内嵌客户端已连接，正在写入 hosts 覆盖（可能弹出 UAC）…");
                var hosts = await HostsOverrideService.SetAsync(current.ProxyDnsHost, AppInfo.ProxyEmbeddedHostsIp, true);
                if (!hosts.Applied)
                {
                    ConfigStore.Update(c => c.ProxyEnabled = true);
                    SetProxyInfo(InfoBarSeverity.Warning,
                        "内嵌客户端已连接，但 DNS 覆盖失败：" + hosts.Message + "（可稍后重试或用 UAC 允许）");
                    _context.EmbeddedProxy = attempt;
                    attempt = null;
                    return;
                }
            }
            _context.EmbeddedProxy = attempt;
            attempt = null;
            ConfigStore.Update(c => c.ProxyEnabled = true);
            SetProxyInfo(InfoBarSeverity.Success,
                $"内嵌客户端代理已开启：{readyIp} · {current.ProxyDnsHost} → {AppInfo.ProxyEmbeddedHostsIp} · 本地转发 {current.ProxyEmbeddedRelays}");
            _context.AddLog($"内嵌客户端代理已开启：{readyIp} / Headscale={current.ProxyLoginServer} / relays={current.ProxyEmbeddedRelays}");
        }
        finally
        {
            attempt?.Dispose();
        }
    }

    private async void ProxyDisableClicked(object sender, RoutedEventArgs e)
    {
        if (_proxyBusy) return;
        _proxyBusy = true;
        try
        {
            var config = ConfigStore.Current;
            var hosts = await HostsOverrideService.SetAsync(config.ProxyDnsHost, config.ProxyDnsIp, false);
            var hadEmbedded = _context.EmbeddedProxy != null;
            _context.EmbeddedProxy?.Dispose();
            _context.EmbeddedProxy = null;
            ConfigStore.Update(c => c.ProxyEnabled = false);
            SetProxyInfo(hosts.Applied ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                hosts.Applied
                    ? (hadEmbedded
                        ? "内嵌客户端已停止，hosts 覆盖已移除。"
                        : "客户端代理已关闭，hosts 覆盖已移除。Tailscale 连接保持不变。")
                    : hosts.Message);
            _context.AddLog("客户端代理关闭：" + hosts.Message);
        }
        catch (Exception ex)
        {
            SetProxyInfo(InfoBarSeverity.Error, ex.Message);
        }
        finally
        {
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
