using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using SweetPotatoManager.Services;
using SweetPotatoManager.Services.Diagnostics;
using SweetPotatoManager.Services.Updates;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows7.0")]

internal static class SessionTests
{
    // Two non-activating top-level windows in the same disposable process.
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(int ex, string cls, string title, uint style, int x, int y, int width,
        int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint handle, int command);
    internal static void Child()
    {
        nint current = 0;
        while (Console.ReadLine() == "window")
        {
            if (current != 0) ShowWindow(current, 0);
            current = CreateWindowEx(0x08000000, "STATIC", "Session test", 0x80000000, -200, -200, 10, 10, 0, 0, 0, 0);
            ShowWindow(current, 4);
            Console.WriteLine(current);
        }
        Environment.ExitCode = 17;
    }

    private static void Reset(Type type, string field, object? value = null) =>
        type.GetField(field, BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, value);

    internal static async Task Run(string root, Action<bool, string> check)
    {
        Directory.CreateDirectory(root);
        Reset(typeof(ConfigStore), "_configDirectory", root);
        File.WriteAllText(ConfigStore.ConfigFile, "playerName: Manager\nserverCookie: dummy\ngamePlayerName: OldGame\n");
        var old = PlayerAccountService.Current;
        PlayerAccountService.SetOffline("NewGame");
        ConfigStore.SetLaunchMemory(8192);
        ConfigStore.SetLaunchOptions(new(1024, false, 1280, 720, false));
        Reset(typeof(ConfigStore), "_config");
        Reset(typeof(PlayerAccountService), "_current");
        var account = await PlayerAccountService.PrepareLaunchAccountAsync();
        check(old.Name == "OldGame" && account.Name == "NewGame" && PlayerAccountService.Current.Uuid == PlayerAccountService.OfflineUuid("NewGame") &&
            ConfigStore.Current is { PlayerName: "Manager", ServerCookie: "dummy", MemoryMb: 8192, InitialMemoryMb: 1024 },
            "offline name, UUID and heap survive cold reload independently of manager identity");
        foreach (var text in new[] { "", "65537", "511", "512.2", "bad" })
        {
            var rejected = false;
            try { ConfigStore.ParseLaunchMemory(text); } catch (ArgumentException) { rejected = true; }
            check(rejected, "invalid memory text rejected before UI coercion: " + text);
        }
        foreach (var mb in new[] { 511, 65537, 768, 4096.5, double.NaN })
        {
            try { ConfigStore.SetLaunchMemory(mb); } catch (ArgumentException) { }
            check(ConfigStore.Current.MemoryMb == 8192, "invalid heap leaves previous setting " + mb);
        }
        using (File.Open(ConfigStore.ConfigFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try { ConfigStore.SetLaunchMemory(4096); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            check(ConfigStore.Current.MemoryMb == 8192, "failed replace restores in-memory and on-disk configuration");
        }
        var accountFile = Path.Combine(root, "account.json");
        var originalAccount = File.ReadAllText(accountFile);
        var originalYaml = File.ReadAllText(ConfigStore.ConfigFile);
        static void ExpectWriteFailure(Action action)
        {
            try { action(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
            throw new Exception("Expected a blocked file replacement");
        }
        using (File.Open(ConfigStore.ConfigFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            ExpectWriteFailure(() => PlayerAccountService.RenameOffline("Rollback"));
            check(File.ReadAllText(accountFile) == originalAccount && PlayerAccountService.Current.Name == "NewGame" &&
                ConfigStore.Current.GamePlayerName == "NewGame", "YAML failure rolls back account and both caches");
            ExpectWriteFailure(() => ConfigStore.Update(c => { c.PlayerName = "Lost"; c.ProxyEnabled = true; }));
            check(!ConfigStore.Current.ProxyEnabled && ConfigStore.Current.PlayerName == "Manager" &&
                File.ReadAllText(ConfigStore.ConfigFile) == originalYaml, "generic update commits all fields or none");
        }
        using (File.Open(accountFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            ExpectWriteFailure(PlayerAccountService.Logout);
            check(PlayerAccountService.Current.Name == "NewGame" && File.ReadAllText(ConfigStore.ConfigFile) == originalYaml,
                "account replace failure leaves current identity and YAML unchanged");
        }
        PlayerAccountService.Current.Mode = "microsoft";
        PlayerAccountService.Current.AccessToken = "dummy";
        try { PlayerAccountService.RenameOffline("Unexpected"); } catch (InvalidOperationException) { }
        check(PlayerAccountService.Current.AccessToken == "dummy" && File.ReadAllText(accountFile) == originalAccount,
            "pending offline edits cannot overwrite an online identity");
        Reset(typeof(PlayerAccountService), "_current");
        PlayerAccountService.RenameOffline("Pending");
        check((await PlayerAccountService.PrepareLaunchAccountAsync()).Name == "Pending", "submitted nickname is the actual launch identity");
        try { ConfigStore.SetLaunchOptions(new(0, false, 0, 0, false, "-Xmx2G")); } catch (ArgumentException) { }
        check(ConfigStore.Current.InitialMemoryMb == 1024 && ConfigStore.Current.ExtraJvm == "", "invalid advanced settings retain prior snapshot");
        var ctx = new ManagerContext();
        var sink = AppEnvironment.LogSink;
        var writes = 0;
        AppEnvironment.LogSink = _ => writes++;
        foreach (var sample in new[] { "Authorization: Bearer SAMPLE", "[CHAT] <User> SAMPLE",
            "Cookie: abc=1; session=SAMPLE", "--accessToken SAMPLE", "hskey-authreq-SAMPLE", "X-Api-Key: SAMPLE" })
            ctx.AppendSessionLog(sample);
        check(writes == 0 && ctx.SessionLogSnapshot().Length == 0, "session excludes tokens, cookies, keys and chat");
        for (int i = 0; i < 10000; i++) ctx.AppendSessionLog(i.ToString());
        check(ctx.SessionLogSnapshot().Length == 32 && ctx.SessionLogSnapshot()[0] == "9968" &&
            ctx.SessionLogSnapshot(true).Length == 512 && ctx.SessionLogSnapshot()[^1] == "9999", "bounded home and detail buffers");
        AppEnvironment.LogSink = sink;
        check(writes == 10000 && ctx._dispatcher.Count == 0, "background log never schedules UI work");

        var preparing = new ManagerContext();
        var prepRoot = Directory.CreateDirectory(Path.Combine(root, "preparing")).FullName;
        preparing.State.ClientPath = prepRoot;
        preparing.ConfirmMemoryAsync = _ =>
        {
            preparing.CancelGameLaunch();
            return Task.FromResult(true);
        };
        await preparing.StartAsync(new MinecraftVersion { Directory = prepRoot }, "NewGame", 8192);
        check(!preparing.SessionActive && preparing.Game == null &&
            preparing.LastGameOutcome == GameExitOutcome.Cancelled &&
            RunHistory.Scan(new UpdateStore(prepRoot), default).Runs.Single().Status == RunStatus.Cancelled,
            "cancel during preparation creates no process and persists cancellation");

        check(await ctx.Connect(1) && ctx.EmbeddedProxy == null, "automatic proxy is off by default");
        ConfigStore.Update(c => c.ProxyOnGameLaunch = true);
        var manual = ctx.EmbeddedProxy = new();
        await ctx.Connect(2);
        await ctx.Release(2);
        check(!manual.HasExited && ctx.EmbeddedProxy == manual, "reuse manual helper");
        foreach (var existing in new[] { false, true })
        {
            ctx = new();
            NetworkAliasService.Assigned = existing;
            using var cts = new CancellationTokenSource();
            ctx.EmbeddedScale.Next.OnReady = cts.Cancel;
            try { await ctx.Connect(3, cts.Token); } catch (OperationCanceledException) { }
            await ctx.Release(3);
            check(ctx.EmbeddedScale.Next.HasExited && NetworkAliasService.Assigned == existing, "cancel preserves only preexisting alias " + existing);
        }
        ctx = new();
        ctx.EmbeddedScale.Next.OnReady = () => ctx.EmbeddedProxy = manual;
        await ctx.Connect(4);
        check(ctx.EmbeddedProxy == manual && !manual.HasExited && ctx.EmbeddedScale.Next.HasExited, "late helper cannot replace manual connection");
        ctx = new();
        NetworkAliasService.Assigned = false;
        await ctx.Connect(5);
        await ctx.Release(4);
        check(ctx.EmbeddedProxy != null && NetworkAliasService.Assigned, "old session cannot release new connection");
        await ctx.Release(5);
        await ctx.Release(5);
        check(ctx.EmbeddedProxy == null && !NetworkAliasService.Assigned, "automatic helper and alias released once");
        ctx = new();
        await ctx.Connect(6);
        var owned = await ctx.BeginManualProxyAsync();
        ctx.EndManualProxy();
        await ctx.Release(6);
        check(owned && ctx.EmbeddedProxy is { HasExited: false } && NetworkAliasService.Assigned, "manual takeover survives game exit");
        ctx.EmbeddedProxy!.Dispose();
        ConfigStore.Update(c => c.ProxyEnabled = false);
        foreach (var existing in new[] { false, true })
        {
            ctx = new();
            ctx.Tailscale.Status = new(true, existing);
            await ctx.Connect(7);
            await ctx.Release(7);
            check(ctx.Tailscale.Status.Connected == existing && !ConfigStore.Current.ProxyEnabled, "release only owned system session " + existing);
        }

        ctx = new();
        ctx.Tailscale.Status = new(true);
        using (var cancel = new CancellationTokenSource())
        {
            ctx.Tailscale.LoginStarted = cancel.Cancel;
            ctx.Tailscale.DelayedStatus = 1;
            try { await ctx.Connect(8, cancel.Token); } catch (OperationCanceledException) { }
            check(!ctx.Tailscale.Status.Connected && !ctx.OwnsLaunchProxy, "cancel during successful login cleans delayed daemon connection");
        }
        ctx = new();
        ctx.Tailscale.Status = new(true);
        await ctx.Connect(9);
        ctx.Tailscale.Status = new(true, true, "replacement");
        await ctx.Release(9);
        check(ctx.Tailscale.Status.Connected, "different system node on same address remains connected");

        foreach (var withWindow in new[] { false, true })
        {
            ctx = new();
            var dir = Directory.CreateDirectory(Path.Combine(root, "child-" + withWindow)).FullName;
            var start = new ProcessStartInfo(Environment.ProcessPath!)
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(SessionTests).Assembly.Location);
            start.ArgumentList.Add("--session-child");
            using var child = Process.Start(start)!;
            try
            {
                var done = ctx.Observe(child, dir);
                if (withWindow)
                {
                    async Task<long> NextWindow()
                    {
                        await child.StandardInput.WriteLineAsync("window");
                        return long.Parse((await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)))!);
                    }
                    var first = await NextWindow();
                    for (var i = 0; ctx.Phase != GameRunPhase.Running && i < 60; i++) await Task.Delay(50);
                    ctx.CancelGameLaunch();
                    check(first != 0 && ctx.Phase == GameRunPhase.Running && !child.HasExited, "early window wins over late cancel");
                    var replacement = await NextWindow();
                    check(first != replacement && ManagerContext.Find(child) == replacement, "hidden window is replaced by visible window of same PID");
                    child.StandardInput.Close();
                }
                else ctx.CancelGameLaunch();
                await done.WaitAsync(TimeSpan.FromSeconds(10));
                var run = RunHistory.Scan(new UpdateStore(dir), default).Runs.Single();
                check(withWindow ? ctx.LastGameOutcome == GameExitOutcome.Crashed && run.Result == RunResult.Failure :
                    ctx.LastGameOutcome == GameExitOutcome.Cancelled && run.Status == RunStatus.Cancelled &&
                    run.Result != RunResult.Failure && run.Failure == null, "rescan distinguishes crash and cancellation " + withWindow);
            }
            finally { if (!child.HasExited) child.Kill(); }
        }
    }
}
