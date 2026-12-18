using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SweetPotatoManager.Services;

namespace SweetPotatoManager.Views;

public sealed partial class AboutPage : Page
{
    private readonly ManagerContext _context;
    private bool _loadingServerSettings;

    public AboutPage()
    {
        InitializeComponent();
        _context = AppServices.RequireContext();
        Loaded += (_, _) => RefreshPage();
    }

    private void RefreshPage()
    {
        VersionText.Text = AppInfo.Version;
        BuildInfoText.Text =
            $"版本：{AppInfo.Version}\n.NET：10 · WinUI 3 · Windows App SDK 1.8\n" +
            $"客户端：{(string.IsNullOrWhiteSpace(_context.State.ClientPath) ? "未设置" : _context.State.ClientPath)}\n" +
            $"开发人员模式：{(ConfigStore.Current.DeveloperMode ? "已启用" : "未启用")}\n" +
            $"服务器：{ServerLinkService.DisplayUrl(ConfigStore.Current.ServerAddress, ConfigStore.Current.ServerTls)}";
        _loadingServerSettings = true;
        ServerAddressBox.Text = ConfigStore.Current.ServerAddress;
        ServerTlsBox.IsChecked = ConfigStore.Current.ServerTls;
        _loadingServerSettings = false;
        UpdateServerPreview();
        if (!string.IsNullOrWhiteSpace(_context.State.Manager.LatestTag))
        {
            UpdateInfoText.Text = $"当前 {AppInfo.Version} · 云端 {_context.State.Manager.LatestTag}";
        }
    }

    private void UpdateServerPreview()
    {
        ServerUrlText.Text = "连接地址：" + ServerLinkService.DisplayUrl(ServerAddressBox.Text, ServerTlsBox.IsChecked == true);
        var config = ConfigStore.Current;
        ServerCookieText.Text = string.IsNullOrWhiteSpace(config.ServerCookie)
            ? "Cookie：尚未登录（下次启动或保存后重新连接时会提示 AuthMe 密码）。"
            : $"Cookie：已保存 · 有效期至 {config.ServerCookieExpiresAt}";
    }

    private void ServerSettingsChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingServerSettings) return;
        UpdateServerPreview();
    }

    private async void SaveServerClicked(object sender, RoutedEventArgs e)
    {
        if (!ServerLinkService.TryNormalizeAddress(ServerAddressBox.Text, out var address, out var error))
        {
            await UiHelpers.ShowAsync(XamlRoot, "服务器地址无效", error);
            return;
        }
        var old = ConfigStore.Current;
        var tls = ServerTlsBox.IsChecked == true;
        var changed = !string.Equals(old.ServerAddress, address, StringComparison.OrdinalIgnoreCase) || old.ServerTls != tls;
        ConfigStore.Update(c =>
        {
            c.ServerAddress = address;
            c.ServerTls = tls;
            if (changed)
            {
                c.ServerCookie = "";
                c.ServerCookieExpiresAt = "";
            }
        });
        _context.AddLog("服务器设置已保存：" + ServerLinkService.DisplayUrl(address, tls) + (changed ? "（旧 Cookie 已清除）" : ""));
        RefreshPage();
        if (AppServices.MainWindow is MainWindow window)
        {
            await window.ReconnectServerAsync();
        }
    }

    private async void CheckUpdateClicked(object sender, RoutedEventArgs e)
    {
        UpdateInfoText.Text = "正在检查主仓库、加速源和备用仓库...";
        await _context.CheckManagerAsync();
        var manager = _context.State.Manager;
        if (!string.IsNullOrWhiteSpace(manager.Error))
        {
            UpdateInfoText.Text = manager.Error;
            await UiHelpers.ShowAsync(XamlRoot, "检查更新失败", manager.Error);
            return;
        }
        UpdateInfoText.Text =
            $"当前 {manager.CurrentVersion}\n云端 {manager.LatestTag}\n资产：{manager.AssetName}";
        if (!manager.UpdateAvailable)
        {
            await UiHelpers.ShowAsync(XamlRoot, "Manager 更新", "当前已是最新版本。");
            return;
        }

        var apply = await UiHelpers.ConfirmAsync(
            XamlRoot,
            "发现 Manager 更新",
            $"当前 {manager.CurrentVersion} → 云端 {manager.LatestTag}\n\n{manager.Body}\n\n" +
            "将先尝试 GitHub 主仓库，再尝试 gh-proxy，最后尝试 Forgejo 备用。下载完成后程序会退出并由助手替换。",
            "下载并更新");
        if (apply)
        {
            await _context.ApplyManagerUpdateAsync();
        }
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // 忽略浏览器启动失败
        }
    }

    private void OpenMainRepoClicked(object sender, RoutedEventArgs e) => OpenUrl(AppInfo.ManagerMainRepo);
    private void OpenBackupRepoClicked(object sender, RoutedEventArgs e) => OpenUrl(AppInfo.ManagerBackupRepo);
    private void OpenProxyClicked(object sender, RoutedEventArgs e) => OpenUrl(AppInfo.GhProxyPrefix + AppInfo.ManagerMainRepo);
    private void OpenContributingClicked(object sender, RoutedEventArgs e) => OpenUrl(AppInfo.ManagerMainRepo + "#贡献");
    private void OpenLicenseClicked(object sender, RoutedEventArgs e) => OpenUrl(AppInfo.ManagerMainRepo + "/blob/main/LICENSE");
}
