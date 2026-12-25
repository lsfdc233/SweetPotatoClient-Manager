using System.Diagnostics;
using System.Text.Json.Serialization;

namespace SweetPotatoManager.Services.Diagnostics;

/// <summary>单次启动的高级选项。零初始内存表示自动分配，未指定尺寸时沿用游戏默认值。</summary>
public sealed record LaunchOptions(int InitialMemoryMb, bool OverrideSize, int Width, int Height, bool Fullscreen, string ExtraJvm = "")
{
    public IEnumerable<string> ExtraArguments => ExtraJvm.Split(['\r', '\n'],
        StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    // One argument per line. Keep the main class, agent and memory under launcher control.
    private static bool Supported(string arg) =>
        (arg.StartsWith("-D", StringComparison.Ordinal) && arg.Length > 2 ||
         arg.StartsWith("-XX:", StringComparison.Ordinal) && arg.Length > 4 ||
         arg.StartsWith("-Xss", StringComparison.Ordinal) ||
         arg.StartsWith("--add-opens=", StringComparison.Ordinal) ||
         arg.StartsWith("--add-exports=", StringComparison.Ordinal)) &&
        !arg.StartsWith("-XX:MaxHeapSize=", StringComparison.OrdinalIgnoreCase) &&
        !arg.StartsWith("-XX:InitialHeapSize=", StringComparison.OrdinalIgnoreCase) &&
        !arg.Contains('\0') && SessionLogFilter.Clean(arg).Length > 0;

    public string? Validate(int maximum) =>
        ExtraArguments.Any(a => !Supported(a)) ? "附加参数每行一项，仅支持非敏感的 -D、-XX:、-Xss、--add-opens= 和 --add-exports= 选项。堆大小请使用内存设置。" :
        InitialMemoryMb < 0 || InitialMemoryMb > maximum ? "初始内存不能高于最大内存，填 0 使用自动分配。" :
        OverrideSize && (Width <= 0 || Height <= 0) ? "游戏窗口宽度和高度必须为正整数。" : null;
}

/// <summary>稳定标识，不随界面文案改名；写入启动记录后可用于比较和筛选。</summary>
public static class LaunchIssueKinds
{
    public const string VersionJsonMissing = "version-json-missing";
    public const string VersionJsonInvalid = "version-json-invalid";
    public const string MainClassMissing = "main-class-missing";
    public const string GameDirectoryMissing = "game-directory-missing";
    public const string PlayerNameMissing = "player-name-missing";
    public const string MainJarMissing = "main-jar-missing";
    public const string MainJarSizeMismatch = "main-jar-size-mismatch";
    public const string MainJarHashMismatch = "main-jar-hash-mismatch";
    public const string MainJarUnreadable = "main-jar-unreadable";
    public const string LibraryMissing = "library-missing";
    public const string LibraryInvalidPath = "library-invalid-path";
    public const string LibrarySizeMismatch = "library-size-mismatch";
    public const string LibraryHashMismatch = "library-hash-mismatch";
    public const string LibraryUnreadable = "library-unreadable";
    public const string ClasspathMissing = "classpath-missing";
    public const string ModulePathMissing = "module-path-missing";
    public const string NativeMissing = "native-missing";
    public const string NativeSizeMismatch = "native-size-mismatch";
    public const string NativeHashMismatch = "native-hash-mismatch";
    public const string NativeUnreadable = "native-unreadable";
    public const string NativeExtractFailed = "native-extract-failed";
    public const string NativeDirectoryFailed = "native-directory-failed";
    public const string AssetsIndexMissing = "assets-index-missing";
    public const string AssetsIndexInvalid = "assets-index-invalid";
    public const string AssetsIndexSizeMismatch = "assets-index-size-mismatch";
    public const string AssetsIndexHashMismatch = "assets-index-hash-mismatch";
    public const string AssetMissing = "asset-missing";
    public const string AssetSizeMismatch = "asset-size-mismatch";
    public const string AssetHashMismatch = "asset-hash-mismatch";
    public const string JavaMissing = "java-missing";
    public const string JavaUnreadable = "java-unreadable";
    public const string JavaProbeFailed = "java-probe-failed";
    public const string JavaVersionHigher = "java-version-higher";
    public const string JavaVersionIncompatible = "java-version-incompatible";
    public const string JavaArchitectureMismatch = "java-architecture-mismatch";
    public const string ArgumentUnresolved = "argument-unresolved";
    public const string ProcessStartFailed = "process-start-failed";
    public const string IssuesTruncated = "issues-truncated";
}

public sealed class LaunchIssue
{
    public string Kind { get; set; } = "";
    public string Message { get; set; } = "";
    public string? Path { get; set; }
    public bool Blocking { get; set; } = true;
}

public sealed class JavaSelection
{
    public string Path { get; set; } = "";
    public string Home { get; set; } = "";
    public string Version { get; set; } = "";
    public int MajorVersion { get; set; }
    public string Architecture { get; set; } = "";
    public bool Is64Bit { get; set; }
    public string Vendor { get; set; } = "";
    public string Source { get; set; } = "";
    public string Reason { get; set; } = "";
    public bool IsJre { get; set; }
    public bool Available { get; set; } = true;
    public string? Error { get; set; }
    public int? RequiredMajor { get; set; }
    [JsonIgnore] public bool FromCache { get; set; }

