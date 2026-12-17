using SweetPotatoManager.Services.Updates;

internal static class TimelineTests
{
    internal static async Task Run(string root, Action<bool, string> check)
    {
        const string file = "mods/Orbit-1.0.jar";
        const string extra = "mods/personal.jar";
        string a = new('a', 40), b = new('b', 40);
        var store = new UpdateStore(root);
        Directory.CreateDirectory(store.Resolve("mods"));
        void Put(string path, string text) => File.WriteAllText(store.Resolve(path), text);
        Put("version.txt", a);
        Put(file, "first");
        var old = store.Read(file)! with { Id = "orbit_mod", DisplayName = "Planetary", Version = "1.0", Commit = a };
        using (store.Lock()) store.Commit(new Installation { Applied = a, Files = { [file] = old } }, [], (_, _) => { });
        var remote = new Fake(b);
        remote.Add(file, "second");
        var engine = new UpdateEngine(root, remote);
        var initial = engine.Timeline(default).Current!;
        Task<UpdatePlan> Scan() => engine.CheckAsync(false, _ => { }, default);
        Task<HistoryEntry> Apply(UpdatePlan plan) => engine.ApplyAsync(plan, _ => { }, default);
        UpdatePlan Restore(HistoryEntry point) => engine.PreviewHistory(point, _ => { }, default);
        Operation Latest() => store.Operations().OrderByDescending(x => x.Time).First();
        var firstUpdate = await Scan();
        await Apply(firstUpdate);
        var result = engine.Timeline(default);
        var updated = result.Current!;
        check(result.Filter(new(Type: EventType.Operation)).First().Title == "已更新 Orbit",
            "one-file event names the actual component and action");
        check(updated.StateKey != initial.StateKey && Latest().FromState == initial.StateKey && Latest().ToState == updated.StateKey,
            "verified release records the actual before and after states");
        var restore = Restore(initial);
        check(store.Current().ModStateKey == updated.StateKey && store.Read(file)?.Blob != old.Blob,
            "preview leaves files and current state untouched");
        var undo = await Apply(restore);
        var history = engine.Timeline(default);
        check(history.Current != null && history.Current.StateKey == initial.StateKey && history.Current.Time == initial.Time &&
            store.Current().Applied == a && store.Current().Files[file].Id == old.Id &&
            history.Filter(new(Type: EventType.Combination)).Count == 2, "full restore preserves creation time and reuses the old baseline");
        check(undo.Outcome == "已切换至历史组合" && Latest().RequestedState == initial.StateKey && Latest().ToState == initial.StateKey &&
            history.Groups.Any(x => x.Title == "已切换至历史组合" && x.Events[0].Target?.Path == undo.Path),
            "switch back retains audit record and its own undo");
        check(history.Filter(new("orbit_mod", EventType.Version)).Single().Events[0].Target?.File?.Blob == old.Blob &&
            history.Filter(new("Planetary", EventType.Version)).Count == 1 &&
            history.Filter(new("Orbit", EventType.Version)).Count == 2, "version search accepts ID, name and filename");
        await Apply(Restore(undo));
        check(store.Current().ModStateKey == updated.StateKey && store.Current().Applied == b,
            "undo returns to the pre-switch state with no new combination");
        Put(extra, "keep");
        var withExtra = Restore(initial);
        check(withExtra.Items.Single(x => x.Name == extra).Review && !withExtra.Selected.Any(x => x.Name == extra),
            "additional personal Mod requires explicit consent");
        await Apply(withExtra);
        var mixed = engine.Timeline(default).Current!;
        check(mixed.StateKey != initial.StateKey && Latest().RequestedState == initial.StateKey &&
            Latest().ToState == mixed.StateKey && store.ReadApplied() == b && File.Exists(store.Resolve(extra)),
            "keeping extra file records actual partial result without adopting the requested release");
        var finish = Restore(initial);
        await Apply(finish.ForSelection(finish.Items));
        check(store.Current().ModStateKey == initial.StateKey && !File.Exists(store.Resolve(extra)),
            "explicitly disabling the extra completes the original state");
        remote.Add("mods/Fork.jar", "branch");
        var branch = await Scan();
        await Apply(branch.ForSelection(branch.Items.Where(x => x.Name.EndsWith("Fork.jar"))));
        check(Latest().FromState == initial.StateKey && Latest().ToState != updated.StateKey,
            "new change diverges from the verified historical state");
        var fromBranch = Restore(updated);
        var partial = await Apply(fromBranch.ForSelection(fromBranch.Items.Where(x => x.Name == file)));
        check(partial.Outcome == "已部分恢复" && Latest().RequestedState == updated.StateKey && Latest().ToState != updated.StateKey &&
            File.Exists(store.Resolve("mods/Fork.jar")), "single selection cannot falsely switch an entire state");
        var live = store.Current().ModStateKey;
        var before = store.Read(file);
        var interrupted = Restore(partial);
        try
        {
            await engine.ApplyAsync(interrupted, t =>
            {
                if (t.Phase == "核验实际组合") throw new IOException("verification failed");
            }, default);
            throw new Exception("expected failed verification");
        }
        catch (IOException) { }
        check(store.Current().ModStateKey == live && store.Read(file) == before &&
            Latest().Result == OperationResult.RolledBack && Latest().ToState == null,
            "verification failure rolls back bytes and never advances state or reports a switch");
        var manual = Restore(initial);
        await engine.ApplyAsync(manual.ForSelection(manual.Items), t =>
        {
            if (t.Phase == "核验实际组合") Put(extra, "external");
        }, default);
        check(Latest().ToState != initial.StateKey && store.ReadApplied() == b && store.Current().ModStateKey == engine.Timeline(default).Current?.StateKey,
            "new unrelated file during writes is reflected by verification");
        Put(extra, "changed after");
        var timeline = engine.Timeline(default);
        check(timeline.Current?.StateKey != store.Current().ModStateKey &&
            timeline.Filter(new(Type: EventType.Combination)).Count(g => g.Events[0].Target?.Current == true) == 1,
            "fresh scan supersedes stale persisted pointer after external edits");
        check(timeline.Filter(new(Errors: true)).All(g => g.Events.All(x => x.Warning)) &&
            timeline.Filter(new(Offline: true)).All(g => g.Events.All(x => x.CanPreview(true))) &&
            timeline.Filter(new(Type: EventType.Operation)).Count == store.Operations().Count(),
            "filters respect operation and verified preview scope");
        var day = new DateTimeOffset(DateTime.Today);
        TimelineEvent Run(int minute, string? state = null)
        {
            var time = day.AddMinutes(minute);
            return new(time, "已启动", "", [], new(time, time, RunStatus.Started, false, false, "", [], [], state)) { Type = EventType.Run };
        }
        var grouped = TimelineGroup.Group([Run(-1), Run(1), Run(2, a), Run(3, a), Run(4, b), Run(5), Run(6),
            new(day.AddMinutes(7), "配置备份", "", []) { Type = EventType.Backup }, Run(8)]);
        var filtered = new HistoryTimeline(grouped, new([], 0, []), null, []).Filter(new(Type: EventType.Run));
        check(filtered.Select(x => x.Events.Count).SequenceEqual([1, 2, 1, 2, 1, 1]),
            "midnight, known vs unknown, state changes and hidden backups split streaks");
        var hits = new HistoryTimeline(TimelineGroup.Group([Run(1) with { Summary = "A" }, Run(2),
            Run(3) with { Summary = "A" }]), new([], 0, []), null, []).Filter(new("A"));
        check(hits.Count == 2 && hits.All(x => !x.Multiple), "filtered hits never invent a consecutive run");

        var after = UpdateStore.Load<Snapshot>(timeline.Current!.Path);
        var original = new Snapshot("应用前备份", DateTimeOffset.Now, false, b, new(), new(), updated.StateKey);
        var journal = new Journal(store.Current().Revision, [], original, "回退", initial.StateKey, after);
        var pending = store.Resolve(".sweetpotato/updates/pending.json", true);
        var committed = store.Current();
        // Simulate publication after installed.json is saved but before the audit event is written.
        committed.Revision = Guid.NewGuid().ToString("N");
        committed.ModStateKey = timeline.Current.StateKey;
        UpdateStore.Save(store.Resolve(".sweetpotato/updates/installed.json", true), committed);
        UpdateStore.Save(pending, journal with { Revision = committed.Revision });
        check(engine.Timeline(default).Current == null && store.HasJournal, "browsing a pending transaction never guesses current state or replays it");
        store.Recover();
        var replay = store.Operations().Single(op => op.Backup?.Contains(committed.Revision) == true);
        check(replay.FromState == updated.StateKey && replay.ToState == timeline.Current.StateKey &&
            replay.RequestedState == initial.StateKey && replay.Time == after.Time, "committed journal republishes verified result, request and origin");

        const string renamed = "mods/Astronomy-2.0.jar";
        File.Delete(store.Resolve(file));
        using (var zip = System.IO.Compression.ZipFile.Open(store.Resolve(renamed), System.IO.Compression.ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("fabric.mod.json").Open()))
            writer.Write("""{"id":"orbit_mod","name":"Planetary","version":"2.0"}""");
        var library = engine.Timeline(default);
        var orbit = library.Filter(new(renamed, EventType.Version));
        check(orbit.Count == 2 && orbit.All(x => x.Events[0].ModId == "orbit_mod"),
            "stable ID links renamed Fabric version and previous published Mod");
        var previous = orbit.Single(x => x.Events[0].Target?.File?.Blob == old.Blob).Events[0].Target!;
        var restoreFull = Restore(initial);
        check(restoreFull.Risk().Contains(renamed) && restoreFull.ForSelection(restoreFull.Items).Risk() == "",
            "combination risk follows the actual independent selection of extra copies");
        var restoreOne = Restore(previous);
        check(restoreOne.Items.Single().Name == file && restoreOne.Risk().Contains("可能重复加载") &&
            restoreOne.Risk().Contains(renamed) && restoreOne.ValidateSelection() == null,
            "single version preview warns and leaves new filename outside selection");
        await Apply(restoreOne);
        check(File.Exists(store.Resolve(renamed)) && store.Read(file)?.Blob == old.Blob && Latest().RequestedState == null,
            "single version writes only its own file and records actual result");
        const string another = "mods/Moved.jar";
        var last = engine.Timeline(default).Current!;
        File.Move(store.Resolve(renamed), store.Resolve(another));
        var moved = engine.Timeline(default);
        var match = moved.Filter(new(renamed, EventType.Version));
        check(match.Any(x => x.Events[0].Target?.OnlyPath == another) &&
            moved.Groups.Single(x => x.Events[0].Target?.StateKey == last.StateKey && x.Events[0].Type == EventType.Combination).Events[0].Target?.Missing == 0 &&
            Restore(last).Items.Single(x => x.After == renamed) is { Cached: true, NeedsBytes: false },
            "renamed identical bytes remain searchable and verified for offline restore");
        var renamePlan = Restore(last);
        check(renamePlan.Risk().Contains(another) && !renamePlan.ForSelection(renamePlan.Items).Risk().Contains(another) &&
            renamePlan.ForSelection(renamePlan.Items).Risk().Contains(file),
            "removing a renamed duplicate clears that warning but retains the other same-ID warning");
        File.Delete(store.Resolve(file));
        Put(file + ".disabled", "unrelated disabled version");
        var disabledPlan = Restore(initial);
        check(disabledPlan.Selected.Single().Before == null &&
            disabledPlan.Items.Single(x => x.Name == file + ".disabled") is { Kind: Change.Remove, Selected: false },
            "different bytes in an alternate path are an independent personal extra");
        await Apply(disabledPlan);
        check(File.ReadAllText(store.Resolve(file + ".disabled")) == "unrelated disabled version" &&
            store.Read(file)?.Blob == old.Blob && Latest().ToState != initial.StateKey,
            "restoring an enabled original keeps the unrelated disabled copy by default");
    }
}
