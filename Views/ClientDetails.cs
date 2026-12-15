using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using SweetPotatoManager.Services;
using SweetPotatoManager.Services.Updates;
using Windows.Storage.Streams;

namespace SweetPotatoManager.Views;

public sealed class ComponentGroup(string name, IEnumerable<UpdateItem> items) : List<UpdateItem>(items)
{
    public string Label => $"{name}    {Count}" + (name == "可能关联" ? "    ·    可分别勾选" : "");
}

public sealed partial class ClientPage
{
    private async void IconChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is not Image image) return;
        image.Source = null;
        var initial = (image.Parent as Grid)?.Children.OfType<TextBlock>().FirstOrDefault();
        if (initial != null) initial.Visibility = Visibility.Visible;
        if (args.NewValue is not UpdateItem item || item.Info.Icon is not { Length: > 0 } bytes) return;
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            var bitmap = new BitmapImage { DecodePixelWidth = 80 };
            await bitmap.SetSourceAsync(stream);
            if (image.DataContext != item) return;
            image.Source = bitmap;
            if (initial != null) initial.Visibility = Visibility.Collapsed;
        }
        catch (Exception) { /* Keep the initial when the optional logo cannot be decoded. */ }
    }

    private static TextBlock Paragraph(string text, int size = 14) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, FontSize = size, IsTextSelectionEnabled = true
    };

    private static void AppendNotes(StackPanel panel, IEnumerable<GitNote> notes)
    {
        foreach (var note in notes)
        {
            var content = new StackPanel { Spacing = 6 };
            content.Children.Add(Paragraph(note.Message));
            content.Children.Add(new HyperlinkButton { Content = "打开提交 " + note.Sha[..8], NavigateUri = note.Link });
            panel.Children.Add(new Expander
            {
                Header = new TextBlock { Text = note.Title, TextWrapping = TextWrapping.Wrap,
                    MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 345 },
                Content = content, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            });
        }
    }

    private async void OverviewClicked(object sender, RoutedEventArgs e)
    {
        if (_displayed is not { } plan || Busy) return;
        var panel = new StackPanel { Spacing = 10, MaxWidth = 455 };
        panel.Children.Add(Paragraph(plan.Note, 13));
        if (plan.Notes.Count == 0) panel.Children.Add(Paragraph("未获取到 Git 提交说明。"));
        if (plan.Overview.Count > 0)
        {
            panel.Children.Add(Paragraph("跨组件或未归属的提交", 16));
            AppendNotes(panel, plan.Overview);
        }
        var assigned = plan.Notes.Except(plan.Overview).ToList();
        if (assigned.Count > 0)
        {
            panel.Children.Add(Paragraph("按文件路径关联的提交", 16));
            AppendNotes(panel, assigned);
        }
        await new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "本次更新概览", CloseButtonText = "关闭",
            Content = new ScrollViewer { MaxHeight = 450, Content = panel }
        }.ShowAsync();
    }

    private StackPanel DetailPanel(UpdateItem item)
    {
        var panel = new StackPanel { Spacing = 10, MaxWidth = 455 };
        panel.Children.Add(Paragraph($"{item.Action}   ·   {item.VersionText}   ·   {item.Amount}"));
        panel.Children.Add(Paragraph(item.Reason, 13));
        if (item.Notes.Count > 0)
        {
            panel.Children.Add(Paragraph("更新说明 · Git 原文", 16));
            AppendNotes(panel, item.Notes);
        }
        else if (_displayed?.IsRelease == true)
            panel.Children.Add(Paragraph("没有可单独归属的提交说明，可查看本次更新概览。", 13));

        var similar = item.Similar.Concat(_displayed?.Items.Where(x => x.Similar.Contains(item)) ?? []).ToList();
        if (similar.Count > 0)
        {
            panel.Children.Add(Paragraph("可能关联 · 可分别勾选", 16));
            foreach (var other in similar)
                panel.Children.Add(Paragraph($"{other.Action}   {other.Title}   {other.VersionText}   ·   {other.StateLabel}"));
        }
        if (item.Managed?.Group is { } group) panel.Children.Add(Paragraph($"配套组件组   {group}"));
        var technical = new StackPanel { Spacing = 8 };
        var expanded = new Expander
        {
            Header = "文件、来源与历史", Content = technical, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        expanded.Expanding += async (_, _) =>
        {
            if (technical.Children.Count > 0) return;
            var file = item.Desired ?? item.Local;
            var source = file != null && UpdateStore.IsOid(file.Commit) ? RepositoryService.RawUrl(file) : "本地文件或历史原件";
            var requirements = file?.Requires is { Length: > 0 } ids ? string.Join("、", ids) : "未声明";
            technical.Children.Add(Paragraph($"文件   {item.Name}\n本地 Blob   {item.Local?.Blob ?? "无"}\n目标 Blob   {item.Desired?.Blob ?? "无"}\nSHA-256   {file?.Sha256 ?? "未提供"}\n来源   {source}\n依赖   {requirements}", 13));
            try
            {
                var records = await Task.Run(() => _engine!.HistoryFor(item.Name));
                technical.Children.Add(Paragraph(records.Count > 0 ? "最近记录\n" + string.Join("\n", records) : "暂无相关历史", 13));
            }
            catch (Exception ex) { technical.Children.Add(Paragraph("无法读取历史 " + ex.Message, 13)); }
        };
        panel.Children.Add(expanded);
        return panel;
    }
}
