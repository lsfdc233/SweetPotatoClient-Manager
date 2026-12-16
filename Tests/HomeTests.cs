using SweetPotatoManager.Services;
using SweetPotatoManager.Services.Updates;

internal static class HomeTests
{
    public static void Run(string root, Action<bool, string> check)
    {
        Directory.CreateDirectory(root);
        var home = new HomeSettings();
        foreach (int width in new[] { 320, 579, 580, 612, 875, 876, 900, 924, 1260 })
        {
            var (columns, unit) = HomeSettings.GridSize(width);
            var occupied = new HashSet<(int, int)>();
            home.Tiles = [new("server", 2, 2), new("quick", 1, 2), new("tasks", 2, 1), new("version", 1, 1)];
            bool ok = unit % 4 == 0 && columns * unit + (columns - 1) * 12 <= width;
            foreach (var (tile, x, y) in home.Layout(columns))
                for (int c = x; c < x + tile.Columns; c++)
                    for (int r = y; r < y + tile.Rows; r++) ok &= c < columns && occupied.Add((c, r));
            check(ok && occupied.Count == 9, "home grid " + width);
        }
        check(HomeSettings.GridSize(875).Columns == 4 && HomeSettings.GridSize(876) == (6, 136),
            "six-column grid at 125 percent desktop scaling");
        var draft = home.Copy();
        draft.Tiles.Clear(); draft.Pins.Clear(); draft.Tasks.Add(new HomeTask("demo"));
        check(home.Tiles.Count == 4 && home.Pins.Count == 7 && home.Tasks.Count == 0, "independent home draft");
        var settings = Path.Combine(root, "home.json");
        home.Tiles.Add(new("unknown", 4, 3)); home.Tiles.Add(new("tasks", 1, 1)); home.Style = 2;
        UpdateStore.Save(settings, home);
        var loaded = HomeSettings.Read(settings);
        check(loaded.Tiles.Count == 4 && loaded.Style == 2, "home settings and validation");
        var now = new DateTimeOffset(new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Local));
        GameRun Run(int a, int b, RunStatus status) => new(now.AddHours(a), now.AddHours(b), status, false, false, "", [], [], null);
        var days = HomeDay.Build([Run(-13,-11,RunStatus.RuntimeCrash),Run(-13,-12,RunStatus.World),
            Run(-10,-8,RunStatus.LaunchFailure),Run(-8,-6,RunStatus.Unknown),Run(-24*32,-24*31,RunStatus.Crash)], now);
        check(days.Length == 30 && days[^1].Date == new DateOnly(2026, 12, 16), "30 local days");
        check(days[^1].Duration.TotalHours == 1 && days[^2].Duration.TotalHours == 1, "midnight split and interval de-duplication");
        check(days[^1].Crashes == 1 && days.Sum(x => x.Crashes) == 1, "crashes counted at exit, no failed startup");
        var failed = HomeDay.Build([Run(-13, -12, RunStatus.LaunchFailure)], now);
        check(days[^1].StartupFailures == 1 && failed.Sum(d => d.StartupFailures) == 1 &&
            failed[^1] is { StartupFailures: 1, Active: false, Crashes: 0 } && failed[^1].Level(true) == 6,
            "launch failures are visible separately at midnight");
        check(days[0].Runs.Length == 0 && !days[0].Active, "unknown dates have no invented activity");
        check(HomeServer.Endpoint("play.example.com:25567", out _, out int port) && port == 25567 &&
            HomeServer.Endpoint("[::1]:25565", out _, out _) && !HomeServer.Endpoint("--demo", out _, out _) &&
            !HomeServer.Endpoint("http://example.com", out _, out _), "server endpoint validation");
        var store = new UpdateStore(root);
        File.WriteAllBytes(store.Resolve("servers.dat"), Convert.FromHexString(
            "0A0000090007736572766572730A000000010800046E616D650003416263080002697000096C6F63616C686F73740000"));
        check(HomeServer.Read(store) is [{ Name: "Abc", Address: "localhost" }], "read Java servers.dat");
        File.WriteAllText(store.Resolve("home-servers.json"), """[{"name":"服","address":"localhost:25566","maintenance":true,"wiki":"https://example.org/wiki"},{"name":"bad","address":"--demo"}]""");
        check(HomeServer.Read(store) is [{ Name: "服", Maintenance: true }], "distribution servers override game list");
        check(HomeServer.Read(store)[0].WikiPage?.AbsolutePath == "/wiki" &&
            new HomeServer("服", "localhost", Wiki: "file:///demo").WikiPage == null &&
            new HomeServer("服", "localhost", Wiki: "https://test@example.org").WikiPage == null, "server Wiki HTTPS only");
        check(LoopbackStatus().GetAwaiter().GetResult(), "server status request and player counts");
    }

    private static async Task<bool> LoopbackStatus()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (System.Net.IPEndPoint)listener.LocalEndpoint;
        var status = new HomeServer("test", endpoint.ToString()).StatusAsync(timeout.Token);
        using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
        using var stream = connection.GetStream();
        byte[] size = new byte[1];
        await stream.ReadExactlyAsync(size, timeout.Token);
        var request = new byte[size[0] + 2];
        await stream.ReadExactlyAsync(request, timeout.Token);
        if (request is not [0, .., 1, 1, 0]) return false;
        var json = """{"players":{"online":3,"max":25}}"""u8.ToArray();
        byte[] reply = [(byte)(json.Length + 2), 0, (byte)json.Length, .. json];
        await stream.WriteAsync(reply, timeout.Token);
        return (await status).StartsWith("3 / 25 人");
    }
}
