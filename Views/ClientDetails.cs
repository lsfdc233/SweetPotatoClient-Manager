using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using SweetPotatoManager.Services;
using SweetPotatoManager.Services.Updates;
using Windows.Storage.Streams;

namespace SweetPotatoManager.Views;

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
        if (_plan is not { } plan || Busy) return;
        var panel = new StackPanel { Spacing = 10, MaxWidth = 455 };
        panel.Children.Add(Paragraph($"上次应用 {Short(plan.Baseline.Applied)}    上游 {Short(plan.Target)}", 13));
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
            XamlRoot = XamlRoot, Title = "版本更新说明", CloseButtonText = "关闭",
            Content = new ScrollViewer { MaxHeight = 450, Content = panel }
        }.ShowAsync();
    }


    private Control? _opener;
    private int _detailRequest;

    private ContentPresenter SummaryRow(UpdateItem item) => new()
    {
        ContentTemplate = (DataTemplate)Resources["SummaryRow"], Content = item,
        HorizontalAlignment = HorizontalAlignment.Stretch
    };

    private void RowMenuClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: UpdateItem row } button || Busy) return;
        var menu = new MenuFlyout();
        void Add(string label, Symbol icon, RoutedEventHandler onClick)
        {
            var entry = new MenuFlyoutItem { Text = label, Icon = new SymbolIcon(icon) };
            entry.Click += onClick;
            menu.Items.Add(entry);
        }
        Add("查看详情", Symbol.View, (_, _) => OpenDetail(row, button, 0));
        if (row.HasNotes) Add("版本说明", Symbol.Document, (_, _) => OpenDetail(row, button, 1));
        Add("查看此项历史", Symbol.Clock, (_, _) => OpenDetail(row, button, 2));
        if (Planner.Mod(row.Name) && _returnTo == null && AppServices.MainWindow is MainWindow window)
            Add("在时间线查看版本", Symbol.List, (_, _) => window.ShowVersions(row.Counterpart?.Before ?? row.Name));
        if (row.CanCheck && row.Counterpart != null)
            Add(row.SingleLabel + "…", Symbol.Accept, async (_, _) => await ConfirmAsync([row], "仅此一项", button));
        if (_plan is { Mode: PlanMode.Update } plan && row.Selectable)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            if (row.Ignore != "") Add("取消忽略", Symbol.Undo, async (_, _) => await RememberAsync(row, "", button));
            else
            {
                var ignore = new MenuFlyoutSubItem { Text = $"忽略此项的{row.Action}操作", Icon = new SymbolIcon(Symbol.BlockContact) };
                var once = new MenuFlyoutItem { Text = "仅本次发布" };
                once.Click += async (_, _) => await RememberAsync(row, plan.Target, button);
                var always = new MenuFlyoutItem { Text = "持续忽略…" };
                always.Click += async (_, _) =>
                {
                    if (await UiHelpers.ConfirmAsync(XamlRoot, $"持续忽略 {row.Title} 的{row.Action}操作？",
                        $"后续发布中，匹配「{RuleName(row.RuleKey)}」的操作将移到已忽略且不再勾选。可从「更多 → 忽略管理」取消。", "持续忽略"))
                        await RememberAsync(row, "*", button);
                };
                ignore.Items.Add(once);
                ignore.Items.Add(always);
                menu.Items.Add(ignore);
            }
        }
        menu.ShowAt(button);
    }

    private static string RuleName(string key)
    {
        var end = key.LastIndexOf('|');
        return end < 0 ? key : key[..end] + (key[(end + 1)..] == "remove" ? " · 禁用或移至历史" : " · 新增或更新");
    }

    private async Task RememberAsync(UpdateItem item, string rule, Control? origin)
    {
        if (_plan == null || Busy) return;
        var plan = _plan;
        var anchor = Position(origin);
        var old = item.Ignore;
        var affected = plan.Items.Where(x => StringComparer.OrdinalIgnoreCase.Equals(x.RuleKey, item.RuleKey)).ToArray();
        var selected = affected.Where(x => x.Selected).ToHashSet();
        try
        {
            _engine!.SetRule(item.RuleKey, rule);
            ClearRetry();
            _batch = true;
            foreach (var row in affected) { row.Ignore = rule; row.Selected = false; }
            _batch = false;
            FilterRows(anchor);
            var what = rule == "" ? "已取消忽略" : rule == "*" ? "已持续忽略" : "仅本次发布忽略";
            ShowMessage(what + " · " + item.Title, $"{item.Action} · 可在「更多 → 忽略管理」查看规则。", "撤销", async () =>
            {
                if (_plan != plan) return;
                try
                {
                    _engine!.SetRule(item.RuleKey, old);
                    _batch = true;
                    foreach (var row in affected) { row.Ignore = old; row.Selected = selected.Contains(row); }
                    _batch = false;
                    FilterRows(anchor);
                    ShowMessage("已撤销 · " + item.Title);
                }
                catch (Exception ex) { await UiHelpers.ShowAsync(XamlRoot, "撤销失败", ex.Message); }
            });
        }
        catch (Exception ex) { await UiHelpers.ShowAsync(XamlRoot, "保存失败", ex.Message); }
        finally { _batch = false; }
    }

    private async void RulesClicked(object sender, RoutedEventArgs e)
    {
        if (Busy || _plan == null) return;
        try
        {
            var rules = _engine!.Rules().OrderBy(x => x.Key).ToArray();
            if (rules.Length == 0) { await UiHelpers.ShowAsync(XamlRoot, "忽略管理", "没有保存的忽略规则。"); return; }
            var list = new ListView { MaxHeight = 320 };
            foreach (var (key, value) in rules)
            {
                var expiry = value == "*" ? "持续有效" : value == _plan.Target ? "仅本次发布" : $"其他发布 {Short(value)} · 当前无效";
                list.Items.Add(Paragraph($"{RuleName(key)}\n{expiry}", 13));
            }
            list.SelectedIndex = 0;
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "忽略管理", Content = list,
                PrimaryButtonText = "取消所选规则", CloseButtonText = "关闭" };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || list.SelectedIndex < 0) return;
            var rule = rules[list.SelectedIndex];
            var item = _plan.Items.FirstOrDefault(x => x.RuleKey.Equals(rule.Key, StringComparison.OrdinalIgnoreCase) && x.Ignore == rule.Value);
            if (item != null) await RememberAsync(item, "", MoreButton);
            else
            {
                _engine.SetRule(rule.Key, "");
                ShowMessage("已取消忽略", RuleName(rule.Key), "撤销", async () =>
                {
                    try { _engine.SetRule(rule.Key, rule.Value); ShowMessage("已恢复忽略规则", RuleName(rule.Key)); }
                    catch (Exception ex) { await UiHelpers.ShowAsync(XamlRoot, "撤销失败", ex.Message); }
                });
            }
        }
        catch (Exception ex) { await UiHelpers.ShowAsync(XamlRoot, "读取或保存规则失败", ex.Message); }
    }

    private void ReadNotesClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: UpdateItem item } button && !Busy) OpenDetail(item, button, 1);
    }

    private void OpenDetail(UpdateItem item, Control origin, int tab)
    {
        _opener = origin;
        DetailIdentity.Content = item;
        FillDetail(item, tab);
        Details.IsPaneOpen = true;
        CloseDetails.Focus(FocusState.Programmatic);
    }

    private void ClosePane(object sender, RoutedEventArgs e) => Details.IsPaneOpen = false;
    private void DetailsClosed(SplitView sender, object args)
    {
        if (sender.IsPaneOpen) return;
        ++_detailRequest;
        if (!Busy && _opener is { IsLoaded: true }) _opener.Focus(FocusState.Programmatic);
        _opener = null;
        DetailIdentity.Content = null;
        DetailBody.Children.Clear();
    }

    private void TabClicked(object sender, RoutedEventArgs e)
    {
        if (DetailIdentity.Content is UpdateItem item && sender is FrameworkElement { Tag: string value } && int.TryParse(value, out var tab))
            FillDetail(item, tab);
    }

    private async void FillDetail(UpdateItem item, int tab)
    {
        Tab0.IsChecked = tab == 0;
        Tab1.IsChecked = tab == 1;
        Tab2.IsChecked = tab == 2;
        Tab3.IsChecked = tab == 3;
        var request = ++_detailRequest;
        var body = DetailBody.Children;
        body.Clear();
        DetailScroll.ChangeView(null, 0, null, true);
        switch (tab)
        {
            case 0:
                body.Add(Paragraph($"{item.Category}   ·   {item.Amount}   ·   {(item.Selected ? "已选" : "未选")}", 13));
                body.Add(Paragraph(item.Reason));
                if (item.Counterpart is { } paired)
                {
                    body.Add(Paragraph($"同一组件 · {item.Transition}", 16));
                    body.Add(SummaryRow(paired));
                }
                var similar = item.Similar.Concat(_plan?.Items.Where(x => x.Similar.Contains(item)) ?? [])
                    .Where(x => x != item.Counterpart).ToList();
                if (similar.Count > 0)
                {
                    body.Add(Paragraph("可能关联 · 可分别勾选", 16));
                    foreach (var other in similar) body.Add(SummaryRow(other));
                }
                if (item.Managed?.Group is { } group) body.Add(Paragraph($"配套组件组   {group}"));
                if (item.Ignore != "") body.Add(Paragraph(item.Ignore == "*" ? "持续忽略，直至手动取消。" : "仅在本次发布中忽略此操作。"));
                break;
            case 1:
                if (!item.HasNotes) body.Add(Paragraph("没有可单独归属的 Git 提交说明。", 13));
                foreach (var note in item.Notes)
                {
                    body.Add(Paragraph(note.Message));
                    body.Add(new HyperlinkButton { Content = "打开提交 " + Short(note.Sha), NavigateUri = note.Link });
                }
                break;
            case 2:
                body.Add(Paragraph("仅此文件 · " + item.Name, 13));
                try
                {
                    var records = await Task.Run(() => _engine!.History(item.Name));
                    if (request != _detailRequest) return;
                    if (records.Count == 0) body.Add(Paragraph("暂无此文件的历史版本。"));
                    foreach (var entry in records)
                    {
                        body.Add(Paragraph(entry.ToString(), 13));
                        if (_returnTo != null || !entry.CanPreview) continue;
                        var preview = new Button { Content = entry.CanEnable ? "预览重新启用" : "仅预览此文件的恢复…" };
                        preview.Click += async (_, _) =>
                        {
                            var origin = _opener;
                            Details.IsPaneOpen = false;
                            await PreviewAsync(entry with { Enable = entry.CanEnable }, origin);
                        };
                        body.Add(preview);
                    }
                }
                catch (Exception ex) { if (request == _detailRequest) body.Add(Paragraph("无法读取历史 " + ex.Message)); }
                break;
            case 3:
                var file = item.Desired ?? item.Local;
                var source = file != null && UpdateStore.IsOid(file.Commit) ? RepositoryService.RawUrl(file) : "本地文件或历史原件";
                var requirements = file?.Requires is { Length: > 0 } ids ? string.Join("、", ids) : "未声明";
                body.Add(Paragraph($"文件\n{item.Name}\n\n本地 Blob\n{item.Local?.Blob ?? "无"}\n\n目标 Blob\n{item.Desired?.Blob ?? "无"}\n\nSHA-256\n{file?.Sha256 ?? "未提供"}\n\n来源\n{source}\n\n依赖\n{requirements}", 13));
                break;
        }
    }

    private ContentDialog Confirmation(UpdatePlan execution, string scope)
    {
        var chosen = execution.Selected.ToArray();
        var hidden = chosen.Except(VisibleChoices).Count();
        var panel = new StackPanel { Spacing = 8, MaxWidth = 450 };
        panel.Children.Add(Paragraph(scope + (hidden > 0 ? $" · 含筛选外 {hidden} 项" : "")));
        panel.Children.Add(Paragraph($"{DownloadSummary(chosen)}    ·    备份原件 {UpdateItem.SizeText(chosen.Sum(x => x.Local?.Size ?? 0))}", 13));
        panel.Children.Add(Paragraph("操作前自动创建恢复点。请确认游戏已退出。", 13));
        if (execution.Risk() is { Length: > 0 } risk) panel.Children.Add(Paragraph(risk));
        if (Restoring) panel.Children.Add(Paragraph(execution.Note, 13));
        if (chosen.Any(x => x.Kind == Change.Disable))
            panel.Children.Add(Paragraph("禁用会将文件移出加载目录，原件可从「历史与恢复」还原。", 13));
        foreach (var group in chosen.GroupBy(x => x.Action))
        {
            panel.Children.Add(Paragraph($"{group.Key} ({group.Count()})", 16));
            foreach (var row in group)
            {
                var summary = SummaryRow(row.ConfirmationItem());
                panel.Children.Add(summary);
                panel.Children.Add(Paragraph(row.Name + (row.Review ? "\n" + row.Reason : ""), 12));
            }
        }
        return new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = (Restoring ? "确认恢复" : "确认应用") + $" {chosen.Length} 项",
            PrimaryButtonText = Restoring ? "确认恢复" : "确认应用", CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            Content = new ScrollViewer { Content = panel, MaxHeight = 398 }
        };
    }
}
