using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SweetPotatoManager.Services.Updates;

namespace SweetPotatoManager.Views;

public sealed partial class HistoryPage
{
    private async void BackupClicked(object sender, RoutedEventArgs e)
    {
        if (Busy || _engine == null) return;
        (int Count, long Bytes)[] sizes;
        try { sizes = await Task.Run(_engine.BackupSizes); }
        catch (Exception ex) { await UiHelpers.ShowAsync(XamlRoot, "无法读取配置文件", ex.Message); return; }
        var panel = new StackPanel { Spacing = 6 };
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "备份游戏配置", Content = panel,
            PrimaryButtonText = "创建备份", CloseButtonText = "取消" };
        var estimate = Paragraph("", 13);
        string[] labels = ["游戏选项与按键 · options.txt", "Mod 配置 · config/", "光影设置 · shaderpacks/*.txt"];
        var boxes = labels.Select((text, i) => new CheckBox
        {
            Content = $"{text}   ({sizes[i].Count})", IsChecked = sizes[i].Count > 0, IsEnabled = sizes[i].Count > 0
        }).ToArray();
        void UpdateEstimate()
        {
            var selected = sizes.Where((_, i) => boxes[i].IsChecked == true).ToList();
            dialog.IsPrimaryButtonEnabled = selected.Count > 0;
            estimate.Text = $"预计 {selected.Sum(x => x.Count)} 个文件 · {UpdateItem.SizeText(selected.Sum(x => x.Bytes))}";
        }
        foreach (var box in boxes)
        {
            panel.Children.Add(box);
            box.Click += (_, _) => UpdateEstimate();
        }
        UpdateEstimate();
        panel.Children.Add(estimate);
        panel.Children.Add(Paragraph("保存在本机实例的 .sweetpotato/updates/，可从「历史与恢复」还原。不包含世界存档。", 13));
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await Work(async (report, ct) =>
        {
            var selection = boxes.Select(x => x.IsChecked == true).ToArray();
            var count = await Task.Run(() => _engine.Backup(selection[0], selection[1], selection[2], report, ct), ct);
            _context.AddLog($"已备份 {count} 个配置文件");
        });
        if (Error.Visibility != Visibility.Visible)
        {
            _previous.Push(Capture());
            SetFilter(new(Type: EventType.Backup));
            await Refresh();
        }
    }
}
