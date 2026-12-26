using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SweetPotatoManager.Services;

namespace SweetPotatoManager.Views;

public sealed partial class GameSettingsPage
{
    private readonly ConfigDrafts _drafts = new();
    private static string BackupDirectory => Path.Combine(AppEnvironment.OptionsBackupDir, "config-editor");
    internal bool HasPendingChanges => _saving || _drafts.Count != 0;

    private void RefreshDraftStatus()
    {
        var count = _documents.Sum(_drafts.CountIn);
        SaveButton.IsEnabled = count != 0 && !_saving && !_scanning && !_context.SessionActive;
        SaveButton.Content = count == 0 ? "保存配置" : $"保存 {count} 项";
        SaveCommon.Visibility = Common && count > 0 && ConfigPane.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
        SaveCommon.IsEnabled = SaveButton.IsEnabled;
        SaveCommon.Content = SaveButton.Content;
        DraftButton.Visibility = _drafts.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        DraftButton.Content = $"{_drafts.Count} 项未保存";
        DraftButton.IsEnabled = !_saving && !_scanning;
        SaveStatus.Text = count > 0 ? $"当前有 {count} 项修改，尚未写入文件" : "";
    }

    private void ShowDrafts(object sender, RoutedEventArgs e)
    {
        var flyout = new MenuFlyout();
        foreach (var doc in _drafts.Documents)
        {
            var item = new MenuFlyoutItem { Text = $"{doc.Entry.RelativePath}  ·  {_drafts.CountIn(doc)} 项" };
            item.Click += async (_, _) =>
            {
                OpenSection("config");
                ShowDirectory(false);
                SearchBox.Text = "";
                var field = doc.Fields.First(f => _drafts.Value(doc, f) != f.Value);
                await OpenEntryAsync(doc.Entry, field.Index);
            };
            flyout.Items.Add(item);
        }
        flyout.ShowAt(DraftButton);
    }

    // 关闭、重扫和更换实例均需处理所有草稿。重新读取仅影响当前组。
    internal async Task<bool> ResolveDraftsAsync(XamlRoot root, string action, bool currentOnly = false, bool refreshOnDiscard = false)
    {
        if (_saving) return false;
        var docs = _drafts.Documents.Where(d => !currentOnly || _documents.Contains(d)).ToArray();
        if (docs.Length == 0) return true;
        var canSave = !_context.SessionActive && !_context.State.Busy;
        var prompt = new ContentDialog
        {
            XamlRoot = root,
            Title = $"{action}前处理未保存的修改",
            Content = string.Join(Environment.NewLine, docs.Take(5).Select(d => $"{d.Entry.RelativePath} · {_drafts.CountIn(d)} 项")) +
                (docs.Length > 5 ? $" 等 {docs.Length} 个文件" : "") +
                (canSave ? "" : "\n游戏或任务运行期间无法写入。取消后可保留草稿。"),
            PrimaryButtonText = "保存并继续", IsPrimaryButtonEnabled = canSave,
            SecondaryButtonText = "放弃这些修改", CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        var choice = await prompt.ShowAsync();
        if (choice == ContentDialogResult.Primary) return await SaveDocumentsAsync(docs, root);
        if (choice != ContentDialogResult.Secondary) return false;
        foreach (var doc in docs) _drafts.Discard(doc);
        if (refreshOnDiscard && _selected != null && docs.Any(_documents.Contains))
            await OpenEntryAsync(_selected, null);
        RefreshDraftStatus();
        return true;
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        await SaveDocumentsAsync(_documents.Where(doc => _drafts.CountIn(doc) > 0).ToArray());
    }

    private async Task<bool> SaveDocumentsAsync(ConfigDocument[] docs, XamlRoot? promptRoot = null)
    {
        if (_saving || _scanning || _context.SessionActive || _context.State.Busy || docs.Length == 0) return false;
        _saving = true;
        _context.State.Busy = true;
        UpdateEditorEnabled();
        var errors = new List<string>();
        var saved = 0;
        var scroll = Common ? PageScroll : FieldsScroll;
        var offset = scroll.VerticalOffset;
        try
        {
            foreach (var doc in docs)
            {
                var result = await _drafts.SaveAsync(doc, BackupDirectory);
                if (!result.Success && !result.NoChanges)
                {
                    errors.Add(doc.Entry.FileName + "：" + result.Message);
                    continue;
                }
                saved++;
                _docCache.TryRemove(doc.Entry.FullPath, out _);
            }
            if (saved > 0 && _selected != null && docs.Any(_documents.Contains))
            {
                await OpenEntryAsync(_selected, null);
                scroll.UpdateLayout();
                scroll.ChangeView(null, offset, null, true);
            }
        }
        catch (Exception ex) { errors.Add(ex.Message); }
        finally
        {
            _saving = false;
            _context.State.Busy = false;
            UpdateEditorEnabled();
        }
        if (errors.Count != 0)
        {
            var message = (saved > 0 ? $"已保存 {saved} 个文件。" : "") + "未写入的修改已保留。\n" + string.Join("\n", errors);
            if (promptRoot != null)
                await new ContentDialog { XamlRoot = promptRoot, Title = "保存未完成", Content = message, CloseButtonText = "返回" }.ShowAsync();
            else ShowAction(InfoBarSeverity.Error, message);
            return false;
        }
        ActionNotice.IsOpen = false;
        SaveStatus.Text = $"已保存 {saved} 个文件 · 下次启动生效";
        return true;
    }

    private async void Reload_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null || !await ResolveDraftsAsync(XamlRoot, "重新读取", true)) return;
        await OpenEntryAsync(_selected, null);
        SaveStatus.Text = "已从磁盘重新读取";
    }
}
