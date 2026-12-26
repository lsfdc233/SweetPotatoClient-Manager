using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SweetPotatoManager.Services;

namespace SweetPotatoManager.Views;

public sealed partial class ClientPage
{
    private void ShowManager()
    {
        var m = _context.State.Manager;
        ManagerTitle.Text = "管理器 " + m.CurrentVersion + (m.UpdateAvailable ? " → " + m.LatestTag : "");
        ManagerStatus.Text = _context.ManagerStatus + (_context.ApplyOnExit ? " · 退出时安装" : "");
        ManagerProgress.Visibility = Visible(_context.ManagerWorking);
        ManagerProgress.IsIndeterminate = _context.ManagerPercent == 0;
        ManagerProgress.Value = _context.ManagerPercent;
        ManagerAction.IsEnabled = !_context.InstallingManager;
        ManagerAction.Content = _context.ManagerWorking ? "取消" : _context.ManagerReady ? "重启安装" :
            m.UpdateAvailable ? "下载新版" : "检查新版";
    }

    private async void ManagerClicked(object sender, RoutedEventArgs args)
    {
        if (_context.ManagerWorking) { _context.CancelManager(); return; }
        if (_context.ManagerReady)
        {
            if (await UiHelpers.ConfirmAsync(XamlRoot, "重启安装 " + _context.State.Manager.LatestTag,
                "将备份当前程序并重启管理器。游戏运行或任务进行时不会安装。", "重启安装"))
                await _context.InstallManagerAsync(true);
        }
        else if (_context.State.Manager.UpdateAvailable) await _context.DownloadManagerAsync();
        else await _context.CheckManagerAsync();
    }

    private async void ManagerDetails(object sender, RoutedEventArgs args)
    {
        var config = ConfigStore.Current;
        var panel = new StackPanel { Spacing = 6 };
        CheckBox Option(string label, bool value, bool enabled = true)
        {
            var box = new CheckBox { Content = label, IsChecked = value, IsEnabled = enabled };
            panel.Children.Add(box);
            return box;
        }
        var check = Option("启动后自动检查", config.AutoCheckManager);
        var download = Option("自动检查发现新版时后台下载", config.AutoDownloadManager);
        var preview = Option("接收预览版（不会自动降级）", config.PreviewManager, !_context.ManagerWorking);
        var exit = Option("本次退出时安装（游戏与任务结束后）", _context.ApplyOnExit, _context.ManagerReady);
        var m = _context.State.Manager;
        panel.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
            Text = _context.ManagerStatus + "\n" + m.Body + "\n数据目录：" + AppEnvironment.DataRoot });
        var dialog = new ContentDialog
        {
            Title = "管理器更新 · " + (m.LatestTag.Length == 0 ? AppInfo.Version : m.LatestTag), XamlRoot = XamlRoot,
            Content = new ScrollViewer { Content = panel, MaxHeight = 380 },
            PrimaryButtonText = "保存", SecondaryButtonText = "重新检查", IsSecondaryButtonEnabled = !_context.ManagerWorking,
            CloseButtonText = "返回"
        };
        var answer = await dialog.ShowAsync();
        if (answer == ContentDialogResult.None) return;
        try
        {
            var changed = config.PreviewManager != (preview.IsChecked == true);
            if (changed && _context.ManagerWorking) throw new InvalidOperationException("请先等待当前检查或下载结束。");
            ConfigStore.Update(c =>
            {
                c.AutoCheckManager = check.IsChecked == true;
                c.AutoDownloadManager = download.IsChecked == true;
                c.PreviewManager = preview.IsChecked == true;
            });
            if (changed) _context.ResetManager();
            _context.ApplyOnExit = _context.ManagerReady && exit.IsChecked == true;
            ShowManager();
            if (changed || answer == ContentDialogResult.Secondary) await _context.CheckManagerAsync();
        }
        catch (Exception ex) { await UiHelpers.ShowAsync(XamlRoot, "未保存", ex.Message); }
    }
}
