using SweetPotatoManager.Services.Updates;

namespace SweetPotatoManager.Services.Diagnostics;

public static class LaunchFailureTitles
{
    public static string TitleFor(string kind) => kind switch
    {
        LaunchIssueKinds.JavaMissing or LaunchIssueKinds.JavaUnreadable or LaunchIssueKinds.JavaProbeFailed =>
            "缺少或无法识别 Java",
        LaunchIssueKinds.JavaVersionIncompatible or LaunchIssueKinds.JavaArchitectureMismatch =>
            "Java 与版本要求不兼容",
        LaunchIssueKinds.VersionJsonMissing or LaunchIssueKinds.VersionJsonInvalid or LaunchIssueKinds.MainClassMissing
            or LaunchIssueKinds.GameDirectoryMissing or LaunchIssueKinds.PlayerNameMissing => "版本配置无效",
        LaunchIssueKinds.MainJarMissing or LaunchIssueKinds.MainJarSizeMismatch or
            LaunchIssueKinds.MainJarHashMismatch or LaunchIssueKinds.MainJarUnreadable => "客户端主 JAR 缺失或损坏",
        LaunchIssueKinds.LibraryMissing or LaunchIssueKinds.LibraryInvalidPath or LaunchIssueKinds.LibrarySizeMismatch or
            LaunchIssueKinds.LibraryHashMismatch or LaunchIssueKinds.LibraryUnreadable or
            LaunchIssueKinds.ClasspathMissing => "classpath 依赖缺失或损坏",
        LaunchIssueKinds.ModulePathMissing => "module path 依赖缺失",
        LaunchIssueKinds.NativeMissing or LaunchIssueKinds.NativeSizeMismatch or LaunchIssueKinds.NativeHashMismatch or
            LaunchIssueKinds.NativeUnreadable or LaunchIssueKinds.NativeExtractFailed or
            LaunchIssueKinds.NativeDirectoryFailed => "natives 缺失或解压失败",
        LaunchIssueKinds.AssetsIndexMissing or LaunchIssueKinds.AssetsIndexInvalid or
            LaunchIssueKinds.AssetsIndexSizeMismatch or LaunchIssueKinds.AssetsIndexHashMismatch or
            LaunchIssueKinds.AssetMissing or LaunchIssueKinds.AssetSizeMismatch or
            LaunchIssueKinds.AssetHashMismatch => "assets 缺失或损坏",
        LaunchIssueKinds.ArgumentUnresolved => "启动参数存在未解析占位符",
        LaunchIssueKinds.ProcessStartFailed => "Java 进程未能启动",
        LaunchIssueKinds.IssuesTruncated => "启动前检查发现问题",
        _ => "启动前检查未通过"
    };
}

/// <summary>失败分类：稳定的 Code + 可显示的 Label + 关键证据行。</summary>
public sealed record FailureDiagnosis(string Code, string Label, string[] Details);

public static class FailureClassifier
{
    public const string InsufficientEvidence = "insufficient-evidence";
    public const string ProcessExit = "process-exit";

    public static FailureDiagnosis Classify(IEnumerable<string> clues, int? exitCode = null,
        string? explicitKind = null, string? explicitLabel = null, string[]? details = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitKind))
            return new(explicitKind, explicitLabel ?? "启动前检查未通过", details ?? []);
        var text = string.Join('\n', clues);
        bool Has(string value) => text.Contains(value, StringComparison.OrdinalIgnoreCase);
        if (Has("insufficient memory") || Has("Native memory allocation"))
            return new("java-native-memory", "Java 无法分配本机内存", []);
        if (Has("OutOfMemoryError")) return new("java-memory", "Java 内存不足", []);
        if (Has("Mod with id iris not found in ModList"))
            return new("mod-config-iris", "注册配置时未找到 Iris" + (Has("sodium") ? " · 调用栈涉及 Sodium" : ""), []);
        if (Has("registering config options")) return new("mod-config", "Mod 注册配置选项时出错", []);
        if (Has("DuplicateModsFoundException")) return new("duplicate-mods", "检测到重复加载的 Mod", []);
        if (Has("Missing mandatory dependencies") || Has("Incompatible mods found!"))
            return new("mod-dependency", "Mod 依赖缺失或版本不兼容", []);
        if (Has("UnsupportedClassVersionError")) return new("java-version", "Java 版本不兼容", []);
        if (Has("MixinApplyError") || Has("InjectionError")) return new("mixin", "Mixin 注入失败", []);
        if (Has("Rendering Block Entity") || Has("Rendering entity"))
            return new("rendering", "渲染实体或方块实体时出错", []);
        if (Has("EXCEPTION_ACCESS_VIOLATION") || Has("Problematic frame:"))
            return new("jvm-native-crash", "Java 虚拟机或本机库发生异常", []);
        if (Has("AccessDeniedException")) return new("file-access", "文件访问被拒绝", []);
        if (exitCode is not (null or 0))
            return new(ProcessExit, $"Java 进程退出（code={exitCode}），日志不足以判断原因", []);
        return new(InsufficientEvidence, "现有证据不足以判断原因", []);
    }
}

