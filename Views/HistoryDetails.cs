using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SweetPotatoManager.Services.Updates;

namespace SweetPotatoManager.Views;

public sealed partial class HistoryPage
{
    private static Button ActionButton(string text, Action action)
    {
        var button = new Button { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap } };
        button.Click += (_, _) => action();
        return button;
    }

    internal StackPanel Detail(HistoryRow row)
    {
        var e = row.Item;
        var box = new StackPanel { Spacing = 9, Padding = new Thickness(16, 14, 16, 16) };
        var body = box.Children;
        Expander Fold(string label, FrameworkElement content)
        {
            var key = row.Key + "/" + label;
            var fold = new Expander
            {
                Header = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }, Content = content,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            fold.Expanding += (_, _) => _expanded.Add(key);
            fold.Collapsed += (_, _) => { if (!fold.IsExpanded) _expanded.Remove(key); };
            fold.Loaded += (_, _) => fold.IsExpanded = IsOpen(key);
            return fold;
        }
        if (e.Run is { } run)
        {
            var span = run.End - run.Start;
            var duration = span.TotalSeconds < 1 ? "" : $"   ·   {(int)span.TotalMinutes} 分 {span.Seconds} 秒";
            body.Add(Paragraph($"{run.Start.LocalDateTime:MM-dd HH:mm:ss} – {run.End.LocalDateTime:HH:mm:ss}{duration}" +
                (run.Estimated ? " · 时间为估算" : ""), 13));
            body.Add(Paragraph(e.Target == null ? "无法确认当时使用的 Mod 组合。" :
                $"启动前记录了 {e.Target.Count} 个 Mod 文件 · {e.Target.Availability}", 13));
            if (e.Target != null)
                body.Add(ActionButton("查看当时的组合", () => Jump(_timeline!.Groups.SelectMany(g => g.Events)
                    .FirstOrDefault(x => x.Type == EventType.Combination && x.Target?.StateKey == e.Target.StateKey)?.Id, row.Key)));
            if (e.Changes.Length > 0)
                body.Add(Paragraph($"此前操作 ({e.Changes.Length}) · 仅供核对时间\n" + string.Join("\n", e.Changes), 13));
            if (e.Warning && _timeline!.Scan.Runs.Any(x => x.End < run.End && x.Result == RunResult.Success))
                body.Add(ActionButton("定位上次成功记录", () => LocateGood(run.End, row.Key)));

            var evidence = new StackPanel { Spacing = 4 };
            evidence.Children.Add(new TextBlock { Text = "判断依据", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            // Keep the decisive lines visible. Original source links stay within the same event.
            var excerpts = run.Evidence.Distinct().Take(3)
                .Select(line => line.Length <= 160 ? line : line[..157] + "…");
            evidence.Children.Add(Paragraph(run.Evidence.Length == 0 ? "未找到明确的状态标记。" : string.Join("\n", excerpts), 13));
            if (run.Sources.Any(x => x != "管理器启动记录"))
                evidence.Children.Add(new TextBlock { Text = "定位原始日志", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            foreach (var source in run.Sources)
            {
                if (source == "管理器启动记录") { evidence.Children.Add(Paragraph(source, 13)); continue; }
                var link = new HyperlinkButton { Content = new TextBlock { Text = source, FontSize = 13, TextWrapping = TextWrapping.Wrap },
                    MinHeight = 22, Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Left };
                link.Click += async (_, _) =>
                {
                    try
                    {
                        var path = new UpdateStore(Root).Resolve(source);
                        if (!File.Exists(path)) throw new IOException("日志已轮转，请刷新记录。");
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe",
                            $"/select,\"{path}\"") { UseShellExecute = true });
                    }
                    catch (Exception ex) { await UiHelpers.ShowAsync(XamlRoot, "无法定位日志", ex.Message); }
                };
                ToolTipService.SetToolTip(link, "在文件夹中定位原始日志");
                evidence.Children.Add(link);
            }
            body.Add(evidence);
        }
        else if (e.Type == EventType.Version && e.Target is { File: { } file } version)
        {
            body.Add(Paragraph(version.OnlyPath!, 13));
            body.Add(Fold("文件信息", Paragraph($"记录于 {e.Time.LocalDateTime:yyyy-MM-dd HH:mm:ss} · {version.Name}\n" +
                $"Mod ID  {e.ModId ?? "未提供"}\nGit Blob  {file.Blob}\n原件大小  {(file.Size == null ? "未知" : UpdateItem.SizeText(file.Size.Value))}", 13)));
        }
        else
        {
            if (e.Origin != null) body.Add(Paragraph("操作前组合  " + Describe(e.Origin), 13));
            if (e.Requested != null && e.Requested.StateKey != e.Result?.StateKey)
                body.Add(Paragraph("请求的目标  " + Describe(e.Requested), 13));
            if (e.Result != null) body.Add(Paragraph("实际组合  " + Describe(e.Result), 13));
            if (e.Type == EventType.Combination && e.Target != null)
            {
                var previous = _timeline!.Groups.SelectMany(g => g.Events).Where(x =>
                    x.Result != null && x.Result.StateKey == e.Target.StateKey && x.Origin != null && x.Origin.StateKey != x.Result.StateKey).ToList();
                if (previous.Count > 0)
                    body.Add(Fold($"组合来源 ({previous.Count})", Paragraph(string.Join("\n", previous.Select(x =>
                        $"{x.Time.LocalDateTime:MM-dd HH:mm:ss}  {x.Title} · 基于 {Describe(x.Origin!)}")), 13)));
                var runs = _timeline.Scan.Runs.Where(r => r.StateKey == e.Target.StateKey).ToArray();
                body.Add(Paragraph(runs.Length == 0 ? "没有能确认使用此组合的运行记录。" :
                    $"关联 {runs.Length} 次运行 · 启动成功 {runs.Count(x => x.Result == RunResult.Success)} 次 · 异常 {runs.Count(x => x.Result == RunResult.Failure)} 次", 13));
            }
            if (e.Files.Length > 0)
            {
                var files = new StackPanel { Spacing = 5 };
                var fold = Fold($"涉及文件 ({e.Files.Length})", files);
                fold.Expanding += (_, _) =>
                {
                    if (files.Children.Count != 0) return;
                    var i = 0;
                    void Append()
                    {
                        var end = Math.Min(Math.Max(i + 20, Displayed(row.Key)), e.Files.Length);
                        RememberCount(row.Key, end);
                        while (i < end)
                        {
                            var index = i++;
                            var path = e.Files[index];
                            var label = e.Changes.Length == e.Files.Length ? e.Changes[index] : path;
                            if (!Planner.Mod(path)) files.Children.Add(Paragraph(label, 13));
                            else
                            {
                                var button = ActionButton(label + "   ·   查看版本", () => ShowVersions(path, row.Key));
                                button.Tag = path;
                                button.Style = (Style)Application.Current.Resources["SubtleButtonStyle"];
                                button.HorizontalContentAlignment = HorizontalAlignment.Left;
                                files.Children.Add(button);
                            }
                        }
                        if (i < e.Files.Length)
                            files.Children.Add(ActionButton($"再显示 {Math.Min(20, e.Files.Length - i)} 项", () =>
                            {
                                files.Children.RemoveAt(files.Children.Count - 1);
                                Append();
                            }));
                    }
                    Append();
                };
                body.Add(fold);
            }
        }
        if (e.Target is { CanPreview: true } target)
        {
            var label = e.Type switch
            {
                EventType.Operation => "预览撤销本次操作",
                EventType.Version => target.CanEnable ? "预览重新启用" : "预览恢复此文件",
                _ when target.Complete => "预览切换至此组合",
                _ => "预览恢复备份"
            };
            body.Add(ActionButton(label, () => Preview(target, row.Key)));
        }
        if (e.Result is { CanPreview: true } result && result.StateKey != e.Origin?.StateKey)
            body.Add(ActionButton("预览切换至操作后的组合", () => Preview(result, row.Key)));
        return box;
    }

    private static string Describe(HistoryEntry point) =>
        $"{point.Time.LocalDateTime:yyyy-MM-dd HH:mm:ss} · {point.Count} 个文件" + (point.Current ? " · 当前组合" : "");
}
