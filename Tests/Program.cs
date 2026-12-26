using SweetPotatoManager.Services;
using SweetPotatoManager.Services.Git;
using SweetPotatoManager.Services.Updates;
using System.Text;

if (args is ["--session-child"]) { SessionTests.Child(); return; }
var folder = Directory.CreateTempSubdirectory("sp-test-");
var root = folder.FullName;
try
{
    if (args is ["--verify-release", var releases])
    {
        var index = Path.Combine(releases, ReleaseService.Index);
        var signed = ReleaseService.Validate(await File.ReadAllBytesAsync(index),
            await File.ReadAllBytesAsync(index + ".sig"), AppInfo.Version, true, [], ReleaseService.Key);
        await ReleaseService.Verify(Path.Combine(releases, signed.Latest.FileName), signed.Latest, default);
        Console.WriteLine("Verified signed release " + signed.Tag);
        return;
    }
    if (args is ["--check-live-release"])
    {
        var signed = await ReleaseService.Discover(false, default);
        if (signed.Tag != AppInfo.Version) throw new InvalidDataException("Unexpected release: " + signed.Tag);
        Console.WriteLine("Verified live index " + signed.Tag);
        return;
    }
    if (args is ["--home-readonly", var clientRoot])
    {
        var liveStore = new UpdateStore(clientRoot);
        var list = HomeServer.Read(liveStore);
        var scan = RunHistory.Scan(liveStore,default,cache:false);
        var days = HomeDay.Build(scan.Runs, DateTimeOffset.Now);
        Console.WriteLine($"Home: {list.Length} servers, {scan.Runs.Count} runs, {scan.Skipped.Count} skipped, {days.Count(d=>d.Active)} active days, {days.Sum(d=>d.Crashes)} crashes, {days.Sum(d=>d.StartupFailures)} startup failures");
        return;
    }
    if (args is ["--runs", var instance])
    {
        var runs = RunHistory.Scan(new UpdateStore(instance), default, cache: false);
        Console.WriteLine($"{runs.Runs.Count} runs · {runs.Parsed} sources · {runs.Skipped.Count} skipped");
        foreach (var run in runs.Runs)
            Console.WriteLine($"{run.Start.LocalDateTime:MM-dd HH:mm:ss} — {run.End.LocalDateTime:HH:mm:ss} {run.Label} {run.Summary} ({run.Sources.Length})");
        return;
    }
    if (args is ["--diag-precheck", var precheckDir])
    {
        // 只做启动前检查，不创建 Java 进程；用于核对真实实例的依赖完整性。
        var target = Path.GetFullPath(precheckDir);
        var mcRoot = Directory.GetParent(target)?.Parent?.FullName ?? target;
        var env = new SweetPotatoManager.Services.Diagnostics.LaunchEnvironment(target, Path.GetFileName(target),
            "precheck", mcRoot, Path.Combine(target, "SweetPotatoClient.json"));
        var plan = SweetPotatoManager.Services.Diagnostics.LaunchPlanning.Build(env, "Precheck", 4096, null, null, "precheck");
        var java = plan.Diagnostics.Java;
        Console.WriteLine($"Precheck: {(plan.Success ? "OK" : "FAILED")} · java={java?.Version} {java?.Vendor} {java?.Architecture} · {java?.Source}");
        Console.WriteLine($"Reason: {java?.Reason}");
        Console.WriteLine($"classpath={plan.Diagnostics.Classpath.Length} · module={plan.Diagnostics.ModulePath.Length} · natives={plan.Diagnostics.NativeJars.Length} · assets={plan.Diagnostics.AssetsChecked}");
        foreach (var issue in plan.Diagnostics.Issues)
            Console.WriteLine($"{(issue.Blocking ? "ERROR" : "WARN")} [{issue.Kind}] {issue.Message}");
        return;
    }
    if (args.Contains("--live"))
    {
        var live = new RepositoryService();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var commit = await live.LatestAsync(timeout.Token);
        var list = await live.TreeAsync(commit, timeout.Token);
        Console.WriteLine($"{commit}: {list.Count} files, {list.Values.Count(f => f.Size != null)} sizes");
        var example = list.Values.First(x => x.SourcePath == ".gitattributes");
        var local = Path.Combine(root, "example");
        await live.DownloadAsync(example, local, 0, (_, _) => {}, timeout.Token);
        Check(UpdateStore.Verified(local, example), "pinned Git tree + raw + blob hash");
        var jar = list.Values.Where(x => Planner.Mod(x.SourcePath) && x.Size is > 0)
            .MinBy(x => x.Size)!;
        await live.DownloadAsync(jar, local, 0, (_, _) => {}, timeout.Token);
        Check(UpdateStore.Verified(local, jar), $"Mod bytes {jar.Size} + Git blob");
        if (args.Length > 1)
        {
            var installed = new UpdateStore(args[1]);
            var known = installed.Current();
            var inventory = installed.Enumerate("mods").Where(Planner.Mod)
                .ToDictionary(x => x, x => installed.Read(x)!, StringComparer.OrdinalIgnoreCase);
            var result = Planner.Build(args[1], known, commit, list, inventory, installed.Read, new(), false);
            var notes = await live.NotesAsync(known.Applied, commit, timeout.Token);
            GitNote.Assign(result, notes);
            ComponentDetails.Load(result, installed, timeout.Token);
            Console.WriteLine($"Git messages {notes.Count}, overview {result.Overview.Count}, icons {result.Items.Count(x => x.Info.Icon != null)}");
            foreach (var row in result.Items.Where(x => x.Notes.Count != 0))
                Console.WriteLine($"Matched {row.Title} {row.VersionText}: {string.Join(", ", row.Notes.Select(x => x.Sha[..8]))}");
            Check(result.Overview.Count + result.Items.Sum(x => x.Notes.Count) == result.Notes.Count,
                "actual commit attribution covers each note once");
            Console.WriteLine($"Preview {known.Applied} -> {commit}, {inventory.Count} local mods");
            foreach (var group in result.Items.GroupBy(x => x.Kind))
                Console.WriteLine($"{group.First().Action} {group.Count()}, default {group.Count(x => x.Selected)}, paired {group.Count(x => x.PairHint != "")}");
            Console.WriteLine("Default actions " + UpdatePlan.Describe(result.Selected));
        }
        return;
    }
    await ManagerUpdateTests.Run(Path.Combine(root, "manager-update"), Check);
    ConfigDraftTests.Run(Path.Combine(root, "settings"), Check);
    await SettingsTests.Run(Path.Combine(root, "settings-tests"), Check);
    await SessionTests.Run(Path.Combine(root, "session-tests"), Check);
    DiagnosticsTests.Run(Path.Combine(root, "diagnostics-tests"), Check);
    HomeTests.Run(Path.Combine(root,"home-tests"),Check);
    HistoryTests.Run(Path.Combine(root,"history-tests"), Check);
    await TimelineTests.Run(Path.Combine(root,"timeline-tests"), Check);
    string a = new('a', 40), b = new('b', 40);
    var remote = new Fake(b);
    var store = new UpdateStore(root);
    var engine = new UpdateEngine(root, remote);
    var baseline = new SweetPotatoManifest { Commit = a };
    void Put(string path, string content, bool managed = true)
    {
        var file = store.Resolve(path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        if (managed) baseline.Files[path] = new() { Blob = UpdateStore.Hash(file) };
    }
    Put("version.txt", a, false);
    Put("options.txt", "custom", false);
    Put("mods/user.jar", "personal", false);
    Put("mods/remove.jar", "remove");
    Put("mods/a.jar", "v1");
    Put("mods/b.jar", "v1b");
    Put("mods/c.jar", "old");
    Put("mods/d.jar", "prior");
    Put("mods/missing.jar", "missing");
    Put("tools/update.ps1", "line\n");
    Put("tools/update.ps1", "line\r\n", false);
    Put("config/game.toml", "key=1");
    File.Move(store.Resolve("mods/c.jar"), store.Resolve("mods/c.jar.disabled"));
    File.Delete(store.Resolve("mods/missing.jar"));
    new ManifestStore(root).Save(baseline);
    remote.Add("mods/a.jar", "v2");
    remote.Add("mods/b.jar", "v2b");
    remote.Add("mods/c.jar", "fresh");
    remote.Add("mods/missing.jar", "missing");
    remote.Add("tools/update.ps1", "line\n");
    remote.Add("config/game.toml", "key=1");
    remote.Add("mods/new.jar", "added");

    Task<UpdatePlan> Scan() => engine.CheckAsync(false, _ => { }, default);
    Task Apply(UpdatePlan p) => engine.ApplyAsync(p, _ => { }, default);
    remote.FailNotes = true;
    var offline = await Scan();
    Check(offline.Items.Count > 0 && offline.Notes.Count == 0, "optional Git messages can be unavailable");
    remote.FailNotes = false;
    var p = await Scan();
    Check(p.NewRelease && store.ReadApplied() == a && remote.Requests.Count == 0, "preview does not download or advance");
    Check(p.Items.Any(x => x.Kind == Change.Add && x.Name == "mods/missing.jar" && !x.Selected) &&
        p.Items.Any(x => x.Kind == Change.Disable && x.Personal && x.Selectable && !x.Selected), "missing and local");
    Check(!p.Items.Any(x => x.Name.StartsWith("tools")), "CRLF isolation");
    foreach (var row in p.Items) row.Selected = row.Name == "mods/a.jar";
    p.Items.Single(x => x.Name == "mods/b.jar" && x.Kind == Change.Add).Ignore = b;
    engine.SaveRules(p);
    await Apply(p);
    Check(remote.Requests.SequenceEqual(["mods/a.jar"]) && store.ReadApplied() == b &&
        File.ReadAllText(store.Resolve("mods/b.jar")) == "v1b", "partial application");
    var continued = engine.Refresh(p, _ => { }, default);
    Check(continued.Target == b && !continued.NewRelease && continued.Items.All(x => x.Name != "mods/a.jar") &&
        continued.Selected.Count() == 0 && continued.Items.Single(x => x.Name == "mods/new.jar").HasNotes,
        "partial refresh stays pinned, preserves cleared choices and original Git notes");
    continued.ResetChoices();
    Check(continued.Selected.Any() && !continued.Selected.Any(x => x.Personal || x.Review || x.Ignore != ""),
        "reset respects personal files, review and ignore rules");
    var restore = engine.History().First(x => x.Title.Contains("应用前"));
    var previousQueries = remote.NoteQueries;
    p = await Scan();
    Check(remote.NoteQueries == previousQueries && p.Items.Single(x => x.Name == "mods/new.jar").Notes.Count == 1,
        "partial update reuses the original commit message");
    Check(!p.NewRelease && p.Items.Single(x => x.Name == "mods/b.jar" && x.Kind == Change.Add).Ignore == b &&
        p.Items.Any(x => x.Selected), "same release still actionable");
    p.Items.Single(x => x.Name == "mods/b.jar" && x.Kind == Change.Disable).Selected = false;
    await Apply(p);
    Check(!File.Exists(store.Resolve("mods/c.jar")) && File.ReadAllText(store.Resolve("mods/c.jar.disabled")) == "old" &&
        !File.Exists(store.Resolve("mods/remove.jar")) && File.Exists(store.Resolve("mods/user.jar")), "disable and preserve");
    var undo = engine.PreviewHistory(restore, _ => {}, default);
    await Apply(undo);
    Check(File.ReadAllText(store.Resolve("mods/a.jar")) == "v1", "history original");
    var sizes = engine.BackupSizes();
    Check(sizes.SequenceEqual([(1, 6L), (1, 5L), (0, 0L)]), "configuration estimate matches files and bytes");
    var countBefore = store.Snapshots().Count();
    using (var abort = new CancellationTokenSource())
    {
        try
        {
            engine.CreateBackup(true, true, false, t => { if (t.Index == 1) abort.Cancel(); }, abort.Token);
            throw new Exception("expected canceled backup");
        }
        catch (OperationCanceledException) { }
        Check(store.Snapshots().Count() == countBefore, "cancel after first config file publishes no partial backup");
    }
    var progress = new List<Transfer>();
    var savedBackup = engine.CreateBackup(true, true, false, progress.Add, default);
    var config = engine.History().First(x => x.Title.Contains("配置备份"));
    Check(savedBackup.Count == 2 && config.Path == savedBackup.Path &&
        engine.Timeline(default).Filter(new(Type: EventType.Backup)).Count(x => x.Events[0].Target?.Path == savedBackup.Path) == 1,
        "backup receipt identifies the exact new timeline event");
    Check(progress[0].Index == 0 && progress[^1] is { Phase: "保存备份", Percent: 100 } &&
        progress.Any(x => x.File != "" && x.Percent == 50), "small backups report file, progress and save boundary");
    Put("options.txt", "new", false);
    Put("config/game.toml", "local", false);
    var oneConfig = engine.History("options.txt").First(x => x.Title.Contains("配置备份"));
    var scopedRestore = engine.PreviewHistory(oneConfig, _ => {}, default);
    Check(scopedRestore.Items.Single().Name == "options.txt" && scopedRestore.Selected.Single().Cached &&
        !scopedRestore.Selected.Single().NeedsBytes, "file history excludes other config changes and uses verified cache");
    await Apply(scopedRestore);
    Check(File.ReadAllText(store.Resolve("config/game.toml")) == "local" &&
        !engine.Refresh(scopedRestore, _ => { }, default).Items.Any(), "continue scoped restore without touching siblings");
    await Apply(engine.PreviewHistory(config, _ => {}, default));
    Check(File.ReadAllText(store.Resolve("options.txt")) == "custom", "configuration restore");
    File.Delete(store.Resolve("mods/user.jar"));
    var lost = engine.History().First(x => x.Title.Contains("本地清单") && x.Missing > 0);
    Check(engine.PreviewHistory(lost, _ => {}, default).Items.Any(x => x.Kind == Change.Unavailable), "manual deletion warning");

    remote.Add("mods/fail.jar", "wanted");
    remote.Bad = true;
    p = await Scan();
    try { await Apply(p); throw new Exception("expected failure"); } catch (IOException) { }
    Check(!File.Exists(store.Resolve("mods/fail.jar")) && File.ReadAllText(store.Resolve("mods/a.jar")) == "v1", "hash failure before apply");
    Check(store.Operations().Any(x => x.Result == OperationResult.Failed && x.Backup == null),
        "stage failure has no recovery point");
    var beforeFailure = store.Snapshots().Count();
    remote.Bad = false;
    try
    {
        await engine.ApplyAsync(p, t => { if (t.Phase == "应用" && t.Index == 1) throw new IOException("test"); }, default);
        throw new Exception("expected rollback");
    }
    catch (IOException) { }
    Check(!File.Exists(store.Resolve("mods/fail.jar")) && File.ReadAllText(store.Resolve("mods/a.jar")) == "v1", "rollback after first write");
    Check(store.Snapshots().Count() == beforeFailure &&
        store.Operations().Any(x => x.Result == OperationResult.RolledBack && x.Backup == null),
        "rolled back write cannot create a successful restore point");
    var count = remote.Requests.Count;
    await Apply(p);
    Check(remote.Requests.Count == count, "verified cache reused");
    Put("mods/b.jar", "at-preview", false);
    p = await Scan();
    var stale = p.Items.First(x => x.Name == "mods/b.jar" && x.Kind == Change.Add);
    p.Items.Single(x => x.Name == "mods/b.jar" && x.Kind == Change.Disable).Selected = true;
    stale.Ignore = "";
    stale.Selected = true;
    engine.SaveRules(p);
    Put("mods/b.jar","external",false);
    try { await Apply(p); throw new Exception("expected stale"); } catch (IOException) { }
    Check(File.ReadAllText(store.Resolve("mods/b.jar")) == "external", "external edits preserved");

    var pending = store.Resolve(".sweetpotato/updates/pending.json", true);
    var original = store.Read("mods/b.jar")!;
    store.Preserve("mods/b.jar", original);
    Put("mods/b.jar", "interrupted", false);
    var interrupted = new Journal("uncommitted", [new("mods/b.jar",original.Blob,store.Read("mods/b.jar")!.Blob)]);
    File.WriteAllText(pending, System.Text.Json.JsonSerializer.Serialize(interrupted));
    store.Recover();
    Check(store.Read("mods/b.jar")!.Blob == original.Blob && !File.Exists(pending), "recovery after interrupted write");
    File.WriteAllText(pending, System.Text.Json.JsonSerializer.Serialize(interrupted with { Revision = store.Current().Revision }));
    store.Recover();
    Check(!File.Exists(pending), "cleanup after committed transaction");

    p = await Scan();
    p.Items.First(x => x.Name == "mods/b.jar" && x.Kind == Change.Add).Selected = true;
    p.Items.Single(x => x.Name == "mods/b.jar" && x.Kind == Change.Disable).Selected = true;
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    try { await engine.ApplyAsync(p, _ => {}, cancelled.Token); throw new Exception("expected cancellation"); }
    catch (OperationCanceledException) { }
    Check(store.Read("mods/b.jar")!.Blob == original.Blob, "cancel preserves original");

    // A fresh instance for the hash-set / independent selection cases.
    root = Path.Combine(root, "independent");
    store = new UpdateStore(root);
    remote = new Fake(b);
    engine = new UpdateEngine(root, remote);
    baseline = new SweetPotatoManifest { Commit = a };
    Put("version.txt", a, false);
    Put("mods/Foo-1.0.jar", "old-foo");
    Put("mods/Foo-1.1.jar", "extra-foo", false);
    Put("mods/me.jar", "personal", false);
    Put("mods/unchanged.jar", "unchanged");
    Put("mods/kept.jar.disabled", "disabled");
    Put("mods/off.jar.disabled", "inactive", false);
    Put("mods/exact.jar", "old");
    Put("mods/edited.jar", "baseline");
    Put("mods/edited.jar", "changed", false);
    Put("mods/hide.jar", "turn-off");
    new ManifestStore(root).Save(baseline);
    remote.Add("mods/Foo-2.0.jar", "new-foo");
    remote.Add("mods/renamed.jar", "unchanged");
    remote.Add("mods/kept.jar", "disabled");
    remote.Add("mods/hide.jar.disabled", "turn-off");
    remote.Add("mods/exact.jar", "new");
    remote.Add("mods/edited.jar", "target");
    UpdateItem Find(string path, Change kind) => p.Items.Single(x => x.Name == "mods/" + path && x.Kind == kind);
    void Only(params UpdateItem[] chosen)
    {
        foreach (var item in p.Items) item.Selected = chosen.Contains(item);
    }

    p = await Scan();
    Check(p.Items.All(x => !x.Name.Contains("unchanged") && !x.Name.Contains("renamed") &&
        !x.Name.Contains("kept") && !x.Name.Contains("off.jar")), "identical renamed and disabled content stays put");
    Check(!Find("me.jar", Change.Disable).Selected && !Find("edited.jar", Change.Disable).Selected &&
        !Find("edited.jar", Change.Add).Selected && Find("Foo-1.0.jar", Change.Disable).Selected,
        "three-way defaults preserve personal and edited files");
    var text = "上游原始标题\r\n\r\n第二段，保留空格  ";
    using var commitJson = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(new {
        sha = b, commit = new { message = text }, files = new[] { new { filename = "mods/Foo-2.0.jar" } }
    }));
    var exact = GitNote.Read(commitJson.RootElement)!;
    p.Notes.Clear();
    p.Overview.Clear();
    GitNote.Assign(p, [exact, new GitNote(a, "many", ["mods/Foo-2.0.jar", "other.json"]),
        new GitNote(new string('c',40), "unknown", []),
        new GitNote(new string('d',40), "ambiguous", ["mods/exact.jar"]),
        new GitNote(new string('e',40), "similar", ["mods/Foo-2.1.jar"])]);
    Check(Find("Foo-2.0.jar", Change.Add).Notes.Single().Message == text && exact.Title == "上游原始标题" &&
        exact.Link.AbsoluteUri.EndsWith("/commit/" + b), "unaltered upstream message and commit link");
    var annotated = Find("Foo-2.0.jar", Change.Add);
    Check(annotated.HasNotes && annotated.NotePreview == exact.Title &&
        !Find("Foo-1.0.jar", Change.Disable).HasNotes, "inline Git title belongs only to the exact path");
    Check(p.Overview.Count == 4 && p.Items.Sum(x => x.Notes.Count) == 1,
        "multi-path, ambiguous, unknown and similar names stay in overview");
    Check(ComponentDetails.FromName("mods/minevegas-casino-neoforge-1.21.1-1.1.5.jar",null)
        is { Title:"Minevegas casino", Version:"1.1.5" }, "readable name and version fallback");
    Check(ComponentDetails.FromName("mods/c2me-mc1.21.1-0.4.0-alpha.0.120.jar.disabled",null).Version ==
        "0.4.0-alpha.0.120", "long pre-release version is not truncated");

    var exactAdd = Find("exact.jar", Change.Add);
    exactAdd.Ignore = "*";
    exactAdd.Selected = false;
    engine.SaveRules(p);
    p = await Scan();
    Check(!Find("exact.jar", Change.Add).CanCheck && Find("exact.jar", Change.Disable).Selected,
        "ignore add does not ignore disable");
    Find("exact.jar", Change.Add).Ignore = "";
    engine.SaveRules(p);
    p = await Scan();
    var add = Find("Foo-2.0.jar", Change.Add);
    var beforeScope = p.Selected.ToArray();
    var single = p.ForSelection([Find("me.jar", Change.Disable)]);
    Check(single.Selected.Single().Personal && p.Selected.SequenceEqual(beforeScope) &&
        single.Selected.Single().ConfirmationItem().StateLabel == "将禁用", "single confirmation does not change global checks");
    var hidden = p.ForSelection([Find("exact.jar", Change.Add)]);
    Check(hidden.ValidateSelection()?.Contains("占用") == true && p.ValidateSelection() == null,
        "single path check ignores selected disable outside scope");
    var scopedAdd = p.ForSelection([add]);
    Check(scopedAdd.Risk().Contains("2 组") && !scopedAdd.Selected.Any(x => x.Kind == Change.Disable),
        "scope risk includes unchecked and globally selected old versions");
    Check(add.Similar.Count == 2 && p.Items[p.Items.IndexOf(add)+1].Kind == Change.Disable,
        "ambiguous similar names are adjacent suggestions");
    Only(add);
    Check(p.ValidateSelection() == null && p.Risk().Contains("重复加载"), "similarity warns without blocking add");
    await Apply(p);
    Check(File.Exists(store.Resolve("mods/Foo-1.0.jar")) && File.Exists(store.Resolve("mods/Foo-1.1.jar")) &&
        File.Exists(store.Resolve("mods/Foo-2.0.jar")) && remote.Requests.SequenceEqual(["mods/Foo-2.0.jar"]),
        "add only retains both older files");
    p = await Scan();
    Only(Find("Foo-1.0.jar", Change.Disable), Find("me.jar", Change.Disable));
    await Apply(p);
    Check(remote.Requests.Count == 1 && !File.Exists(store.Resolve("mods/me.jar")) &&
        !File.Exists(store.Resolve("mods/Foo-1.0.jar")) && File.Exists(store.Resolve("mods/Foo-1.1.jar")),
        "disable only including opt-in user Mod, no download");
    var manual = engine.History().First(x => x.Title.Contains("应用前"));
    var recover = engine.PreviewHistory(manual, _ => {}, default);
    foreach (var row in recover.Items) row.Selected = row.Name == "mods/me.jar";
    await Apply(recover);
    Check(File.ReadAllText(store.Resolve("mods/me.jar")) == "personal" &&
        !File.Exists(store.Resolve("mods/Foo-1.0.jar")), "partial restore of personal Mod");

    p = await Scan();
    Only(Find("exact.jar", Change.Add));
    Check(p.ValidateSelection()?.Contains("路径已占用") == true, "same path add alone cannot overwrite");
    Only(Find("exact.jar", Change.Disable));
    Check(p.ValidateSelection() == null, "same path disable alone allowed");
    await Apply(p);
    p = await Scan();
    Only(Find("exact.jar", Change.Add));
    await Apply(p);
    Check(File.ReadAllText(store.Resolve("mods/exact.jar")) == "new", "same release add after disable");
    p = await Scan();
    Only(Find("edited.jar", Change.Add), Find("edited.jar", Change.Disable));
    Check(p.ValidateSelection() == null && UpdatePlan.Describe(p.Selected) == "新增 1 · 禁用 1",
        "two actions, one path");
    Check(p.Confirmation().Contains("新增    mods/edited.jar") && p.Confirmation().Contains("禁用    mods/edited.jar"),
        "confirmation retains independent action labels");
    await Apply(p);
    Check(File.ReadAllText(store.Resolve("mods/edited.jar")) == "target", "same path atomic replacement");
    var last = engine.History().First(x => x.Title.Contains("应用前"));
    await Apply(engine.PreviewHistory(last, _ => {}, default));
    Check(File.ReadAllText(store.Resolve("mods/edited.jar")) == "changed", "same path rollback restores player bytes");

    p = await Scan();
    Only(Find("hide.jar", Change.Disable));
    var requestCount = remote.Requests.Count;
    await Apply(p);
    Check(remote.Requests.Count == requestCount && File.Exists(store.Resolve("mods/hide.jar.disabled")) &&
        !File.Exists(store.Resolve("mods/hide.jar")), "same blob requested disabled reuses local content");
    Check(File.Exists(store.Resolve("mods/unchanged.jar")) && !File.Exists(store.Resolve("mods/renamed.jar")) &&
        File.Exists(store.Resolve("mods/kept.jar.disabled")), "unselected names and activation unchanged");

    Put("mods/occupied.jar.disabled", "my old file", false);
    remote.Add("mods/occupied.jar.disabled", "different bytes");
    p = await Scan();
    Only(Find("occupied.jar.disabled", Change.Add));
    Check(p.ValidateSelection()?.Contains("占用") == true && !p.Items.Any(x =>
        x.Kind == Change.Disable && x.Name.EndsWith(".disabled")), "disabled path conflict without duplicate disable");

    using (var zip = System.IO.Compression.ZipFile.Open(store.Resolve("mods/meta.jar"), System.IO.Compression.ZipArchiveMode.Create))
    {
        using (var output = new StreamWriter(zip.CreateEntry("META-INF/neoforge.mods.toml").Open()))
            output.WriteLine("[[mods]]\nmodId=\"readable_mod\"\ndisplayName=\"Readable Name\"\nversion=\"3.0.2\"\nlogoFile=\"icon.png\"");
        using var icon = zip.CreateEntry("icon.png").Open();
        icon.Write([1, 2, 3]);
    }
    p = await Scan();
    Check(Find("meta.jar", Change.Disable).Info is { Title:"Readable Name", Version:"3.0.2", Icon.Length:3 },
        "local NeoForge title version and logo");
    Check(engine.Timeline(default).Filter(new("readable_mod", EventType.Version)).Single().Events[0] is
        { Title: "Readable Name", Target.OnlyPath: "mods/meta.jar" }, "timeline indexes local NeoForge ID without a remote descriptor");
    var previous = store.Read("mods/me.jar")!;
    var oldName = "mods/First-1.0.jar";
    var newName = "mods/Renamed-2.0.jar";
    var originalMod = new Artifact(a, oldName, Id: "sample");
    var newMod = new Artifact(b, newName, Id: "sample");
    var oldInstall = new Installation { Applied = a, Files = { [oldName] = originalMod } };
    UpdatePlan ById(Artifact currentMod, bool ambiguous = false)
    {
        var files = new Dictionary<string, Artifact> { [newName] = newMod };
        if (ambiguous) files["mods/Other.jar"] = newMod with { SourcePath = "mods/Other.jar", Blob = new string('c', 40) };
        return Planner.Build(root, oldInstall, b, files, new() { [oldName] = currentMod }, _ => null, new(), false);
    }
    var paired = ById(originalMod);
    var added = paired.Items.Single(x => x.Kind == Change.Add);
    Check(added.Counterpart?.Name == oldName && added.Transition == "1.0 → 2.0" && added.PairHint == "" &&
        paired.ForSelection([added]).Risk().Contains("重复加载") && paired.ForSelection([added]).ValidateSelection() == null &&
        paired.Risk() == "", "unique ID with verified prior blob pairs without forced selection");
    Check(ById(originalMod, true).Items.All(x => x.Counterpart == null) &&
        ById(originalMod with { Blob = new string('d', 40) }).Items.All(x => x.Counterpart == null),
        "ambiguous IDs and modified player files never auto-pair");
    var previouslyBlocked = new UpdatePlan(root, oldInstall, b, PlanMode.Update);
    previouslyBlocked.Items.Add(new() { Kind = Change.Add, After = newName, Desired = newMod, Review = true });
    paired.CarryChoices(previouslyBlocked);
    Check(!added.Selected, "unblocking a path does not reselect a declined add");
    paired.ResetChoices();
    previouslyBlocked.CarryChoices(paired);
    Check(!previouslyBlocked.Items.Single().Selected, "new review requirement clears an earlier check");
    var grouped = new UpdatePlan(root, oldInstall, b, PlanMode.Update);
    foreach (var name in new[] { "a", "b" })
        grouped.Items.Add(new() { Kind = Change.Add, Selected = true, After = name, Managed = newMod with { Group = "bundle" } });
    Check(grouped.ValidateSelection() == null && grouped.ForSelection([grouped.Items[0]]).ValidateSelection()?.Contains("bundle") == true,
        "declared groups validate the confirmed scope only");
    engine.SetRule("absent|install", "*");
    engine.SetRule("other|remove", a);
    engine.SetRule("absent|install", "");
    Check(!engine.Rules().ContainsKey("absent|install") && engine.Rules()["other|remove"] == a,
        "manage inactive ignore rules without losing unrelated choices");
    var inventoryEntry = engine.History("mods/me.jar").First(x => x.Title.Contains("本地清单"));
    Put("mods/further.jar", "unrelated", false);
    var singlePreview = engine.PreviewHistory(inventoryEntry, _ => { }, default);
    Check(singlePreview.Items.All(x => x.Name == "mods/me.jar") && singlePreview.Target == store.Current().Applied,
        "one-file history never disables unrelated extras or rewinds release");

    store.Preserve("mods/me.jar", previous);
    Put("mods/me.jar", "after write", false);
    Put("mods/concurrent.jar", "external", false);
    var damaged = new Journal("incomplete", [
        new("mods/me.jar", previous.Blob, store.Read("mods/me.jar")!.Blob),
        new("mods/concurrent.jar", null, previous.Blob)
    ]);
    pending = store.Resolve(".sweetpotato/updates/pending.json", true);
    File.WriteAllText(pending, System.Text.Json.JsonSerializer.Serialize(damaged));
    try { store.Recover(); throw new Exception("expected concurrent change"); } catch (IOException) { }
    Check(File.Exists(pending) && store.Read("mods/me.jar")!.Blob == previous.Blob &&
        File.ReadAllText(store.Resolve("mods/concurrent.jar")) == "external", "recover unaffected steps despite external changes");
}
finally { folder.Delete(true); }

