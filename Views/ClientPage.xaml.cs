using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SweetPotatoManager.Services;
using SweetPotatoManager.Services.Updates;
using static SweetPotatoManager.Services.Updates.UpdateItem;

namespace SweetPotatoManager.Views;

public sealed partial class ClientPage : Page
{
    private readonly ManagerContext _context = AppServices.RequireContext();
    private UpdateEngine? _engine;
    private UpdatePlan? _plan;
    private UpdatePlan? _displayed;
    private CancellationTokenSource? _cancel;
    private bool _batch;
    private bool _loaded;
    private bool Busy => _cancel != null;
    private string Root => _context.State.ClientPath;
    private static string Short(string? hash) => string.IsNullOrEmpty(hash) ? "未知" : hash[..Math.Min(8, hash.Length)];

    public ClientPage()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            if (_loaded) return;
            _loaded = true;
            if (!_context.State.Client.Exists)
            {
                Headline.Text = "尚未选择客户端";
                Message.Text = "请从安装页选择已有实例或安装整合包。";
                Enable(Tools, false);
                Enable(FilterBar, false);
                Search.IsEnabled = false;
                HistoryButton.IsEnabled = false;
                Subtitle.Text = "请先选择游戏实例";
                return;
            }
            _engine = new(Root, new RepositoryService());
            await Scan(false);
        };
    }

    private static void Enable(Panel panel, bool enabled)
    {
        foreach (var child in panel.Children.OfType<Control>()) child.IsEnabled = enabled;
    }

    private async Task Run(Func<Action<Transfer>, CancellationToken, Task> work)
    {
        if (_engine == null || Busy || _context.State.Busy) return;
        using var cancel = new CancellationTokenSource();
        _cancel = cancel;
        _context.State.Busy = true;
        Notice.Visibility = Visibility.Visible;
        ReadOverview.Visibility = Visibility.Collapsed;
        Search.IsEnabled = false;
        Enable(FilterBar, false);
        Enable(Tools, false);
        Rows.IsEnabled = false;
        ApplyButton.IsEnabled = false;
        CancelButton.IsEnabled = true;
        CancelButton.Visibility = Bar.Visibility = Visibility.Visible;
        Bar.IsIndeterminate = true;
        var progress = new Progress<Transfer>(t =>
        {
            if (_cancel != cancel) return;
            Headline.Text = t.Count > 0 ? $"{t.Phase}  ·  {t.Index} / {t.Count}" : t.Phase;
            Bar.IsIndeterminate = t.Count == 0;
            Bar.Value = t.Percent;
            if (t.Phase == "应用") CancelButton.IsEnabled = false;
            Message.Text = t.File;
            TransferText.Visibility = t.Phase == "下载" ? Visibility.Visible : Visibility.Collapsed;
            TransferText.Text = $"{SizeText(t.Bytes)} / {(t.Size is long n ? SizeText(n) : "大小待定")}   ·   {SizeText((long)t.Speed)}/s   ·   共收到 {SizeText(t.TotalBytes)}";
            if (_plan != null && t.File != "")
            {
                foreach (var item in _plan.Selected.Where(x =>
                    t.Phase == "应用" ? x.After == t.File || x.Before == t.File : x.Desired?.SourcePath == t.File))
                {
                    item.Status = t.Phase;
                    item.Percent = t.Phase == "下载" && t.Size > 0 ? t.Bytes * 100d / t.Size.Value : 0;
                }
            }
        });
        try
        {
            await work(((IProgress<Transfer>)progress).Report, cancel.Token);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            Headline.Text = "已取消";
            if (_plan == null) Subtitle.Text = "检查已取消";
            if (_plan != null) foreach (var row in _plan.Selected) { row.Percent = 0; row.Status = ""; }
            if (_plan == null) Empty.Text = "检查已取消";
            Message.Text = "保留已校验的文件，稍后可以继续。";
        }
        catch (Exception ex)
        {
            Headline.Text = "操作未完成";
            if (_plan == null) Subtitle.Text = "请重试或查看运行日志";
            if (_plan == null) Empty.Text = "请重新检查更新，或打开历史与恢复";
            Message.Text = ex.Message;
            _context.AddLog(ex.ToString());
            if (_plan != null)
                foreach (var item in _plan.Selected.Where(x => x.Status is "下载" or "正在重试" or "校验"))
                    item.Status = "失败";
        }
        finally
        {
            _cancel = null;
            _context.State.Busy = false;
            CancelButton.Visibility = Bar.Visibility = TransferText.Visibility = Visibility.Collapsed;
            Enable(FilterBar, true);
            Search.IsEnabled = _plan != null;
            Enable(Tools, true);
            OverviewButton.IsEnabled = _displayed?.IsRelease == true;
            Rows.IsEnabled = true;
            Summarize();
        }
    }

    private Task Scan(bool repair) => Run(async (report, ct) =>
    {
        _displayed = _plan = null;
        OverviewButton.IsEnabled = false;
        Rows.ItemsSource = null;
        _sections.Clear();
        Subtitle.Text = repair ? "正在校验全部受管文件" : "正在检查可用更新";
        Empty.Text = "正在核对文件…";
        Summary.Text = "";
        HintText.Visibility = Visibility.Collapsed;
        Headline.Text = "读取上游清单";
        Message.Text = Root;
        var plan = await Task.Run(() => _engine!.CheckAsync(repair, report, ct), ct);
        Display(plan);
    });

    private void Display(UpdatePlan plan)
    {
        _displayed = _plan = plan;
        _expansion.Clear();
        Search.Text = "";
        Filter.SelectedIndex = 0;
        PageTitle.Text = plan.Mode switch
        {
            PlanMode.Config => "配置与文件恢复",
            PlanMode.History => "历史与恢复",
            PlanMode.Repair => "全量校验与恢复",
            _ => "更新和下载"
        };
        Headline.Text = "本次更新概览";
        Message.Text = plan.Overview.FirstOrDefault()?.Title ?? "";
        Notice.Visibility = ReadOverview.Visibility = plan.NewRelease && plan.Overview.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        OverviewButton.IsEnabled = plan.IsRelease;
        foreach (var item in plan.Items)
            item.PropertyChanged += (_, args) =>
            {
                if (_batch || args.PropertyName != nameof(UpdateItem.Selected)) return;
                Summarize();
            };
        ApplyButton.Content = plan.IsRelease ? "应用所选变更" : "恢复所选内容";
        FilterRows();
        _context.AddLog($"{PageTitle.Text} · {plan.Target} · 可选 {plan.Items.Count(x => x.Selectable)} 项");
        if (plan.IsRelease)
            _context.PublishClientStatus(Root, plan.Baseline.Applied, plan.Target, plan.Items.Count(x => x.Selectable));
    }

    private void FilterRows()
    {
        if (_plan == null) return;
        var filtering = Search.Text.Length != 0 || Filter.SelectedIndex > 0;
        if (_filtering || filtering) _expansion.Clear();
        _filtering = filtering;
        var list = _plan.Items.Where(x =>
            (x.Title.Contains(Search.Text, StringComparison.OrdinalIgnoreCase) ||
             x.VersionText.Contains(Search.Text, StringComparison.OrdinalIgnoreCase) ||
             x.Name.Contains(Search.Text, StringComparison.OrdinalIgnoreCase) ||
             x.Description.Contains(Search.Text, StringComparison.OrdinalIgnoreCase)) &&
            (Filter.SelectedIndex switch
            {
                1 => Planner.Mod(x.Name),
                2 => !Planner.Mod(x.Name),
                3 => x.Review || !x.Selectable,
                4 => x.Personal,
                5 => x.Kind == Change.Add,
                6 => x.Kind == Change.Disable,
                _ => true
            })).ToList();
        ShowGroups(list);
        Empty.Text = list.Count > 0 ? "" : _plan.Items.Count == 0 ? "未发现差异" : "当前筛选下没有项目";
        if (_filtering) Subtitle.Text = $"筛选结果 {list.Count} / {_plan.Items.Count}    ·    {Filter.SelectedItem}";
        else Subtitle.Text = _plan.Items.Count == 0 ? "没有需要处理的变更" :
            _plan.Mode == PlanMode.Update && !_plan.NewRelease ? $"没有新提交，可查看 {_plan.Items.Count} 项本地差异。" :
            $"发现 {_plan.Items.Count} 项变更，可单独操作或勾选后应用。";
        Summarize();
    }

    private void Summarize()
    {
        if (_plan == null) { ApplyButton.IsEnabled = false; return; }
        var selected = _plan.Selected.ToArray();
        var downloads = selected.Where(x => x.NeedsBytes).Select(x => x.Desired!).DistinctBy(x => x.Blob).ToArray();
        var known = SizeText(downloads.Sum(x => x.Size ?? 0));
        var unknown = downloads.Count(x => x.Size == null);
        var amount = unknown == 0 ? known : known == "0 B" ? $"{unknown} 项大小待定" : $"{known} + {unknown} 项待定";
        var issue = _plan.ValidateSelection();
        Summary.Text = selected.Length == 0 ? "未选择变更" : $"已选择 {selected.Length} 项   ·   下载 {amount}";
        var risk = _plan.Risk();
        HintText.Text = issue ?? (risk.Length > 0 ? "可能重复加载，请核对相似的旧版。" : "");
        HintText.Visibility = selected.Length > 0 && HintText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var group in _sections) group.RefreshBatch();
        ApplyButton.IsEnabled = !Busy && issue == null;
    }

    private async void ApplyClicked(object sender, RoutedEventArgs e) => await ApplySelectionAsync();

    private async void SingleClicked(object sender, RoutedEventArgs e)
    {
        if (Busy || _plan is not { } plan || sender is not Button { DataContext: UpdateItem row } || !row.CanCheck) return;
        await ApplySubsetAsync([row]);
    }

    private async Task ApplySubsetAsync(HashSet<UpdateItem> subset)
    {
        if (Busy || _plan is not { } plan || subset.Count == 0) return;
        var previous = plan.Selected.ToHashSet();
        try
        {
            _batch = true;
            foreach (var item in plan.Items) item.Selected = subset.Contains(item);
            _batch = false;
            Summarize();
            if (plan.ValidateSelection() is { } message)
            {
                await UiHelpers.ShowAsync(XamlRoot, "请核对所选变更", message);
                return;
            }
            await ApplySelectionAsync();
        }
        finally
        {
            _batch = true;
            if (_plan == plan)
                foreach (var item in plan.Items) item.Selected = previous.Contains(item);
            _batch = false;
            Summarize();
        }
    }

    private async Task ApplySelectionAsync()
    {
        if (_plan is not { } plan || Busy || plan.ValidateSelection() != null) return;
        if (_context.StartingGame || _context.Game is { HasExited: false })
        {
            await UiHelpers.ShowAsync(XamlRoot, "游戏正在运行", "请先退出游戏再应用变更。");
            return;
        }
        var chosen = plan.Selected.ToList();
        var actions = UpdatePlan.Describe(chosen);
        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = chosen.Count == 1 ? $"确认{chosen[0].Action}" : "确认批量应用",
            PrimaryButtonText = "确认应用",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            Content = new ScrollViewer
            {
                MaxHeight = 380,
                Content = new TextBlock
                {
                    Text = Summary.Text + $"   ·   备份 {SizeText(chosen.Sum(x => x.Local?.Size ?? 0))}" +
                        Environment.NewLine + plan.Confirmation(),
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                }
            }
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        await Run(async (report, ct) =>
        {
            foreach (var row in chosen) { row.Percent = 0; row.Status = "等待"; }
            await Task.Run(() => _engine!.ApplyAsync(plan, report, ct), ct);
            var pending = plan.Items.Count(x => !x.Selected && x.Selectable);
            var applied = plan.Mode == PlanMode.Config ? plan.Baseline.Applied : plan.Target;
            _context.PublishClientStatus(Root, applied, plan.IsRelease ? plan.Target : "", plan.IsRelease ? pending : 0);
            foreach (var row in chosen) row.Status = "已完成";
            Headline.Text = $"已应用 {chosen.Count} 项 · {actions}";
            Message.Text = $"保留 {pending} 个未选项目。重新检查可继续处理，历史与恢复可撤回变更。";
            _context.AddLog(Headline.Text + " · " + plan.Target);
            NotificationService.UpdateCompleted("整合包", Headline.Text);
            Subtitle.Text = "上次应用 " + Short(applied);
            _plan = null;
            ShowGroups(chosen);
            Empty.Text = "";
            Summary.Text = "已保存恢复点";
            HintText.Visibility = Visibility.Collapsed;
        });
    }

    private async void DetailsClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: UpdateItem item } || Busy) return;
        var panel = DetailPanel(item);
        var remember = item.Selectable && _plan?.Mode == PlanMode.Update;
        var rule = new ComboBox { Header = "记住选择", ItemsSource = new[] { "不忽略", "忽略此次发布", "持续忽略此操作" },
            SelectedIndex = item.Ignore == "" ? 0 : item.Ignore == "*" ? 2 : 1 };
        if (remember) panel.Children.Add(rule);
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = item.Title, CloseButtonText = "关闭",
            PrimaryButtonText = remember ? "保存选择" : "", Content = new ScrollViewer { Content = panel, MaxHeight = 460 } };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || _plan == null) return;
        await RememberAsync(item, rule.SelectedIndex switch { 1 => _plan.Target, 2 => "*", _ => "" });
    }

    private async void BackupClicked(object sender, RoutedEventArgs e)
    {
        var panel = new StackPanel();
        var options = new CheckBox { Content = "游戏选项与按键  ·  options.txt", IsChecked = true };
        var configs = new CheckBox { Content = "Mod 配置  ·  config/", IsChecked = true };
        var shaders = new CheckBox { Content = "光影设置  ·  shaderpacks/*.txt", IsChecked = true };
        panel.Children.Add(options);
        panel.Children.Add(configs);
        panel.Children.Add(shaders);
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "备份玩家配置", Content = panel,
            PrimaryButtonText = "在本机备份", CloseButtonText = "取消" };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var selection = (options.IsChecked == true, configs.IsChecked == true, shaders.IsChecked == true);
        await Run(async (report, ct) =>
        {
            var count = await Task.Run(() => _engine!.Backup(selection.Item1, selection.Item2, selection.Item3, report, ct), ct);
            Headline.Text = $"已备份 {count} 个配置文件";
            Message.Text = "打开历史与恢复可逐个还原。";
        });
    }

    private async void HistoryClicked(object sender, RoutedEventArgs e)
    {
        await Run(async (report, ct) =>
        {
            var history = await Task.Run(() => _engine!.History(), ct);
            if (history.Count == 0) { Headline.Text = "暂无历史记录"; Message.Text = ""; return; }
            var list = new ListView { ItemsSource = history, MaxHeight = 360, SelectedIndex = 0 };
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "历史与恢复", Content = list,
                PrimaryButtonText = "预览恢复", CloseButtonText = "取消" };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || list.SelectedItem is not HistoryEntry item)
            {
                Notice.Visibility = ReadOverview.Visibility = _displayed is { NewRelease: true, Overview.Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
                return;
            }
            var plan = await Task.Run(() => _engine!.PreviewHistory(item, report, ct), ct);
            Display(plan);
        });
    }

    private void SelectClicked(object sender, RoutedEventArgs e)
    {
        if (_plan == null) return;
        _batch = true;
        foreach (var row in VisibleChoices.Where(x => x.Default)) row.Selected = true;
        _batch = false;
        Summarize();
    }

    private void ClearClicked(object sender, RoutedEventArgs e)
    {
        if (_plan == null) return;
        _batch = true;
        foreach (var row in _plan.Items) row.Selected = false;
        _batch = false;
        Summarize();
    }

    private async void RepairClicked(object sender, RoutedEventArgs e)
    {
        if (await UiHelpers.ConfirmAsync(XamlRoot, "全量校验与恢复",
            "将校验全部受管文件，可能耗时较长。随后可选择恢复项目。不会自动覆盖配置、存档或个人 Mod。", "开始校验"))
            await Scan(true);
    }

    private async void LogClicked(object sender, RoutedEventArgs e) =>
        await UiHelpers.ShowAsync(XamlRoot, "运行日志", string.Join("\n", _context.State.Logs.TakeLast(30)));
    private async void CheckClicked(object sender, RoutedEventArgs e) => await Scan(false);
    private void CancelClicked(object sender, RoutedEventArgs e) => _cancel?.Cancel();
    private void SearchChanged(object sender, TextChangedEventArgs e) => FilterRows();
    private void FilterChanged(object sender, SelectionChangedEventArgs e) => FilterRows();
}
