using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SweetPotatoManager.Services;
using SweetPotatoManager.Services.Updates;
using static SweetPotatoManager.Services.Updates.UpdateItem;

namespace SweetPotatoManager.Views;

public sealed partial class ClientPage : Page
{
    internal PageSearch Search { get; } = new("搜索 Mod、版本或文件名", "搜索更新");
    private readonly ManagerContext _context = AppServices.RequireContext();
    private UpdateEngine? _engine;
    private UpdatePlan? _plan;
    private CancellationTokenSource? _cancel;
    private Func<Task>? _noticeAction, _retry;
    private string _error = "";
    private bool _batch, _loaded, _confirming;
    private bool Busy => _cancel != null;
    private bool Restoring => _plan is { IsRelease: false };
    private string Root => _context.State.ClientPath;
    private static string Short(string? hash) => string.IsNullOrEmpty(hash) ? "未知" : hash[..Math.Min(8, hash.Length)];
    private static Visibility Visible(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    public ClientPage()
    {
        InitializeComponent();
        Loaded += (_, _) => { _context.ManagerChanged += ShowManager; ShowManager(); };
        Unloaded += (_, _) => _context.ManagerChanged -= ShowManager;
        Search.Edited += FiltersEdited;
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        Loaded += async (_, _) =>
        {
            if (_loaded)
            {
                await ResumeAsync();
                return;
            }
            _loaded = true;
            if (!_context.State.Client.Exists)
            {
                Headline.Text = "尚未选择客户端";
                Message.Text = "请从安装页选择已有实例或安装整合包。";
                Enable(Tools, false);
                Enable(FilterBar, false);
                Search.Enabled = false;
                Subtitle.Text = "请先选择游戏实例";
                ActionBar.Visibility = Visibility.Collapsed;
                return;
            }
            _engine = new(Root, new RepositoryService());
            if (_incoming != null) await ResumeAsync();
            else await Scan(false);
        };
    }

    private static void Enable(Panel panel, bool enabled)
    {
        foreach (var child in panel.Children.OfType<Control>()) child.IsEnabled = enabled;
    }

    private void ShowMessage(string title, string message = "", string action = "", Func<Task>? onClick = null)
    {
        Notice.Visibility = Visible(title != "");
        Headline.Text = title;
        Headline.Visibility = Visible(title.Length != 0);
        Message.Text = message;
        Message.Visibility = Visible(message != "");
        ReadOverview.Visibility = ErrorDetails.Visibility = Visibility.Collapsed;
        _noticeAction = onClick;
        NoticeAction.Content = action;
        NoticeAction.Visibility = Visible(onClick != null);
    }

    private void ClearRetry()
    {
        _retry = null;
        if (_error == "") return;
        _error = "";
        ShowMessage("");
        if (_plan != null)
            foreach (var item in _plan.Items.Where(x => x.Status == "失败")) item.Status = "";
    }

    private void Failure(Exception ex, Func<Task>? retry, string action)
    {
        var reason = ex.Message;
        var stale = reason.Contains("重新检查") || reason.Contains("外部修改") || reason.Contains("未能撤回");
        var message = reason switch
        {
            _ when reason.Contains("未能撤回") => "有文件未能撤回，已保留备份。请先核对技术详情并重新检查。",
            _ when stale => "检查后本地文件有变动，请重新核对差异。",
            _ when reason.Contains("已撤回") => "写入未完成，本次变更已撤回。请关闭游戏后重试。",
            _ when reason.Contains("哈希") => "文件与发布清单不符，未应用变更。请重新下载。",
            _ when reason.Contains("空间不足") || (ex.HResult & 0xffff) == 112 => "磁盘空间不足，请释放空间后重试。",
            _ when ex is UnauthorizedAccessException || (ex.HResult & 0xffff) is 32 or 33 => "文件被占用或无法写入，请关闭游戏并检查目录权限。",
            _ when ex is HttpRequestException or OperationCanceledException || reason.Contains("下载失败") => "无法完成下载，请检查网络后重试。已校验的文件可复用。",
            _ => reason
        };
        _error = ex.ToString();
        _context.AddLog(_error);
        ShowMessage("操作未完成", message);
        ErrorDetails.Visibility = Visibility.Visible;
        _retry = stale && _plan != null ? RecheckAsync : retry;
        RetryButton.Content = stale && _plan != null ? "重新检查" : action;
        if (_plan == null) { Subtitle.Text = "可重试或查看操作日志"; Empty.Text = ""; }
    }

    private async Task Run(Func<Action<Transfer>, CancellationToken, Task> work,
        Func<Task>? retry = null, string retryLabel = "重试", UpdatePlan? execution = null)
    {
        if (_engine == null || Busy || _context.State.Busy) return;
        using var cancel = new CancellationTokenSource();
        _cancel = cancel;
        _context.State.Busy = true;
        ClearRetry();
        ShowMessage("");
        Enable(FilterBar, false);
        Enable(Tools, false);
        Chips.IsHitTestVisible = Search.Enabled = false;
        Rows.IsEnabled = BackButton.IsEnabled = ResetResults.IsEnabled = false;
        Activity.Start("正在准备…", cancel);
        Summarize();
        var running = execution?.Selected.ToList() ?? [];
        ActionBar.Visibility = Visible(running.Count > 0);
        HintText.Visibility = Visibility.Collapsed;
        Summary.Text = running.Count == 0 ? "" : $"本次执行 {running.Count} 项   ·   {UpdatePlan.Describe(running)}";
        var progress = new Progress<Transfer>(t =>
        {
            if (_cancel != cancel || running.FirstOrDefault()?.Status == "已完成") return;
            var matches = running.Where(x => t.File != "" && (t.Phase == "应用"
                ? x.After == t.File || x.Before == t.File : x.Desired?.SourcePath == t.File)).ToList();
            ActiveTransfer.Content = matches.FirstOrDefault();
            ActiveTransfer.Visibility = Visible(matches.Count > 0);
            Activity.Report(t, matches.Count == 0);
            Notice.Visibility = Visible(matches.Count > 0 || t.Phase == "下载");
            TransferText.Visibility = Visible(t.Phase == "下载");
            TransferText.Text = $"{SizeText(t.Bytes)} / {(t.Size is long n ? SizeText(n) : "大小待定")}   ·   {SizeText((long)t.Speed)}/s   ·   共收到 {SizeText(t.TotalBytes)}";
            foreach (var item in matches)
            {
                item.Status = t.Phase;
                item.Percent = t.Phase == "下载" && t.Size > 0 ? t.Bytes * 100d / t.Size.Value : 0;
            }
        });
        try
        {
            await work(((IProgress<Transfer>)progress).Report, cancel.Token);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            if (_plan == null) { Subtitle.Text = "检查已取消"; Empty.Text = ""; }
            foreach (var row in running) { row.Percent = 0; row.Status = ""; }
            ShowMessage("已取消", "保留已校验的文件，稍后可以继续。");
        }
        catch (Exception ex)
        {
            foreach (var item in running)
            {
                item.Percent = 0;
                item.Status = item.Status is "下载" or "校验" or "正在重试" or "应用" ? "失败" : "";
            }
            Failure(ex, retry, retryLabel);
        }
        finally
        {
            _cancel = null;
            _context.State.Busy = false;
            ActiveTransfer.Content = null;
            Activity.Finish();
            ActiveTransfer.Visibility = TransferText.Visibility = Visibility.Collapsed;
            Enable(FilterBar, true);
            Enable(Tools, true);
            Chips.IsHitTestVisible = true;
            BackButton.IsEnabled = Rows.IsEnabled = ResetResults.IsEnabled = true;
            Search.Enabled = ChooseButton.IsEnabled = FilterButton.IsEnabled = _plan != null;
            OverviewButton.IsEnabled = _plan?.IsRelease == true;
            RulesMenu.IsEnabled = _plan?.Mode == PlanMode.Update;
            RepairMenu.IsEnabled = HistoryMenu.IsEnabled = _returnTo == null;
            Summarize();
        }
    }

    private Task Scan(bool repair)
    {
        var previous = CaptureState();
        return Run(async (report, ct) =>
        {
            if (_plan == null) { Subtitle.Text = "正在检查可用更新"; Empty.Text = "正在核对文件…"; }
            var plan = await Task.Run(() => _engine!.CheckAsync(repair, report, ct), ct);
            if (repair) _returnTo = previous;
            var keep = !repair && _plan?.Mode == PlanMode.Update && _plan.Target == plan.Target;
            if (keep) plan.CarryChoices(_plan!);
            Display(plan, keep ? previous : null);
        }, () => Scan(repair), "重试检查");
    }

    private Task RecheckAsync() => _returnTo == null ? Scan(false) : Run(async (report, ct) =>
    {
        var state = CaptureState();
        Display(await Task.Run(() => _engine!.Refresh(state.Plan!, report, ct), ct), state);
    }, RecheckAsync, "重新检查");

    private void Display(UpdatePlan plan, PageState? saved = null)
    {
        if (_plan != null) foreach (var row in _plan.Items) row.PropertyChanged -= OnChoiceChanged;
        _plan = plan;
        foreach (var item in plan.Items) item.PropertyChanged += OnChoiceChanged;
        _expansion.Clear();
        _filteredExpansion.Clear();
        if (saved != null)
        {
            foreach (var (name, open) in saved.Groups) _expansion[name] = open;
            foreach (var (name, open) in saved.Filtered) _filteredExpansion[name] = open;
        }
        _beforeSelected = saved?.BeforeSelected;
        _beforeSelectedView = saved?.BeforeView;
        _unfiltered = saved?.Unfiltered;
        SetFilters(saved?.Filters ?? new(plan.Mode == PlanMode.Update ? Search.Text : "", 0, 0, 0));
        _filtering = saved != null && (Search.Text.Length > 0 || FileFilter.SelectedIndex + ActionFilter.SelectedIndex + StateFilter.SelectedIndex > 0);
        PageTitle.Text = plan.Mode switch
        {
            PlanMode.Config or PlanMode.History => "恢复预览",
            PlanMode.Repair => "文件完整性检查",
            _ => "更新和下载"
        };
        Search.SetHint(Restoring ? "搜索恢复项目或文件名" : "搜索 Mod、版本或文件名", Restoring ? "搜索恢复项目" : "搜索更新");
        BackButton.Visibility = Visible(_returnTo != null);
        CheckButton.Visibility = Visible(_returnTo == null);
        if (Restoring) ShowMessage("仅预览，尚未修改文件", plan.Note);
        else if (plan.Mode == PlanMode.Repair) ShowMessage("已检查全部受管文件", plan.Note);
        else if (plan.NewRelease && plan.Overview.Count != 0)
        {
            ShowMessage("本次更新", plan.Overview[0].Title);
            ReadOverview.Visibility = Visibility.Visible;
        }
        else ShowMessage("");
        FilterRows(saved?.Position);
        _context.AddLog($"{PageTitle.Text} · {plan.Target} · 可选 {plan.Items.Count(x => x.Selectable)} 项");
        if (plan.IsRelease)
            _context.PublishClientStatus(Root, plan.Baseline.Applied, plan.Target, plan.Items.Count(x => x.Selectable));
    }

    private void OnChoiceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (_batch || args.PropertyName != nameof(UpdateItem.Selected)) return;
        ClearRetry();
        if (StateFilter.SelectedIndex is 1 or 2) DispatcherQueue.TryEnqueue(() => FilterRows(Position()));
        else Summarize();
    }

