namespace SweetPotatoManager.Services.Updates;

public enum EventType { All, Run, Operation, Combination, Backup, Version }

public sealed record TimelineEvent(DateTimeOffset Time, string Title, string Summary, string[] Changes,
    GameRun? Run = null, HistoryEntry? Target = null, bool Warning = false)
{
    public EventType Type { get; init; } = EventType.Operation;
    public string[] Files { get; init; } = [];
    public string? ModId { get; init; }
    public HistoryEntry? Origin { get; init; }
    public HistoryEntry? Requested { get; init; }
    public HistoryEntry? Result { get; init; }
    public string Id => $"{Type}/{Time.UtcTicks}/{Target?.Path}/{Target?.OnlyPath}/{Run?.Sources.FirstOrDefault()}/{Title}";
    public bool CanPreview(bool offline) => new[] { Target, Result }.Any(x =>
        x is { CanPreview: true } && (!offline || x.Checked && x.Missing == 0 && x.Remote == 0));
    public bool Contains(string query)
    {
        bool Match(string? s) => s?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
        if (query.Length == 0 || Match(Title) || Match(Summary)) return true;
        if (Type == EventType.Version)
            return Files.Any(Match) || Match(ModId) || Match(Target?.File?.Blob);
        return Files.Any(Match) || Run?.Evidence.Any(Match) == true || Match(Target?.StateKey);
    }
}

public sealed record TimelineGroup(List<TimelineEvent> Events)
{
    public bool Multiple => Events.Count > 1;
    public string Id => (Multiple ? "group/" : "") + Events[0].Id;
    public string Title => !Multiple ? Events[0].Title : Events[0].Run!.Result == RunResult.Success
        ? $"连续启动成功 {Events.Count} 次" : Events.All(x => x.Run!.Status == RunStatus.LaunchFailure)
            ? $"连续启动失败 {Events.Count} 次" : $"连续异常 {Events.Count} 次";
    public string Summary
    {
        get
        {
            if (!Multiple) return Events[0].Summary;
            if (Events[0].Run!.Result == RunResult.Success)
                return $"{Events.Count(x => x.Run!.World)} 次进入世界 · {Events.Count(x => x.Run!.Status == RunStatus.Stopped)} 次正常退出";
            var causes = Events.GroupBy(x => x.Summary).OrderByDescending(g => g.Count()).ToList();
            return string.Join(" · ", causes.Take(2).Select(g => $"{g.Key} × {g.Count()}")) +
                (causes.Count > 2 ? $" 等 {causes.Count} 类记录" : "");
        }
    }

    public static List<TimelineGroup> Group(IEnumerable<TimelineEvent> items)
    {
        var groups = new List<TimelineGroup>();
        foreach (var item in items.OrderByDescending(x => x.Time))
        {
            var last = groups.LastOrDefault()?.Events;
            if (item.Run != null && item.Run.Result != RunResult.Unknown &&
                last?.Last().Run is { } newer && newer.Result == item.Run.Result &&
                newer.End.LocalDateTime.Date == item.Run.End.LocalDateTime.Date && newer.StateKey == item.Run.StateKey)
                last.Add(item);
            else groups.Add(new([item]));
        }
        return groups;
    }
}

public sealed record HistoryFilter(string Search = "", EventType Type = EventType.All, bool Errors = false,
    bool Restorable = false, bool Offline = false, int Days = 0);

