using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SweetPotatoManager.Services;

namespace SweetPotatoManager.Views;

public sealed partial class PathsPage : Page
{
    private readonly ManagerContext _context;
    private bool _subscribed;

    public PathsPage()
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
        var config = ConfigStore.Current;
        var client = _context.State.Client;
        ClientPathText.Text = "客户端目录：" + (string.IsNullOrWhiteSpace(client.Path) ? "未设置" : client.Path);
        ConfigFileText.Text = "配置文件：" + ConfigStore.ConfigFile;
        VersionText.Text = "上次应用：" +
                           (string.IsNullOrWhiteSpace(client.Path)
                               ? "-"
                               : client.LocalVersion);
        RepositoryText.Text = "仓库：" + config.Repository + " · " + config.Branch;
        PlayerText.Text = "玩家名：" + (string.IsNullOrWhiteSpace(_context.State.PlayerName)
            ? "未设置"
            : _context.State.PlayerName);
    }

    private async void SelectClicked(object sender, RoutedEventArgs e)
    {
        var folder = await UiHelpers.PickFolderAsync();
        if (string.IsNullOrWhiteSpace(folder)) return;
        if (!await _context.SelectAsync(folder))
        {
            await UiHelpers.ShowAsync(XamlRoot, "不是有效客户端", "该目录缺少 version.txt（或可迁移的旧 .git 客户端）。");
        }
    }

    private void InstallClicked(object sender, RoutedEventArgs e)
    {
        if (AppServices.MainWindow is MainWindow window) window.ShowInstall();
    }

    private void OpenClicked(object sender, RoutedEventArgs e) => _context.OpenClientDirectory();
}
