using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SweetPotatoManager.Services;
using Windows.ApplicationModel.DataTransfer;

namespace SweetPotatoManager.Views;

public sealed partial class LaunchPage
{
    private int _lastLogVersion = -1;
    private string[]? _pausedLines;
    private DateTimeOffset? _displayedStart;

    internal void FocusSession() => DispatcherQueue.TryEnqueue(() =>
    {
        SessionExpander.IsExpanded = true;
        LogSearch.StartBringIntoView();
        LogSearch.Focus(FocusState.Programmatic);
    });

    private void LogFilterChanged(object sender, TextChangedEventArgs e) => RefreshLaunchLog(true);
    private void LogLevelChanged(object sender, SelectionChangedEventArgs e) => RefreshLaunchLog(true);

    private void PauseLogClicked(object sender, RoutedEventArgs e)
    {
        _pausedLines = LogPaused.IsChecked == true ? _context.SessionLogSnapshot(true) : null;
        RefreshLaunchLog(true);
    }

    private void RefreshLaunchLog(bool force = false)
    {
        if (!IsLoaded || !SessionExpander.IsExpanded || LogBox == null || AppServices.MainWindow is not MainWindow { IsWindowActive: true }) return;
        if (_displayedStart != _context.GameStartedAt)
        {
            _displayedStart = _context.GameStartedAt;
            _pausedLines = null;
            LogPaused.IsChecked = false;
        }
        var version = _context.SessionLogVersion;
        if (!force && (_pausedLines != null || _lastLogVersion == version)) return;
        _lastLogVersion = version;
        var query = LogSearch.Text.Trim();
        var level = LogLevel.SelectedIndex;
        bool Match(string line)
        {
            bool Has(string value) => line.Contains(value, StringComparison.OrdinalIgnoreCase);
            if (!Has(query)) return false;
            return level <= 0 || Has("error") || Has("fatal") || Has("exception") || Has("失败") ||
                Has("异常") || (level == 1 && (Has("warn") || Has("提醒") || Has("警告")));
        }
        var lines = _pausedLines ?? _context.SessionLogSnapshot(true);
        LogBox.Text = string.Join(Environment.NewLine, lines.Where(Match));
        LogBox.SelectionStart = LogBox.Text.Length;
    }

    private void CopySessionClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var data = new DataPackage();
            data.SetText(_context.SessionSummary);
            Clipboard.SetContent(data);
            LaunchInfo.Severity = InfoBarSeverity.Success;
            LaunchInfo.Message = "已复制阶段、耗时和运行结果。";
            LaunchInfo.IsOpen = true;
        }
        catch (Exception ex) { RuntimeError("复制失败：" + ex.Message); }
    }

    private void OpenLogsClicked(object sender, RoutedEventArgs e)
    {
        if (_version == null) { RuntimeError("请先选择客户端。"); return; }
        var path = Path.Combine(_version.Directory, "logs");
        if (!Directory.Exists(path)) { RuntimeError("当前实例尚未生成日志。"); return; }
        try { Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { path }, UseShellExecute = false }); }
        catch (Exception ex) { RuntimeError("无法打开日志目录：" + ex.Message); }
    }

    private void SessionHistoryClicked(object sender, RoutedEventArgs e) => AppServices.Navigate("history");
}
