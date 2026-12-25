using System.Globalization;
using System.Text.Json;
using SweetPotatoManager.Services.Diagnostics;

namespace SweetPotatoManager.Services.Updates;

public enum RunStatus { Unknown, Started, World, Stopped, LaunchFailure, RuntimeCrash, Crash, Cancelled }
public enum RunResult { Unknown, Success, Failure }
public sealed record GameRun(DateTimeOffset Start, DateTimeOffset End, RunStatus Status, bool Estimated,
    bool World, string Summary, string[] Sources, string[] Evidence, string? StateKey)
{
    /// <summary>失败分类（仅异常运行）；旧运行在扫描时根据证据即时重算。</summary>
    public FailureDiagnosis? Failure { get; init; }
    /// <summary>仅管理器启动的失败运行会与最近一次成功运行比较；外部启动保持无比较。</summary>
    public RunComparison? Comparison { get; init; }
    /// <summary>关联的 LaunchRecord 标识（Start.UtcTicks），旧启动记录同样可关联。</summary>
    public string? LaunchId { get; init; }
    public RunResult Result => Status switch
    {
        RunStatus.Unknown or RunStatus.Cancelled => RunResult.Unknown,
        RunStatus.Started or RunStatus.World or RunStatus.Stopped => RunResult.Success,
        _ => RunResult.Failure
    };
    public string Label => Status switch
    {
        RunStatus.Started => "已启动", RunStatus.World => "已进入世界", RunStatus.Stopped => "正常退出",
        RunStatus.LaunchFailure => "启动失败", RunStatus.RuntimeCrash => "运行中崩溃",
        RunStatus.Cancelled => "已取消启动", RunStatus.Crash => "游戏异常退出", _ => "证据不足"
    };
}

public sealed record RunScan(List<GameRun> Runs, int Parsed, List<string> Skipped);
public sealed record LaunchRecord(DateTimeOffset Start, string? StateKey = null, DateTimeOffset? End = null, int? Code = null,
    LaunchDiagnostics? Launch = null, bool Cancelled = false, DateTimeOffset? WindowShown = null, int? ProcessId = null)
{
    public void Write(string root)
    {
        var store = new UpdateStore(root);
        UpdateStore.Save(store.Resolve($".sweetpotato/updates/launches/{Start.UtcTicks}.json", true), this);
    }
}

public static class RunHistory
{
    private sealed record Indexed(long Size, long Modified, RunEvidence[] Runs, int Revision);
    private const int ParserRevision = 2;
    private static IEnumerable<string> Sources(UpdateStore store)
    {
        foreach (var path in store.Enumerate("logs", false))
            if (path is "logs/latest.log" or "logs/debug.log" || path.EndsWith(".log.gz", StringComparison.OrdinalIgnoreCase))
                yield return path;
        foreach (var path in store.Enumerate("crash-reports", false))
            if (path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) yield return path;
        foreach (var file in Directory.EnumerateFiles(store.Root, "hs_err_pid*.log"))
            yield return Path.GetFileName(file);
    }

