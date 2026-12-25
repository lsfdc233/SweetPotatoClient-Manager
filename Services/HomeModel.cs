using SweetPotatoManager.Services.Updates;

namespace SweetPotatoManager.Services;

internal sealed record HomeTile(string Key, int Columns, int Rows);
internal sealed record HomeTask(string Text, bool Done = false);
internal sealed record TileSlot(HomeTile Tile, int Column, int Row);

internal sealed class HomeSettings
{
    public static readonly HomeTile[] Catalog = [
        new("server",2,2), new("updates",2,1), new("quick",2,2), new("tasks",2,1),
        new("backup",1,1), new("version",1,1)];
    public static readonly string[] Shortcuts = ["游戏目录","我的截图","模组目录","光影包","启动设置","崩溃报告","资源包","服务器 Wiki",
        "本地存档","进入存档","最近存档","最近服务器","检查更新","历史与恢复","备份配置","游戏日志","管理器更新","刷新客户端","玩家名"];
    public int Style { get; set; }
    public bool Daily { get; set; } = true;
    public bool Crashes { get; set; }
    public string LastWelcome { get; set; } = "";
    public string Background { get; set; } = "";
    public int Shade { get; set; } = 90;
    public List<HomeTile> Tiles { get; set; } = Catalog[..4].ToList();
    public List<string> Pins { get; set; } = Shortcuts[..7].ToList();
    public List<HomeTask> Tasks { get; set; } = [];
    public HomeSettings Copy()
    {
        var copy = (HomeSettings)MemberwiseClone();
        copy.Tiles = [.. Tiles]; copy.Pins = [.. Pins]; copy.Tasks = [.. Tasks];
        return copy;
    }

    public static HomeSettings Read(string path)
    {
        if (!File.Exists(path)) return new();
        var s = UpdateStore.Load<HomeSettings>(path);
        s.Tiles = (s.Tiles ?? []).Where(t => t is { Columns: 1 or 2, Rows: 1 or 2 } &&
            Catalog.Any(item => item.Key == t.Key)).DistinctBy(t => t.Key).ToList();
        s.Pins = (s.Pins ?? []).Intersect(Shortcuts).ToList();
        s.Tasks = (s.Tasks ?? []).Where(t => !string.IsNullOrWhiteSpace(t?.Text)).ToList();
        s.Style = Math.Clamp(s.Style, 0, 2);
        s.Shade = Math.Clamp(s.Shade, 65, 100);
        if (!Path.IsPathFullyQualified(s.Background ?? "") || s.Background!.StartsWith(@"\\")) s.Background = "";
        return s;
    }

    public static (int Columns, int Unit) GridSize(double width)
    {
        // Keep columns in pairs so a 2×2 tile fits. Reserve 136 effective pixels per cell.
        var pairs = (int)((width + 12) / (2 * (136 + 12)));
        var columns = 2 * Math.Clamp(pairs, 1, 3);
        return (columns, Math.Max(1, (int)((width + 12) / columns - 12) / 4) * 4);
    }

    // Find the first free rectangle, including gaps left by preceding taller tiles.
    public IEnumerable<TileSlot> Layout(int columns)
    {
        var occupied = new HashSet<int>();
        foreach (var tile in Tiles)
        {
            if (columns < tile.Columns) throw new ArgumentOutOfRangeException(nameof(columns));
            var offsets = Enumerable.Range(0, tile.Rows * tile.Columns)
                .Select(i => i / tile.Columns * columns + i % tile.Columns).ToArray();
            var pos = 0;
            while (pos % columns + tile.Columns > columns || offsets.Any(i => occupied.Contains(pos + i))) pos++;
            foreach (var offset in offsets) occupied.Add(pos + offset);
            yield return new(tile, pos % columns, pos / columns);
        }
    }
}

internal sealed record HomeDay(DateOnly Date, GameRun[] Runs, TimeSpan Duration, int Crashes, int StartupFailures)
{
    public bool Active => Runs.Any(r =>
        (r.Status is RunStatus.Started or RunStatus.World or RunStatus.Stopped or RunStatus.RuntimeCrash)
        && (DateOnly.FromDateTime(r.Start.LocalDateTime) == Date || r.End.LocalDateTime > Date.ToDateTime(TimeOnly.MinValue)));
    public string Time => Format(Duration);
    public static string Format(TimeSpan time) => time.TotalMinutes < 1 ? time > TimeSpan.Zero ? "不足 1 分钟" : "无时长记录" :
        time.TotalHours < 1 ? $"{time.Minutes} 分钟" : $"{(int)time.TotalHours} 小时 {time.Minutes} 分钟";
    public int Level(bool crashes) => crashes
        ? Crashes switch { 0 when StartupFailures > 0 => 6, 0 => Active ? 1 : 0, 1 => 2, 2 => 3, < 5 => 4, _ => 5 }
        : !Active ? 0 : Duration.TotalMinutes switch { < 30 => 1, < 120 => 2, < 240 => 3, _ => 4 };

    // Attribute a crash to the day of exit. A failed startup alone is not proof of a runtime crash.
    public static HomeDay[] Build(IEnumerable<GameRun> source, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        var recent = source.Where(r => r.Start <= now && r.End.LocalDateTime.Date >= now.LocalDateTime.Date.AddDays(-29)).ToArray();
        return Enumerable.Range(-29, 30).Select(offset =>
        {
            var date = today.AddDays(offset);
            var start = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local));
            var next = new DateTimeOffset(date.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Local));
            var end = now < next ? now : next;
            var runs = recent.Where(r => r.Start < next && (r.End > start || r.Start >= start || (r.End == start && r.Status is RunStatus.RuntimeCrash or RunStatus.Crash or RunStatus.LaunchFailure))).ToArray();
            var duration = TimeSpan.Zero;
            var cursor = start;
            foreach (var run in runs.OrderBy(r => r.Start))
            {
                if (run.Status is RunStatus.LaunchFailure or RunStatus.Unknown or RunStatus.Cancelled or RunStatus.Crash) continue;
                var left = run.Start > cursor ? run.Start : cursor;
                var right = run.End < end ? run.End : end;
                if (right <= left) continue;
                duration += right - left;
                cursor = right;
            }
            var crashes = runs.Count(r => r.Status is RunStatus.RuntimeCrash or RunStatus.Crash && r.End < next && r.End <= now);
            var failures = runs.Count(r => r.Status == RunStatus.LaunchFailure && r.End < next && r.End <= now);
            return new HomeDay(date, runs, duration, crashes, failures);
        }).ToArray();
    }
}
