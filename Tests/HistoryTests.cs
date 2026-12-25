using System.IO.Compression;
using SweetPotatoManager.Services.Updates;

internal static class HistoryTests
{
    public static void Run(string root, Action<bool, string> check)
    {
        Directory.CreateDirectory(root);
        var store = new UpdateStore(root);
        string revision = new('e', 40);
        var engine = new UpdateEngine(root, new Fake(revision));
        void Put(string path, string text)
        {
            var file = store.Resolve(path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            if (file.EndsWith(".gz"))
            {
                using var gzip = new GZipStream(File.Create(file), CompressionMode.Compress);
                using var writer = new StreamWriter(gzip);
                writer.Write(text);
            }
            else File.WriteAllText(file, text);
        }
        var heapRoot = Path.Combine(root, "heap-test");
        var at = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 25)));
        Put("heap-test/logs/latest.log", "[2512月2026 12:00:01.000] [main/INFO] ModLauncher running:\n" +
            "[2512月2026 12:00:02.000] [Render thread/INFO] Caught error loading resourcepacks\n" +
            "java.util.concurrent.CompletionException: java.lang.OutOfMemoryError: Java heap space REDACTME\n" +
            "Caused by: java.lang.OutOfMemoryError: Java heap space\n");
        new LaunchRecord(at, End: at.AddMinutes(2), Code: -1).Write(heapRoot);
        var heapStore = new UpdateStore(heapRoot);
        check(RunHistory.Scan(heapStore, default).Runs.Single().Failure?.Code == "java-memory" &&
            !File.ReadAllText(heapStore.Resolve(".sweetpotato/updates/run-index-v1.json", true)).Contains("REDACTME"),
            "heap exhaustion before a crash banner explains nonzero exit without retaining payload");
        File.AppendAllText(Path.Combine(heapRoot, "logs/latest.log"), "[2512月2026 12:01:58.000] [Render thread/INFO] Stopping!\n");
        new LaunchRecord(at, End: at.AddMinutes(2), Code: 0).Write(heapRoot);
        check(RunHistory.Scan(heapStore, default).Runs.Single().Failure == null,
            "recovered resource reload does not force a crash classification");
        Put("version.txt", revision);
        const string mod = "mods/Casino-1.1.5.jar";
        Put(mod, "first");
        var first = store.Read(mod)!;
        var save = engine.CaptureLaunchState(default);
        store.Preserve(mod, first);
        Put(mod, "second");
        var second = engine.CaptureLaunchState(default);
        Put(mod, "first");
        var again = engine.CaptureLaunchState(default);
        check(save == again && second != save && store.Snapshots().Count() == 2, "A-B-A reuses the complete inventory");
        var t = new DateTimeOffset(2026, 12, 14, 15, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 14)));
        Snapshot Make(string name, Artifact? value) => new(name, t, false, revision, new() { [mod] = value }, new());
        using (store.Lock())
        {
            store.Record(Make("应用前备份", null));
            store.Record(Make("应用前备份", first));
            store.Record(Make("应用前备份", first));
            store.Record(Make("应用前备份", first));
        }
        var versions = engine.History(mod);
        check(versions.Count == 2 && versions.Single(x => x.Current).File?.Blob == first.Blob &&
            versions.Count(x => x.Missing == 1) == 1, "file versions aggregate by hash, skip absence and verify the path");
        var hash = UpdateStore.StateKey(new("本地清单", t, true, revision, new() { [mod] = first }, new() { [mod] = first }));
        check(hash != save, "managed baseline contributes to inventory identity");
        string Pinned(string commit)
        {
            var pinned = first with { Commit = commit };
            return UpdateStore.StateKey(new("本地清单", t, true, revision, new() { [mod] = pinned }, new() { [mod] = pinned }));
        }
        check(Pinned(revision) == Pinned(new string('a', 40)), "republished identical blobs reuse the same combination");
        File.Move(store.Resolve(mod), store.Resolve(mod + ".disabled"));
        check(engine.CaptureLaunchState(default) != save, "disabled path changes the state key");
        var disabled = engine.History(view: HistoryView.Versions).Single(x => x.CanEnable);
        var enable = engine.PreviewHistory(disabled with { Enable = true }, _ => {}, default);
        check(enable.Selected.Single().Before == mod + ".disabled" && enable.Selected.Single().After == mod &&
            !enable.Selected.Single().NeedsBytes, "disabled file can be re-enabled through a scoped preview");
        Put(mod, "external");
        try
        {
            engine.PreviewHistory(disabled with { Enable = true }, _ => {}, default);
            throw new Exception("expected collision");
        }
        catch (IOException) { check(File.ReadAllText(store.Resolve(mod)) == "external", "enable rejects an occupied path"); }
        File.Delete(store.Resolve(mod));
        File.Delete(store.Resolve(mod + ".disabled"));
        File.WriteAllText(store.ObjectPath(first.Blob), "damaged");
        check(engine.History(mod).All(x => x.Missing == 1), "a damaged cache never advertises offline restore");
        store.Record(Make("应用前备份", first with { Commit = revision }) with { Time = DateTimeOffset.Now.AddMinutes(1) });
        check(engine.History(mod).Single(x => x.File!.Blob == first.Blob).Remote == 1, "remote only original requires download");

        var log = "[1412月2026 15:00:04.200] [main/INFO] ModLauncher running: args [--accessToken, REDACTME]\n" +
            "[1412月2026 15:00:05.000] [Render thread/FATAL] OK\n" +
            "[1412月2026 15:00:09.000] [Render thread/ERROR] Game crashed! Crash report saved to crash-2026-12-14_15.00.09-client.txt";
        Put("logs/2026-12-14-1.log.gz", log);
        Put("logs/debug-1.log.gz", log);
        foreach (var kind in new[] { "client", "fml" })
            Put($"crash-reports/crash-2026-12-14_15.00.09-{kind}.txt",
                "---- Minecraft Crash Report ----\nTime: 2026-12-14 15:00:09\nDescription: Mod 'iris' failed while registering config options.\n" +
                "java.lang.NullPointerException: Mod with id iris not found in ModList\n at foo.sodium.ConfigLoaderForge.get");
        Put("logs/2026-12-14-2.log.gz", "[15:04:10] [main/INFO] ModLauncher running:\n[15:05:12] [Render thread/FATAL] OK");
        Put("logs/2026-12-14-3.log.gz", "[23:59:59] [main/INFO] ModLauncher running:\n[00:01:12] [Render thread/INFO] Game took 73 seconds to start\n" +
            "[00:01:22] [Render thread/INFO] Stopping!");
        Put("logs/latest.log", "[15Dec2026 11:30:22.230] [Render thread/INFO] Joined the world\n" +
            "[15Dec2026 11:30:23.240] [Render thread/INFO] [CHAT] Game crashed!");
        Put("hs_err_pid1.log", "# There is insufficient memory for the Java Runtime Environment to continue.\n" +
            "Time: Tue Dec 15 11:00:05 2026 elapsed time: 18.999 seconds");
        var scan = RunHistory.Scan(store, default);
        check(scan.Parsed == 8 && scan.Runs.Count == 5 && scan.Skipped.Count == 0, "external latest, gzip, FML, JVM and debug logs reconstruct sessions");
        var iris = scan.Runs.Last();
        check(iris.Sources.Length == 4 && iris.Status == RunStatus.LaunchFailure && iris.Summary.Contains("Sodium") &&
            !iris.Summary.Contains("写入") && iris.StateKey == null, "one crash merges four sources without inferred file association");
        check(scan.Runs[0].Status == RunStatus.World && scan.Runs[1].Summary.Contains("本机内存") &&
            scan.Runs[1].Status == RunStatus.Crash &&
            scan.Runs[2].Status == RunStatus.Stopped && scan.Runs[2].End.Date > scan.Runs[2].Start.Date &&
            scan.Runs[3].Status == RunStatus.Unknown, "positive milestones, chat, JVM, midnight and inconclusive FATAL");
        check(!File.ReadAllText(store.Resolve(".sweetpotato/updates/run-index-v1.json", true)).Contains("REDACTME") &&
            RunHistory.Scan(store, default).Parsed == 0, "index skips unchanged inputs and never stores launch arguments");
        File.AppendAllText(store.Resolve("logs/latest.log"), "\n[15Dec2026 11:32:23.220] [Render thread/ERROR] Game crashed!");
        var next = RunHistory.Scan(store, default);
        check(next.Parsed == 1 && next.Runs.First().Status == RunStatus.RuntimeCrash, "rescan only changed log, crash overrides world evidence");
        Put("logs/debug.log", "[2026-12-15 13:15:00] [main/INFO] ModLauncher running:\n" +
            "[2026-12-15 13:17:00] [Render thread/INFO] Game took 120 seconds to start");
        var launch = t.AddHours(22).AddMinutes(15);
        new LaunchRecord(launch, save, launch.AddMinutes(3), 0).Write(root);
        var timeline = engine.Timeline(default);
        var all = timeline.Groups.SelectMany(g => g.Events).ToList();
        check(all.Single(x => x.Run?.StateKey == save).Target?.StateKey == save &&
            all.Where(x => x.Run != null && x.Run.StateKey == null).All(x => x.Target == null),
            "only launch-time inventories link a run to a restore point");
        check(all.Count(x => x.Summary.Contains("执行结果未知")) == 5, "legacy backup events survive without invented success");
        TimelineEvent Event(int n, RunStatus status) => new(t.AddMinutes(n), "", "失败摘要", [],
            iris with { Status = status, End = t.AddMinutes(n) });
        var groups = TimelineGroup.Group([Event(0, RunStatus.Started), Event(1, RunStatus.Stopped), Event(2, RunStatus.World),
            new(t.AddMinutes(3), "备份", "", []), Event(4, RunStatus.Started), Event(5, RunStatus.LaunchFailure),
            Event(6, RunStatus.LaunchFailure), new(t.AddMinutes(7), "回退", "", []), Event(8, RunStatus.LaunchFailure)]);
        check(groups.Select(x => x.Events.Count).SequenceEqual([1, 1, 2, 1, 1, 3]) &&
            groups[2].Summary.Contains("× 2") && groups[^1].Title.Contains("3 次"), "success and failure streaks stop at changes or opposite results");
        var pending = store.Resolve(".sweetpotato/updates/pending.json", true);
        var committed = new Installation { Applied = revision };
        store.Commit(committed, [], (_, _) => { });
        var interrupted = new Journal(committed.Revision, [], Make("应用前备份", first), "更新");
        UpdateStore.Save(pending, interrupted);
        store.Recover();
        UpdateStore.Save(pending, interrupted);
        store.Recover();
        var op = store.Operations().Single();
        check(op.Result == OperationResult.Committed && File.Exists(Path.Combine(store.History, op.Backup!)),
            "replaying interrupted history publication produces one successful event and backup");
    }
}
