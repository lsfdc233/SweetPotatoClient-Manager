using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using SweetPotatoManager.Services.Modpacks;

namespace SweetPotatoManager.Services;

public enum GameContentExportFormat
{
    CurseForgeZip,
    ModrinthMrpack,
}

/// <summary>一个可勾选的导出内容类别；Files 是游戏根目录下的固定文件，Folders 是整目录。</summary>
public sealed record GameContentExportCategory(
    string Key,
    string Title,
    string Description,
    IReadOnlyList<string> Files,
    IReadOnlyList<string> Folders,
    bool IsMods = false);

public static class GameContentExportCatalog
{
    public const string OptionsKey = "options";
    public const string ModsKey = "mods";
    public const string ConfigKey = "config";
    public const string DefaultConfigsKey = "defaultconfigs";
    public const string ResourcePacksKey = "resourcepacks";
    public const string ShaderPacksKey = "shaderpacks";
    public const string ScriptsKey = "scripts";
    public const string ExtrasKey = "extras";

    public static IReadOnlyList<GameContentExportCategory> Categories { get; } =
    [
        new(OptionsKey, "游戏选项与按键", "options.txt（含按键绑定与资源包选择），以及 OptiFine 的选项文件。",
            ["options.txt", "optionsof.txt", "optionsshaders.txt"], []),
        new(ModsKey, "Mods", "mods/ 目录。默认只打包启用中的 Mod，可额外勾选包含已禁用项。",
            [], ["mods"], IsMods: true),
        new(ConfigKey, "Mod 配置", "config/ 目录中的 Mod 配置。", [], ["config"]),
        new(DefaultConfigsKey, "默认配置", "defaultconfigs/ 目录中的默认配置。", [], ["defaultconfigs"]),
        new(ResourcePacksKey, "资源包", "resourcepacks/ 与 texturepacks/ 目录（包含 .disabled 文件）。",
            [], ["resourcepacks", "texturepacks"]),
        new(ShaderPacksKey, "光影包", "shaderpacks/ 目录及其配置文件。", [], ["shaderpacks"]),
        new(ScriptsKey, "KubeJS 与脚本", "kubejs/ 与 scripts/ 目录中的整合包脚本和资源。", [], ["kubejs", "scripts"]),
        new(ExtrasKey, "其他整合包内容", "tacz/、datapacks/、structures/、global_packs/ 等已存在的整合包目录。",
            [], ["tacz", "addons", "global_packs", "global_resource_packs", "global_data_packs", "optional_data_packs",
                "datapacks", "openloader", "structures", "schematics", "patchouli_books", "maps", "resources",
                "fontfiles", "mods-resourcepacks", "resource_assorts"]),
    ];

    public static string FormatLabel(GameContentExportFormat format) => format switch
    {
        GameContentExportFormat.CurseForgeZip => "CurseForge 整合包 (.zip)",
        GameContentExportFormat.ModrinthMrpack => "Modrinth 整合包 (.mrpack)",
        _ => "整合包",
    };

    public static string FormatShortLabel(GameContentExportFormat format) => format switch
    {
        GameContentExportFormat.CurseForgeZip => "CurseForge ZIP",
        GameContentExportFormat.ModrinthMrpack => "Modrinth .mrpack",
        _ => "整合包",
    };

    public static string Extension(GameContentExportFormat format) => format switch
    {
        GameContentExportFormat.ModrinthMrpack => ".mrpack",
        _ => ".zip",
    };
}

public sealed record GameContentExportCategoryStat(
    GameContentExportCategory Category,
    bool Exists,
    int FileCount,
    long TotalBytes,
    int DisabledFileCount,
    long DisabledBytes);

public sealed class GameContentExportRequest
{
    public string PackName { get; init; } = "";
    public string PackVersion { get; init; } = "1.0.0";
    public string Author { get; init; } = "";
    public string Summary { get; init; } = "由SweetPotato Manager导出的整合包。";
    public GameContentExportFormat Format { get; init; } = GameContentExportFormat.CurseForgeZip;
    public IReadOnlyCollection<string> Categories { get; init; } = [];
    public bool IncludeDisabledMods { get; init; }
    public string OutputPath { get; init; } = "";
}

