using System.Text.Json;

namespace SweetPotatoManager.Services.Updates;

public enum RunStatus { Unknown, Started, World, Stopped, LaunchFailure, RuntimeCrash, Crash }
public enum RunResult { Unknown, Success, Failure }
public sealed record GameRun(DateTimeOffset Start, DateTimeOffset End, RunStatus Status, bool Estimated,
    bool World, string Summary, string[] Sources, string[] Evidence, string? StateKey)
{
    public RunResult Result => Status switch
    {
        RunStatus.Unknown => RunResult.Unknown,
        RunStatus.Started or RunStatus.World or RunStatus.Stopped => RunResult.Success,
        _ => RunResult.Failure
    };
    public string Label => Status switch
    {
        RunStatus.Started => "已启动", RunStatus.World => "已进入世界", RunStatus.Stopped => "正常退出",
        RunStatus.LaunchFailure => "启动失败", RunStatus.RuntimeCrash => "运行中崩溃",
        RunStatus.Crash => "游戏异常退出", _ => "证据不足"
    };
}

public sealed record RunScan(List<GameRun> Runs, int Parsed, List<string> Skipped);
public sealed record LaunchRecord(DateTimeOffset Start, string? StateKey, DateTimeOffset? End = null, int? Code = null)
{
    public void Write(string root)
    {
        var store = new UpdateStore(root);
        UpdateStore.Save(store.Resolve($".sweetpotato/updates/launches/{Start.UtcTicks}.json", true), this);
    }
}

public static class RunHistory
{
    private sealed record Indexed(long Size, long Modified, RunEvidence[] Runs);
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
                if (!previous.TryGetValue(path, out var entry) || entry.Size != size || entry.Modified != stamp)
                {
                    entry = new(size, stamp, GameLog.Read(file, path, ct));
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
        return new(Merge(next.Values.SelectMany(x => x.Runs).ToList(), launches), parsed, skipped);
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
            var evidence = new RunEvidence { Source = "管理器启动记录", Launch = true,
                Start = launch.Start, End = launch.End ?? launch.Start, StateKey = launch.StateKey, ExitCode = launch.Code,
                Clues = launch.Code == null ? ["管理器已启动 Java 进程"] : [$"Java 进程退出码 {launch.Code}"] };
            var matches = sessions.Where(s => !s.Any(x => x.Source == evidence.Source) &&
                s[0].Start >= launch.Start.AddSeconds(-1) && Near(s[0].Start, launch.Start, 90) &&
                (launch.End == null || s[0].End <= launch.End.Value.AddSeconds(3))).ToList();
            if (matches.Count == 1)
            {
                // Do not attribute a nearby external run when the manager stopped observing the process.
                if (launch.End == null || launches.Any(x => x != launch && x.Start >= launch.Start && x.Start <= launch.End))
                    evidence.StateKey = null;
                matches[0].Add(evidence);
            }
            else sessions.Add([evidence]);
        }
        return sessions.Select(Combine).OrderByDescending(x => x.End).ToList();
    }

    private static GameRun Combine(List<RunEvidence> entries)
    {
        var world = entries.Any(x => x.World);
        var ready = world || entries.Any(x => x.Ready);
        var stopped = entries.Any(x => x.Stop || x.ExitCode == 0 && ready);
        var crash = entries.Any(x => x.Crash || x.ExitCode is not (null or 0));
        var status = crash ? ready || entries.Any(x => x.Runtime) ? RunStatus.RuntimeCrash :
            entries.Any(x => x.Early || x.Launch) ? RunStatus.LaunchFailure : RunStatus.Crash :
            stopped && ready ? RunStatus.Stopped : world ? RunStatus.World : ready ? RunStatus.Started : RunStatus.Unknown;
        var summary = crash ? GameLog.Diagnosis(entries) : status switch
        {
            RunStatus.Stopped => world ? "已进入世界 · 正常退出" : "启动完成 · 正常退出",
            RunStatus.Unknown => "未发现明确的启动完成或崩溃证据",
            _ => "未确认退出结果"
        };
        var timed = entries.Where(x => x.Report && !x.Estimated).ToList();
        var end = timed.Count > 0 ? timed.Max(x => x.End) : entries.Max(x => x.End);
        return new(entries.Min(x => x.Start), end, status, entries.All(x => x.Estimated), world, summary,
            entries.Select(x => x.Source).Distinct().ToArray(),
            entries.OrderByDescending(x => x.Report).SelectMany(x => x.Clues).Distinct().ToArray(),
            entries.Select(x => x.StateKey).FirstOrDefault(x => x != null));
    }
}
