using SweetPotatoManager.Services;
using SweetPotatoManager.Services.Git;
using SweetPotatoManager.Services.Updates;
using System.Text;

var folder = Directory.CreateTempSubdirectory("sp-test-");
var root = folder.FullName;
try
{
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
            Console.WriteLine($"Preview {known.Applied} -> {commit}, {inventory.Count} local mods");
            foreach (var group in result.Items.GroupBy(x => x.Kind))
                Console.WriteLine($"{group.Key} {group.Count()} {string.Join(", ", group.Take(3).Select(x => x.Name))}");
        }
        return;
    }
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
    var p = await Scan();
    Check(p.NewRelease && store.ReadApplied() == a && remote.Requests.Count == 0, "preview does not download or advance");
    Check(p.Items.Any(x => x.Kind == Change.Missing && !x.Selected) &&
        p.Items.Any(x => x.Kind == Change.Local && !x.Selectable), "missing and local");
    Check(!p.Items.Any(x => x.Name.StartsWith("tools")), "CRLF isolation");
    foreach (var row in p.Items) row.Selected = row.Name == "mods/a.jar";
    p.Items.Single(x => x.Name == "mods/b.jar").Ignore = b;
    engine.SaveRules(p);
    await Apply(p);
    Check(remote.Requests.SequenceEqual(["mods/a.jar"]) && store.ReadApplied() == b &&
        File.ReadAllText(store.Resolve("mods/b.jar")) == "v1b", "partial application");
    var restore = engine.History().First(x => x.Title.Contains("应用前"));
    p = await Scan();
    Check(!p.NewRelease && p.Items.Single(x => x.Name == "mods/b.jar").Ignore == b &&
        p.Items.Any(x => x.Selected), "same release still actionable");
    await Apply(p);
    Check(File.ReadAllText(store.Resolve("mods/c.jar.disabled")) == "fresh" &&
        !File.Exists(store.Resolve("mods/remove.jar")) && File.Exists(store.Resolve("mods/user.jar")), "disable and preserve");
    var undo = engine.PreviewHistory(restore, _ => {}, default);
    await Apply(undo);
    Check(File.ReadAllText(store.Resolve("mods/a.jar")) == "v1", "history original");
    engine.Backup(true, true, false, _ => {}, default);
    var config = engine.History().First(x => x.Title.Contains("配置备份"));
    Put("options.txt", "new", false);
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
    remote.Bad = false;
    try
    {
        await engine.ApplyAsync(p, t => { if (t.Phase == "应用" && t.Index == 1) throw new IOException("test"); }, default);
        throw new Exception("expected rollback");
    }
    catch (IOException) { }
    Check(!File.Exists(store.Resolve("mods/fail.jar")) && File.ReadAllText(store.Resolve("mods/a.jar")) == "v1", "rollback after first write");
    var count = remote.Requests.Count;
    await Apply(p);
    Check(remote.Requests.Count == count, "verified cache reused");
    p = await Scan();
    var stale = p.Items.First(x => x.Name == "mods/b.jar");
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
    p.Items.First(x => x.Name == "mods/b.jar").Selected = true;
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    try { await engine.ApplyAsync(p, _ => {}, cancelled.Token); throw new Exception("expected cancellation"); }
    catch (OperationCanceledException) { }
    Check(store.Read("mods/b.jar")!.Blob == original.Blob, "cancel preserves original");
}
finally { folder.Delete(true); }

static void Check(bool ok, string name)
{
    if (!ok) throw new Exception("FAIL " + name);
    Console.WriteLine("PASS " + name);
}

sealed class Fake(string latest) : IUpdateSource
{
    private readonly Dictionary<string, string> _files = [];
    public readonly List<string> Requests = [];
    public bool Bad;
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
        public static string TempRoot => Path.GetTempPath();
        public static string ReadVersion(string root) => File.ReadAllText(Path.Combine(root, "version.txt"));
        public static void WriteVersion(string root, string hash) => throw new NotSupportedException();
        public static void Log(string message) => Console.WriteLine(message);
    }
}