public sealed record HistoryTimeline(List<TimelineGroup> Groups, RunScan Scan, HistoryEntry? Current,
    List<TimelineEvent> Versions)
{
    // Filter the original streaks separately. Hiding a backup must never join two runs across it.
    public List<TimelineGroup> Filter(HistoryFilter filter)
    {
        var query = filter.Search.Trim();
        var since = DateTime.Today.AddDays(1 - filter.Days);
        var byFile = filter.Type == EventType.Version && Planner.Mod(query);
        bool SameFile(TimelineEvent e) => e.Files.Any(path =>
            Planner.EnabledPath(path).Equals(Planner.EnabledPath(query), StringComparison.OrdinalIgnoreCase));
        var ids = byFile ? Versions.Where(SameFile)
            .Select(x => x.ModId).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList() : [];
        var id = ids.Count == 1 ? ids[0] : null;
        bool Match(TimelineEvent e) => !byFile ? e.Contains(query) :
            SameFile(e) || id != null && id.Equals(e.ModId, StringComparison.OrdinalIgnoreCase);
        bool Visible(TimelineEvent e) => (filter.Type == EventType.All || e.Type == filter.Type) &&
            (!filter.Errors || e.Warning) && (!(filter.Offline || filter.Restorable) || e.CanPreview(filter.Offline)) &&
            (filter.Days == 0 || e.Time.LocalDateTime >= since) && Match(e);
        IEnumerable<TimelineGroup> rows = Groups.SelectMany(g =>
        {
            var visible = g.Events.Where(Visible).ToList();
            // Search hits separated by hidden runs must not be presented as consecutive.
            return visible.Count == g.Events.Count ? [g] : visible.Select(x => new TimelineGroup([x]));
        });
        // Versions are observations within a snapshot. Expose them on demand instead of
        // inserting hundreds of phantom installation events at every inventory timestamp.
        if (query.Length > 0 || filter.Type == EventType.Version)
            rows = rows.Concat(Versions.Where(Visible).Select(x => new TimelineGroup([x])));
        return rows.OrderByDescending(x => x.Events[0].Time).ThenByDescending(x => x.Events[0].Type == EventType.Version).ToList();
    }
}

