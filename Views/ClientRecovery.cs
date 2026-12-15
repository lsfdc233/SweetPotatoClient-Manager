using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SweetPotatoManager.Services.Updates;

namespace SweetPotatoManager.Views;

public sealed partial class ClientPage
{
    private HistoryEntry? _incoming;
    private bool _fromHistory;

    protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _incoming = e.Parameter as HistoryEntry;
    }

    private async Task ResumeAsync()
    {
        if (_incoming is { } entry)
        {
            _incoming = null;
            _fromHistory = true;
            _returnTo ??= CaptureState();
            if (_plan != null) foreach (var row in _plan.Items) row.PropertyChanged -= OnChoiceChanged;
            _plan = null;
            Rows.ItemsSource = null;
            _sections.Clear();
            PageTitle.Text = "恢复预览";
            Subtitle.Text = "正在核对本地文件…";
            Empty.Text = "";
            HistoryButton.Visibility = CheckButton.Visibility = Visibility.Collapsed;
            BackButton.Content = "← 返回历史与恢复";
            BackButton.Visibility = Visibility.Visible;
            await PreviewAsync(entry, null);
        }
        else if (_fromHistory)
        {
            _fromHistory = false;
            BackButton.Content = "← 返回更新和下载";
            if (_returnTo != null) await ReturnToUpdatesAsync();
            else if (_plan == null) await Scan(false);
        }
    }

    private void HistoryClicked(object sender, RoutedEventArgs e)
    {
        if (_returnTo == null && !Busy) AppServices.Navigate("history");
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

    private async void BackClicked(object sender, RoutedEventArgs e)
    {
        if (_fromHistory) AppServices.Navigate("history");
        else await ReturnToUpdatesAsync();
    }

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
