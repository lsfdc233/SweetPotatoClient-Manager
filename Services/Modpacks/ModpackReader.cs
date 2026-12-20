using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using SweetPotatoManager.Services.Updates;

namespace SweetPotatoManager.Services.Modpacks;

/// <summary>
/// 解析 Modrinth .mrpack 与 CurseForge ZIP，并生成统一清单。
/// 覆盖层文件在解析时即写入内容寻址缓存；网络下载延后到应用前，并且必须先校验再写入实例。
/// </summary>
public sealed class ModpackReader
{
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private const string ModrinthIndex = "modrinth.index.json";
    private const string CurseForgeManifest = "manifest.json";
    private const long MaxManifestBytes = 16L * 1024 * 1024;
    private const long MaxOverrideFileBytes = 2L * 1024 * 1024 * 1024;
    private const long MaxOverrideTotalBytes = 6L * 1024 * 1024 * 1024;

    private readonly ModpackStore _store;
    private readonly Func<ICurseForgeResolver> _resolverFactory;

    public ModpackReader(ModpackStore store, Func<ICurseForgeResolver>? resolverFactory = null)
    {
        _store = store;
        _resolverFactory = resolverFactory ?? (() => new CurseForgeApiClient());
    }

    private sealed record ParsedArchive(ModpackManifest Manifest, List<CurseForgeRef> CurseForge);

    public async Task<ModpackManifest> ReadAsync(string archivePath, Action<Transfer> report, CancellationToken ct)
    {
        report(new("解析整合包", 0, 0));
        var parsed = await Task.Run(() => ParseArchive(archivePath, report, ct), ct).ConfigureAwait(false);
        var manifest = parsed.Manifest;
        if (parsed.CurseForge.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            report(new("解析 CurseForge 文件", 0, parsed.CurseForge.Count));
            ICurseForgeResolver? resolver = null;
            string? initError = null;
            try { resolver = _resolverFactory(); }
            catch (Exception ex) when (ex is not OperationCanceledException) { initError = ex.Message; }
            if (resolver == null)
            {
                AddPendingAll(manifest, parsed.CurseForge, "无法初始化 CurseForge 接口客户端：" + initError);
                manifest.Warnings.Add("CurseForge 文件尚未解析：" + initError);
            }
            else
            {
                try { await ResolveCurseForgeAsync(manifest, parsed.CurseForge, resolver, report, ct).ConfigureAwait(false); }
                finally { (resolver as IDisposable)?.Dispose(); }
            }
        }

        manifest.Files = manifest.Files.OrderBy(x => x.Path, Paths).ToList();
        report(new("保存统一清单", 0, 0));
        _store.SaveManifest(manifest);
        return manifest;
    }

