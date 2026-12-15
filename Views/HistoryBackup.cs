using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SweetPotatoManager.Services.Updates;

namespace SweetPotatoManager.Views;

public sealed partial class HistoryPage
{
    private string? _backupEvent;
    private void LocateBackupClicked(object sender, RoutedEventArgs e) => Jump(_backupEvent);

    private async void BackupClicked(object sender, RoutedEventArgs e)
    {
        if (Busy || _engine == null || !BackupButton.IsEnabled) return;
        (int Count, long Bytes)[]? sizes = null;
        await Work("正在统计配置文件…", async (_, ct) =>
        {
            var estimate = await Task.Run(() => _engine.BackupSizes(ct), ct);
            ct.ThrowIfCancellationRequested();
            sizes = estimate;
        });
        if (sizes == null || !IsLoaded) return;
        var panel = new StackPanel { Spacing = 6 };
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "创建配置备份", Content = panel,
            PrimaryButtonText = "创建", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary };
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
        panel.Children.Add(Paragraph("仅备份勾选的配置文件。不含世界存档、Mod 本体、资源包和光影包本体。", 13));
        panel.Children.Add(Paragraph("保存在当前实例的 .sweetpotato/updates/，可从时间线预览恢复。", 13));
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var selection = boxes.Select(x => x.IsChecked == true).ToArray();
        var resume = Capture();
        (string Path, int Count)? created = null;
        await Work("正在备份配置…", async (report, ct) =>
        {
            created = await Task.Run(() => _engine.CreateBackup(selection[0], selection[1], selection[2], report, ct), ct);
            _context.AddLog($"已备份 {created.Value.Count} 个配置文件");
        });
        if (created is not { } saved) return;
        await Refresh(resume);
        _backupEvent = _timeline?.Groups.SelectMany(g => g.Events)
            .FirstOrDefault(x => x.Type == EventType.Backup && x.Target?.Path == saved.Path)?.Id;
        Receipt.Text = $"已备份 {saved.Count} 个配置文件";
        LocateBackup.Visibility = _backupEvent != null ? Visibility.Visible : Visibility.Collapsed;
        Success.Visibility = Visibility.Visible;
    }
}
