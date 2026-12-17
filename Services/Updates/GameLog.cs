using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace SweetPotatoManager.Services.Updates;

internal sealed class RunEvidence
{
    public string Source { get; set; } = "";
    public DateTimeOffset Start { get; set; }
    public DateTimeOffset End { get; set; }
    public bool Estimated { get; set; }
    public bool Report { get; set; }
    public bool Launch { get; set; }
    public bool Ready { get; set; }
    public bool World { get; set; }
    public bool Stop { get; set; }
    public bool Crash { get; set; }
    public bool Early { get; set; }
    public bool Runtime { get; set; }
    public List<string> Clues { get; set; } = [];
    public string? StateKey { get; set; }
    public int? ExitCode { get; set; }
}

// Only retain selected evidence. Launch arguments and chat are neither indexed nor displayed.
internal static class GameLog
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly string[] Dates = ["ddMM'月'yyyy", "ddM'月'yyyy", "ddMMMyyyy", "yyyy-MM-dd"];
    private static readonly string[] Times = ["HH:mm:ss", "HH:mm:ss.FFFFFFF", "HH:mm:ss,FFFFFFF"];

    private static DateTimeOffset? Timestamp(string stamp, DateTime fallback, out bool dated)
    {
        dated = false;
        var date = fallback.Date;
        var split = stamp.IndexOf(' ');
        if (split > 0)
        {
            if (!DateTime.TryParseExact(stamp[..split], Dates, Invariant, DateTimeStyles.None, out date))
                return null;
            dated = true;
            stamp = stamp[(split + 1)..];
        }
        if (!DateTime.TryParseExact(stamp, Times, Invariant, DateTimeStyles.NoCurrentDateDefault, out var time)) return null;
        return new DateTimeOffset(date.Date + time.TimeOfDay);
    }

    private static DateTimeOffset? ReportTime(string line)
    {
        var stamp = line[5..].Split(" elapsed time:", 2)[0].Trim();
        // HotSpot uses e.g. Tue Dec 15 11:00:05 2026, sometimes with a zone abbreviation.
        stamp = Regex.Replace(stamp, @"(?<=\d\d:\d\d:\d\d) [A-Z]+ (?=\d{4}$)", " ");
        string[] formats = ["yyyy-MM-dd HH:mm:ss", "yyyy/M/d H:mm", "M/d/yy, h:mm tt", "ddd MMM d HH:mm:ss yyyy"];
        return DateTime.TryParseExact(stamp, formats, Invariant, DateTimeStyles.AllowWhiteSpaces, out var date)
            ? new DateTimeOffset(date) : null;
    }

    public static RunEvidence[] Read(FileInfo info, string source, CancellationToken ct)
    {
        var name = info.Name;
        var native = name.StartsWith("hs_err_pid", StringComparison.OrdinalIgnoreCase);
        var report = native || source.StartsWith("crash-reports/");
        var fallback = info.LastWriteTime;
        var knownDay = name.Length >= 10 && DateTime.TryParseExact(name[..10], "yyyy-MM-dd", Invariant,
            DateTimeStyles.None, out fallback);
        if (!knownDay) fallback = info.LastWriteTime;
        var fromName = Regex.Match(name, @"\d{4}-\d\d-\d\d_\d\d\.\d\d\.\d\d");
        var named = DateTime.TryParseExact(fromName.Value, "yyyy-MM-dd_HH.mm.ss", Invariant, DateTimeStyles.None, out var at);
        if (named) fallback = at;

        using var file = info.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var input = name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
            ? (Stream)new GZipStream(file, CompressionMode.Decompress) : file;
        using var reader = new StreamReader(input);
        var runs = new List<RunEvidence>();
        var run = new RunEvidence { Source = source, Report = report, Estimated = !named };
        string? last = null;
        bool valid = false;
        void Finish()
        {
            if (report)
            {
                if (!valid) return;
                run.Crash = true;
                if (run.Start == default) run.Start = fallback;
                run.End = run.Start;
            }
            else
            {
                if (run.Start == default)
                {
                    if (!run.Crash && !run.Ready && !run.World) return;
                    run.Start = info.LastWriteTime;
                    run.Estimated = true;
                }
                run.End = last != null ? Timestamp(last, run.Start.LocalDateTime, out _) ?? run.Start : run.Start;
                if (run.End < run.Start && run.Start - run.End > TimeSpan.FromHours(12))
                {
                    if (run.Estimated) run.Start = run.Start.AddDays(-1);
                    else run.End = run.End.AddDays(1);
                }
                if (run.End < run.Start) run.End = run.Start;
            }
            runs.Add(run);
        }

        int lineNumber = 0;
        long chars = 0;
        while (reader.ReadLine() is { } line)
        {
            if (++lineNumber % 256 == 0) ct.ThrowIfCancellationRequested();
            chars += line.Length;
            if (chars > 256 * 1024 * 1024) throw new InvalidDataException("日志过大");
            if (line.Length == 0) continue;
            if (report)
            {
                if (line.Contains("Minecraft Crash Report") || native &&
                    (line.Contains("Java Runtime Environment") || line.Contains("Problematic frame:"))) valid = true;
                if (line.StartsWith("Time:") && ReportTime(line) is { } time)
                {
                    run.Start = time;
                    run.Estimated = false;
                }
                if (line.StartsWith("Description:"))
                {
                    run.Early = line.Contains("Initializing game") || line.Contains("registering config options") ||
                        line.Contains("mod loading", StringComparison.OrdinalIgnoreCase);
                    run.Runtime = line.Contains("Ticking entity") || line.Contains("Rendering entity") ||
                        line.Contains("Ticking block entity") || line.Contains("Rendering Block Entity");
                }
                // A short lifetime alone does not establish the stage of a JVM failure.
                if (native && (line.Contains("not fully initialized") || line.Contains("Error occurred during initialization of VM") ||
                    line.StartsWith("Event:") && line.Contains("fml.loading.modscan.")))
                {
                    run.Early = true;
                    Add(run, line);
                }
            }
            else if (line[0] == '[' && line.IndexOf(']') is > 7 and < 40)
            {
                if (line.Contains("[CHAT]")) continue;
                var launch = line.Contains("ModLauncher running:") || line.Contains("Loading Minecraft ") && line.Contains("Fabric Loader");
                var stamp = line[1..line.IndexOf(']')];
                if (launch && run.Launch && Timestamp(stamp, fallback, out _) is { } start && start > run.Start.AddSeconds(1))
                {
                    Finish();
                    run = new RunEvidence { Source = source };
                }
                if (run.Start == default && Timestamp(stamp, fallback, out var dated) is { } first)
                {
                    run.Start = first;
                    run.Estimated = !dated && !knownDay;
                }
                last = stamp;
                if (launch) { run.Launch = true; continue; }
                var render = line.Contains("[Render thread/") || line.Contains("[Client thread/");
                if (line.Contains("Game took ") && line.Contains(" seconds to start") ||
                    render && (line.EndsWith("Startup complete") || line.EndsWith("Reached main menu")))
                {
                    run.Ready = true;
                    Add(run, line);
                }
                if (line.Contains("[local:") && line.Contains(" logged in with entity id ") ||
                    render && (line.Contains("ClientAdvancements") && line.Contains(" advancements") ||
                        line.Contains("Minimap updated server level id:") || line.Contains("Joined the world") || line.Contains("ClientLevel") && line.Contains("Joining world")))
                {
                    run.World = true;
                    Add(run, line.Contains(" logged in ") ? "logged in with entity id" : line);
                }
                if (render && line.EndsWith("Stopping!"))
                {
                    run.Stop = true;
                    Add(run, line);
                }
                if (line.Contains("Game crashed!") || line.Contains("Crash report saved to") ||
                    line.Contains("This crash report has been saved to") || line.Contains("Encountered an unexpected exception"))
                {
                    run.Crash = true;
                    Add(run, line);
                }
            }
            if (!report && (line.StartsWith("Exception in thread \"main\"") || line.Contains("Failed to start Minecraft") ||
                line.Contains("Incompatible mods found!") || line.Contains("Failed to complete lifecycle event")))
            {
                run.Crash = run.Early = true;
                Add(run, line);
            }
            if (report && lineNumber <= 160 || run.Crash)
            {
                if (line.StartsWith("Description:") || line.StartsWith("Caused by:") ||
                    line.StartsWith("java.") && line.Contains("Exception") || line.Contains("OutOfMemoryError") ||
                    line.Contains("Native memory allocation") || line.Contains("insufficient memory for the Java") ||
                    line.Contains("Problematic frame:") || line.Contains("EXCEPTION_ACCESS_VIOLATION") ||
                    line.Contains("MixinApplyError") || line.Contains("Missing mandatory dependencies") ||
                    line.Contains("DuplicateModsFoundException") || line.Contains("UnsupportedClassVersionError") ||
                    line.Contains("ConfigLoaderForge.") || line.Contains("IrisConfig."))
                    Add(run, line);
            }
        }
        Finish();
        return runs.ToArray();
    }

    private static void Add(RunEvidence run, string text)
    {
        if (run.Clues.Count >= 14 || text.Contains("accessToken", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Command Line:") || text.Contains("[CHAT]")) return;
        var clue = text.Trim();
        if (clue.Length > 220) clue = clue[..220] + "…";
        if (!run.Clues.Contains(clue)) run.Clues.Add(clue);
    }

    public static string Diagnosis(IEnumerable<RunEvidence> evidence)
    {
        var text = string.Join('\n', evidence.SelectMany(x => x.Clues));
        bool Has(string value) => text.Contains(value, StringComparison.OrdinalIgnoreCase);
        if (Has("insufficient memory") || Has("Native memory allocation")) return "Java 无法分配本机内存";
        if (Has("OutOfMemoryError")) return "Java 内存不足";
        if (Has("Mod with id iris not found in ModList")) return "注册配置时未找到 Iris" +
            (Has("sodium") ? " · 调用栈涉及 Sodium" : "");
        if (Has("registering config options")) return "Mod 注册配置选项时出错";
        if (Has("DuplicateModsFoundException")) return "检测到重复加载的 Mod";
        if (Has("Missing mandatory dependencies") || Has("Incompatible mods found!")) return "Mod 依赖缺失或版本不兼容";
        if (Has("UnsupportedClassVersionError")) return "Java 版本不兼容";
        if (Has("MixinApplyError") || Has("InjectionError")) return "Mixin 注入失败";
        if (Has("Rendering Block Entity") || Has("Rendering entity")) return "渲染实体或方块实体时出错";
        if (Has("EXCEPTION_ACCESS_VIOLATION") || Has("Problematic frame:")) return "Java 虚拟机或本机库发生异常";
        if (Has("AccessDeniedException")) return "文件访问被拒绝";
        return "现有证据不足以判断原因";
    }
}
