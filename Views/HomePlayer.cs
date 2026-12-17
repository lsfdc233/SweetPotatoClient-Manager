using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SweetPotatoManager.Services;

namespace SweetPotatoManager.Views;

public sealed partial class OverviewPage
{
    private async void CheckManagerClicked(object sender, RoutedEventArgs e)
    {
        await _context.CheckManagerAsync();
        var manager = _context.State.Manager;
        await UiHelpers.ShowAsync(XamlRoot, "Manager 更新",
            string.IsNullOrWhiteSpace(manager.Error)
                ? $"当前 {manager.CurrentVersion}\n云端 {manager.LatestTag}\n\n{manager.Body}"
                : manager.Error);
    }

    private async void PlayerCardTapped(object sender, RoutedEventArgs e)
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
            Text = "玩家名保存在管理器配置中，用于启动游戏、欢迎语和头像。",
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