    private static string DownloadSummary(IEnumerable<UpdateItem> rows)
    {
        var downloads = rows.Where(x => x.NeedsBytes).Select(x => x.Desired!).DistinctBy(x => x.Blob).ToArray();
        if (downloads.Length == 0) return "无需下载";
        var known = SizeText(downloads.Sum(x => x.Size ?? 0));
        var unknown = downloads.Count(x => x.Size == null);
        return "下载 " + (unknown == 0 ? known : known == "0 B" ? $"{unknown} 项大小待定" : $"{known} + {unknown} 项待定");
    }

    private void Summarize()
    {
        var chosen = _plan?.Selected.ToArray() ?? [];
        var issue = _plan?.ValidateSelection();
        var count = chosen.Length;
        var visible = VisibleChoices.ToList();
        var marked = visible.Count(x => x.Selected);
        SelectResults.IsEnabled = !Busy && visible.Count != 0;
        SelectResults.Content = _filtering ? "全选当前结果" : "全选";
        SelectResults.IsChecked = marked == 0 ? false : marked == visible.Count ? true : null;
        ToolTipService.SetToolTip(SelectResults, $"当前结果已选 {marked} / {visible.Count} 项，含折叠组，保留筛选外的选择");
        var filtered = chosen.Except(visible).Count();
        var collapsed = _sections.Where(s => !s.Expanded).Sum(s => s.Items.Count(x => x.CanCheck && x.Selected));
        var hints = new List<string>();
        if (filtered > 0) hints.Add($"{filtered} 项在筛选外");
        if (collapsed > 0) hints.Add($"{collapsed} 项已折叠");
        if (count > 0 && issue != null) hints.Add(issue);
        if (_plan?.Risk().Length > 0) hints.Add("可能重复加载，请核对旧版");
        if (Restoring && count > 0)
        {
            hints.Add(UpdatePlan.Describe(chosen));
            var overwrite = chosen.Count(x => x.Kind == Change.Restore && x.Local != null && x.Local.Blob != x.Desired?.Blob);
            if (overwrite != 0) hints.Add($"将覆盖 {overwrite} 个现有文件");
        }
        Summary.Text = _plan == null ? "" : count == 0 ? "未选择变更" : $"已选 {count} 项   ·   {DownloadSummary(chosen)}";
        HintText.Text = string.Join("  ·  ", hints);
        HintText.Visibility = Visible(hints.Count != 0);
        foreach (var group in _sections) group.RefreshBatch();
        ViewChosen.Content = _beforeSelected == null ? "查看已选" : "返回筛选";
        ViewChosen.Visibility = Visible(!Busy && (count > 0 || _beforeSelected != null));
        ApplyButton.Content = (Restoring ? "恢复全部已选" : "应用全部已选") + $" ({count})";
        ApplyButton.IsEnabled = !Busy && count > 0 && issue == null;
        ApplyButton.Visibility = Visible(!Busy && _retry == null && count > 0);
        RetryButton.Visibility = Visible(!Busy && _retry != null);
        ActionBar.Visibility = Visible(Busy ? Summary.Text.Length != 0 : count != 0 || _retry != null || _beforeSelected != null);
        CheckButton.Style = (Style)Application.Current.Resources[count == 0 && _retry == null && !Busy ? "AccentButtonStyle" : "DefaultButtonStyle"];
        CheckButton.Content = _plan == null ? "检查更新" : "重新检查";
    }