public sealed partial class UpdateEngine
{
    public HistoryTimeline Timeline(CancellationToken ct)
    {
        using var lease = _store.Lock();
        var index = RunHistory.Scan(_store, ct);
        var current = InspectCurrent(ct, record: true);
        var points = Points();
        var entries = Evaluate(points, current, HistoryView.All, ct);
        var known = entries.ToDictionary(x => Path.GetFileName(x.Path), Paths);
        var states = entries.Where(x => x.Complete).ToDictionary(x => x.StateKey!);
        HistoryEntry? State(string? key) => key == null ? null : states.GetValueOrDefault(key);
        var operations = _store.Operations().OrderByDescending(x => x.Time).ToArray();
        var linked = operations.Select(x => x.Backup).OfType<string>().ToHashSet(Paths);
        var events = new List<TimelineEvent>();
        foreach (var op in operations)
        {
            var status = op.Result switch
            {
                OperationResult.Committed => "完成", OperationResult.RolledBack => "失败，已撤回",
                OperationResult.Failed => "未写入", _ => "中断，待核对"
            };
            var changes = op.Steps.Select(s =>
                (s.Original == null ? "新增 " : s.Replacement == null ? Planner.Mod(s.Path) && !Planner.Disabled(s.Path) ? "禁用 " : "移至历史 " : "变更 ") +
                s.Path).ToArray();
            var committed = op.Result == OperationResult.Committed;
            var backup = committed && op.Backup != null ? known.GetValueOrDefault(op.Backup) : null;
            var title = op.Action + status;
            var summary = (committed ? "涉及" : "计划处理") + $" {changes.Length} 个文件";
            if (committed && op.RequestedState != null && op.ToState != null)
            {
                var exact = op.RequestedState == op.ToState;
                title = exact ? "已切换至历史组合" : "已部分恢复";
                if (!exact) summary += " · 实际组合与请求的目标不同";
            }
            else if (op.Steps is [var step])
            {
                var name = ComponentDetails.FromName(step.Path, null).Title;
                title = (op.Result, op.Action) switch
                {
                    (OperationResult.Committed, "更新") => (step.Original == null ? "已新增 " :
                        step.Replacement != null ? "已更新 " :
                        Planner.Mod(step.Path) && !Planner.Disabled(step.Path) ? "已禁用 " : "已移至历史 ") + name,
                    (OperationResult.Failed, _) => $"{name} {op.Action}失败",
                    _ => $"{name} · {title}"
                };
                summary = (committed ? "" : status + " · ") + Path.GetFileName(step.Path);
            }
            events.Add(new(op.Time, title, summary, changes, Target: backup, Warning: !committed)
            {
                Files = op.Steps.Select(x => x.Path).ToArray(), Origin = State(op.FromState),
                Requested = State(op.RequestedState), Result = State(op.ToState)
            });
        }
        foreach (var point in points)
        {
            var name = Path.GetFileName(point.Path);
            if (linked.Contains(name) || !known.TryGetValue(name, out var entry)) continue;
            var s = point.Data;
            var files = s.Files.Keys.Order(Paths).ToArray();
            if (s.IncludesMods)
            {
                var disabled = files.Count(Planner.Disabled);
                events.Add(new(s.Time, $"Mod 组合 · {files.Length} 个文件",
                    $"启用 {files.Length - disabled} · 禁用 {disabled}" + (entry.Current ? "" : " · " + entry.Availability),
                    [], Target: entry) { Type = EventType.Combination, Files = files });
            }
            else
            {
                var label = s.Name == "应用前备份" ? "旧版记录 · 执行结果未知" :
                    "配置备份 · " + UpdateItem.SizeText(s.Files.Values.Sum(x => x?.Size ?? 0));
                events.Add(new(s.Time, s.Name, $"{label} · {files.Length} 个文件 · {entry.Availability}", [],
                    Target: entry) { Type = EventType.Backup, Files = files });
            }
        }
        var actions = events.Where(x => x.Type != EventType.Combination).OrderByDescending(x => x.Time).ToList();
        var lastGood = DateTimeOffset.MinValue;
        foreach (var run in index.Runs.AsEnumerable().Reverse())
        {
            ct.ThrowIfCancellationRequested();
            var changes = actions.Where(x => x.Time <= run.End && x.Time > lastGood).Select(x =>
                $"{x.Time.LocalDateTime:MM-dd HH:mm:ss}  {x.Title} · {x.Summary}").ToArray();
            events.Add(new(run.End, run.Label, run.Summary, changes, run, State(run.StateKey), run.Result == RunResult.Failure)
                { Type = EventType.Run });
            if (run.Result == RunResult.Success) lastGood = run.End;
        }
        var aliases = points.SelectMany(x => x.Data.Files)
            .Where(x => x.Value != null && Planner.Mod(x.Key)).ToLookup(x => x.Value!.Blob, x => x.Key);
        var versions = Evaluate(points, current, HistoryView.Versions, ct).Select(entry =>
        {
            ct.ThrowIfCancellationRequested();
            var path = entry.OnlyPath!;
            var file = entry.File!;
            var info = ComponentDetails.FromName(path, file);
            if (entry.VerifiedPath is { } source)
                info = ComponentDetails.ReadJar(source, info, readIcon: false);
            var id = file.Id ?? info.Id;
            if (string.IsNullOrWhiteSpace(id)) id = null;
            var version = $"{info.Version} · {entry.Availability} · {file.Blob[..8]}";
            return new TimelineEvent(entry.Time, info.Title, version, [], Target: entry with { ComponentId = id })
                { Type = EventType.Version, Files = aliases[file.Blob].Distinct(Paths).ToArray(), ModId = id };
        }).ToList();
        return new(TimelineGroup.Group(events), index, states.Values.SingleOrDefault(x => x.Current), versions);
    }

    public string CaptureLaunchState(CancellationToken ct)
    {
        using var lease = _store.Lock();
        if (_store.HasJournal) throw new IOException("有中断的更新，请先核对文件");
        return InspectCurrent(ct, record: true).Key!;
    }
}
