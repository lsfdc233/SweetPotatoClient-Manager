using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SweetPotatoManager.Services;

namespace SweetPotatoManager.Views;

public sealed partial class OverviewPage : Page
{
    private readonly ManagerContext _context;
    private bool _subscribed;

    public OverviewPage()
    {
        InitializeComponent();
        _context = AppServices.RequireContext();
        Loaded += (_, _) => Subscribe();
        Unloaded += (_, _) => Unsubscribe();
    }

    private void Subscribe()
    {
        if (_subscribed) return;
        _subscribed = true;
        _context.StateChanged += OnStateChanged;
        RefreshUi();
    }

    private void Unsubscribe()
    {
        if (!_subscribed) return;
        _subscribed = false;
        _context.StateChanged -= OnStateChanged;
    }

    private void OnStateChanged()
    {
        if (DispatcherQueue.HasThreadAccess) RefreshUi();
        else DispatcherQueue.TryEnqueue(RefreshUi);
    }

    private void RefreshUi()
    {
        var state = _context.State;
        var client = state.Client;
        WelcomeText.Text = string.IsNullOrWhiteSpace(state.PlayerName)
            ? "欢迎！玩家"
            : $"欢迎！{state.PlayerName}";
        PlayerNameText.Text = string.IsNullOrWhiteSpace(state.PlayerName) ? "未设置玩家名" : state.PlayerName;
        PlayerHintText.Text = string.IsNullOrWhiteSpace(state.PlayerName)
            ? "点击设置玩家名"
            : "官方 Mojang 皮肤";
        PlayerAvatar.Source = UiHelpers.LoadBitmap(_context.AvatarPath);

        ClientStatus.Text = string.IsNullOrWhiteSpace(client.Path) ? "未安装" : client.Loading ? "读取中" : "已就绪";
        ClientPath.Text = string.IsNullOrWhiteSpace(client.Path) ? "-" : client.Path;
        GitStatus.Text = ShortHash(client.LocalVersion);
        GitBranch.Text = string.IsNullOrWhiteSpace(client.LatestVersion) ? "待检查更新" : "最新 " + ShortHash(client.LatestVersion);
        BehindText.Text = string.IsNullOrWhiteSpace(client.LatestVersion)
            ? "待检查"
            : !string.Equals(client.LocalVersion, client.LatestVersion, StringComparison.OrdinalIgnoreCase)
                ? "有新发布" : client.Pending > 0 ? $"可选 {client.Pending} 项" : "无新提交";
        ManagerVersion.Text = AppInfo.Version;
        ClientSummary.Text = string.IsNullOrWhiteSpace(client.Path)
            ? "没有客户端"
            : $"上次应用 · {ShortHash(client.LocalVersion)}";
        ClientDetails.Text = string.IsNullOrWhiteSpace(client.Path)
            ? "尚未找到客户端。"
            : $"路径：{client.Path}\n上次应用：{ShortHash(client.LocalVersion)}\n远程最新：{ShortHash(client.LatestVersion)}\nPCL：{(client.PclReadOnly ? "只读锁定" : "已解锁")}";
        ManagerDetails.Text = string.IsNullOrWhiteSpace(state.Manager.LatestTag)
            ? $"当前 {state.Manager.CurrentVersion}，尚未检查 Release。"
            : $"当前 {state.Manager.CurrentVersion}\n云端 {state.Manager.LatestTag}\n{state.Manager.Error}";
    }

    private static string ShortHash(string hash) =>
        string.IsNullOrWhiteSpace(hash) ? "-" : hash[..Math.Min(8, hash.Length)];

    private async void RefreshClicked(object sender, RoutedEventArgs e)
    {
        await _context.RefreshClientAsync();
    }

    private void CheckClicked(object sender, RoutedEventArgs e) => AppServices.Navigate("client");

    private async void CheckManagerClicked(object sender, RoutedEventArgs e)
    {
        await _context.CheckManagerAsync();
        var manager = _context.State.Manager;
        await UiHelpers.ShowAsync(XamlRoot, "Manager 更新",
            string.IsNullOrWhiteSpace(manager.Error)
                ? $"当前 {manager.CurrentVersion}\n云端 {manager.LatestTag}\n\n{manager.Body}"
                : manager.Error);
    }

    private void OpenLaunchPageClicked(object sender, RoutedEventArgs e)
    {
        AppServices.Navigate("launch");
    }

    private async void PlayerCardTapped(object sender, TappedRoutedEventArgs e)
    {
        var box = new TextBox
        {
            Text = _context.State.PlayerName,
            PlaceholderText = "Minecraft 玩家名",
            MaxLength = 32,
        };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = "玩家名会写入 SweetPotatoClient_PlayerName，用于欢迎语、头像和 Git 兜底身份。",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(box);
        var dialog = new ContentDialog
        {
            Title = "设置玩家名",
            Content = panel,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(box.Text))
        {
            await _context.SavePlayerAsync(box.Text.Trim());
        }
    }
}