public sealed record RunComparison(
    DateTimeOffset BaselineStart,
    string[] ModAdded, string[] ModRemoved, string[] ModChanged, bool ModsKnown,
    bool JavaKnown, bool JavaChanged, string JavaDetail,
    bool ArgumentsKnown, bool ArgumentsChanged, string[] ArgumentAdded, string[] ArgumentRemoved,
    string[] Notes)
{
    public bool ModsChanged => ModAdded.Length + ModRemoved.Length + ModChanged.Length > 0;
    public bool HasChanges => ModsChanged || JavaChanged || ArgumentsChanged;

    public string Describe()
    {
        var parts = new List<string>();
        if (!ModsKnown) parts.Add("Mod 无法比较");
        else if (!ModsChanged) parts.Add("Mod 无变化");
        else
        {
            var bits = new List<string>();
            if (ModAdded.Length > 0) bits.Add($"新增 {ModAdded.Length} 项（{BriefList(ModAdded)}）");
            if (ModRemoved.Length > 0) bits.Add($"移除 {ModRemoved.Length} 项（{BriefList(ModRemoved)}）");
            if (ModChanged.Length > 0) bits.Add($"修改 {ModChanged.Length} 项（{BriefList(ModChanged)}）");
            parts.Add("Mod 变化：" + string.Join("，", bits));
        }
        if (!JavaKnown) parts.Add("Java 无法比较");
        else if (!JavaChanged) parts.Add("Java 无变化");
        else parts.Add("Java 变化：" + (JavaDetail.Length > 0 ? JavaDetail : "选中项已变"));
        if (!ArgumentsKnown) parts.Add("启动参数无法比较");
        else if (!ArgumentsChanged) parts.Add("启动参数无变化");
        else
        {
            var bits = new List<string>();
            if (ArgumentAdded.Length > 0) bits.Add("新增 " + BriefList(ArgumentAdded, 3));
            if (ArgumentRemoved.Length > 0) bits.Add("移除 " + BriefList(ArgumentRemoved, 3));
            parts.Add("启动参数变化" + (bits.Count > 0 ? "（" + string.Join("；", bits) + "）" : "（内容摘要变化）"));
        }
        var text = "与上次成功运行相比：" + string.Join("；", parts);
        if (Notes.Length > 0) text += "（" + string.Join("；", Notes) + "）";
        return text;
    }

    private static string BriefList(string[] values, int max = 2)
    {
        static string Brief(string value) => value.Length <= 72 ? value : value[..71] + "…";
        var shown = string.Join("、", values.Take(max).Select(Brief));
        return values.Length > max ? shown + $" 等 {values.Length} 项" : shown;
    }
}

