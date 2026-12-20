using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using SweetPotatoManager.Services;
using SweetPotatoManager.Services.Modpacks;
using SweetPotatoManager.Services.Updates;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace SweetPotatoManager.Views;

/// <summary>
/// 整合包导入窗口页面：选择 .mrpack / CurseForge ZIP → 统一清单摘要 → 本地差异预览（独立勾选）→ 确认 → 复用 UpdateStore 事务应用。
/// 页面只做展示与交互；解析、校验、缓存与事务都在 Services/Modpacks 中。
/// </summary>
public sealed partial class ModpackImportPage : Page
{
    private readonly ManagerContext _context = AppServices.RequireContext();
    private string _directory = "";
    private string _archivePath = "";
    private ModpackImportEngine? _engine;
    private ModpackImportSession? _session;
    private CancellationTokenSource? _cancel;
    private bool _busy;
    private bool _rendering;

    public ModpackImportPage()
    {
        InitializeComponent();
        Unloaded += (_, _) => _cancel?.Cancel();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _directory = (e.Parameter as string ?? "").Trim();
        InstanceText.Text = "实例目录：" + (_directory.Length == 0 ? "未找到" : _directory);
        if (_directory.Length == 0) return;
        try
        {
            _engine = new ModpackImportEngine(_directory);
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "无法打开实例：" + ex.Message);
        }
    }

    private async void PickClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _engine == null) return;
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Downloads };
            picker.FileTypeFilter.Add(".mrpack");
            picker.FileTypeFilter.Add(".zip");
            var handle = ModpackImportWindow.ActiveHandle;
            if (handle == 0) throw new InvalidOperationException("找不到导入窗口");
            InitializeWithWindow.Initialize(picker, handle);
            var file = await picker.PickSingleFileAsync();
            if (file == null) return;
            if (file.Path.StartsWith(@"\\", StringComparison.Ordinal) || !File.Exists(file.Path))
            {
                ShowNotice(InfoBarSeverity.Error, "请选择本机磁盘上的整合包文件。");
                return;
            }
            await LoadAsync(file.Path);
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "选择文件失败：" + ex.Message);
        }
    }

    private async void ReloadClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _engine == null || _archivePath.Length == 0) return;
        await LoadAsync(_archivePath);
    }

    private void CancelClicked(object sender, RoutedEventArgs e)
    {
        if (!_busy) return;
        _cancel?.Cancel();
        ProgressText.Text = "正在取消…";
    }

    private void CloseClicked(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            _cancel?.Cancel();
            ProgressText.Text = "正在取消… 当前步骤结束前不会关闭窗口。";
            return;
        }
        ModpackImportWindow.CloseCurrent();
    }

    private async Task LoadAsync(string path)
    {
        if (_engine == null || _busy) return;
        _archivePath = path;
        FileText.Text = Path.GetFileName(path);
        Notice.IsOpen = false;
        WarnBar.IsOpen = false;
        var ct = BeginWork("正在解析整合包并生成统一清单…");
        try
        {
            var session = await _engine.PrepareAsync(path, Report, ct);
            _session = session;
            Render();
            ShowNotice(InfoBarSeverity.Success, "已生成统一清单与差异预览，确认勾选后再应用。");
            _context.AddLog($"整合包预览：{session.Manifest.Name} {session.Manifest.Version}（{session.Manifest.FormatLabel}），" +
                            $"{session.Manifest.Files.Count} 个条目，{session.Plan.Plan.Items.Count} 项待选，{session.Manifest.Pending.Count} 项待解析");
            ProgressText.Text = "预览已生成。确认勾选后点击「应用所选…」。";
        }
        catch (OperationCanceledException)
        {
            ProgressText.Text = "已取消解析。";
        }
        catch (Exception ex)
        {
            _session = null;
            RenderEmpty();
            ShowNotice(InfoBarSeverity.Error, "无法解析整合包：" + ex.Message);
            _context.AddLog("解析整合包失败：" + ex.Message);
            ProgressText.Text = "解析失败，实例未被修改。";
        }
        finally
        {
            EndWork();
        }
    }

    private void SelectAllClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _session == null) return;
        foreach (var row in _session.Plan.Rows) row.Item.Selected = row.Item.CanCheck;
        Render();
    }

    private void ClearClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _session == null) return;
        foreach (var row in _session.Plan.Rows) row.Item.Selected = false;
        Render();
    }

    private void DefaultClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _session == null) return;
        _session.Plan.Plan.ResetChoices();
        Render();
    }

    private void RowChecked(object sender, RoutedEventArgs e)
    {
        if (_rendering) return;
        if (sender is CheckBox { Tag: ModpackRow row } box)
        {
            row.Item.Selected = box.IsChecked == true;
            RefreshSummary();
        }
    }

    private void OpenUrlClicked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string url || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)) return;
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "无法打开浏览器：" + ex.Message);
        }
    }

    private async void ManualClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _session == null || _engine == null) return;
        if ((sender as FrameworkElement)?.Tag is not ModpackRow row || row.Entry == null) return;
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Downloads };
            picker.FileTypeFilter.Add("*");
            var handle = ModpackImportWindow.ActiveHandle;
            if (handle == 0) return;
            InitializeWithWindow.Initialize(picker, handle);
            var file = await picker.PickSingleFileAsync();
            if (file == null) return;
            if (!File.Exists(file.Path))
            {
                ShowNotice(InfoBarSeverity.Error, "无法读取所选文件。");
                return;
            }
            var name = Path.GetFileName(file.Path);
            var ct = BeginWork($"正在校验手动导入文件：{name}…");
            try
            {
                var result = await _engine.ImportManualAsync(_session, [file.Path], Report, ct);
                _session = result.Session;
                Render();
                if (result.Rejected.Count > 0)
                {
                    ShowNotice(InfoBarSeverity.Error, string.Join("；", result.Rejected));
                }
                else if (result.Accepted > 0)
                {
                    ShowNotice(InfoBarSeverity.Success, $"已按清单大小与哈希校验并缓存：{string.Join("、", result.AcceptedPaths)}");
                    _context.AddLog($"整合包手动导入校验通过：{name} → {string.Join("、", result.AcceptedPaths)}");
                }
                ProgressText.Text = "预览已按新的缓存状态刷新。";
            }
            catch (OperationCanceledException)
            {
                ProgressText.Text = "已取消手动导入。";
            }
            catch (Exception ex)
            {
                ShowNotice(InfoBarSeverity.Error, "手动导入失败：" + ex.Message);
            }
            finally
            {
                EndWork();
            }
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "选择文件失败：" + ex.Message);
        }
    }

    private async void ApplyClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _session == null || _engine == null) return;
        var plan = _session.Plan;
        if (!plan.Plan.Selected.Any())
        {
            ShowNotice(InfoBarSeverity.Warning, "请先勾选要应用的项目。");
            return;
        }
        if (_context.StartingGame || _context.IsGameRunning)
        {
            ShowNotice(InfoBarSeverity.Warning, "游戏正在运行或启动中，请退出游戏后再导入整合包。");
            return;
        }
        if (plan.Plan.ValidateSelection() is { } issue)
        {
            ShowNotice(InfoBarSeverity.Warning, issue);
            return;
        }
        var confirmation = plan.Plan.Confirmation() + Environment.NewLine + Environment.NewLine +
                           "应用前会备份受影响的原件并写入恢复记录；下载/哈希校验失败不会提前禁用旧文件。请确认游戏已退出。";
        if (!await UiHelpers.ConfirmAsync(XamlRoot, $"应用整合包 · {_session.Manifest.Name}", confirmation, "应用所选"))
            return;
        var ct = BeginWork("正在准备应用…");
        try
        {
            var result = await _engine.ApplyAsync(_session, Report, ct);
            _context.AddLog($"整合包导入：{_session.Manifest.Name} {_session.Manifest.Version} · {result.Summary} 恢复记录：{result.Backup}");
            NotificationService.UpdateCompleted("整合包", result.Summary);
            ProgressText.Text = "已应用，正在按当前本地状态刷新预览…";
            try
            {
                _session = await _engine.RefreshAsync(_session, Report, CancellationToken.None);
                Render();
            }
            catch (Exception refreshError)
            {
                _context.AddLog("整合包导入后刷新预览失败：" + refreshError.Message);
            }
            var message = $"{result.Summary} 恢复记录：{result.Backup}。可在「历史与恢复」查看本次变更与原件。";
            if (result.OwnershipWarning != null) message += " " + result.OwnershipWarning;
            ShowNotice(result.OwnershipWarning == null ? InfoBarSeverity.Success : InfoBarSeverity.Warning, message);
            ProgressText.Text = "已应用。旧受管文件可在「历史与恢复」中恢复。";
            await _context.RefreshClientAsync();
        }
        catch (OperationCanceledException)
        {
            ProgressText.Text = "已取消，未应用任何变更。";
            ShowNotice(InfoBarSeverity.Informational, "已取消，未应用任何变更。");
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "导入未完成：" + ex.Message);
            _context.AddLog("整合包导入失败：" + ex.Message);
            NotificationService.UpdateFailed("整合包", ex.Message);
            ProgressText.Text = "导入失败；已按原状态保留本地文件，可重试或在修正后重新解析。";
            try
            {
                _session = await _engine.RefreshAsync(_session, _ => { }, CancellationToken.None);
                Render();
            }
            catch (Exception refreshError)
            {
                _context.AddLog("导入失败后刷新预览失败：" + refreshError.Message);
            }
        }
        finally
        {
            EndWork();
        }
    }

    private CancellationToken BeginWork(string message)
    {
        _busy = true;
        _cancel?.Dispose();
        _cancel = new CancellationTokenSource();
        PickButton.IsEnabled = false;
        ReloadButton.IsEnabled = false;
        ApplyButton.IsEnabled = false;
        CancelButton.Visibility = Visibility.Visible;
        ProgressBar.IsIndeterminate = true;
        ProgressBar.Value = 0;
        ProgressText.Text = message;
        return _cancel.Token;
    }

    private void EndWork()
    {
        _busy = false;
        PickButton.IsEnabled = _engine != null;
        ReloadButton.IsEnabled = _archivePath.Length > 0;
        CancelButton.Visibility = Visibility.Collapsed;
        ProgressBar.IsIndeterminate = false;
        UpdateCommands();
    }

    private void Report(Transfer transfer)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_busy) return;
            var text = transfer.Phase;
            if (transfer.File.Length > 0) text += " · " + transfer.File;
            if (transfer.Count > 0) text += $"（{transfer.Index}/{transfer.Count}）";
            if (transfer.Phase == "下载") text += $" · {transfer.Percent}%";
            ProgressText.Text = text;
            if (transfer.Count > 0 || transfer.Phase == "下载")
            {
                ProgressBar.IsIndeterminate = false;
                ProgressBar.Value = transfer.Percent;
            }
            else
            {
                ProgressBar.IsIndeterminate = true;
            }
        });
    }

    private void ShowNotice(InfoBarSeverity severity, string message)
    {
        Notice.Severity = severity;
        Notice.Message = message;
        Notice.IsOpen = true;
    }

    private void RenderEmpty()
    {
        ChangeList.ItemsSource = null;
        DetailHost.Children.Clear();
        PackTitle.Text = "统一清单";
        PackMeta.Text = "";
        SummaryText.Text = "选择整合包文件后在此显示差异摘要。";
        SelectAllButton.IsEnabled = false;
        ClearButton.IsEnabled = false;
        DefaultButton.IsEnabled = false;
        ApplyButton.IsEnabled = false;
    }

    private void Render()
    {
        if (_session == null)
        {
            RenderEmpty();
            return;
        }
        _rendering = true;
        try
        {
            var manifest = _session.Manifest;
            var plan = _session.Plan;
            PackTitle.Text = $"{manifest.Name} {manifest.Version}".Trim();
            PackMeta.Text = $"{manifest.FormatLabel} · Minecraft {manifest.Minecraft} · {manifest.LoaderSummary} · 来源修订 {manifest.SourceRevision}";
            BuildDetails(_session);
            var elements = new List<UIElement>();
            foreach (var row in plan.Rows) elements.Add(BuildRow(row));
            if (elements.Count == 0)
            {
                elements.Add(new TextBlock
                {
                    Text = plan.Matched.Count > 0 ? "清单内容与本地一致，没有需要应用的项目。" : "清单中没有可导入的文件。",
                    Opacity = 0.72, Margin = new Thickness(6, 12, 0, 0), TextWrapping = TextWrapping.Wrap
                });
            }
            ChangeList.ItemsSource = elements;
            if (manifest.Warnings.Count > 0)
            {
                WarnBar.Title = $"清单提示（{manifest.Warnings.Count} 条，详情见上方展开区）";
                WarnBar.Message = string.Join(" ", manifest.Warnings.Take(2)) + (manifest.Warnings.Count > 2 ? " …" : "");
                WarnBar.IsOpen = true;
            }
            else
            {
                WarnBar.IsOpen = false;
            }
            RefreshSummary();
        }
        finally
        {
            _rendering = false;
        }
    }

    private void RefreshSummary()
    {
        if (_session == null)
        {
            ApplyButton.IsEnabled = false;
            return;
        }
        var plan = _session.Plan;
        var rows = plan.Rows;
        var add = rows.Count(r => r.Item.Kind == Change.Add);
        var replace = rows.Count(r => r.Item.Kind == Change.Replace);
        var disable = rows.Count(r => r.Item.Kind == Change.Disable);
        var remove = rows.Count(r => r.Item.Kind == Change.Remove);
        var selected = plan.Plan.Selected.Count();
        var selectable = rows.Count(r => r.Item.CanCheck);
        SummaryText.Text = $"新增 {add} · 更新/覆盖 {replace} · 禁用 {disable} · 移至历史 {remove} · 与本地一致 {plan.Matched.Count} · 待解析 {_session.Manifest.Pending.Count}\n" +
                           $"已选 {selected} / 可选 {selectable} 项。未勾选的旧文件与玩家个人文件保持不变；各项互不强制联动。";
        SelectAllButton.IsEnabled = !_busy && selectable > 0;
        ClearButton.IsEnabled = !_busy && selectable > 0;
        DefaultButton.IsEnabled = !_busy && selectable > 0;
        UpdateCommands();
    }

    private void UpdateCommands()
    {
        ApplyButton.IsEnabled = !_busy && _session != null && _session.Plan.Plan.Selected.Any();
    }

    private void BuildDetails(ModpackImportSession session)
    {
        DetailHost.Children.Clear();
        var manifest = session.Manifest;
        var plan = session.Plan;

        void Line(string text, double size = 11, double opacity = 0.72)
        {
            DetailHost.Children.Add(new TextBlock
            {
                Text = text, FontSize = size, Opacity = opacity, TextWrapping = TextWrapping.Wrap
            });
        }

        var sha = manifest.SourceSha256.Length > 16 ? manifest.SourceSha256[..16] + "…" : manifest.SourceSha256;
        Line($"格式：{manifest.FormatLabel} · 来源文件：{manifest.SourceFile} · SHA-256 {sha}", 11, 0.62);
        Line($"Minecraft {manifest.Minecraft} · {manifest.LoaderSummary} · 来源修订 {manifest.SourceRevision}", 11, 0.62);
        if (manifest.IgnoredServerOverrides > 0)
            Line($"已忽略 server-overrides：{manifest.IgnoredServerOverrides} 个文件（客户端不安装）", 11, 0.75);
        if (plan.Issues.Count > 0)
        {
            Line($"无法参与比较的路径（{plan.Issues.Count}）", 12, 0.86);
            foreach (var issue in plan.Issues.Take(20)) Line("• " + issue, 11, 0.72);
            if (plan.Issues.Count > 20) Line($"…另有 {plan.Issues.Count - 20} 项", 11, 0.65);
        }
        if (manifest.Pending.Count > 0)
        {
            Line($"待解析 / 待处理的 CurseForge 文件（{manifest.Pending.Count}）—— 不在差异预览中，不会写入实例", 12, 0.86);
            foreach (var pending in manifest.Pending.Take(30))
            {
                var panel = new StackPanel { Spacing = 2 };
                panel.Children.Add(new TextBlock
                {
                    Text = $"{pending.Label} · {(pending.Required ? "必需" : "可选")}", FontSize = 12,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap
                });
                panel.Children.Add(new TextBlock
                {
                    Text = pending.Reason ?? "未解析", FontSize = 11, Opacity = 0.74, TextWrapping = TextWrapping.Wrap
                });
                if (!string.IsNullOrEmpty(pending.SourcePage))
                {
                    var link = new Button
                    {
                        Content = "打开官方页面", Tag = pending.SourcePage, Padding = new Thickness(8, 3, 8, 3),
                        MinHeight = 0, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Left
                    };
                    link.Click += OpenUrlClicked;
                    panel.Children.Add(link);
                }
                DetailHost.Children.Add(panel);
            }
            if (manifest.Pending.Count > 30) Line($"…另有 {manifest.Pending.Count - 30} 项待解析", 11, 0.68);
        }
        if (manifest.Skipped.Count > 0)
        {
            Line($"解析阶段跳过的条目（{manifest.Skipped.Count}）", 12, 0.86);
            foreach (var skip in manifest.Skipped.Take(25)) Line($"• {skip.Path}：{skip.Reason}", 11, 0.72);
            if (manifest.Skipped.Count > 25) Line($"…另有 {manifest.Skipped.Count - 25} 项", 11, 0.65);
        }
        if (manifest.Warnings.Count > 0)
        {
            Line($"清单警告（{manifest.Warnings.Count}）", 12, 0.86);
            foreach (var warning in manifest.Warnings.Take(40)) Line("• " + warning, 11, 0.72);
            if (manifest.Warnings.Count > 40) Line($"…另有 {manifest.Warnings.Count - 40} 条", 11, 0.65);
        }
        if (plan.Matched.Count > 0)
        {
            Line($"与本地一致、无需写入（{plan.Matched.Count}）", 12, 0.86);
            foreach (var match in plan.Matched.Take(40))
                Line($"✓ {match.Path}" + (match.ReusedLocal ? "（复用本地内容，已写入缓存）" : "（已缓存）"), 11, 0.72);
            if (plan.Matched.Count > 40) Line($"…另有 {plan.Matched.Count - 40} 项一致", 11, 0.65);
        }
        if (DetailHost.Children.Count == 0) Line("没有额外的清单信息。", 11, 0.65);
    }

    private UIElement BuildRow(ModpackRow row)
    {
        var item = row.Item;
        var border = new Border
        {
            Padding = new Thickness(10, 8, 10, 8), CornerRadius = new CornerRadius(8),
            Background = Brush("CardBackgroundFillColorSecondaryBrush") ??
                         new SolidColorBrush(Windows.UI.Color.FromArgb(18, 128, 128, 128)),
            BorderBrush = Brush("CardStrokeColorDefaultBrush") ??
                          new SolidColorBrush(Windows.UI.Color.FromArgb(36, 128, 128, 128)),
            BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 6)
        };
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var check = new CheckBox
        {
            IsChecked = item.Selected, IsEnabled = item.CanCheck, MinWidth = 0, Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Top, Tag = row
        };
        ToolTipService.SetToolTip(check, item.CanCheck ? "勾选后应用此项；各项互不强制联动" : "此项当前不可选择");
        check.Checked += RowChecked;
        check.Unchecked += RowChecked;
        grid.Children.Add(check);

        var content = new StackPanel { Spacing = 3 };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(new TextBlock
        {
            Text = item.Title, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 600
        });
        head.Children.Add(new TextBlock
        {
            Text = row.ActionLabel, FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Opacity = 0.9, VerticalAlignment = VerticalAlignment.Center
        });
        content.Children.Add(head);
        content.Children.Add(new TextBlock { Text = item.Name, FontSize = 11, Opacity = 0.62, TextWrapping = TextWrapping.Wrap });
        var badges = string.Join("  ·  ", Badges(row));
        if (badges.Length > 0)
            content.Children.Add(new TextBlock { Text = badges, FontSize = 11, Opacity = 0.8, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new TextBlock { Text = item.Reason, FontSize = 12, Opacity = 0.88, TextWrapping = TextWrapping.Wrap });
        var meta = string.Join(" · ", new[] { row.SourceLabel, row.VersionLabel, row.HashLabel }
            .Where(x => !string.IsNullOrWhiteSpace(x)));
        if (meta.Length > 0)
            content.Children.Add(new TextBlock { Text = meta, FontSize = 10.5, Opacity = 0.6, TextWrapping = TextWrapping.Wrap });
        Grid.SetColumn(content, 1);
        grid.Children.Add(content);

        var right = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Top, MinWidth = 100 };
        right.Children.Add(new TextBlock
        {
            Text = item.Amount, FontSize = 11, Opacity = 0.7, HorizontalAlignment = HorizontalAlignment.Right,
            TextWrapping = TextWrapping.Wrap
        });
        if (row.Entry != null && item.CanCheck)
        {
            var manual = new Button
            {
                Content = "手动导入…", Tag = row, Padding = new Thickness(8, 3, 8, 3), MinHeight = 0, FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            ToolTipService.SetToolTip(manual, "选择本地已下载的同一文件：按清单的大小与哈希校验后放入缓存");
            manual.Click += ManualClicked;
            right.Children.Add(manual);
        }
        if (!string.IsNullOrEmpty(row.OfficialUrl))
        {
            var link = new Button
            {
                Content = "官方页面", Tag = row.OfficialUrl, Padding = new Thickness(8, 3, 8, 3), MinHeight = 0,
                FontSize = 11, HorizontalAlignment = HorizontalAlignment.Right
            };
            ToolTipService.SetToolTip(link, row.OfficialUrl);
            link.Click += OpenUrlClicked;
            right.Children.Add(link);
        }
        Grid.SetColumn(right, 2);
        grid.Children.Add(right);
        border.Child = grid;
        return border;
    }

    private static IEnumerable<string> Badges(ModpackRow row)
    {
        var item = row.Item;
        yield return row.ActionLabel;
        if (row.Optional) yield return "可选";
        if (row.Conflict) yield return "需确认";
        if (item.Personal) yield return "默认保留";
        if (row.Entry != null)
        {
            if (item.Cached) yield return "已缓存";
            else if (row.Entry.ManualOnly) yield return "需手动导入";
            else yield return "待下载校验";
            if (row.Entry.FromArchive) yield return "覆盖层";
        }
    }

    private static Brush? Brush(string key)
    {
        try { return Application.Current.Resources[key] as Brush; }
        catch { return null; }
    }
}