    private ParsedArchive ParseArchive(string archivePath, Action<Transfer> report, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string sha256;
        using (var stream = File.OpenRead(archivePath))
            sha256 = Convert.ToHexStringLower(SHA256.HashData(stream));
        ct.ThrowIfCancellationRequested();
        var manifest = new ModpackManifest
        {
            SourceFile = Path.GetFileName(archivePath),
            SourceSha256 = sha256,
            ImportedAt = DateTimeOffset.Now
        };
        using var stream2 = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        ZipArchive zip;
        try { zip = new ZipArchive(stream2, ZipArchiveMode.Read); }
        catch (InvalidDataException ex) { throw new InvalidDataException("无法读取整合包压缩文件：" + ex.Message, ex); }
        using var ownedZip = zip;
        var entries = new List<(ZipArchiveEntry Entry, string Name)>();
        foreach (var entry in zip.Entries)
        {
            var name = ModpackPaths.NormalizeEntryName(entry.FullName);
            if (name.Length == 0) continue;
            entries.Add((entry, name));
        }
        var files = entries.Where(x => !x.Name.EndsWith('/')).ToList();
        var names = files.Select(x => x.Name).ToHashSet(Paths);
        string? kind = null;
        var basePrefix = "";
        if (names.Contains(ModrinthIndex)) kind = "modrinth";
        else if (names.Contains(CurseForgeManifest)) kind = "curseforge";
        else
        {
            // 兼容被单层目录包裹的压缩包（与 PCL-CE 的 archiveBaseFolder 行为一致）。
            var groups = files.Select(x => x.Name.Split('/'))
                .Where(parts => parts.Length == 2 &&
                    (parts[1].Equals(ModrinthIndex, StringComparison.OrdinalIgnoreCase) ||
                     parts[1].Equals(CurseForgeManifest, StringComparison.OrdinalIgnoreCase)))
                .GroupBy(parts => parts[0], StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (groups.Count == 1)
            {
                basePrefix = groups[0].Key + "/";
                kind = groups[0].Any(parts => parts[1].Equals(ModrinthIndex, StringComparison.OrdinalIgnoreCase))
                    ? "modrinth" : "curseforge";
                manifest.Warnings.Add($"整合包清单位于顶层目录 {groups[0].Key}/，已按该目录解析");
            }
        }
        if (kind == null)
        {
            throw new InvalidDataException(Path.GetExtension(archivePath).Equals(".mrpack", StringComparison.OrdinalIgnoreCase)
                ? "不是有效的 Modrinth 整合包：缺少 modrinth.index.json"
                : "无法识别的整合包：ZIP 根目录缺少 modrinth.index.json 或 CurseForge manifest.json");
        }
        manifest.Format = kind;
        manifest.Id = (kind == "modrinth" ? "mrpack-" : "curseforge-") + sha256[..16];
        var curseForge = kind == "modrinth"
            ? ParseModrinth(entries, basePrefix, manifest, report, ct)
            : ParseCurseForge(entries, basePrefix, manifest, report, ct);
        if (string.IsNullOrWhiteSpace(manifest.Name))
            manifest.Name = Path.GetFileNameWithoutExtension(archivePath);
        return new ParsedArchive(manifest, curseForge);
    }

    private List<CurseForgeRef> ParseModrinth(List<(ZipArchiveEntry Entry, string Name)> entries, string basePrefix,
        ModpackManifest manifest, Action<Transfer> report, CancellationToken ct)
    {
        var index = Find(entries, basePrefix + ModrinthIndex) ??
            throw new InvalidDataException("不是有效的 Modrinth 整合包：缺少 modrinth.index.json");
        using var document = ReadJson(index, MaxManifestBytes, ModrinthIndex);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("modrinth.index.json 的根节点不是对象");
        if (root.TryGetProperty("formatVersion", out var formatVersion) &&
            formatVersion.ValueKind == JsonValueKind.Number && formatVersion.TryGetInt32(out var versionNumber) &&
            versionNumber != 1)
            manifest.Warnings.Add($"Modrinth 清单格式版本 {versionNumber} 未经验证，按版本 1 解析");
        var game = StringProp(root, "game");
        if (!string.IsNullOrWhiteSpace(game) && !game.Equals("minecraft", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"不是 Minecraft 整合包：game={game}");
        manifest.Name = StringProp(root, "name")?.Trim() ?? "";
        manifest.Version = StringProp(root, "versionId")?.Trim() ?? "";
        manifest.Summary = StringProp(root, "summary");
        if (!root.TryGetProperty("dependencies", out var dependencies) || dependencies.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Modrinth 清单缺少 dependencies");
        var minecraft = StringProp(dependencies, "minecraft");
        if (string.IsNullOrWhiteSpace(minecraft))
            throw new InvalidDataException("Modrinth 清单缺少 Minecraft 版本（dependencies.minecraft）");
        manifest.Minecraft = minecraft;
        manifest.Loaders = new(StringComparer.OrdinalIgnoreCase);
        foreach (var property in dependencies.EnumerateObject())
        {
            if (property.Name.Equals("minecraft", StringComparison.OrdinalIgnoreCase)) continue;
            if (property.Value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException($"dependencies.{property.Name} 不是字符串");
            manifest.Loaders[property.Name] = property.Value.GetString() ?? "";
        }
        manifest.SourceRevision = manifest.Version.Length > 0
            ? "modrinth:" + manifest.Version
            : "sha256:" + manifest.SourceSha256;
        report(new("读取 Modrinth 清单", 0, 0));

        if (root.TryGetProperty("files", out var files))
        {
            if (files.ValueKind != JsonValueKind.Array) throw new InvalidDataException("modrinth.index.json 的 files 不是数组");
            var position = 0;
            foreach (var file in files.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                position++;
                if (file.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException($"modrinth.index.json 的 files[{position - 1}] 不是对象");
                var pathText = StringProp(file, "path");
                if (string.IsNullOrWhiteSpace(pathText))
                    throw new InvalidDataException($"files[{position - 1}] 缺少 path");
                var path = ModpackPaths.Normalize(pathText, "files.path");
                var hashes = file.TryGetProperty("hashes", out var hashesNode) && hashesNode.ValueKind == JsonValueKind.Object
                    ? hashesNode : default;
                var sha1 = HashProp(hashes, "sha1", 40, path);
                var sha512 = HashProp(hashes, "sha512", 128, path);
                if (sha1 == null && sha512 == null)
                    throw new InvalidDataException($"{path} 缺少有效的 hashes.sha1 / hashes.sha512");
                var downloads = new List<string>();
                if (file.TryGetProperty("downloads", out var urls) && urls.ValueKind == JsonValueKind.Array)
                {
                    foreach (var node in urls.EnumerateArray())
                    {
                        var url = node.ValueKind == JsonValueKind.String ? node.GetString() : null;
                        if (string.IsNullOrWhiteSpace(url)) continue;
                        if (!ModpackPaths.IsAllowedDownload(url, out _))
                        {
                            manifest.Warnings.Add($"{path} 的下载地址不是 HTTPS（或本机回环），已忽略");
                            continue;
                        }
                        downloads.Add(url);
                    }
                }
                if (downloads.Count == 0) throw new InvalidDataException($"{path} 缺少有效的下载地址（HTTPS，或本机回环 HTTP）");
                long? size = null;
                if (file.TryGetProperty("fileSize", out var sizeNode))
                {
                    if (sizeNode.ValueKind != JsonValueKind.Number || !sizeNode.TryGetInt64(out var length) || length < 0)
                        throw new InvalidDataException($"{path} 的 fileSize 无效");
                    size = length;
                }
                else manifest.Warnings.Add($"{path} 未声明 fileSize，仅按哈希校验");
                var clientEnv = EnvValue(file, "client", path);
                var serverEnv = EnvValue(file, "server", path);
                if (clientEnv == "unsupported")
                {
                    manifest.Skipped.Add(new() { Path = path, Reason = "客户端不支持（env.client=unsupported），已排除" });
                    continue;
                }
                if (ModpackPaths.IsProtected(path))
                {
                    manifest.Skipped.Add(new() { Path = path, Reason = "受保护路径，清单文件不会写入此处" });
                    continue;
                }
                if (manifest.Files.Any(x => ModpackPaths.PathEquals(x.Path, path)))
                    throw new InvalidDataException("整合包清单重名冲突（忽略大小写）：" + path);
                var entry = new ModpackFile
                {
                    Path = path, Platform = "modrinth", Origin = "modrinth", FileName = Path.GetFileName(path),
                    Downloads = downloads, Sha1 = sha1, Sha512 = sha512, Size = size,
                    ClientEnv = clientEnv, ServerEnv = serverEnv, Required = clientEnv != "optional"
                };
                foreach (var url in downloads)
                {
                    if (!TryModrinthSource(url, out var projectId, out var versionId)) continue;
                    entry.ProjectId = projectId;
                    entry.VersionId = versionId;
                    break;
                }
                entry.Version = entry.VersionId;
                manifest.Files.Add(entry);
            }
        }
        else manifest.Warnings.Add("modrinth.index.json 没有 files 数组");

        // 覆盖顺序：先 overrides，后 client-overrides（后者覆盖前者）；server-overrides 完全忽略。
        var merged = new Dictionary<string, (ZipArchiveEntry Entry, string Origin)>(Paths);
        var shadowed = 0;
        foreach (var (folder, origin) in new[] { ("overrides", "overrides"), ("client-overrides", "client-overrides") })
        {
            var layer = GatherLayer(entries, basePrefix + folder + "/", origin, manifest);
            foreach (var pair in layer)
            {
                if (merged.ContainsKey(pair.Key)) shadowed++;
                merged[pair.Key] = pair.Value;
            }
        }
        if (shadowed > 0) manifest.Warnings.Add($"client-overrides 覆盖了 overrides 中 {shadowed} 个同名文件（以后者为准）");
        long total = 0;
        AddOverrides(manifest, merged, report, ref total, ct, strictCollision: true);
        var serverCount = CountLayer(entries, basePrefix + "server-overrides/");
        manifest.IgnoredServerOverrides = serverCount;
        if (serverCount > 0) manifest.Warnings.Add($"已忽略 server-overrides（{serverCount} 个文件）");
        return [];
    }

    private List<CurseForgeRef> ParseCurseForge(List<(ZipArchiveEntry Entry, string Name)> entries, string basePrefix,
        ModpackManifest manifest, Action<Transfer> report, CancellationToken ct)
    {
        var manifestEntry = Find(entries, basePrefix + CurseForgeManifest) ??
            throw new InvalidDataException("不是有效的 CurseForge 整合包：缺少 manifest.json");
        using var document = ReadJson(manifestEntry, MaxManifestBytes, CurseForgeManifest);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("manifest.json 的根节点不是对象");
        var manifestType = StringProp(root, "manifestType");
        if (!string.IsNullOrWhiteSpace(manifestType) &&
            !manifestType.Equals("minecraftModpack", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"不是 CurseForge Minecraft 整合包清单：manifestType={manifestType}");
        var manifestVersion = 1;
        if (root.TryGetProperty("manifestVersion", out var mv))
        {
            if (mv.ValueKind == JsonValueKind.Number && mv.TryGetInt32(out var value)) manifestVersion = value;
            else throw new InvalidDataException("manifest.json 的 manifestVersion 无效");
            if (manifestVersion != 1) manifest.Warnings.Add($"CurseForge 清单版本 {manifestVersion} 未经验证，按版本 1 解析");
        }
        manifest.Name = StringProp(root, "name")?.Trim() ?? "";
        manifest.Version = StringProp(root, "version")?.Trim() ?? "";
        manifest.Author = StringProp(root, "author");
        if (!root.TryGetProperty("minecraft", out var minecraft) || minecraft.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("CurseForge 清单缺少 minecraft");
        var mcVersion = StringProp(minecraft, "version");
        if (string.IsNullOrWhiteSpace(mcVersion))
            throw new InvalidDataException("CurseForge 清单缺少 minecraft.version");
        manifest.Minecraft = mcVersion;
        manifest.Loaders = new(StringComparer.OrdinalIgnoreCase);
        if (minecraft.TryGetProperty("modLoaders", out var loaders) && loaders.ValueKind == JsonValueKind.Array)
        {
            foreach (var loader in loaders.EnumerateArray())
            {
                if (loader.ValueKind != JsonValueKind.Object) continue;
                var id = StringProp(loader, "id");
                if (string.IsNullOrWhiteSpace(id)) continue;
                var primary = loader.TryGetProperty("primary", out var primaryNode) &&
                              primaryNode.ValueKind == JsonValueKind.True;
                var dash = id.IndexOf('-');
                var key = (dash > 0 ? id[..dash] : id).ToLowerInvariant();
                var value = dash > 0 ? id[(dash + 1)..] : "";
                if (primary || !manifest.Loaders.ContainsKey(key)) manifest.Loaders[key] = value;
            }
        }
        if (manifest.Loaders.Count == 0) manifest.Warnings.Add("CurseForge 清单没有声明 modLoaders");
        manifest.SourceRevision = "curseforge:" +
            (manifest.Version.Length > 0 ? manifest.Version : manifest.SourceSha256[..16]) +
            ":manifest" + manifestVersion;

        var overrideFolder = StringProp(root, "overrides");
        report(new("读取 CurseForge 覆盖层", 0, 0));
        var merged = new Dictionary<string, (ZipArchiveEntry Entry, string Origin)>(Paths);
        var folder = (overrideFolder ?? "").Replace('\\', '/').Trim('/');
        if (folder.Length > 0 && folder != ".")
        {
            folder = ModpackPaths.Normalize(folder, "overrides 目录");
            merged = GatherLayer(entries, basePrefix + folder + "/", "overrides", manifest);
        }
        long total = 0;
        AddOverrides(manifest, merged, report, ref total, ct, strictCollision: false);

        var refs = new List<CurseForgeRef>();
        if (root.TryGetProperty("files", out var files))
        {
            if (files.ValueKind != JsonValueKind.Array) throw new InvalidDataException("manifest.json 的 files 不是数组");
            var position = 0;
            foreach (var file in files.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                position++;
                if (file.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException($"manifest.json 的 files[{position - 1}] 不是对象");
                var projectId = IdProp(file, "projectID") ??
                    throw new InvalidDataException($"files[{position - 1}] 缺少有效的 projectID");
                var fileId = IdProp(file, "fileID") ??
                    throw new InvalidDataException($"files[{position - 1}] 缺少有效的 fileID");
                var required = !(file.TryGetProperty("required", out var requiredNode) &&
                                 requiredNode.ValueKind == JsonValueKind.False);
                if (refs.Any(x => x.FileId == fileId))
                {
                    manifest.Warnings.Add($"CurseForge 清单重复引用文件 {fileId}，已忽略重复项");
                    continue;
                }
                refs.Add(new(projectId, fileId, required));
            }
        }
        else manifest.Warnings.Add("CurseForge 清单没有 files 数组");
        if (refs.Count == 0 && manifest.Files.Count == 0)
            manifest.Warnings.Add("CurseForge 清单既没有文件引用，也没有可导入的 overrides");
        return refs;
    }

    private async Task ResolveCurseForgeAsync(ModpackManifest manifest, List<CurseForgeRef> refs,
        ICurseForgeResolver resolver, Action<Transfer> report, CancellationToken ct)
    {
        CurseForgeResolution resolution;
        try { resolution = await resolver.ResolveAsync(refs, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { resolution = new() { Available = false, Reason = ex.Message }; }
        manifest.Warnings.AddRange(resolution.Warnings);
        if (!resolution.Available)
        {
            AddPendingAll(manifest, refs, resolution.Reason ?? "CurseForge 接口不可用");
            manifest.Warnings.Add("CurseForge 文件尚未解析：" + (resolution.Reason ?? "接口不可用"));
            return;
        }
        var done = 0;
        foreach (var reference in refs)
        {
            ct.ThrowIfCancellationRequested();
            done++;
            report(new("解析 CurseForge 文件", done, refs.Count));
            var page = $"https://www.curseforge.com/projects/{reference.ProjectId}/files/{reference.FileId}";
            void Pending(string reason, string? name = null) => manifest.Pending.Add(new ModpackPending
            {
                ProjectId = reference.ProjectId, FileId = reference.FileId, Required = reference.Required,
                FileName = name, Reason = reason, SourcePage = page
            });
            if (!resolution.Files.TryGetValue(reference.FileId, out var info))
            {
                Pending("CurseForge 接口未返回该文件（可能已删除或无权访问）");
                continue;
            }
            if (!string.IsNullOrEmpty(info.WebsiteUrl))
                page = info.WebsiteUrl!.TrimEnd('/') + "/files/" + reference.FileId;
            if (!info.Available) { Pending("CurseForge 标记该文件当前不可用"); continue; }
            if (info.ModId.Length > 0 && info.ModId != reference.ProjectId)
            {
                Pending($"接口返回的项目 {info.ModId} 与清单 projectID {reference.ProjectId} 不一致");
                continue;
            }
            if (string.IsNullOrWhiteSpace(info.FileName)) { Pending("CurseForge 接口未返回文件名"); continue; }
            if (string.IsNullOrWhiteSpace(info.Sha1) || !ModpackHashes.IsHex(info.Sha1, 40))
            {
                Pending("CurseForge 接口未返回可用的 SHA-1，无法校验文件", info.FileName);
                continue;
            }
            string fileName;
            try { fileName = ModpackPaths.Normalize(info.FileName, "文件名"); }
            catch (InvalidDataException ex) { Pending("文件名无效：" + ex.Message, info.FileName); continue; }
            if (fileName.Contains('/'))
            {
                Pending("接口返回的文件名包含路径", info.FileName);
                continue;
            }
            var (folder, skip) = Classify(info);
            if (folder == null)
            {
                if (skip != null) manifest.Skipped.Add(new() { Path = fileName, Reason = skip });
                else Pending("无法可靠判定目标目录（项目分类未知）", fileName);
                continue;
            }
            var path = folder + "/" + fileName;
            if (manifest.Files.Any(x => ModpackPaths.PathEquals(x.Path, path)))
            {
                Pending("目标路径与清单/覆盖层文件重名冲突：" + path, fileName);
                continue;
            }
            var entry = new ModpackFile
            {
                Path = path, Platform = "curseforge", Origin = "curseforge",
                ProjectId = string.IsNullOrEmpty(info.ModId) ? reference.ProjectId : info.ModId,
                FileId = reference.FileId, VersionId = reference.FileId,
                Version = string.IsNullOrWhiteSpace(info.DisplayName) ? info.FileName : info.DisplayName,
                DisplayName = string.IsNullOrWhiteSpace(info.DisplayName) ? info.FileName : info.DisplayName,
                FileName = fileName, Sha1 = info.Sha1.ToLowerInvariant(), Size = info.FileLength,
                ClientEnv = reference.Required ? "required" : "optional",
                ServerEnv = reference.Required ? "required" : "optional",
                Required = reference.Required, SourcePage = page
            };
            if (ModpackPaths.IsAllowedDownload(info.DownloadUrl, out _) && !string.IsNullOrWhiteSpace(info.DownloadUrl))
                entry.Downloads.Add(info.DownloadUrl);
            else
            {
                // 只使用官方接口明确给出的下载地址，不自行拼接/替换 CDN 地址，避免绕过分发限制。
                entry.ManualOnly = true;
                manifest.Warnings.Add($"CurseForge 未给出 {fileName} 的直接下载地址（作者限制分发），请从官方页面手动下载后导入校验。");
            }
            manifest.Files.Add(entry);
        }
    }

    private static void AddPendingAll(ModpackManifest manifest, List<CurseForgeRef> refs, string reason)
    {
        foreach (var reference in refs)
            manifest.Pending.Add(new ModpackPending
            {
                ProjectId = reference.ProjectId, FileId = reference.FileId, Required = reference.Required,
                Reason = reason,
                SourcePage = $"https://www.curseforge.com/projects/{reference.ProjectId}/files/{reference.FileId}"
            });
    }

    private static (string? Folder, string? Skip) Classify(CurseForgeFileInfo info)
    {
        switch (info.ClassId)
        {
            case "6": return ("mods", null);
            case "12": return ("resourcepacks", null);
            case "6552": return ("shaderpacks", null);
            case "17": return (null, "存档类文件不导入（CurseForge 项目分类 17）");
            case "4471": return (null, "整合包类文件不导入（CurseForge 项目分类 4471）");
        }
        var modules = info.Modules.Select(m => m.Replace('\\', '/').Trim('/').ToLowerInvariant())
            .Where(m => m.Length > 0).ToArray();
        if (info.FileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
            modules.Any(m => m is "meta-inf" or "mcmod.info" or "fabric.mod.json" or "quilt.mod.json"))
            return ("mods", null);
        if (modules.Any(m => m is "pack.mcmeta" or "assets" || m.StartsWith("assets/")))
            return ("resourcepacks", null);
        if (modules.Any(m => m is "shaders" or "shaderpacks" || m.StartsWith("shaders/")))
            return ("shaderpacks", null);
        if (modules.Any(m => m is "level.dat" or "datapacks" || m.StartsWith("region/") || m.StartsWith("data/")))
            return (null, "存档类文件不导入");
        return (null, null);
    }

    private static Dictionary<string, (ZipArchiveEntry Entry, string Origin)> GatherLayer(
        List<(ZipArchiveEntry Entry, string Name)> entries, string prefix, string origin, ModpackManifest manifest)
    {
        var result = new Dictionary<string, (ZipArchiveEntry, string)>(Paths);
        foreach (var (entry, name) in entries)
        {
            if (name.EndsWith('/')) continue;
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var relative = name[prefix.Length..];
            if (relative.Length == 0) continue;
            string target;
            try { target = ModpackPaths.Normalize(relative, "覆盖层路径"); }
            catch (InvalidDataException ex)
            {
                throw new InvalidDataException($"整合包覆盖层 {origin} 的路径无效：{ex.Message}", ex);
            }
            if (ModpackPaths.IsJunk(target)) continue;
            if (ModpackPaths.IsProtected(target))
            {
                manifest.Warnings.Add($"已忽略 {origin} 中受保护路径的覆盖文件：{target}");
                continue;
            }
            if (!result.TryAdd(target, (entry, origin)))
                throw new InvalidDataException($"整合包 {origin} 覆盖层重名冲突：{target}");
        }
        return result;
    }

    private static int CountLayer(List<(ZipArchiveEntry Entry, string Name)> entries, string prefix) =>
        entries.Count(x => !x.Name.EndsWith('/') && x.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private void AddOverrides(ModpackManifest manifest, Dictionary<string, (ZipArchiveEntry Entry, string Origin)> merged,
        Action<Transfer> report, ref long total, CancellationToken ct, bool strictCollision)
    {
        var existing = manifest.Files.Select(x => x.Path).ToHashSet(Paths);
        var position = 0;
        foreach (var (path, (entry, origin)) in merged.OrderBy(x => x.Key, Paths))
        {
            ct.ThrowIfCancellationRequested();
            position++;
            if (existing.Contains(path))
            {
                var message = "整合包清单重名冲突：" + path + " 同时由下载清单与 " + origin + " 覆盖层提供";
                if (strictCollision) throw new InvalidDataException(message);
                manifest.Skipped.Add(new() { Path = path, Reason = message + "，保留下载条目" });
                continue;
            }
            report(new("缓存覆盖文件", position, merged.Count, path));
            if (total >= MaxOverrideTotalBytes) throw new InvalidDataException("整合包覆盖层总大小超过上限");
            var limit = Math.Min(MaxOverrideFileBytes, MaxOverrideTotalBytes - total);
            using var input = entry.Open();
            _store.StoreStream(input, limit, ct, out var size, out var sha256);
            total += size;
            manifest.Files.Add(new ModpackFile
            {
                Path = path, Platform = "archive", Origin = origin, FileName = Path.GetFileName(path),
                DisplayName = Path.GetFileName(path), Sha256 = sha256, Size = size,
                ClientEnv = "required", ServerEnv = "required", Required = true
            });
            existing.Add(path);
        }
    }

    private static ZipArchiveEntry? Find(List<(ZipArchiveEntry Entry, string Name)> entries, string name) =>
        entries.FirstOrDefault(x => !x.Name.EndsWith('/') && x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Entry;

    private static string? StringProp(JsonElement parent, string name)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static string? HashProp(JsonElement hashes, string name, int length, string path)
    {
        var value = StringProp(hashes, name);
        if (value == null) return null;
        if (!ModpackHashes.IsHex(value, length))
            throw new InvalidDataException($"{path} 的 hashes.{name} 不是有效的 {length} 位十六进制值");
        return value.ToLowerInvariant();
    }

    private static string EnvValue(JsonElement file, string side, string path)
    {
        if (!file.TryGetProperty("env", out var env) || env.ValueKind == JsonValueKind.Null) return "required";
        if (env.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"{path} 的 env 不是对象");
        if (!env.TryGetProperty(side, out var node)) return "required";
        if (node.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"{path} 的 env.{side} 不是字符串");
        var value = (node.GetString() ?? "").Trim().ToLowerInvariant();
        if (value is "required" or "optional" or "unsupported") return value;
        throw new InvalidDataException($"{path} 的 env.{side} 值无效：{value}");
    }

    private static string? IdProp(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value)) return null;
        var text = value.ValueKind switch
        {
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.String => value.GetString(),
            _ => null
        };
        return text != null && text.Length > 0 && text.All(char.IsAsciiDigit) ? text : null;
    }

    private static bool TryModrinthSource(string url, out string? projectId, out string? versionId)
    {
        projectId = null;
        versionId = null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!uri.Host.Equals("cdn.modrinth.com", StringComparison.OrdinalIgnoreCase) &&
            !uri.Host.Equals("cdn-raw.modrinth.com", StringComparison.OrdinalIgnoreCase)) return false;
        var parts = uri.AbsolutePath.Trim('/').Split('/');
        if (parts.Length >= 5 && parts[0].Equals("data", StringComparison.OrdinalIgnoreCase) &&
            parts[2].Equals("versions", StringComparison.OrdinalIgnoreCase))
        {
            projectId = parts[1];
            versionId = parts[3];
            return projectId.Length > 0 && versionId.Length > 0;
        }
        return false;
    }

    private static JsonDocument ReadJson(ZipArchiveEntry entry, long maxBytes, string what)
    {
        if (entry.Length > maxBytes) throw new InvalidDataException($"{what} 超过大小上限");
        using var input = entry.Open();
        using var buffer = new MemoryStream();
        var chunk = new byte[1 << 16];
        long total = 0;
        int read;
        while ((read = input.Read(chunk, 0, chunk.Length)) > 0)
        {
            total += read;
            if (total > maxBytes) throw new InvalidDataException($"{what} 超过大小上限");
            buffer.Write(chunk, 0, read);
        }
        var bytes = buffer.ToArray();
        var offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        try
        {
            return JsonDocument.Parse(bytes.AsMemory(offset), new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = false
            });
        }
        catch (JsonException ex) { throw new InvalidDataException($"无法解析 {what}：{ex.Message}", ex); }
    }
}