    public static RunScan Scan(UpdateStore store, CancellationToken ct, bool cache = true)
    {
        var index = store.Resolve(".sweetpotato/updates/run-index-v1.json", true);
        var skipped = new List<string>();
        Dictionary<string, Indexed> previous = [];
        if (cache && File.Exists(index))
        {
            try { previous = UpdateStore.Load<Dictionary<string, Indexed>>(index); }
            catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException) { /* Rebuild. */ }
        }
        var next = new Dictionary<string, Indexed>();
        var parsed = 0;
        foreach (var path in Sources(store))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var file = new FileInfo(store.Resolve(path));
                var size = file.Length;
                var stamp = file.LastWriteTimeUtc.Ticks;
                if (!previous.TryGetValue(path, out var entry) || entry.Revision != ParserRevision || entry.Size != size || entry.Modified != stamp)
                {
                    entry = new(size, stamp, GameLog.Read(file, path, ct), ParserRevision);
                    parsed++;
                }
                next.Add(path, entry);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                skipped.Add(path);
            }
        }
        if (cache && (parsed > 0 || previous.Count != next.Count))
        {
            try { UpdateStore.Save(index, next); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped.Add("运行索引未保存"); }
        }
        var launches = new List<LaunchRecord>();
        var folder = store.Resolve(".sweetpotato/updates/launches", true);
        if (Directory.Exists(folder))
            foreach (var path in Directory.EnumerateFiles(folder, "*.json"))
            {
                try { launches.Add(UpdateStore.Load<LaunchRecord>(path)); }
                catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException)
                {
                    skipped.Add(Path.GetFileName(path));
                }
            }
        var runs = Merge(next.Values.SelectMany(x => x.Runs).ToList(), launches);
        runs = Enrich(runs, launches, store, ct);
        return new(runs, parsed, skipped);
    }

    private static bool Near(DateTimeOffset a, DateTimeOffset b, int seconds) => (a - b).Duration().TotalSeconds <= seconds;

    private static List<GameRun> Merge(List<RunEvidence> all, List<LaunchRecord> launches)
    {
        // A debug log is a second view of a run. Never combine two ordinary launches just
        // because the player retried quickly. Prefer exact report references over timestamps.
        var sessions = new List<List<RunEvidence>>();
        foreach (var log in all.Where(x => !x.Report).OrderBy(x => x.Source.StartsWith("logs/debug")))
        {
            var match = sessions.FirstOrDefault(s => s[0].Start == log.Start && s.All(x => x.Source != log.Source));
            if (match == null && log.Source.StartsWith("logs/debug"))
            {
                var candidates = sessions.Where(s => !s.Any(x => x.Source.StartsWith("logs/debug")) &&
                    (Near(s[0].Start, log.Start, 3) && Near(s[0].End, log.End, 15) ||
                     log.Estimated && s[0].Start.TimeOfDay == log.Start.TimeOfDay &&
                     (s[0].End.TimeOfDay - log.End.TimeOfDay).Duration().TotalSeconds <= 15)).ToList();
                if (candidates.Count == 1)
                {
                    match = candidates[0];
                    if (log.Estimated && !match[0].Estimated)
                    {
                        log.End = match[0].Start + (log.End - log.Start);
                        log.Start = match[0].Start;
                    }
                }
            }
            if (match == null) sessions.Add([log]);
            else match.Add(log);
        }
        foreach (var report in all.Where(x => x.Report).OrderBy(x => x.End))
        {
            var file = Path.GetFileName(report.Source);
            var match = sessions.FirstOrDefault(s => s.Any(x => x.Clues.Any(line => line.Contains(file))));
            match ??= sessions.FirstOrDefault(s => s.Any(x => x.Report && x.End == report.End &&
                !report.Estimated && !x.Estimated && x.Source.StartsWith("crash-reports/") && report.Source.StartsWith("crash-reports/")));
            if (match == null && !report.Estimated)
            {
                var candidates = sessions.Where(s => s.Any(x => !x.Report && (x.Crash || !x.Stop) &&
                    x.Start <= report.End.AddSeconds(1) && Near(x.End, report.End, x.Crash ? 15 : 4)) &&
                    s.All(x => !x.Report || Near(x.End, report.End, 2))).ToList();
                if (candidates.Count == 1) match = candidates[0];
            }
            if (match == null) sessions.Add([report]);
            else match.Add(report);
        }
        foreach (var launch in launches.OrderBy(x => x.Start))
        {
            var launchId = launch.Start.UtcTicks.ToString(CultureInfo.InvariantCulture);
            var diag = launch.Launch;
            if (launch.Cancelled && launch.ProcessId == null && launch.Code == null)
            {
                // 准备阶段没有游戏进程，不能按时间吞掉其他启动器的日志。
                sessions.Add([new RunEvidence { Source = "管理器启动记录", Cancelled = true, Start = launch.Start,
                    End = launch.End ?? launch.Start, LaunchId = launchId, Clues = ["在创建游戏进程前取消"] }]);
                continue;
            }
            if (!launch.Cancelled && diag != null && (!diag.PrecheckPassed || !diag.ProcessStarted))
            {
                // 预检失败从未创建 Java 进程：这是独立的管理器证据，不能按时间并入附近日志
                // （附近日志可能来自外部启动器），也不声称成功创建了 Java。
                var clues = new List<string>();
                foreach (var line in (diag.FailureDetail ?? "").Split('\n',
                             StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    if (clues.Count < 12 && SessionLogFilter.Clean(line).Length > 0) clues.Add(line);
                if (clues.Count == 0 && !string.IsNullOrWhiteSpace(diag.FailureLabel)) clues.Add(diag.FailureLabel);
                clues.Add("未创建 Java 进程（启动前检查未通过）");
                sessions.Add([
                    new RunEvidence
                    {
                        Source = "管理器启动记录", Launch = false, Crash = true, Early = true,
                        Start = launch.Start, End = launch.End ?? launch.Start, StateKey = launch.StateKey,
                        LaunchId = launchId, FailureKind = diag.FailureKind ?? "precheck-failed",
                        FailureLabel = diag.FailureLabel ?? "启动前检查未通过", Clues = clues
                    }
                ]);
                continue;
            }
            var evidence = new RunEvidence
            {
                Source = "管理器启动记录", Launch = true, Start = launch.Start, End = launch.End ?? launch.Start,
                Cancelled = launch.Cancelled, StateKey = launch.StateKey, ExitCode = launch.Code, LaunchId = launchId,
                Clues = launch.Code == null ? ["管理器已启动 Java 进程"] : [$"Java 进程退出码 {launch.Code}"]
            };
            if (launch.WindowShown is { } shown)
                evidence.Clues.Add($"游戏窗口出现于 {shown:HH:mm:ss}，启动后 {(shown - launch.Start).TotalSeconds:F1} 秒");
            var matches = sessions.Where(s => !s.Any(x => x.Source == evidence.Source) &&
                s[0].Start >= launch.Start.AddSeconds(-1) && Near(s[0].Start, launch.Start, 90) &&
                (launch.End == null || s[0].End <= launch.End.Value.AddSeconds(3))).ToList();
            if (matches.Count == 1)
            {
                // 只有管理器完整观察了进程退出，且期间没有另一次启动，才把启动前组合归给日志会话。
                // 否则仍保留管理器启动证据，但把 StateKey 留空，避免把外部启动的日志当成已知组合。
                var observed = launch.End != null && launch.Code != null;
                var overlapped = launch.End != null && launches.Any(x => !ReferenceEquals(x, launch) &&
                    x.Start <= launch.End.Value && (x.End ?? DateTimeOffset.MaxValue) >= launch.Start);
                if (!observed || overlapped) evidence.StateKey = null;
                matches[0].Add(evidence);
            }
            else sessions.Add([evidence]);
        }
        return sessions.Select(Combine).OrderByDescending(x => x.End).ToList();
    }

    private static List<GameRun> Enrich(List<GameRun> runs, List<LaunchRecord> launches, UpdateStore store, CancellationToken ct)
    {
        if (runs.Count == 0) return runs;
        var launchById = new Dictionary<string, LaunchRecord>(StringComparer.Ordinal);
        foreach (var launch in launches)
            launchById[launch.Start.UtcTicks.ToString(CultureInfo.InvariantCulture)] = launch;
        var snapshots = new Dictionary<string, Snapshot?>(StringComparer.Ordinal);
        Snapshot? SnapshotOf(string key)
        {
            if (!snapshots.TryGetValue(key, out var snapshot)) snapshots[key] = snapshot = store.SnapshotForState(key);
            return snapshot;
        }
        var result = new List<GameRun>(runs.Count);
        var successes = new List<GameRun>();
        foreach (var run in runs.OrderBy(x => x.Start).ThenBy(x => x.End))
        {
            ct.ThrowIfCancellationRequested();
            if (run.Result == RunResult.Success)
            {
                successes.Add(run);
                result.Add(run);
                continue;
            }
            if (run.Result != RunResult.Failure || run.LaunchId == null)
            {
                // 外部启动/仅日志的运行没有启动时配置证据，不做差异推断。
                result.Add(run);
                continue;
            }
            var baseline = successes.Where(x => x.Start < run.Start)
                .OrderByDescending(x => x.End).ThenByDescending(x => x.Start).FirstOrDefault();
            if (baseline == null)
            {
                result.Add(run with { Summary = run.Summary + " · 此前没有成功证据运行，无法对比" });
                continue;
            }
            launchById.TryGetValue(run.LaunchId, out var currentLaunch);
            LaunchRecord? baselineLaunch = null;
            if (baseline.LaunchId != null) launchById.TryGetValue(baseline.LaunchId, out baselineLaunch);
            var comparison = RunComparisonBuilder.Compare(baseline.Start,
                run.StateKey, run.StateKey == null ? null : SnapshotOf(run.StateKey),
                baseline.StateKey, baseline.StateKey == null ? null : SnapshotOf(baseline.StateKey),
                currentLaunch?.Launch, baselineLaunch?.Launch, baseline.LaunchId == null);
            result.Add(run with { Comparison = comparison, Summary = run.Summary + " · " + comparison.Describe() });
        }
        return result.OrderByDescending(x => x.End).ToList();
    }

    private static GameRun Combine(List<RunEvidence> entries)
    {
        var world = entries.Any(x => x.World);
        var ready = world || entries.Any(x => x.Ready);
        var stopped = entries.Any(x => x.Stop || x.ExitCode == 0 && ready);
        var cancelled = entries.Any(x => x.Cancelled);
        var crash = !cancelled && entries.Any(x => x.Crash || x.ExitCode is not (null or 0));
        var status = cancelled ? RunStatus.Cancelled : crash ? ready || entries.Any(x => x.Runtime) ? RunStatus.RuntimeCrash :
            entries.Any(x => x.Early || x.Launch) ? RunStatus.LaunchFailure : RunStatus.Crash :
            stopped && ready ? RunStatus.Stopped : world ? RunStatus.World : ready ? RunStatus.Started : RunStatus.Unknown;
        var explicitEvidence = entries.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.FailureKind));
        var exitCode = entries.Select(x => x.ExitCode).FirstOrDefault(x => x != null);
        var details = explicitEvidence == null ? [] : explicitEvidence.Clues
            .Where(x => x != "未创建 Java 进程（启动前检查未通过）").ToArray();
        var failure = crash ? FailureClassifier.Classify(entries.SelectMany(x => x.Clues).Select(SessionLogFilter.Clean), exitCode,
            explicitEvidence?.FailureKind, explicitEvidence?.FailureLabel, details) : null;
        var summary = failure?.Label ?? status switch
        {
            RunStatus.Cancelled => "用户取消了本次启动",
            RunStatus.Stopped => world ? "已进入世界 · 正常退出" : "启动完成 · 正常退出",
            RunStatus.Unknown => "未发现明确的启动完成或崩溃证据",
            _ => "未确认退出结果"
        };
        var timed = entries.Where(x => x.Report && !x.Estimated).ToList();
        var end = timed.Count > 0 ? timed.Max(x => x.End) : entries.Max(x => x.End);
        return new(entries.Min(x => x.Start), end, status, entries.All(x => x.Estimated), world, summary,
            entries.Select(x => x.Source).Distinct().ToArray(),
            entries.OrderByDescending(x => x.Report).SelectMany(x => x.Clues).Select(SessionLogFilter.Clean).Where(x => x.Length != 0).Distinct().ToArray(),
            entries.Select(x => x.StateKey).FirstOrDefault(x => x != null))
        {
            Failure = failure,
            LaunchId = entries.Select(x => x.LaunchId).FirstOrDefault(x => x != null)
        };
    }
}
