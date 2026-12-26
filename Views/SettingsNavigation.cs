using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SweetPotatoManager.Services;
using Windows.ApplicationModel.DataTransfer;

namespace SweetPotatoManager.Views;

public sealed partial class GameSettingsPage
{
    private bool Common => SectionBar.SelectedItem == LaunchTab;
    private bool _showDirectory;
    private bool _changingSection;
    private bool _jumpToCommon;
    private string? _pendingKey;
    private string _requestedSection = "launch";
    private ConfigFileEntry? MinecraftOptions => _workspace?.Files.FirstOrDefault(f =>
        f.Format == ConfigFileFormat.Options && f.FileName.Equals("options.txt", StringComparison.OrdinalIgnoreCase));

    private void SectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (IsLoaded && !_changingSection) OpenSection(Common ? "launch" : "config");
    }

    internal void OpenSection(string section)
    {
        if (!IsLoaded) { _requestedSection = section; return; }
        _requestedSection = "launch";
        _changingSection = true;
        try { SectionBar.SelectedItem = section == "config" ? ModTab : LaunchTab; }
        finally { _changingSection = false; }

        var install = section == "install" && !_context.SessionActive;
        _pendingKey = section.StartsWith("option:") ? section[7..] : null;
        _jumpToCommon = section == "common";
        StartFrame.Visibility = Common ? Visibility.Visible : Visibility.Collapsed;
        ConfigPane.Visibility = install ? Visibility.Collapsed : Visibility.Visible;
        CommonJump.Visibility = AllFields.Visibility = Common && !install ? Visibility.Visible : Visibility.Collapsed;
        PageScroll.VerticalScrollBarVisibility = Common ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        PageScroll.VerticalScrollMode = Common ? ScrollMode.Auto : ScrollMode.Disabled;
        FieldsScroll.VerticalScrollBarVisibility = Common ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        FieldsScroll.VerticalScrollMode = Common ? ScrollMode.Disabled : ScrollMode.Auto;
        PageScroll.ChangeView(null, 0, null, true);

        if (Common)
        {
            var type = install ? typeof(InstallPage) : typeof(LaunchPage);
            if (StartFrame.Content?.GetType() != type) StartFrame.Navigate(type);
            StartFrame.BackStack.Clear();
            if (StartFrame.Content is LaunchPage launch)
            {
                if (section == "session") launch.FocusSession();
                else launch.FocusSetting(section);
            }
        }
        RefreshDraftStatus();
        if (install) return;
        ShowDirectory(!Common);
        if (Common) SearchBox.Text = "";
        EnsureWorkspace();
        if (_workspace == null || _scanning || _saving) return;
        var selected = Common ? MinecraftOptions : _selected ?? _workspace.Files.FirstOrDefault();
        if (selected != null) _ = OpenEntryAsync(selected, null);
        else ClearEditor();
    }

    private void ScrollToCommon()
    {
        _jumpToCommon = false;
        PageScroll.UpdateLayout();
        ConfigPane.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0 });
    }

    private void CommonClicked(object sender, RoutedEventArgs e) => ScrollToCommon();

    private void AllFieldsClicked(object sender, RoutedEventArgs e)
    {
        OpenSection("config");
        ShowDirectory(false);
    }

    private void PaneResized(object sender, SizeChangedEventArgs e) => ShowDirectory(_showDirectory);
    private void DirectoryBackClicked(object sender, RoutedEventArgs e) => ShowDirectory(true);

    private void ShowDirectory(bool preferList)
    {
        if (DirectoryPanel == null || EditorPanel == null) return;
        _showDirectory = preferList;
        var width = ConfigPane.ActualWidth;
        var compact = width < 740;
        var list = !Common && (!compact || preferList || _selected == null);
        var editor = !list || !compact;
        DirectoryPanel.Visibility = list ? Visibility.Visible : Visibility.Collapsed;
        EditorPanel.Visibility = editor ? Visibility.Visible : Visibility.Collapsed;
        DirectoryWidth.Width = new GridLength(list && editor ? Math.Clamp(width * .27, 204, 252) : 0);
        Grid.SetColumnSpan(DirectoryPanel, compact ? 2 : 1);
        ConfigPane.ColumnSpacing = list && editor ? 20 : 0;
        DirectoryBack.Visibility = compact && !Common ? Visibility.Visible : Visibility.Collapsed;
        var wrap = width - DirectoryWidth.Width.Value < 585;
        Grid.SetColumnSpan(FileHeading, wrap ? 2 : 1);
        Grid.SetColumn(EditorActions, wrap ? 0 : 1);
        Grid.SetColumnSpan(EditorActions, wrap ? 2 : 1);
        Grid.SetRow(EditorActions, wrap ? 1 : 0);
    }

    private void CopyFilePath(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        try
        {
            var data = new DataPackage();
            data.SetText(_selected.FullPath);
            Clipboard.SetContent(data);
            SaveStatus.Text = "已复制文件路径";
        }
        catch (Exception ex) { ShowAction(InfoBarSeverity.Error, ex.Message); }
    }

    private void OpenFileFolder(object sender, RoutedEventArgs e) => OpenDirectory(Path.GetDirectoryName(_selected?.FullPath));
    private void OpenBackupFolder(object sender, RoutedEventArgs e) => OpenDirectory(BackupDirectory);

    private void OpenDirectory(string? path)
    {
        if (!Directory.Exists(path)) { SaveStatus.Text = "目录尚未生成"; return; }
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { ShowAction(InfoBarSeverity.Error, ex.Message); }
    }
}
