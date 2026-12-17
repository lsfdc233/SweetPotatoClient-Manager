using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SweetPotatoManager.Services;

public sealed class MinecraftVersion
{
    public string Name { get; init; } = "";
    public string Directory { get; init; } = "";
    public string Root { get; init; } = "";
    public string JsonPath { get; init; } = "";
    public string JsonId { get; init; } = "";
    public string JavaPath { get; init; } = "";
}

/// <summary>
/// 轻量 WinUI 启动器：只读取客户端现有 version JSON / libraries / assets，
/// 组装 Java 命令行，不携带或调用 PCL-CE 的 Avalonia UI。
/// </summary>
public static class MinecraftLauncher
{
    public static string? ResolveMinecraftRoot(string? clientPath)
    {
        if (string.IsNullOrWhiteSpace(clientPath)) return null;
        var full = Path.GetFullPath(clientPath);
        var directory = new DirectoryInfo(full);
        if (directory.Name.Equals("versions", StringComparison.OrdinalIgnoreCase))
            return directory.Parent?.FullName;
        if (directory.Parent?.Name.Equals("versions", StringComparison.OrdinalIgnoreCase) == true)
            return directory.Parent.Parent?.FullName;
        if (Directory.Exists(Path.Combine(full, "versions")))
            return full;
        return directory.Parent?.FullName;
    }

    /// <summary>
    /// 只返回配置目录中的 SweetPotatoClient；不扫描 versions 下的其他实例。
    /// </summary>
    public static MinecraftVersion? GetClientVersion(string? clientPath)
    {
        if (string.IsNullOrWhiteSpace(clientPath) || !Directory.Exists(clientPath)) return null;
        if (!AppEnvironment.IsSweetPotatoClient(clientPath)) return null;
        var root = ResolveMinecraftRoot(clientPath);
        if (string.IsNullOrWhiteSpace(root)) return null;
        var json = Path.Combine(clientPath, "SweetPotatoClient.json");
        if (!File.Exists(json))
        {
            json = Directory.EnumerateFiles(clientPath, "*.json").FirstOrDefault(path =>
                !Path.GetFileName(path).Equals(HomeServer.ConfigName, StringComparison.OrdinalIgnoreCase)) ?? "";
        }
        if (string.IsNullOrWhiteSpace(json) || !File.Exists(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(json));
            var id = doc.RootElement.TryGetProperty("id", out var idNode)
                ? idNode.GetString() ?? Path.GetFileName(clientPath)
                : Path.GetFileName(clientPath);
            return new MinecraftVersion
            {
                Name = Path.GetFileName(clientPath),
                Directory = Path.GetFullPath(clientPath),
                Root = root,
                JsonPath = json,
                JsonId = id,
                JavaPath = FindJava(clientPath, root) ?? "",
            };
        }
        catch
        {
            return null;
        }
    }

