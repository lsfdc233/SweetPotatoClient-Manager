using System.Text.Json.Nodes;
using SweetPotatoManager.Services.Diagnostics;
using SweetPotatoManager.Services.Updates;

internal static partial class DiagnosticsTests
{
    private static void CheckLaunchRegressions(string root, Action<bool, string> check)
    {
        var sample = CreateInstance(root);
        var json = JsonNode.Parse(File.ReadAllText(sample.JsonPath))!;
        var jvm = json["arguments"]!["jvm"]!.AsArray();
        foreach (var arg in new[] { "-Xmx4096m", "-Xms16G", "-Xmx2G", "--add-opens", "a/b=c", "--add-opens", "x/y=z" })
            jvm.Add(arg);
        var game = json["arguments"]!["game"]!.AsArray();
        game.Add("--server");
        game.Add("legacy.invalid");
        game.Add("--port=25565");
        game.Add("--quickPlayMultiplayer");
        game.Add("old.invalid");
        game.Add("--quickPlaySingleplayer=old");
        LaunchPlan Plan(string? server = null, string? world = null, string? java = null) =>
            LaunchPlanning.Build(sample.Env, LaunchAccount.Offline("Tester"), 8192, java, server, "test", world: world);
        foreach (var key in new[] { "has_custom_resolution", "is_quick_play_singleplayer", "is_quick_play_multiplayer" })
            jvm.Add(new JsonObject
            {
                ["rules"] = new JsonArray(new JsonObject
                {
                    ["action"] = "allow", ["features"] = new JsonObject { [key] = true }
                }),
                ["value"] = new JsonArray("-Dfeature=" + key)
            });
        game.Add("--width");
        game.Add("800");
        game.Add("--height=600");
        game.Add("--fullscreen");
        File.WriteAllText(sample.JsonPath, json.ToJsonString());
        LaunchPlan Advanced(int initial) => LaunchPlanning.Build(sample.Env, LaunchAccount.Offline("Tester"),
            8192, null, null, "test", options: new(initial, true, 1600, 900, true));
        LaunchPlan WithJvm(string value) => LaunchPlanning.Build(sample.Env, LaunchAccount.Offline("Tester"),
            8192, null, null, "test", options: new(0, false, 0, 0, false, value));
        check(WithJvm("-Ddemo=two words\r\n-XX:+UseG1GC").StartInfo!.ArgumentList.Contains("-Ddemo=two words"),
            "JVM options preserve spaces inside a single argument");
        foreach (var bad in new[] { "-Xmx1G", "-XX:MaxHeapSize=4G", "-DapiKey=PRIVATE", "other.Main" })
            check(WithJvm(bad).StartInfo == null, "reject conflicting, sensitive or positional JVM argument");
        var custom = Advanced(3072).StartInfo!.ArgumentList;
        check(custom.Contains("-Xms3072m") && custom.Count(x => x == "--fullscreen") == 1 &&
            custom[custom.IndexOf("--width") + 1] == "1600" && custom[custom.IndexOf("--height") + 1] == "900" &&
            !custom.Contains("--height=600") && !custom.Contains("800"), "advanced options override template dimensions and heap exactly once");
        check(Advanced(8193).StartInfo == null, "initial heap cannot exceed the configured maximum");
        var args = Plan().StartInfo!.ArgumentList;
        check(args.Where(x => x.StartsWith("-Xm")).SequenceEqual(["-Xmx8192m", "-Xms2048m"]) &&
            args.Count(x => x == "--add-opens") == 2, "heap override is unique and preserves repeated module options");
        check(!args.Any(x => x.StartsWith("--quickPlay") || x is "old.invalid" or "legacy.invalid" or "--server" or "--port=25565") &&
            args[args.IndexOf("--gameDir") + 1] == sample.VersionDir, "ordinary launch drops inherited targets and retains paths with spaces");
        var direct = Plan("test.invalid:25565").StartInfo!.ArgumentList;
        check(direct.Count(x => x.StartsWith("--quickPlay")) == 1 &&
            direct[direct.IndexOf("--quickPlayMultiplayer") + 1] == "test.invalid:25565" && direct.Contains("-Xmx8192m"),
            "direct launch has one target and the same memory settings");
        var save = Directory.CreateDirectory(Path.Combine(sample.VersionDir, "saves", "World One"));
        File.WriteAllText(Path.Combine(save.FullName, "level.dat"), "");
        var single = Plan(world: save.Name).StartInfo!.ArgumentList;
        check(single.Count(x => x.StartsWith("--quickPlay")) == 1 &&
            single[single.IndexOf("--quickPlaySingleplayer") + 1] == save.Name, "world name is a single argument");
        check(!args.Any(x => x.StartsWith("-Dfeature=")) && custom.Contains("-Dfeature=has_custom_resolution") &&
            direct.Contains("-Dfeature=is_quick_play_multiplayer") && !direct.Contains("-Dfeature=is_quick_play_singleplayer") &&
            single.Contains("-Dfeature=is_quick_play_singleplayer") && !single.Contains("-Dfeature=is_quick_play_multiplayer"),
            "feature rules follow the request even in nested argument arrays");
        check(Plan("test.invalid", save.Name).StartInfo == null && Plan(world: "missing").StartInfo == null &&
            Plan(world: "../saves/World One").StartInfo == null, "conflicting, missing and escaping worlds are blocked");

        foreach (var major in new[] { 17, 25 })
        {
            var home = Path.Combine(root, $"java {major}");
            WriteJdk(home, $"{major}.0.1", "Test");
            var plan = Plan(java: Path.Combine(home, "bin", "java.exe"));
            var higher = major == 25;
            var kind = higher ? LaunchIssueKinds.JavaVersionHigher : LaunchIssueKinds.JavaVersionIncompatible;
            check((plan.StartInfo != null) == higher && plan.Diagnostics.Issues.Any(i => i.Kind == kind && i.Blocking != higher),
                $"Java {major} has correct preflight severity for Java 21");
        }
        game[game.Select(x => x!.ToString()).ToList().IndexOf("--gameDir") + 1] = "${unknown_directory}";
        File.WriteAllText(sample.JsonPath, json.ToJsonString());
        var invalid = Plan();
        check(invalid.StartInfo == null && invalid.Diagnostics.Issues.Any(i => i.Blocking && i.Kind == LaunchIssueKinds.ArgumentUnresolved),
            "unresolved game directory prevents process creation");

        foreach (var line in new[] { "Authorization: Bearer PRIVATE", "Cookie: session=PRIVATE", "[CHAT] <Alex> PRIVATE",
            "--accessToken PRIVATE", "{\"refresh_token\":\"PRIVATE\"}", "hskey-authreq-PRIVATE" })
            check(SessionLogFilter.Clean(line) == "", "private game output is excluded before buffering: " + line.Split(' ')[0]);
        check(SessionLogFilter.Clean("Failed to load mod") == "Failed to load mod", "ordinary errors remain available");

        var start = DateTimeOffset.Now.AddMinutes(-10);
        new LaunchRecord(start, End: start.AddSeconds(1), Cancelled: true).Write(sample.VersionDir);
        new LaunchRecord(start.AddMinutes(2), End: start.AddMinutes(3), Code: -1, Cancelled: true, ProcessId: 123).Write(sample.VersionDir);
        new LaunchRecord(start.AddMinutes(5), End: start.AddMinutes(6), Code: -1).Write(sample.VersionDir);
        for (var pass = 1; pass <= 2; pass++)
        {
            var runs = RunHistory.Scan(new UpdateStore(sample.VersionDir), default).Runs;
            check(runs.Count == 3 && runs.Count(x => x.Status == RunStatus.Cancelled &&
                x.Result == RunResult.Unknown && x.Failure == null) == 2 &&
                runs.Count(x => x.Result == RunResult.Failure) == 1, $"history separates both cancellation stages from failures on scan {pass}");
        }
    }
}