static void Check(bool ok, string name)
{
    if (!ok) throw new Exception("FAIL " + name);
    Console.WriteLine("PASS " + name);
}

sealed class Fake(string latest) : IUpdateSource, IReleaseNotes
{
    private readonly Dictionary<string, string> _files = [];
    public readonly List<string> Requests = [];
    public bool Bad;
    public int NoteQueries;
    public bool FailNotes;
    public Task<IReadOnlyList<GitNote>> NotesAsync(string from, string target, CancellationToken ct)
    {
        NoteQueries++;
        if (FailNotes) throw new System.Net.Http.HttpRequestException("offline");
        return Task.FromResult<IReadOnlyList<GitNote>>([new GitNote(target, "raw title\nmessage", ["mods/new.jar"])]);
    }
    public void Add(string path, string data) => _files[path] = data;
    public Task<string> LatestAsync(CancellationToken ct) => Task.FromResult(latest);
    public Task<Dictionary<string, Artifact>> TreeAsync(string commit, CancellationToken ct) => Task.FromResult(
        _files.ToDictionary(x => x.Key, x => new Artifact(GitObjectStore.ComputeSha(GitObjectType.Blob,
            Encoding.UTF8.GetBytes(x.Value)), x.Key, commit), StringComparer.OrdinalIgnoreCase));
    public Task DownloadAsync(Artifact file, string output, int attempt, Action<long, long?> report, CancellationToken ct)
    {
        Requests.Add(file.SourcePath);
        return File.WriteAllTextAsync(output, Bad ? "corrupt" : _files[file.SourcePath], ct);
    }
}

namespace SweetPotatoManager.Services
{
    static class AppEnvironment
    {
        public static string DataRoot => throw new InvalidOperationException("Use isolated storage");
        public static string LocalAppData => throw new InvalidOperationException("Use isolated storage");
        public static bool IsSweetPotatoClient(string path) => File.Exists(Path.Combine(path, "SweetPotatoClient.json"));
        public static string TempRoot => Path.GetTempPath();
        public static string ReadVersion(string root) => File.ReadAllText(Path.Combine(root, "version.txt"));
        public static void WriteVersion(string root, string hash) => throw new NotSupportedException();
        public static void Log(string message) => LogSink(message);
        internal static Action<string> LogSink = Console.WriteLine;
    }
}