public sealed record GameContentArchiveEntry(string ArchivePath, long SizeBytes, long CompressedBytes);

public sealed record GameContentExportResult(
    string OutputPath,
    GameContentExportFormat Format,
    string PackName,
    string PackVersion,
    string MinecraftVersion,
    string LoaderDisplay,
    long ArchiveBytes,
    string Sha256,
    IReadOnlyList<GameContentArchiveEntry> Entries,
    int ContentFileCount,
    IReadOnlyList<string> Warnings,
    TimeSpan Duration,
    string ManifestName)
{
    public string FormatLabel => GameContentExportCatalog.FormatLabel(Format);
}

public sealed record GameContentExportProgress(string Phase, long BytesDone, long BytesTotal, int FilesDone, int FilesTotal);

public sealed record GameContentInstanceInfo(string MinecraftVersion, string? LoaderKey, string? LoaderVersion)
{
    public string LoaderDisplay => string.IsNullOrWhiteSpace(LoaderKey) || string.IsNullOrWhiteSpace(LoaderVersion)
        ? "未检测到 Mod 加载器"
        : LoaderName(LoaderKey) + " " + LoaderVersion;

    public string? ManifestLoaderId => string.IsNullOrWhiteSpace(LoaderKey) || string.IsNullOrWhiteSpace(LoaderVersion)
        ? null
        : LoaderKey + "-" + LoaderVersion;

    public string? DependencyKey => LoaderKey switch
    {
        "fabric" => "fabric-loader",
        "quilt" => "quilt-loader",
        null or "" => null,
        _ => LoaderKey,
    };

    public string Display => "Minecraft " + (string.IsNullOrWhiteSpace(MinecraftVersion) ? "未知版本" : MinecraftVersion) +
                             " · " + LoaderDisplay;

    private static string LoaderName(string key) => key.ToLowerInvariant() switch
    {
        "neoforge" => "NeoForge",
        "forge" => "Forge",
        "fabric" => "Fabric",
        "quilt" => "Quilt",
        _ => key,
    };
}

/// <summary>
/// 整合包导出。生成两种当前导入器都能直接读取的离线整合包（全部内容位于 overrides/，files 为空）：
/// CurseForge ZIP（根目录 manifest.json）和 Modrinth .mrpack（根目录 modrinth.index.json）。
/// </summary>
public static class GameContentExportService
{
    private const string ManifestZip = "manifest.json";
    private const string ManifestMrpack = "modrinth.index.json";

    private static readonly EnumerationOptions RecursiveOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    private static readonly Regex MinecraftVersionPattern = new(@"^\d+\.\d+(?:\.\d+)?$", RegexOptions.CultureInvariant);

    private sealed record PlannedFile(string RelativePath, string FullPath, long Length, bool Disabled);

    private sealed record LoaderInfo(string Key, string Version);

    // ---------- 实例信息 ----------

    public static GameContentInstanceInfo ReadInstanceInfo(string gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            return new GameContentInstanceInfo("", null, null);
        var jsonPath = FindVersionJson(gameDir);
        string mc = "";
        JsonDocument? document = null;
        if (jsonPath != null)
        {
            try
            {
                document = JsonDocument.Parse(File.ReadAllText(jsonPath));
                var root = document.RootElement;
                mc = StringProperty(root, "inheritsFrom");
                if (mc.Length == 0) mc = StringProperty(root, "clientVersion");
                if (mc.Length == 0)
                {
                    var id = StringProperty(root, "id");
                    if (MinecraftVersionPattern.IsMatch(id)) mc = id;
                }
                mc = mc.Trim();
            }
            catch
            {
                document?.Dispose();
                document = null;
                mc = "";
            }
        }

        LoaderInfo? loader = null;
        try { loader = ReadLoaderFromPcl(gameDir, mc); } catch { }
        if (loader == null && document != null)
        {
            try { loader = ReadLoaderFromLibraries(document.RootElement, mc); } catch { }
        }
        document?.Dispose();
        return new GameContentInstanceInfo(mc, loader?.Key, loader?.Version);
    }