public static class RunComparisonBuilder
{
    public static RunComparison Compare(DateTimeOffset baselineStart,
        string? currentStateKey, Snapshot? currentSnapshot,
        string? baselineStateKey, Snapshot? baselineSnapshot,
        LaunchDiagnostics? currentLaunch, LaunchDiagnostics? baselineLaunch, bool baselineExternal)
    {
        var notes = new List<string>();
        var added = new List<string>();
        var removed = new List<string>();
        var changed = new List<string>();
        var modsKnown = false;
        if (!string.IsNullOrWhiteSpace(currentStateKey) && !string.IsNullOrWhiteSpace(baselineStateKey))
        {
            if (currentStateKey.Equals(baselineStateKey, StringComparison.Ordinal))
            {
                modsKnown = true;
            }
            else if (currentSnapshot != null && baselineSnapshot != null)
            {
                modsKnown = true;
                var now = currentSnapshot.Files.Where(x => x.Value != null)
                    .ToDictionary(x => x.Key, x => x.Value!.Blob, StringComparer.OrdinalIgnoreCase);
                var old = baselineSnapshot.Files.Where(x => x.Value != null)
                    .ToDictionary(x => x.Key, x => x.Value!.Blob, StringComparer.OrdinalIgnoreCase);
                added.AddRange(now.Keys.Where(x => !old.ContainsKey(x)).OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
                removed.AddRange(old.Keys.Where(x => !now.ContainsKey(x)).OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
                changed.AddRange(now.Keys.Where(x => old.TryGetValue(x, out var blob) && !blob.Equals(now[x], StringComparison.Ordinal))
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
            }
            else
            {
                notes.Add("缺少可比较的启动前 Mod 组合快照");
            }
        }
        else
        {
            notes.Add("缺少启动前 Mod 组合记录");
        }

        var javaKnown = false;
        var javaChanged = false;
        var javaDetail = "";
        var currentJava = currentLaunch?.Java;
        var baselineJava = baselineLaunch?.Java;
        if (currentJava is { Available: true, Version.Length: > 0 } &&
            baselineJava is { Available: true, Version.Length: > 0 })
        {
            javaKnown = true;
            var same = currentJava.MajorVersion == baselineJava.MajorVersion &&
                       currentJava.Version.Equals(baselineJava.Version, StringComparison.OrdinalIgnoreCase) &&
                       currentJava.Architecture.Equals(baselineJava.Architecture, StringComparison.OrdinalIgnoreCase) &&
                       currentJava.Vendor.Equals(baselineJava.Vendor, StringComparison.OrdinalIgnoreCase) &&
                       currentJava.Is64Bit == baselineJava.Is64Bit;
            if (!same)
            {
                javaChanged = true;
                javaDetail = $"{baselineJava.Version} {baselineJava.Vendor} {baselineJava.Architecture} → " +
                             $"{currentJava.Version} {currentJava.Vendor} {currentJava.Architecture}";
            }
            else if (!currentJava.Path.Equals(baselineJava.Path, StringComparison.OrdinalIgnoreCase))
            {
                javaChanged = true;
                javaDetail = $"路径 {Brief(baselineJava.Path)} → {Brief(currentJava.Path)}";
            }
        }

        var argumentsKnown = false;
        var argumentsChanged = false;
        var argumentAdded = new List<string>();
        var argumentRemoved = new List<string>();
        var currentParameters = currentLaunch?.Parameters;
        var baselineParameters = baselineLaunch?.Parameters;
        if (currentParameters is { ArgumentsDigest.Length: > 0 } &&
            baselineParameters is { ArgumentsDigest.Length: > 0 })
        {
            argumentsKnown = true;
            if (!currentParameters.ArgumentsDigest.Equals(baselineParameters.ArgumentsDigest, StringComparison.Ordinal))
            {
                argumentsChanged = true;
                var oldArgs = baselineParameters.JvmArgs.Concat(baselineParameters.GameArgs).ToArray();
                var newArgs = currentParameters.JvmArgs.Concat(currentParameters.GameArgs).ToArray();
                var oldCounts = oldArgs.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
                var newCounts = newArgs.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
                argumentAdded.AddRange(newArgs.Where(x => newCounts[x] > oldCounts.GetValueOrDefault(x))
                    .Select(Readable).Distinct());
                argumentRemoved.AddRange(oldArgs.Where(x => oldCounts[x] > newCounts.GetValueOrDefault(x))
                    .Select(Readable).Distinct());
                if (!string.Equals(currentParameters.MainClass, baselineParameters.MainClass, StringComparison.Ordinal))
                {
                    argumentAdded.Add("主类 " + currentParameters.MainClass);
                    argumentRemoved.Add("主类 " + baselineParameters.MainClass);
                }
            }
        }

        if (baselineExternal)
        {
            notes.Add("最近一次成功运行来自外部启动，没有启动配置证据");
        }
        else if (currentLaunch == null)
        {
            notes.Add("本次失败缺少启动记录");
        }
        else if (baselineLaunch == null)
        {
            notes.Add("找不到上次成功运行的启动记录");
        }
        else
        {
            if (!javaKnown)
                notes.Add(baselineLaunch.Java == null
                    ? "上次成功运行缺少 Java 记录（旧版启动记录）"
                    : "本次失败缺少可比较的 Java 记录");
            if (!argumentsKnown)
                notes.Add(baselineLaunch.Parameters == null
                    ? "上次成功运行缺少启动参数记录（旧版启动记录）"
                    : "本次失败缺少可比较的启动参数记录");
        }

        return new RunComparison(baselineStart,
            added.ToArray(), removed.ToArray(), changed.ToArray(), modsKnown,
            javaKnown, javaChanged, javaDetail,
            argumentsKnown, argumentsChanged, argumentAdded.ToArray(), argumentRemoved.ToArray(),
            notes.Distinct().ToArray());
    }

    private static string Brief(string value) => value.Length <= 80 ? value : value[..79] + "…";

    private static string Readable(string argument)
    {
        if (argument.StartsWith("<classpath:", StringComparison.Ordinal) ||
            argument.StartsWith("<modulepath:", StringComparison.Ordinal))
        {
            var label = argument.StartsWith("<classpath:", StringComparison.Ordinal) ? "classpath" : "module path";
            var body = argument[(argument.IndexOf(':') + 1)..].TrimEnd('>');
            var split = body.IndexOf(':');
            if (split > 0) return $"{label}（{body[..split]} 项，摘要 {body[(split + 1)..]}）";
        }
        return Brief(argument);
    }
}
