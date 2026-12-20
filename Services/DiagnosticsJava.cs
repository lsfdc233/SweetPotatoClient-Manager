using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SweetPotatoManager.Services.Diagnostics;

/// <summary>从 java.exe 本身和旁边的 release 文件读出的探测结果；不执行 java -version。</summary>
public sealed class JavaProbe
{
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public long ModifiedUtcTicks { get; set; }
    public string? ReleaseStamp { get; set; }
    public string Home { get; set; } = "";
    public string Version { get; set; } = "";
    public int MajorVersion { get; set; }
    public string Architecture { get; set; } = "unknown";
    public bool Is64Bit { get; set; }
    public string Vendor { get; set; } = "未知";
    public bool IsJre { get; set; }
}

/// <summary>
/// 实例内 .sweetpotato/updates/java-probe-v1.json 的 Java 探测缓存。
/// 以 java.exe 加 release 文件的长度/修改时间判定失效，文件变化时重新探测。
/// </summary>
public sealed class JavaProbeCache
{
    private const int Schema = 1;
    public int Version { get; set; } = Schema;
    public Dictionary<string, JavaProbe> Entries { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public JavaSelection? LastSelection { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    [JsonIgnore] public string? Directory { get; private set; }

    public static string PathFor(string versionDirectory) =>
        Path.Combine(Path.GetFullPath(versionDirectory), ".sweetpotato", "updates", "java-probe-v1.json");

    public static JavaProbeCache Load(string versionDirectory)
    {
        var cache = new JavaProbeCache();
        try
        {
            cache.Directory = Path.GetFullPath(versionDirectory);
            var path = PathFor(cache.Directory);
            if (!File.Exists(path)) return cache;
            var loaded = JsonSerializer.Deserialize<JavaProbeCache>(File.ReadAllBytes(path));
            if (loaded == null) return cache;
            cache.LastSelection = loaded.LastSelection;
            cache.UpdatedAt = loaded.UpdatedAt;
            if (loaded.Version != Schema) return cache;
            cache.Entries = new Dictionary<string, JavaProbe>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in loaded.Entries ?? [])
            {
                var probe = value;
                if (probe != null) cache.Entries[key] = probe;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            // 缓存损坏只影响命中率，不能影响启动。
        }
        return cache;
    }

    public void Save(string versionDirectory)
    {
        string? temp = null;
        try
        {
            var path = PathFor(versionDirectory);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            temp = path + "." + Guid.NewGuid().ToString("N");
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, this);
                stream.Flush(true);
            }
            File.Move(temp, path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 只读目录/并发写入时保持内存中的缓存，不阻断启动。
        }
        finally
        {
            if (temp != null)
            {
                try { File.Delete(temp); } catch { }
            }
        }
    }
}

public sealed record JavaCandidate(string Path, string Source, int Rank);

public static class JavaDiagnostics
{
    private static readonly Regex VersionLead = new(@"^\d+", RegexOptions.Compiled);
    private static readonly Regex PathVersion = new(@"(?:jdk|jre|java)[-_]?(\d+(?:[._]\d+)+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string HostArchitecture => RuntimeInformation.OSArchitecture switch
    {
        Architecture.X64 => "x64",
        Architecture.Arm64 => "arm64",
        Architecture.X86 => "x86",
        Architecture.Arm => "arm",
        _ => "unknown"
    };

    public static bool ArchitectureCompatible(string architecture, bool is64Bit)
    {
        var host = HostArchitecture;
        if (host == "unknown" || string.IsNullOrWhiteSpace(architecture) || architecture == "unknown") return true;
        return architecture.Equals(host, StringComparison.OrdinalIgnoreCase);
    }

    public static JavaProbeCache LoadCache(string versionDirectory) => JavaProbeCache.Load(versionDirectory);

    /// <summary>读取缓存；exe 或 release 文件发生变化、或缓存不存在时重新探测。</summary>
    public static JavaProbe? Probe(string javaPath, JavaProbeCache cache, out bool fromCache)
    {
        fromCache = false;
        string full;
        try { full = Path.GetFullPath(javaPath); } catch { return null; }
        long size, ticks;
        string? releaseStamp;
        try
        {
            var info = new FileInfo(full);
            if (!info.Exists) return null;
            size = info.Length;
            ticks = info.LastWriteTimeUtc.Ticks;
            releaseStamp = ReleaseStamp(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
        if (cache.Entries.TryGetValue(full, out var existing) &&
            existing.Size == size && existing.ModifiedUtcTicks == ticks && existing.ReleaseStamp == releaseStamp)
        {
            fromCache = true;
            return existing;
        }
        var probed = ProbeCore(full, size, ticks, releaseStamp);
        if (probed == null)
        {
            cache.Entries.Remove(full);
            return null;
        }
        cache.Entries[full] = probed;
        return probed;
    }

    private static string? ReleaseStamp(string javaPath)
    {
        var home = ExpectedHome(javaPath);
        if (home == null) return null;
        try
        {
            var release = new FileInfo(Path.Combine(home, "release"));
            return release.Exists ? release.Length + ":" + release.LastWriteTimeUtc.Ticks : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? ExpectedHome(string javaPath)
    {
        var bin = Path.GetDirectoryName(javaPath);
        return string.IsNullOrWhiteSpace(bin) ? null : Path.GetDirectoryName(bin);
    }

    private static JavaProbe? ProbeCore(string full, long size, long ticks, string? releaseStamp)
    {
        var home = ExpectedHome(full) ?? Path.GetDirectoryName(full) ?? "";
        var release = ReadRelease(home);
        string company = "", product = "", description = "", fileVersion = "";
        try
        {
            var info = FileVersionInfo.GetVersionInfo(full);
            company = info.CompanyName ?? "";
            product = info.ProductName ?? "";
            description = info.FileDescription ?? "";
            fileVersion = info.FileVersion ?? info.ProductVersion ?? "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // 非标准/精简 JRE 可能没有版本资源；仍可依赖 release 文件。
        }

        var version = ReleaseValue(release, "JAVA_VERSION") ?? ReleaseValue(release, "JAVA_RUNTIME_VERSION");
        if (string.IsNullOrWhiteSpace(version)) version = fileVersion;
        version = NormalizeVersion(version);
        if (version.Length == 0)
        {
            var match = PathVersion.Match(Path.GetFileName(home));
            if (match.Success) version = match.Groups[1].Value.Replace('_', '.');
        }
        var major = MajorOf(version);
        if (version.Length == 0 || major <= 0) return null;

        var architecture = ReadPeArchitecture(full) ?? ArchitectureFromRelease(ReleaseValue(release, "OS_ARCH")) ?? "unknown";
        var vendor = DetermineVendor(release, company, product, description);
        var javac = OperatingSystem.IsWindows() ? "javac.exe" : "javac";
        return new JavaProbe
        {
            Path = full,
            Size = size,
            ModifiedUtcTicks = ticks,
            ReleaseStamp = releaseStamp,
            Home = home,
            Version = version,
            MajorVersion = major,
            Architecture = architecture,
            Is64Bit = architecture is "x64" or "arm64",
            Vendor = vendor,
            IsJre = !File.Exists(Path.Combine(home, "bin", javac)),
        };
    }

    private static Dictionary<string, string>? ReadRelease(string home)
    {
        try
        {
            var path = Path.Combine(home, "release");
            if (!File.Exists(path)) return null;
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in File.ReadLines(path))
            {
                var split = line.IndexOf('=');
                if (split <= 0) continue;
                values[line[..split].Trim()] = line[(split + 1)..].Trim().Trim('"');
            }
            return values;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? ReleaseValue(Dictionary<string, string>? release, string key) =>
        release != null && release.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static string NormalizeVersion(string? value)
    {
        var text = (value ?? "").Trim().Trim('"').Trim();
        if (text.StartsWith("v", StringComparison.OrdinalIgnoreCase)) text = text[1..];
        var space = text.IndexOfAny([' ', '\t']);
        if (space > 0) text = text[..space];
        return text;
    }

    public static int MajorOf(string? version)
    {
        var text = NormalizeVersion(version);
        if (text.Length == 0) return 0;
        if (text.StartsWith("1.", StringComparison.Ordinal))
        {
            var legacy = VersionLead.Match(text[2..]);
            return legacy.Success && int.TryParse(legacy.Value, out var old) ? old : 0;
        }
        var lead = VersionLead.Match(text);
        return lead.Success && int.TryParse(lead.Value, out var major) ? major : 0;
    }

    private static string? ReadPeArchitecture(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new BinaryReader(stream);
            if (stream.Length < 0x40 || reader.ReadUInt16() != 0x5A4D) return null;
            stream.Position = 0x3C;
            var pe = reader.ReadInt32();
            if (pe <= 0 || pe + 6 > stream.Length) return null;
            stream.Position = pe;
            if (reader.ReadUInt32() != 0x00004550) return null;
            var machine = reader.ReadUInt16();
            return machine switch
            {
                0x8664 => "x64",
                0x014C => "x86",
                0xAA64 => "arm64",
                0x01C0 or 0x01C4 => "arm",
                _ => null
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? ArchitectureFromRelease(string? raw)
    {
        return raw?.Trim().Trim('"').ToLowerInvariant() switch
        {
            "x86_64" or "amd64" or "x64" => "x64",
            "x86" or "i386" or "i486" or "i586" or "i686" => "x86",
            "aarch64" or "arm64" => "arm64",
            "arm" or "arm32" or "armhf" => "arm",
            _ => null
        };
    }

    private static string DetermineVendor(Dictionary<string, string>? release, string company, string product, string description)
    {
        foreach (var key in new[] { "IMPLEMENTOR", "JAVA_VENDOR", "IMPLEMENTOR_VERSION" })
        {
            var value = ReleaseValue(release, key);
            if (value != null)
            {
                var brand = Brand(value, product);
                if (brand != null) return brand;
            }
        }
        return Brand($"{company} {product} {description}", product) ?? "未知";
    }

    private static string? Brand(string raw, string extra)
    {
        var text = $"{raw} {extra}";
        if (text.Length == 0 || text.Trim() == "N/A") return null;
        bool Has(params string[] words) => words.Any(x => text.Contains(x, StringComparison.OrdinalIgnoreCase));
        if (Has("Eclipse", "Temurin", "Adoptium")) return "Eclipse Temurin";
        if (Has("BellSoft", "Liberica")) return "BellSoft Liberica";
        if (Has("Azul", "Zulu")) return "Azul Zulu";
        if (Has("Amazon", "Corretto")) return "Amazon Corretto";
        if (Has("Microsoft")) return "Microsoft";
        if (Has("IBM", "Semeru")) return "IBM Semeru";
        if (Has("OpenJDK") && !Has("Java(TM)")) return "OpenJDK";
        if (Has("Oracle", "Java(TM)")) return "Oracle";
        if (Has("Alibaba", "Dragonwell")) return "Alibaba Dragonwell";
        if (Has("Tencent", "Kona")) return "Tencent Kona";
        if (Has("GraalVM")) return "GraalVM";
        if (Has("JetBrains")) return "JetBrains";
        if (Has("OpenJDK")) return "OpenJDK";
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed == "N/A") return null;
        return trimmed.Length > 60 ? trimmed[..60] : trimmed;
    }

    private static int VendorRank(string vendor) => vendor switch
    {
        "Eclipse Temurin" => 0,
        "BellSoft Liberica" => 1,
        "Azul Zulu" => 2,
        "Amazon Corretto" => 3,
        "Microsoft" => 4,
        "IBM Semeru" => 5,
        "Oracle" => 6,
        "Alibaba Dragonwell" => 7,
        "Tencent Kona" => 8,
        "OpenJDK" => 9,
        "GraalVM" => 10,
        "JetBrains" => 11,
        _ => 12
    };

    public static List<JavaCandidate> DiscoverCandidates(string versionDirectory, string root)
    {
        var result = new List<JavaCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? path, string source, int rank)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string full;
            try { full = Path.GetFullPath(path.Trim().Trim('"')); } catch { return; }
            if (!File.Exists(full)) return;
            if (seen.Add(full)) result.Add(new JavaCandidate(full, source, rank));
        }
        void AddJdks(string directory, string source, int rank)
        {
            try
            {
                if (!Directory.Exists(directory)) return;
                foreach (var jdk in Directory.EnumerateDirectories(directory, "jdk*", SearchOption.TopDirectoryOnly)
                             .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    var java = Path.Combine(jdk, "bin", "java.exe");
                    if (!File.Exists(java)) java = Path.Combine(jdk, "bin", "javaw.exe");
                    Add(java, source, rank);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // 某个目录不可读时继续尝试其他来源。
            }
        }
        AddJdks(versionDirectory, "实例目录 jdk", 1);
        AddJdks(root, "Minecraft 根目录 jdk", 2);
        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(javaHome))
        {
            var java = Path.Combine(javaHome.Trim().Trim('"'), "bin", "java.exe");
            if (!File.Exists(java)) java = Path.Combine(javaHome.Trim().Trim('"'), "bin", "javaw.exe");
            Add(java, "JAVA_HOME", 3);
        }
        foreach (var segment in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = segment.Trim().Trim('"');
            if (dir.Length == 0) continue;
            Add(Path.Combine(dir, OperatingSystem.IsWindows() ? "java.exe" : "java"), "PATH", 4);
        }
        return result;
    }

    public static JavaSelection? Detect(string versionDirectory, string root, int? requiredMajor, string? configuredJavaPath,
        JavaProbeCache? cache = null, bool persist = true)
    {
        string versionFull;
        try { versionFull = Path.GetFullPath(versionDirectory); } catch { return null; }
        cache ??= JavaProbeCache.Load(versionFull);
        var selection = string.IsNullOrWhiteSpace(configuredJavaPath)
            ? DetectAuto(versionFull, root, requiredMajor, cache)
            : DetectConfigured(configuredJavaPath.Trim(), requiredMajor, cache);
        cache.LastSelection = selection;
        cache.UpdatedAt = DateTimeOffset.Now;
        if (persist) cache.Save(versionFull);
        return selection;
    }

    public static string? FindJava(string versionDirectory, string root)
    {
        try { return Detect(versionDirectory, root, null, null, persist: false)?.Path; }
        catch { return null; }
    }

    private static JavaSelection DetectConfigured(string configured, int? requiredMajor, JavaProbeCache cache)
    {
        string full;
        try { full = Path.GetFullPath(configured); } catch { full = configured; }
        const string source = "启动设置指定";
        const string priority = "启动设置中指定了 Java，直接使用该路径，不会自动回退到其他 Java";
        if (!File.Exists(full))
        {
            return new JavaSelection
            {
                Path = full, Source = source, Reason = priority + "；所选文件不存在", Available = false,
                Error = "所选 Java 不存在", RequiredMajor = requiredMajor
            };
        }
        var probe = Probe(full, cache, out var fromCache);
        if (probe == null)
        {
            return new JavaSelection
            {
                Path = full, Home = ExpectedHome(full) ?? "", Source = source,
                Reason = priority + "；无法读取 Java 版本元数据", Available = true,
                Error = "无法识别 Java 版本", RequiredMajor = requiredMajor, FromCache = fromCache,
                Architecture = "unknown", Vendor = "未知"
            };
        }
        return FromProbe(probe, source, priority + CompatibilityNotes(probe, requiredMajor), requiredMajor, fromCache);
    }

    private static JavaSelection? DetectAuto(string versionDirectory, string root, int? requiredMajor, JavaProbeCache cache)
    {
        var candidates = DiscoverCandidates(versionDirectory, root);
        if (candidates.Count == 0) return null;
        var probed = new List<(JavaCandidate Candidate, JavaProbe? Probe, bool FromCache)>();
        foreach (var candidate in candidates)
        {
            probed.Add((candidate, Probe(candidate.Path, cache, out var fromCache), fromCache));
        }
        var compatible = probed.Where(x => IsCompatible(x.Probe, requiredMajor)).ToList();
        var pool = compatible.Count > 0 ? compatible : probed;
        var ordered = Order(pool, compatible.Count == 0);
        var chosen = ordered[0];
        var source = chosen.Candidate.Source;
        var reason = new System.Text.StringBuilder();
        reason.Append("使用").Append(source).Append("的 Java");
        if (requiredMajor is > 0)
        {
            if (compatible.Count == 0)
                reason.Append("；没有满足版本 JSON 要求的 Java " + requiredMajor + "+ 候选");
            else if (chosen.Candidate.Rank > candidates.Min(x => x.Rank))
                reason.Append("；更高优先级来源没有满足要求的候选");
        }
        if (chosen.Probe == null)
        {
            reason.Append("；但无法读取版本元数据");
            return new JavaSelection
            {
                Path = chosen.Candidate.Path, Home = ExpectedHome(chosen.Candidate.Path) ?? "", Source = source,
                Reason = reason.ToString(), Available = true, Error = "无法识别 Java 版本", RequiredMajor = requiredMajor,
                FromCache = chosen.FromCache, Architecture = "unknown", Vendor = "未知"
            };
        }
        reason.Append(CompatibilityNotes(chosen.Probe, requiredMajor));
        if (chosen.Probe.MajorVersion >= (requiredMajor ?? 0))
        {
            var sameTier = candidates.Count(x => x.Rank == chosen.Candidate.Rank);
            if (sameTier > 1)
                reason.Append("；同来源候选中按兼容主版本、JDK 优先、供应商与版本排序");
            else if (chosen.Candidate.Rank == candidates.Min(x => x.Rank))
                reason.Append("；按来源优先级选择");
        }
        if (chosen.FromCache) reason.Append("；元数据来自探测缓存");
        return FromProbe(chosen.Probe, source, reason.ToString(), requiredMajor, chosen.FromCache);
    }

    private static bool IsCompatible(JavaProbe? probe, int? requiredMajor) =>
        probe != null &&
        (requiredMajor is null or <= 0 || probe.MajorVersion >= requiredMajor.Value) &&
        ArchitectureCompatible(probe.Architecture, probe.Is64Bit);

    private static List<(JavaCandidate Candidate, JavaProbe? Probe, bool FromCache)> Order(
        List<(JavaCandidate Candidate, JavaProbe? Probe, bool FromCache)> pool, bool fallback)
    {
        var ordered = pool.OrderBy(x => x.Candidate.Rank)
            .ThenBy(x => x.Probe == null ? 1 : 0);
        if (fallback)
            ordered = ordered.ThenByDescending(x => x.Probe?.MajorVersion ?? 0).ThenBy(x => x.Probe?.IsJre == true ? 1 : 0);
        else
            ordered = ordered.ThenBy(x => x.Probe?.MajorVersion ?? int.MaxValue).ThenBy(x => x.Probe?.IsJre == true ? 1 : 0);
        return ordered.ThenBy(x => VendorRank(x.Probe?.Vendor ?? "")).ThenByDescending(x => x.Probe?.MajorVersion ?? 0)
            .ThenBy(x => x.Candidate.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string CompatibilityNotes(JavaProbe probe, int? requiredMajor)
    {
        var text = $"（{probe.Version}）";
        if (requiredMajor is > 0)
        {
            text += probe.MajorVersion >= requiredMajor.Value
                ? $"；主版本 {probe.MajorVersion} 满足版本 JSON 的 Java {requiredMajor}+ 要求"
                : $"；主版本 {probe.MajorVersion} 低于版本 JSON 要求的 Java {requiredMajor}";
        }
        else
        {
            text += "；版本 JSON 未声明 Java 要求";
        }
        if (!ArchitectureCompatible(probe.Architecture, probe.Is64Bit))
            text += $"；架构 {probe.Architecture} 与当前系统 {HostArchitecture} 不匹配";
        else
            text += $"；架构 {probe.Architecture}";
        if (probe.IsJre) text += "；是 JRE（无 javac）";
        return text;
    }

    private static JavaSelection FromProbe(JavaProbe probe, string source, string reason, int? requiredMajor, bool fromCache) => new()
    {
        Path = probe.Path, Home = probe.Home, Version = probe.Version, MajorVersion = probe.MajorVersion,
        Architecture = probe.Architecture, Is64Bit = probe.Is64Bit, Vendor = probe.Vendor,
        Source = source, Reason = reason, IsJre = probe.IsJre, Available = true, RequiredMajor = requiredMajor,
        FromCache = fromCache
    };
}