    private static string? FindVersionJson(string gameDir)
    {
        var preferred = Path.Combine(gameDir, "SweetPotatoClient.json");
        if (File.Exists(preferred)) return preferred;
        try
        {
            foreach (var file in Directory.EnumerateFiles(gameDir, "*.json", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(file);
                if (name.Contains("server", StringComparison.OrdinalIgnoreCase) || name.StartsWith('.')) continue;
                try
                {
                    var text = File.ReadAllText(file);
                    if (text.Contains("\"libraries\"", StringComparison.Ordinal) &&
                        (text.Contains("\"mainClass\"", StringComparison.Ordinal) || text.Contains("\"inheritsFrom\"", StringComparison.Ordinal)))
                        return file;
                }
                catch { }
            }
        }
        catch { }
        return null;
    }

    private static LoaderInfo? ReadLoaderFromPcl(string gameDir, string mc)
    {
        var config = Path.Combine(gameDir, "PCL", "config.json");
        if (!File.Exists(config)) return null;
        using var document = JsonDocument.Parse(File.ReadAllText(config));
        if (!document.RootElement.TryGetProperty("MinecraftInstallManifest", out var manifest) ||
            manifest.ValueKind != JsonValueKind.Object ||
            !manifest.TryGetProperty("Components", out var components) ||
            components.ValueKind != JsonValueKind.Object ||
            !components.TryGetProperty("ModLoaderVersions", out var loaders) ||
            loaders.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var property in loaders.EnumerateObject())
        {
            var key = IdentifyLoaderKey(property.Name);
            if (key == null || property.Value.ValueKind != JsonValueKind.String) continue;
            var version = NormalizeLoaderVersion(property.Value.GetString() ?? "", mc, key);
            if (version.Length > 0) return new LoaderInfo(key, version);
        }
        return null;
    }

    private static LoaderInfo? ReadLoaderFromLibraries(JsonElement root, string mc)
    {
        if (!root.TryGetProperty("libraries", out var libraries) || libraries.ValueKind != JsonValueKind.Array) return null;
        foreach (var library in libraries.EnumerateArray())
        {
            if (library.ValueKind != JsonValueKind.Object) continue;
            var name = StringProperty(library, "name");
            if (name.Length == 0) continue;
            var parts = name.Split(':');
            if (parts.Length < 3) continue;
            var group = parts[0].ToLowerInvariant();
            var artifact = parts[1].ToLowerInvariant();
            var version = parts[2];
            string? key = null;
            if (artifact == "neoforge" && group.Contains("neoforged")) key = "neoforge";
            else if ((artifact == "forge" || artifact == "fmlloader" || artifact == "fmlcore") &&
                     (group.Contains("minecraftforge") || group.Contains("neoforged"))) key = "forge";
            else if (artifact == "fabric-loader") key = "fabric";
            else if (artifact == "quilt-loader") key = "quilt";
            if (key == null) continue;
            version = NormalizeLoaderVersion(version, mc, key);
            if (version.Length > 0) return new LoaderInfo(key, version);
        }
        return null;
    }

    private static string? IdentifyLoaderKey(string name) =>
        name.Replace("_", "").Replace("-", "").Replace(" ", "").ToLowerInvariant() switch
        {
            "neoforge" => "neoforge",
            "forge" => "forge",
            "fabric" or "fabricloader" => "fabric",
            "quilt" or "quiltloader" => "quilt",
            _ => null,
        };

    private static string NormalizeLoaderVersion(string version, string mc, string key)
    {
        var value = version.Trim();
        if (mc.Length > 0 && value.StartsWith(mc + "-", StringComparison.OrdinalIgnoreCase))
            value = value[(mc.Length + 1)..];
        if (key == "forge" && value.Contains('-'))
        {
            var tail = value[(value.LastIndexOf('-') + 1)..];
            if (tail.Length > 0) value = tail;
        }
        return value.Trim();
    }

    private static string StringProperty(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value) ||
            value.ValueKind != JsonValueKind.String) return "";
        return value.GetString() ?? "";
    }

    // ---------- 内容清单 ----------

    public static IReadOnlyList<GameContentExportCategoryStat> Inspect(string gameDir)
    {
        var result = new List<GameContentExportCategoryStat>();
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return result;
        foreach (var category in GameContentExportCatalog.Categories)
        {
            var exists = category.Files.Any(file => File.Exists(Path.Combine(gameDir, file))) ||
                         category.Folders.Any(folder => Directory.Exists(Path.Combine(gameDir, folder)));
            List<PlannedFile> files = exists
                ? EnumerateCategory(gameDir, category, includeDisabledMods: true, warnings: null, outputPath: null)
                : [];
            var disabled = category.IsMods ? files.Where(file => file.Disabled).ToList() : [];
            result.Add(new GameContentExportCategoryStat(
                category,
                exists,
                files.Count,
                files.Sum(file => file.Length),
                disabled.Count,
                disabled.Sum(file => file.Length)));
        }
        return result;
    }

    private static List<PlannedFile> EnumerateCategory(string gameDir, GameContentExportCategory category,
        bool includeDisabledMods, List<string>? warnings, string? outputPath)
    {
        var root = Path.GetFullPath(gameDir);
        var result = new Dictionary<string, PlannedFile>(StringComparer.OrdinalIgnoreCase);
        var excluded = outputPath == null ? null : Path.GetFullPath(outputPath);

        void AddFile(string fullPath, string relativePath, bool disabled)
        {
            try
            {
                var full = Path.GetFullPath(fullPath);
                if (excluded != null && string.Equals(full, excluded, StringComparison.OrdinalIgnoreCase)) return;
                if (!GameContentStorage.IsWithin(root, full)) return;
                var relative = ModpackPaths.Normalize(relativePath.Replace('\\', '/'), "导出路径");
                if (ModpackPaths.IsJunk(relative)) return;
                if (result.ContainsKey(relative)) return;
                var info = new FileInfo(full);
                if (!info.Exists) return;
                result[relative] = new PlannedFile(relative, full, info.Length, disabled);
            }
            catch (Exception ex)
            {
                AddWarning(warnings, "已跳过无法导入的文件「" + relativePath + "」：" + ex.Message);
            }
        }

        foreach (var file in category.Files)
        {
            var full = Path.Combine(root, file);
            if (File.Exists(full)) AddFile(full, file, false);
        }

        foreach (var folder in category.Folders)
        {
            var folderFull = Path.Combine(root, folder);
            if (!Directory.Exists(folderFull)) continue;
            List<string> files;
            try
            {
                files = Directory.EnumerateFiles(folderFull, "*", RecursiveOptions).ToList();
            }
            catch (Exception ex)
            {
                AddWarning(warnings, "无法读取目录 " + folder + "/：" + ex.Message);
                continue;
            }
            foreach (var file in files)
            {
                var relative = Path.GetRelativePath(root, file);
                var relativeSlash = relative.Replace('\\', '/');
                var prefix = folder + "/";
                var sub = relativeSlash.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    ? relativeSlash[prefix.Length..]
                    : relativeSlash;
                var disabled = category.IsMods &&
                               sub.Split('/').Any(segment =>
                                   segment.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) ||
                                   segment.EndsWith(".old", StringComparison.OrdinalIgnoreCase));
                if (category.IsMods)
                {
                    if (sub.Split('/').Any(segment => segment.StartsWith('.'))) continue;
                    if (disabled && !includeDisabledMods) continue;
                }
                AddFile(file, relativeSlash, disabled);
            }
        }
        return result.Values.ToList();
    }

    private static void AddWarning(List<string>? warnings, string message)
    {
        if (warnings == null) return;
        if (warnings.Count >= 80) return;
        if (warnings.Contains(message, StringComparer.Ordinal)) return;
        warnings.Add(message);
    }

    // ---------- 导出 ----------

    public static Task<GameContentExportResult> ExportAsync(string gameDir, GameContentExportRequest request,
        IProgress<GameContentExportProgress>? progress = null, CancellationToken ct = default) =>
        Task.Run(() => ExportCore(gameDir, request, progress, ct), ct);

    private static GameContentExportResult ExportCore(string gameDir, GameContentExportRequest request,
        IProgress<GameContentExportProgress>? progress, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            throw new InvalidOperationException("没有找到游戏实例目录。");
        var root = Path.GetFullPath(gameDir);
        var info = ReadInstanceInfo(root);
        if (string.IsNullOrWhiteSpace(info.MinecraftVersion))
            throw new InvalidOperationException("无法从版本 JSON 确定 Minecraft 版本；缺少版本号的整合包无法被导入器识别，已取消导出。");

        var name = CleanLine(request.PackName).Trim();
        if (name.Length == 0) name = "整合包";
        if (name.Length > 120) name = name[..120];
        var version = CleanLine(request.PackVersion).Trim();
        if (version.Length == 0) version = "1.0.0";
        if (version.Length > 80) version = version[..80];
        var author = CleanLine(request.Author).Trim();
        if (author.Length > 80) author = author[..80];
        var summary = CleanLine(request.Summary).Trim();
        if (summary.Length == 0) summary = "由SweetPotato Manager导出的整合包。";
        if (summary.Length > 300) summary = summary[..300];

        var selected = new HashSet<string>(request.Categories ?? [], StringComparer.OrdinalIgnoreCase);
        if (selected.Count == 0) throw new InvalidOperationException("请至少选择一类要导出的内容。");
        if (string.IsNullOrWhiteSpace(request.OutputPath)) throw new InvalidOperationException("缺少导出文件路径。");
        var extension = GameContentExportCatalog.Extension(request.Format);
        var output = Path.GetFullPath(request.OutputPath);
        if (!output.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) output += extension;
        var directory = Path.GetDirectoryName(output);
        if (string.IsNullOrWhiteSpace(directory)) throw new InvalidOperationException("导出路径无效。");
        Directory.CreateDirectory(directory);

        progress?.Report(new("扫描要打包的内容", 0, 0, 0, 0));
        var warnings = new List<string>();
        var files = new Dictionary<string, PlannedFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var category in GameContentExportCatalog.Categories)
        {
            ct.ThrowIfCancellationRequested();
            if (!selected.Contains(category.Key)) continue;
            foreach (var planned in EnumerateCategory(root, category, request.IncludeDisabledMods, warnings, output))
                files[planned.RelativePath] = planned;
        }
        if (files.Count == 0)
            throw new InvalidOperationException("所选内容里没有任何文件可以导出。请检查目录是否存在，或改选其他内容。");
        var ordered = files.Values.OrderBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
        var totalBytes = ordered.Sum(file => file.Length);

        var manifestName = request.Format == GameContentExportFormat.ModrinthMrpack ? ManifestMrpack : ManifestZip;
        var temp = output + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        var lastProgress = 0L;
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: Encoding.UTF8))
            {
                WriteManifest(archive, request.Format, info, name, version, author, summary);
                long done = 0;
                var finished = 0;
                progress?.Report(new("写入整合包", 0, totalBytes, 0, ordered.Count));
                foreach (var file in ordered)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!File.Exists(file.FullPath))
                    {
                        AddWarning(warnings, "文件在导出过程中消失，已跳过：" + file.RelativePath);
                        continue;
                    }
                    var entry = archive.CreateEntry("overrides/" + file.RelativePath, CompressionLevel.Optimal);
                    using (var input = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read,
                               FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan))
                    using (var target = entry.Open())
                    {
                        var buffer = new byte[1 << 16];
                        int read;
                        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            target.Write(buffer, 0, read);
                            done += read;
                            var now = watch.ElapsedMilliseconds;
                            if (now - lastProgress < 80) continue;
                            lastProgress = now;
                            progress?.Report(new("写入整合包", Math.Min(done, totalBytes), totalBytes, finished, ordered.Count));
                        }
                    }
                    finished++;
                    progress?.Report(new("写入整合包", Math.Min(done, totalBytes), totalBytes, finished, ordered.Count));
                }
            }

            progress?.Report(new("校验整合包", totalBytes, totalBytes, ordered.Count, ordered.Count));
            var archiveLength = new FileInfo(temp).Length;
            var sha256 = ComputeSha256(temp);
            List<GameContentArchiveEntry> entries;
            int contentCount;
            using (var verify = ZipFile.OpenRead(temp))
            {
                var manifestEntry = verify.GetEntry(manifestName)
                    ?? throw new InvalidDataException("导出校验失败：整合包里缺少 " + manifestName + "。");
                using (var manifestStream = manifestEntry.Open())
                using (var document = JsonDocument.Parse(manifestStream))
                {
                    if (document.RootElement.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException("导出校验失败：整合包清单不是 JSON 对象。");
                }
                entries = verify.Entries
                    .Select(entry => new GameContentArchiveEntry(entry.FullName, entry.Length, entry.CompressedLength))
                    .ToList();
                contentCount = entries.Count(entry => entry.ArchivePath.StartsWith("overrides/", StringComparison.OrdinalIgnoreCase));
            }
            File.Move(temp, output, true);
            watch.Stop();
            progress?.Report(new("导出完成", totalBytes, totalBytes, ordered.Count, ordered.Count));
            return new GameContentExportResult(
                output,
                request.Format,
                name,
                version,
                info.MinecraftVersion,
                info.LoaderDisplay,
                archiveLength,
                sha256,
                entries,
                contentCount,
                warnings.ToList(),
                watch.Elapsed,
                manifestName);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }
    }

    private static void WriteManifest(ZipArchive archive, GameContentExportFormat format,
        GameContentInstanceInfo info, string name, string version, string author, string summary)
    {
        var manifestName = format == GameContentExportFormat.ModrinthMrpack ? ManifestMrpack : ManifestZip;
        var entry = archive.CreateEntry(manifestName, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Indented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        writer.WriteStartObject();
        if (format == GameContentExportFormat.ModrinthMrpack)
        {
            writer.WriteString("game", "minecraft");
            writer.WriteNumber("formatVersion", 1);
            writer.WriteString("versionId", version);
            writer.WriteString("name", name);
            writer.WriteString("summary", summary);
            writer.WriteStartArray("files");
            writer.WriteEndArray();
            writer.WriteStartObject("dependencies");
            writer.WriteString("minecraft", info.MinecraftVersion);
            if (info.DependencyKey != null && !string.IsNullOrWhiteSpace(info.LoaderVersion))
                writer.WriteString(info.DependencyKey, info.LoaderVersion);
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteString("manifestType", "minecraftModpack");
            writer.WriteNumber("manifestVersion", 1);
            writer.WriteString("name", name);
            writer.WriteString("version", version);
            if (author.Length > 0) writer.WriteString("author", author);
            writer.WriteStartArray("files");
            writer.WriteEndArray();
            writer.WriteString("overrides", "overrides");
            writer.WriteStartObject("minecraft");
            writer.WriteString("version", info.MinecraftVersion);
            writer.WriteStartArray("modLoaders");
            if (info.ManifestLoaderId != null)
            {
                writer.WriteStartObject();
                writer.WriteString("id", info.ManifestLoaderId);
                writer.WriteBoolean("primary", true);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }

    private static string ComputeSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16,
            FileOptions.SequentialScan);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    // ---------- 文件名 ----------

    public static string SafeFileStem(string? text)
    {
        var raw = CleanLine(text).Trim();
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(raw.Length);
        foreach (var c in raw) builder.Append(invalid.Contains(c) || c < 32 ? '_' : c);
        var result = builder.ToString().Trim().TrimEnd('.');
        return result.Length == 0 ? "整合包" : result;
    }

    public static string SuggestedFileName(string? name, string? version)
    {
        var stem = SafeFileStem(name);
        var ver = SafeFileStem(version);
        if (string.IsNullOrWhiteSpace(version)) ver = "";
        return ver.Length == 0 ? stem : stem + " " + ver;
    }

    public static string CreateDefaultOutputPath(string? name, string? version, GameContentExportFormat format)
    {
        var ext = GameContentExportCatalog.Extension(format);
        return GameContentStorage.UniquePath(GameContentStorage.ExportsRoot, SuggestedFileName(name, version), ext);
    }

    private static string CleanLine(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c == '\r' || c == '\n' || c == '\0' || char.IsControl(c)) builder.Append(' ');
            else builder.Append(c);
        }
        return builder.ToString();
    }
}