    public string Identity => $"{Version} {Vendor} {Architecture}".Trim();
    public string Describe() => $"{Version} {Vendor} {Architecture}".Trim() +
        (IsJre ? "（JRE）" : "（JDK）") + $" · {Path}";
}

/// <summary>启动参数的脱敏视图和摘要。原始参数（含访问令牌）不写入诊断记录。</summary>
public sealed class LaunchParameters
{
    public string MainClass { get; set; } = "";
    public int MemoryMb { get; set; }
    public string[] JvmArgs { get; set; } = [];
    public string[] GameArgs { get; set; } = [];
    public string ArgumentsDigest { get; set; } = "";
    public string ClasspathDigest { get; set; } = "";
    public int ClasspathCount { get; set; }
    public string ModulePathDigest { get; set; } = "";
    public int ModulePathCount { get; set; }
}

/// <summary>一次管理器启动尝试的诊断快照，随 LaunchRecord 保存。</summary>
public sealed class LaunchDiagnostics
{
    public DateTimeOffset At { get; set; }
    public bool PrecheckPassed { get; set; }
    public bool ProcessStarted { get; set; }
    public string? FailureKind { get; set; }
    public string? FailureLabel { get; set; }
    public string? FailureDetail { get; set; }
    public List<LaunchIssue> Issues { get; set; } = [];
    public JavaSelection? Java { get; set; }
    public LaunchParameters? Parameters { get; set; }
    public string MainJar { get; set; } = "";
    public string[] Classpath { get; set; } = [];
    public string[] ModulePath { get; set; } = [];
    public string[] NativeJars { get; set; } = [];
    public string AssetsIndex { get; set; } = "";
    public int AssetsChecked { get; set; }
    [JsonIgnore] public bool Success => PrecheckPassed && FailureKind == null;
    [JsonIgnore] public LaunchIssue[] BlockingIssues => Issues.Where(x => x.Blocking).ToArray();
}

public sealed record LaunchEnvironment(string VersionDirectory, string VersionName, string JsonId, string Root, string JsonPath);

/// <summary>预检产物。只有 Diagnostics.Success 为真时才会创建 ProcessStartInfo/进程。</summary>
public sealed class LaunchPlan
{
    public LaunchDiagnostics Diagnostics { get; init; } = new();
    public ProcessStartInfo? StartInfo { get; init; }
    public string JavaPath { get; init; } = "";
    public string GameDirectory { get; init; } = "";
    public string VersionName { get; init; } = "";
    public string VersionLabel { get; init; } = "";
    public int MemoryMb { get; init; }
    public bool Success => Diagnostics.Success && StartInfo != null;
}

public sealed class LaunchPrecheckException : Exception
{
    public LaunchDiagnostics Diagnostics { get; }

    public LaunchPrecheckException(LaunchDiagnostics diagnostics, string? message = null, Exception? inner = null)
        : base(message ?? diagnostics.FailureLabel ?? "启动前检查未通过", inner)
    {
        Diagnostics = diagnostics;
    }
}
