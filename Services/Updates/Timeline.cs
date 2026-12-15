namespace SweetPotatoManager.Services.Updates;

public sealed record TimelineEvent(DateTimeOffset Time, string Title, string Summary, string[] Changes,
    GameRun? Run = null, HistoryEntry? Target = null, bool Warning = false);

public sealed record TimelineGroup(List<TimelineEvent> Events)
{
    public bool Multiple => Events.Count > 1;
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
                (newer.StateKey == null || item.Run.StateKey == null || newer.StateKey == item.Run.StateKey))
                last.Add(item);
            else groups.Add(new([item]));
        }
        return groups;
    }
}

public sealed record HistoryTimeline(List<TimelineGroup> Groups, RunScan Scan);

public sealed partial class UpdateEngine
{
    public HistoryTimeline Timeline(CancellationToken ct)
    {
        using var lease = _store.Lock();
        var index = RunHistory.Scan(_store, ct);
        var points = Points();
        var known = points.ToDictionary(x => Path.GetFileName(x.Path), Paths);
        var operations = _store.Operations().OrderByDescending(x => x.Time).ToArray();
        var linked = operations.Select(x => x.Backup).OfType<string>().ToHashSet(Paths);
        var events = new List<TimelineEvent>();
        foreach (var op in operations)
        {
            var result = op.Result switch
            {
                OperationResult.Committed => "完成", OperationResult.RolledBack => "失败，已撤回",
                OperationResult.Failed => "未写入", _ => "中断，待核对"
            };
            var changes = op.Steps.Select(s =>
                (s.Original == null ? "新增 " : s.Replacement == null ? Planner.Mod(s.Path) ? "禁用 " : "移至历史 " : "变更 ") +
                s.Path).ToArray();
            var point = op.Result == OperationResult.Committed && op.Backup != null
                ? known.GetValueOrDefault(op.Backup)?.Reference : null;
            var label = op.Result == OperationResult.Committed ? "涉及" : "计划处理";
            events.Add(new(op.Time, op.Action + result, $"{label} {changes.Length} 个文件" +
                (changes.Length == 1 ? " · " + Path.GetFileName(op.Steps[0].Path) : ""),
                changes, Target: point, Warning: op.Result != OperationResult.Committed));
        }
        foreach (var point in points.Where(x => !x.Data.IncludesMods && !linked.Contains(Path.GetFileName(x.Path))))
        {
            var s = point.Data;
            var label = s.Name == "应用前备份" ? "旧版记录 · 执行结果未知" : "本地备份";
            events.Add(new(s.Time, s.Name, $"{label} · {s.Files.Count} 个文件", s.Files.Keys.ToArray(),
                Target: point.Reference));
        }
        var actions = events.OrderByDescending(x => x.Time).ToList();
        var lastGood = DateTimeOffset.MinValue;
        foreach (var run in index.Runs.AsEnumerable().Reverse())
        {
            ct.ThrowIfCancellationRequested();
            var changes = actions.Where(x => x.Time <= run.End && x.Time > lastGood).Select(x =>
                $"{x.Time.LocalDateTime:MM-dd HH:mm:ss}  {x.Title} · {x.Summary}").ToArray();
            var state = run.StateKey == null ? null : points.FirstOrDefault(x => x.Key == run.StateKey)?.Reference;
            events.Add(new(run.End, run.Label, run.Summary, changes, run, state, run.Result == RunResult.Failure));
            if (run.Result == RunResult.Success) lastGood = run.End;
        }
        return new(TimelineGroup.Group(events), index);
    }

    // Only a scan immediately before an explicit launch is eligible for a state association.
    public string CaptureLaunchState(CancellationToken ct)
    {
        using var lease = _store.Lock();
        if (_store.HasJournal) throw new IOException("有中断的更新，请先核对文件");
        var state = _store.Current();
        var mods = ScanMods(state, _ => { }, ct, record: false);
        return _store.Inventory(ModSnapshot(state, mods));
    }
}
