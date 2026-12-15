using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SweetPotatoManager.Services.Updates;

namespace SweetPotatoManager.Views;

public sealed partial class ClientPage
{
    private async void BackupClicked(object sender, RoutedEventArgs e)
    {
        if (Busy || _engine == null) return;
        (int Count, long Bytes)[] sizes;
        try { sizes = _engine.BackupSizes(); }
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
        panel.Children.Add(Paragraph("保存在本机实例的 .sweetpotato/updates/，可从「备份与恢复」还原。不包含世界存档。", 13));
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await Run(async (report, ct) =>
        {
            var selection = boxes.Select(x => x.IsChecked == true).ToArray();
            var count = await Task.Run(() => _engine.Backup(selection[0], selection[1], selection[2], report, ct), ct);
            ShowMessage($"已备份 {count} 个配置文件", "可从「备份与恢复」逐个还原。");
        });
    }

    private async void HistoryClicked(object sender, RoutedEventArgs e)
    {
        if (_returnTo != null || Busy) return;
        HistoryEntry? selected = null;
        await Run(async (_, ct) =>
        {
            var history = await Task.Run(() => _engine!.History(), ct);
            if (history.Count == 0) { ShowMessage("暂无历史记录"); return; }
            var list = new ListView { MaxHeight = 340, SelectedIndex = -1 };
            foreach (var record in history) list.Items.Add(Paragraph(record.ToString(), 13));
            list.SelectedIndex = 0;
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "备份与恢复", Content = list,
                PrimaryButtonText = "预览恢复", CloseButtonText = "取消" };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary && list.SelectedIndex >= 0)
                selected = history[list.SelectedIndex];
            ShowMessage("");
        });
        if (selected != null) await PreviewAsync(selected, MoreButton);
    }

    private Task PreviewAsync(HistoryEntry entry, Control? origin)
    {
        var saved = CaptureState(origin);
        return Run(async (report, ct) =>
        {
            var plan = await Task.Run(() => _engine!.PreviewHistory(entry, report, ct), ct);
            _returnTo ??= saved;
            Display(plan);
        }, () => PreviewAsync(entry, origin), "重试预览");
    }

    private async void BackClicked(object sender, RoutedEventArgs e) => await ReturnToUpdatesAsync();

    private Task ReturnToUpdatesAsync() => Run(async (report, ct) =>
    {
        if (_returnTo is not { } saved) return;
        var plan = saved.Plan;
        if (plan == null) plan = await Task.Run(() => _engine!.CheckAsync(false, report, ct), ct);
        else if (_returnDirty) plan = await Task.Run(() => _engine!.Refresh(plan, report, ct), ct);
        _returnDirty = false;
        _returnTo = null;
        Display(plan, saved);
    }, ReturnToUpdatesAsync, "重试返回");
}