    private async void ApplyClicked(object sender, RoutedEventArgs e)
    {
        if (_plan != null) await ConfirmAsync(_plan.Selected, "跨组 · 全部已选", ApplyButton);
    }

    private async void SingleClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: UpdateItem row } button && row.CanCheck)
            await ConfirmAsync([row], "仅此一项", button);
    }

    private async Task ConfirmAsync(IEnumerable<UpdateItem> rows, string scope, Control origin)
    {
        if (_plan is not { } plan || Busy || _confirming) return;
        var execution = plan.ForSelection(rows);
        if (execution.ValidateSelection() is { } issue)
        {
            await UiHelpers.ShowAsync(XamlRoot, "请核对所选变更", issue);
            return;
        }
        if (_context.SessionActive)
        {
            await UiHelpers.ShowAsync(XamlRoot, "游戏正在运行", "请先退出游戏再应用变更。");
            return;
        }
        var saved = CaptureState(origin);
        _confirming = true;
        try
        {
            if (await Confirmation(execution, scope).ShowAsync() != ContentDialogResult.Primary) return;
        }
        finally { _confirming = false; }
        await ExecuteAsync(execution, saved, scope);
    }

    private Task ExecuteAsync(UpdatePlan execution, PageState saved, string scope)
    {
        var chosen = execution.Selected.ToArray();
        return Run(async (report, ct) =>
        {
            foreach (var row in chosen) { row.Percent = 0; row.Status = "等待"; }
            var backup = await Task.Run(() => _engine!.ApplyAsync(execution, report, ct), ct);
            Activity.LockCancellation();
            ActiveTransfer.Visibility = TransferText.Visibility = Visibility.Collapsed;
            foreach (var row in chosen) row.Status = "已完成";
            var title = (backup.Outcome ?? (Restoring ? "已恢复" : "已应用")) + $" · {chosen.Length} 项 · {UpdatePlan.Describe(chosen)}";
            _context.AddLog(Restoring ? title : title + " · " + execution.Target);
            NotificationService.UpdateCompleted("整合包", title);
            ShowMessage(title, "正在核对剩余变更…");
            // A completed transaction must never be offered for download or execution again when refresh fails.
            if (_returnTo != null) _returnDirty = true;
            await RefreshAppliedAsync(saved, title, backup);
        }, () => ConfirmAsync(chosen, scope.StartsWith("重试") ? scope : "重试 · " + scope, RetryButton),
            $"重试 {chosen.Length} 项", execution);
    }

    private bool _returnDirty;
    private async Task RefreshAppliedAsync(PageState saved, string title, HistoryEntry backup)
    {
        try
        {
            var fresh = await Task.Run(() => _engine!.Refresh(saved.Plan!, _ => { }, CancellationToken.None));
            Display(fresh, saved);
            var pending = fresh.Items.Count(x => x.CanCheck);
            ShowMessage(title, $"剩余 {pending} 项可选，已保存恢复点。", "预览撤销本次变更",
                () => PreviewAsync(backup, NoticeAction));
        }
        catch (Exception ex)
        {
            _plan = null;
            ResetResults.Visibility = Visibility.Collapsed;
            Rows.ItemsSource = null;
            _sections.Clear();
            Failure(ex, null, "重试核对");
            Headline.Text = title + "，剩余项核对失败";
            Message.Text = "变更已保存。重试只会核对剩余项目。";
            _retry = () => Run((_, _) => RefreshAppliedAsync(saved, title, backup));
            RetryButton.Content = "重试核对";
        }
    }

    private async void RepairClicked(object sender, RoutedEventArgs e)
    {
        if (await UiHelpers.ConfirmAsync(XamlRoot, "检查文件完整性",
            "将校验全部受管文件，可能耗时较长。随后可选择恢复项目。不会自动覆盖配置、存档或个人 Mod。", "开始校验"))
            await Scan(true);
    }

    private async void LogClicked(object sender, RoutedEventArgs e) =>
        await UiHelpers.ShowAsync(XamlRoot, "操作日志", string.Join("\n", _context.State.Logs.TakeLast(30)));
    private async void ErrorClicked(object sender, RoutedEventArgs e) => await UiHelpers.ShowAsync(XamlRoot, "技术详情", _error);
    private async void CheckClicked(object sender, RoutedEventArgs e) => await Scan(false);
    private async void RetryClicked(object sender, RoutedEventArgs e) { if (_retry != null) await _retry(); }
    private async void NoticeClicked(object sender, RoutedEventArgs e) { if (_noticeAction != null) await _noticeAction(); }
}