    public static string? FindJava(string versionDirectory, string root)
    {
        foreach (var baseDir in new[] { versionDirectory, root })
        {
            foreach (var jdk in Directory.EnumerateDirectories(baseDir, "jdk*", SearchOption.TopDirectoryOnly))
            {
                var java = Path.Combine(jdk, "bin", "java.exe");
                if (File.Exists(java)) return java;
                var javaw = Path.Combine(jdk, "bin", "javaw.exe");
                if (File.Exists(javaw)) return javaw;
            }
        }

        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(javaHome))
        {
            var java = Path.Combine(javaHome, "bin", "java.exe");
            if (File.Exists(java)) return java;
        }
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var segment in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var java = Path.Combine(segment.Trim(), "java.exe");
            if (File.Exists(java)) return java;
        }
        return null;
    }

    public static async Task<Process> LaunchAsync(
        MinecraftVersion version,
        string playerName,
        int memoryMb,
        Action<string> log,
        CancellationToken ct = default, string? server = null)
    {
        if (!File.Exists(version.JsonPath)) throw new FileNotFoundException("找不到版本 JSON", version.JsonPath);
        var java = string.IsNullOrWhiteSpace(version.JavaPath) ? FindJava(version.Directory, version.Root) : version.JavaPath;
        if (string.IsNullOrWhiteSpace(java) || !File.Exists(java))
            throw new FileNotFoundException("找不到 Java，请检查客户端 jdk 目录或 JAVA_HOME");

        var root = version.Root;
        var librariesDir = Path.Combine(root, "libraries");
        var assetsDir = Path.Combine(root, "assets");
        var nativesDir = Path.Combine(version.Directory, "natives");
        var gameDir = version.Directory;
        Directory.CreateDirectory(nativesDir);
        Directory.CreateDirectory(gameDir);

        var json = JsonNode.Parse(File.ReadAllText(version.JsonPath)) ?? throw new InvalidDataException("版本 JSON 为空");
        var versionName = version.Name;
        var assetsIndex = json["assetIndex"]?["id"]?.GetValue<string>()
                          ?? json["assets"]?.GetValue<string>()
                          ?? "legacy";
        var versionType = json["type"]?.GetValue<string>() ?? "release";
        var mainClass = json["mainClass"]?.GetValue<string>() ?? "";
        if (string.IsNullOrWhiteSpace(mainClass))
            throw new InvalidDataException("版本 JSON 缺少 mainClass");
        var uuid = OfflineUuid(playerName);
        var clientJar = FindClientJar(version, json);
        var libraries = new List<string>();
        var classPath = new List<string>();
        var modulePath = new List<string>();
        var seenLibraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var library in EnumerateLibraries(json["libraries"] as JsonArray, root))
        {
            if (!seenLibraries.Add(library.Path)) continue;
            libraries.Add(library.Path);
            if (library.IsNative)
            {
                try { ExtractNative(library.Path, nativesDir); } catch (Exception e) { log("解析 natives 失败：" + e.Message); }
            }
            else if (File.Exists(library.Path))
            {
                classPath.Add(library.Path);
            }
            else
            {
                log("缺少 library：" + library.Path);
            }
        }
        if (!string.IsNullOrWhiteSpace(clientJar) && File.Exists(clientJar))
            classPath.Add(clientJar);

        var classPathText = string.Join(";", classPath);
        var placeholders = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["auth_player_name"] = playerName,
            ["version_name"] = versionName,
            ["game_directory"] = gameDir,
            ["assets_root"] = assetsDir,
            ["assets_index_name"] = assetsIndex,
            ["auth_uuid"] = uuid,
            ["auth_access_token"] = "0",
            ["auth_session"] = "0",
            ["clientid"] = "",
            ["auth_xuid"] = "",
            ["user_type"] = "legacy",
            ["version_type"] = versionType,
            ["natives_directory"] = nativesDir,
            ["launcher_name"] = "SweetPotatoClient-Manager",
            ["launcher_version"] = AppInfo.Version,
            ["classpath"] = classPathText,
            ["classpath_separator"] = ";",
            ["library_directory"] = librariesDir,
            ["resolution_width"] = "1280",
            ["resolution_height"] = "720",
            ["quickPlayPath"] = "",
            ["quickPlaySingleplayer"] = "",
            ["quickPlayMultiplayer"] = "",
            ["quickPlayRealms"] = "",
        };

        var args = new List<string>();
        var jvmArgs = ReadArgumentArray(json["arguments"]?["jvm"] as JsonArray);
        if (jvmArgs.Count == 0)
        {
            jvmArgs.Add("-Djava.library.path=${natives_directory}");
            jvmArgs.Add("-cp");
            jvmArgs.Add("${classpath}");
        }
        args.AddRange(ReplaceArgs(jvmArgs, placeholders));
        if (!args.Any(a => a.StartsWith("-Xmx", StringComparison.OrdinalIgnoreCase)))
        {
            args.Add("-Xmx" + Math.Max(512, memoryMb) + "m");
            args.Add("-Xms" + Math.Max(512, memoryMb / 4) + "m");
        }
        args.Add(mainClass);

        var gameArgs = ReadArgumentArray(json["arguments"]?["game"] as JsonArray);
        if (gameArgs.Count == 0 && json["minecraftArguments"] is JsonNode legacy)
            gameArgs = legacy.GetValue<string>().Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        args.AddRange(ReplaceArgs(gameArgs, placeholders));

        if (!args.Contains("--gameDir")) { args.Add("--gameDir"); args.Add(gameDir); }
        if (!args.Contains("--username")) { args.Add("--username"); args.Add(playerName); }
        if (!args.Contains("--uuid")) { args.Add("--uuid"); args.Add(uuid); }
        if (!args.Contains("--accessToken")) { args.Add("--accessToken"); args.Add("0"); }
        if (!args.Contains("--userType")) { args.Add("--userType"); args.Add("legacy"); }
        if (!args.Contains("--versionType")) { args.Add("--versionType"); args.Add(versionType); }
        if (!args.Contains("--assetsDir")) { args.Add("--assetsDir"); args.Add(assetsDir); }
        if (!args.Contains("--assetIndex")) { args.Add("--assetIndex"); args.Add(assetsIndex); }

        if (server != null)
        {
            if (!HomeServer.Endpoint(server, out _, out _)) throw new ArgumentException("无效的服务器地址。");
            args.Add("--quickPlayMultiplayer");
            args.Add(server);
        }

        var psi = new ProcessStartInfo
        {
            FileName = java,
            WorkingDirectory = gameDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        log("启动 Java：" + java);
        log("游戏目录：" + gameDir);
        log("版本：" + versionName + " / " + version.JsonId);
        log("内存：" + memoryMb + " MB");
        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) log("[游戏] " + e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) log("[游戏错误] " + e.Data);
        };
        if (!process.Start()) throw new InvalidOperationException("无法启动 Java 进程");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static string? FindClientJar(MinecraftVersion version, JsonNode json)
    {
        var downloadsPath = json["downloads"]?["client"]?["path"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(downloadsPath))
        {
            var candidate = Path.Combine(version.Directory, downloadsPath);
            if (File.Exists(candidate)) return candidate;
        }
        foreach (var candidate in new[]
                 {
                     Path.Combine(version.Directory, "SweetPotatoClient.jar"),
                     Path.Combine(version.Directory, version.Name + ".jar"),
                     Path.Combine(version.Directory, "client.jar"),
                 })
        {
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private readonly record struct Library(string Path, bool IsNative);

    private static IEnumerable<Library> EnumerateLibraries(JsonArray? libraries, string root)
    {
        if (libraries == null) yield break;
        foreach (var item in libraries)
        {
            if (item is not JsonObject library) continue;
            if (!RulesAllow(library["rules"] as JsonArray)) continue;
            var name = library["name"]?.GetValue<string>() ?? "";
            var downloadsPath = library["downloads"]?["artifact"]?["path"]?.GetValue<string>();
            var relative = !string.IsNullOrWhiteSpace(downloadsPath) ? downloadsPath : MavenPath(name);
            if (string.IsNullOrWhiteSpace(relative)) continue;
            var path = Path.Combine(root, "libraries", relative.Replace('/', Path.DirectorySeparatorChar));
            var native = library["natives"] != null;
            yield return new Library(path, native);
        }
    }

    private static string MavenPath(string coordinate)
    {
        var parts = coordinate.Split(':');
        if (parts.Length < 3) return "";
        var group = parts[0].Replace('.', '/');
        var artifact = parts[1];
        var version = parts[2];
        var classifier = parts.Length > 3 ? "-" + parts[3] : "";
        return $"{group}/{artifact}/{version}/{artifact}-{version}{classifier}.jar";
    }

    private static List<string> ReadArgumentArray(JsonArray? array)
    {
        var result = new List<string>();
        if (array == null) return result;
        foreach (var node in array)
        {
            if (node is JsonValue value && value.TryGetValue<string>(out var text))
            {
                result.Add(text);
            }
            else if (node is JsonArray nested)
            {
                result.AddRange(ReadArgumentArray(nested));
            }
            else if (node is JsonObject obj && RulesAllow(obj["rules"] as JsonArray))
            {
                var valueNode = obj["value"];
                if (valueNode is JsonValue v && v.TryGetValue<string>(out var s)) result.Add(s);
                else if (valueNode is JsonArray values) result.AddRange(ReadArgumentArray(values));
            }
        }
        return result;
    }

    private static List<string> ReplaceArgs(IEnumerable<string> source, Dictionary<string, string> values)
    {
        var result = new List<string>();
        foreach (var item in source)
        {
            var text = item;
            var unresolved = false;
            foreach (var (key, value) in values)
            {
                var token = "${" + key + "}";
                if (text.Contains(token, StringComparison.Ordinal))
                {
                    text = text.Replace(token, value, StringComparison.Ordinal);
                }
            }
            if (text.Contains("${", StringComparison.Ordinal))
            {
                unresolved = true;
            }
            if (!unresolved) result.Add(text);
        }
        return result;
    }

    private static bool RulesAllow(JsonArray? rules)
    {
        if (rules == null) return true;
        var allowed = false;
        foreach (var node in rules)
        {
            if (node is not JsonObject rule) continue;
            var action = rule["action"]?.GetValue<string>() ?? "allow";
            if (!RuleMatches(rule)) continue;
            allowed = string.Equals(action, "allow", StringComparison.OrdinalIgnoreCase);
        }
        return allowed;
    }

    private static bool RuleMatches(JsonObject rule)
    {
        var os = rule["os"] as JsonObject;
        if (os != null)
        {
            var name = os["name"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(name) &&
                !string.Equals(name, "windows", StringComparison.OrdinalIgnoreCase)) return false;
            var arch = os["arch"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(arch) && !Environment.Is64BitOperatingSystem &&
                arch.Contains("64", StringComparison.Ordinal)) return false;
        }
        var features = rule["features"] as JsonObject;
        if (features != null)
        {
            foreach (var (key, value) in features)
            {
                var expected = value?.GetValue<bool>() ?? false;
                if (expected) return false; // 当前不启用 demo/自定义分辨率/quickPlay
            }
        }
        return true;
    }

    private static void ExtractNative(string jarPath, string targetDir)
    {
        if (!File.Exists(jarPath)) return;
        using var archive = System.IO.Compression.ZipFile.OpenRead(jarPath);
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/') || entry.Name.Length == 0) continue;
            var extension = Path.GetExtension(entry.Name);
            if (!extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) &&
                !extension.Equals(".so", StringComparison.OrdinalIgnoreCase) &&
                !extension.Equals(".dylib", StringComparison.OrdinalIgnoreCase)) continue;
            var target = Path.Combine(targetDir, entry.Name);
            if (File.Exists(target)) continue;
            using var input = entry.Open();
            using var output = File.Create(target);
            input.CopyTo(output);
        }
    }

    private static string OfflineUuid(string name)
    {
        using var md5 = MD5.Create();
        var hash = md5.ComputeHash(Encoding.UTF8.GetBytes("OfflinePlayer:" + name));
        hash[6] = (byte)((hash[6] & 0x0f) | 0x30);
        hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
