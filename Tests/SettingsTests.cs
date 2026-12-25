using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SweetPotatoManager.Services;
using SweetPotatoManager.Services.Modpacks;

internal static class SettingsTests
{
    internal static async Task Run(string root, Action<bool, string> check)
    {
        var config = Directory.CreateDirectory(Path.Combine(root, "config")).FullName;
        var backup = Path.Combine(root, "backup");
        foreach (var (name, body) in new[] {
            ("options.txt", "renderDistance:12\nunknown:keep\n"),
            ("alpha-client.toml", "# keep\n[graphics]\ncount = 12 # comment\nunknown = true\n"),
            ("alpha-common.json", "{\"graphics\":{\"count\":12,\"unknown\":true}}"),
            ("beta.json5", "// keep\n{count:12,unknown:true,}\n") })
        {
            var file = Path.Combine(name == "options.txt" ? root : config, name);
            File.WriteAllText(file, body);
            var workspace = ConfigWorkspace.Scan(root);
            var entry = workspace.Files.Single(x => x.FileName == name);
            var doc = workspace.LoadDocument(entry);
            var field = doc.Fields.First(x => x.Value == "12");
            ConfigSaveResult Save(string value, string dir) =>
                ConfigDocumentLoader.Save(doc, new Dictionary<int,string> { [field.Index] = value }, dir);
            check(!Save("invalid", backup).Success && File.ReadAllText(file) == body, name + " refuses malformed numeric input");
            check(!Save("18", file).Success && File.ReadAllText(file) == body, name + " backup failure protects original");
            var result = Save("18", backup);
            check(result.Success && File.ReadAllText(result.BackupPath!) == body &&
                File.ReadAllText(file) == body.Replace("12","18"), name + " surgical write preserves unknown keys and comments");
            File.WriteAllText(file, body + "\n");
            check(!Save("20", backup).Success && File.ReadAllText(file) == body + "\n", name + " refuses overwriting external edits");
        }

        var mods = Directory.CreateDirectory(Path.Combine(root, "mods"));
        foreach (var id in new[] { "alpha", "beta", "gamma" })
            Zip(Path.Combine(mods.FullName, id + ".jar"), ("fabric.mod.json", JsonSerializer.Serialize(new { id, name = id, version = "1" })));
        var index = ConfigWorkspace.Scan(root);
        var owners = index.Files.GroupBy(f => f.OwnerId).OrderBy(g => g.First().IsModOwner).ToList();
        check(!owners.First().First().IsModOwner && owners.Count == 3, "Minecraft first, one entry per matched mod");
        var alpha = owners.Single(o => o.First().OwnerName == "alpha");
        var docs = alpha.Select(index.LoadDocument).ToArray();
        check(docs.Length == 2 && docs.All(d => d.Groups.Any(g => g.Path.Length > 0)), "both files under one mod, separate section anchors");
        check(!index.LoadDocument(index.Files.Single(f => f.FileName == "beta.json5")).Groups.Any(g => g.Path.Length > 0),
            "ungrouped mod creates no empty child");
        await Packs(root, check);
    }

    private static void Zip(string path, params (string Name, string Body)[] entries)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, body) in entries)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
            writer.Write(body);
        }
    }

    private static string Hash(string content) => Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(content)));

    private sealed class Resolver : ICurseForgeResolver
    {
        public Task<CurseForgeResolution> ResolveAsync(IReadOnlyList<CurseForgeRef> refs, CancellationToken ct)
        {
            var resolved = new CurseForgeResolution();
            resolved.Files.Add("34", new() { ModId = "12", Id = "34", FileName = "limited.jar", Sha1 = Hash("good"), FileLength = 4, ClassId = "6" });
            return Task.FromResult(resolved);
        }
    }

    private static async Task Packs(string root, Action<bool, string> check)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "pack")).FullName;
        File.WriteAllText(Path.Combine(dir, "version.txt"), new string('a', 40));
        var engine = new ModpackImportEngine(dir, () => new Resolver());
        var mr = Path.Combine(root, "demo.mrpack");
        var descriptor = JsonSerializer.Serialize(new
        {
            formatVersion = 1, game = "minecraft", name = "demo", versionId = "1",
            dependencies = new { minecraft = "1.21.1", neoforge = "21.1" },
            files = new[] { "optional", "unsupported" }.Select(client => new
            {
                path = "mods/" + client + ".jar", hashes = new { sha1 = Hash("file") }, fileSize = 4,
                env = new { client, server = "required" }, downloads = new[] { "https://example.invalid/file" }
            })
        });
        Zip(mr, ("modrinth.index.json", descriptor), ("overrides/config/demo.toml", "common"),
            ("client-overrides/config/demo.toml", "client"), ("server-overrides/config/ignored.toml", "server"));
        var plan = await engine.PrepareAsync(mr, _ => {}, default);
        check(plan.Manifest.Minecraft == "1.21.1" && plan.Manifest.Loaders.ContainsKey("neoforge") &&
            plan.Manifest.Files.Any(f => f.Optional) && !plan.Manifest.Files.Any(f => f.Path.Contains("unsupported")),
            "mrpack environment and loader metadata");
        var target = Path.Combine(dir, "config", "demo.toml");
        check(!File.Exists(target) && plan.Plan.Plan.Selected.Count() == 1, "preview writes no live file and skips optional content");
        await engine.ApplyAsync(plan, _ => {}, default);
        check(File.ReadAllText(target) == "client" && !File.Exists(Path.Combine(dir, "config", "ignored.toml")), "client overrides take precedence, server files excluded");
        var bad = Path.Combine(root, "bad.mrpack");
        Zip(bad, ("modrinth.index.json", descriptor), ("overrides/../escape", "bad"));
        var refused = false;
        try { await engine.PrepareAsync(bad, _ => {}, default); } catch (InvalidDataException) { refused = true; }
        check(refused && !File.Exists(Path.Combine(root, "escape")), "archive traversal rejected");
        var cf = Path.Combine(root, "demo.zip");
        Zip(cf, ("manifest.json", JsonSerializer.Serialize(new
        {
            manifestType = "minecraftModpack", manifestVersion = 1, name = "sample", version = "1",
            minecraft = new { version = "1.21.1", modLoaders = new[] { new { id = "neoforge-21.1", primary = true } } },
            files = new[] { new { projectID = 12, fileID = 34, required = true } }, overrides = "overrides"
        })));
        var pack = await engine.PrepareAsync(cf, _ => {}, default);
        check(pack.Manifest.Files.Single() is { ManualOnly: true, Required: true, FileId: "34" }, "restricted CurseForge file requires manual import");
        var jar = Path.Combine(root, "limited.jar");
        File.WriteAllText(jar, "evil");
        var badImport = await engine.ImportManualAsync(pack, [jar], _ => {}, default);
        check(badImport.Accepted == 0 && badImport.Rejected.Count > 0, "same size wrong digest rejected");
        File.WriteAllText(jar, "good");
        var ok = await engine.ImportManualAsync(pack, [jar], _ => {}, default);
        await engine.ApplyAsync(ok.Session, _ => {}, default);
        check(ok.Accepted == 1 && File.ReadAllText(Path.Combine(dir,"mods","limited.jar")) == "good", "verified manual download applied");
    }
}
