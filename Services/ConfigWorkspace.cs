using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SweetPotatoManager.Services;

/// <summary>扫描结果：实例的 Mod 元数据、语言包、配置文件列表与归属。只读的数据快照。</summary>
public sealed class ConfigWorkspace
{
    public string GameDir { get; private set; } = "";
    public string DataDir { get; private set; } = "";
    public string ModsDir { get; private set; } = "";
    public string ConfigDir { get; private set; } = "";
    public ConfigOwnerInfo MinecraftOwner { get; private set; } = new();
    public IReadOnlyList<ConfigOwnerInfo> Owners { get; private set; } = [];
    public IReadOnlyList<ConfigFileEntry> Files { get; private set; } = [];
    public ConfigLanguageCatalog Language { get; private set; } = new();
    public IReadOnlyList<string> Warnings { get; private set; } = [];
    public int ModCount { get; private set; }

    private readonly Dictionary<string, ConfigOwnerInfo> _ownersById = new(StringComparer.OrdinalIgnoreCase);

    public ConfigOwnerInfo OwnerFor(string id) =>
        _ownersById.TryGetValue(id, out var owner) ? owner : MinecraftOwner;

    public ConfigDocument LoadDocument(ConfigFileEntry entry) =>
        ConfigDocumentLoader.Load(entry, OwnerFor(entry.OwnerId), Language);

    public static ConfigWorkspace Empty(string warning, string gameDir = "")
    {
        var workspace = new ConfigWorkspace
        {
            GameDir = gameDir,
            DataDir = gameDir,
            Warnings = [warning],
        };
        workspace.MinecraftOwner = new ConfigOwnerInfo
        {
            Id = ConfigOwnerIds.Minecraft,
            Name = "Minecraft",
            SecondaryName = "原版设置与未匹配到 Mod 的配置",
        };
        workspace._ownersById[workspace.MinecraftOwner.Id] = workspace.MinecraftOwner;
        workspace.Owners = [workspace.MinecraftOwner];
        return workspace;
    }

    public static ConfigWorkspace Scan(string gameDir, string? minecraftRoot = null, string? versionJsonPath = null)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            return Empty("未找到游戏目录", gameDir ?? "");
        gameDir = Path.GetFullPath(gameDir);
        var root = string.IsNullOrWhiteSpace(minecraftRoot) ? null : Path.GetFullPath(minecraftRoot);

        var warnings = new List<string>();
        var dataDir = gameDir;
        if (!Directory.Exists(Path.Combine(gameDir, "config")) &&
            !Directory.Exists(Path.Combine(gameDir, "mods")) &&
            root != null && root.Length > 0)
        {
            if (Directory.Exists(Path.Combine(root, "config")) || Directory.Exists(Path.Combine(root, "mods")) ||
                File.Exists(Path.Combine(root, "options.txt")))
            {
                dataDir = root;
            }
        }

        var workspace = new ConfigWorkspace
        {
            GameDir = gameDir,
            DataDir = dataDir,
            ModsDir = Path.Combine(dataDir, "mods"),
            ConfigDir = Path.Combine(dataDir, "config"),
        };
        var minecraft = new ConfigOwnerInfo
        {
            Id = ConfigOwnerIds.Minecraft,
            Name = "Minecraft",
            SecondaryName = "原版设置与未匹配到 Mod 的配置",
        };
        workspace.MinecraftOwner = minecraft;
        workspace._ownersById[minecraft.Id] = minecraft;

        var language = new ConfigLanguageCatalog();
        LoadGlobalLanguage(language.Global, dataDir, root, versionJsonPath);
        LoadResourcePackLanguage(language.Overrides, dataDir);

        // ---------- Mod 元数据与语言包 ----------
        var mods = new List<ModRecord>();
        if (Directory.Exists(workspace.ModsDir))
        {
            List<string> modFiles;
            try
            {
                modFiles = Directory.EnumerateFiles(workspace.ModsDir, "*", SearchOption.TopDirectoryOnly)
                    .Where(f => f.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch (Exception ex)
            {
                modFiles = [];
                warnings.Add("读取 mods 目录失败：" + ex.Message);
            }
            if (modFiles.Count > ConfigLimits.MaxModJars)
            {
                warnings.Add($"Mod 数量超过 {ConfigLimits.MaxModJars} 个，仅索引前 {ConfigLimits.MaxModJars} 个。");
                modFiles = modFiles.Take(ConfigLimits.MaxModJars).ToList();
            }
            var modResults = new ModRecord?[modFiles.Count];
            try
            {
                Parallel.For(0, modFiles.Count,
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 6) },
                    i => { modResults[i] = ReadModRecord(modFiles[i]); });
            }
            catch
            {
                // 并行读取出现意外时逐项补齐。
            }
            for (var i = 0; i < modFiles.Count; i++) mods.Add(modResults[i] ?? ReadModRecord(modFiles[i]));
        }

        var candidates = new List<AttributionCandidate>();
        var modOwners = new List<ConfigOwnerInfo>();
        var recordGroups = mods.GroupBy(m => m.PrimaryId, StringComparer.OrdinalIgnoreCase);
        foreach (var group in recordGroups.OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var list = group.OrderByDescending(r => r.Enabled).ThenBy(r => r.JarFileName, StringComparer.OrdinalIgnoreCase).ToList();
            var primary = list[0];
            var merged = new ConfigLanguagePack();
            foreach (var record in list) merged.MergeFrom(record.Language);
            var ids = new List<string>();
            void AddId(string? value)
            {
                if (string.IsNullOrWhiteSpace(value)) return;
                value = value.Trim();
                if (value.Length > 120) return;
                if (!ids.Contains(value, StringComparer.OrdinalIgnoreCase)) ids.Add(value);
            }
            AddId(primary.PrimaryId);
            foreach (var record in list)
            {
                foreach (var id in record.Ids) AddId(id);
                AddId(record.FileNameToken);
            }

            var chinese = list.Select(r => r.ChineseName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
            var displayName = list.Select(r => r.DisplayName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
            var name = !string.IsNullOrWhiteSpace(chinese) ? chinese! :
                !string.IsNullOrWhiteSpace(displayName) ? displayName! : primary.PrimaryId;
            var owner = new ConfigOwnerInfo
            {
                Id = "mod:" + primary.PrimaryId.ToLowerInvariant(),
                Name = name,
                SecondaryName = primary.PrimaryId,
                IsMod = true,
                ModId = primary.PrimaryId,
                ModFileName = primary.JarFileName,
                Enabled = list.Any(r => r.Enabled),
                ModIds = ids,
            };
            modOwners.Add(owner);
            workspace._ownersById[owner.Id] = owner;
            language.SetOwnerPack(owner.Id, merged);
            foreach (var id in ids)
            {
                var compact = Compact(id);
                if (compact.Length > 0) candidates.Add(new AttributionCandidate(owner, compact, id));
            }
        }

        workspace.ModCount = modOwners.Count;

        // ---------- 配置文件列表 ----------
        var entries = new List<ConfigFileEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddEntry(string fullPath, ConfigFileFormat format, string formatLabel, string? readOnlyReason, bool isOptionsFile)
        {
            var normalized = Path.GetFullPath(fullPath);
            if (!seen.Add(normalized)) return;
            if (entries.Count >= ConfigLimits.MaxConfigFiles)
            {
                if (!warnings.Any(w => w.Contains("配置文件数量超过", StringComparison.Ordinal)))
                    warnings.Add($"配置文件数量超过 {ConfigLimits.MaxConfigFiles} 个，其余未列出。");
                return;
            }
            long size = 0;
            try { size = new FileInfo(normalized).Length; } catch { }
            var relative = Path.GetRelativePath(dataDir, normalized);
            var folder = Path.GetDirectoryName(relative) ?? "";
            if (folder.Equals(".", StringComparison.Ordinal)) folder = "";
            folder = folder.Replace('\\', '/');
            if (folder.Equals("config", StringComparison.OrdinalIgnoreCase)) folder = "";
            else if (folder.StartsWith("config/", StringComparison.OrdinalIgnoreCase)) folder = folder["config/".Length..];
            var owner = minecraft;
            if (!isOptionsFile && !string.IsNullOrWhiteSpace(relToConfig(normalized)))
                owner = Attribute(relToConfig(normalized), Path.GetFileNameWithoutExtension(normalized), candidates) ?? minecraft;
            var reason = readOnlyReason;
            if (reason == null && size > ConfigLimits.MaxLoadBytes)
                reason = $"文件过大（{ConfigFormatting.FormatSize(size)}），仅列出，不载入。";
            entries.Add(new ConfigFileEntry
            {
                FullPath = normalized,
                RelativePath = relative,
                FileName = Path.GetFileName(normalized),
                FolderLabel = folder,
                Format = format,
                FormatLabel = formatLabel,
                OwnerId = owner.Id,
                OwnerName = owner.Name,
                IsModOwner = owner.IsMod,
                Size = size,
                ReadOnlyReason = reason,
            });
        }

        foreach (var name in new[] { "options.txt", "optionsof.txt", "optionsshaders.txt" })
        {
            var path = Path.Combine(dataDir, name);
            if (File.Exists(path)) AddEntry(path, ConfigFileFormat.Options, name, null, true);
        }

        if (Directory.Exists(workspace.ConfigDir))
        {
            var files = new List<(string Path, int Depth)>();
            CollectConfigFiles(workspace.ConfigDir, 0, files, ref warnings);
            files.Sort((a, b) => string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase));
            foreach (var (path, depth) in files)
            {
                var ext = Path.GetExtension(path).ToLowerInvariant();
                var classified = Classify(ext, depth);
                if (classified == null) continue;
                AddEntry(path, classified.Value.Format, classified.Value.Label, classified.Value.ReadOnlyReason, false);
            }
        }
        else if (mods.Count > 0 || File.Exists(Path.Combine(dataDir, "options.txt")))
        {
            warnings.Add("未找到 config 目录；仅显示 options.txt 与 mods 归属信息。");
        }
        if (mods.Count == 0) warnings.Add("未在 mods 目录中找到 .jar；配置将全部归入 Minecraft。");

        var ownerOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [minecraft.Id] = 0 };
        var ownerList = new List<ConfigOwnerInfo> { minecraft };
        foreach (var owner in modOwners.OrderBy(o => o.Name, StringComparer.CurrentCultureIgnoreCase)
                     .ThenBy(o => o.ModId, StringComparer.OrdinalIgnoreCase))
        {
            ownerList.Add(owner);
            ownerOrder[owner.Id] = ownerList.Count - 1;
        }
        entries.Sort((a, b) =>
        {
            var oa = ownerOrder.GetValueOrDefault(a.OwnerId, int.MaxValue);
            var ob = ownerOrder.GetValueOrDefault(b.OwnerId, int.MaxValue);
            return oa != ob ? oa.CompareTo(ob) : string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase);
        });
        var usedOwners = new HashSet<string>(entries.Select(e => e.OwnerId), StringComparer.OrdinalIgnoreCase);
        workspace.Owners = ownerList.Where(o => !o.IsMod || usedOwners.Contains(o.Id)).ToList();
        workspace.Files = entries;
        workspace.Language = language;
        workspace.Warnings = warnings;
        return workspace;

        string relToConfig(string full)
        {
            var relative = Path.GetRelativePath(workspace.ConfigDir, full);
            if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)) return "";
            return relative;
        }
    }

    private static bool ContainsCjk(string text)
    {
        foreach (var c in text)
        {
            if (c is >= '\u4e00' and <= '\u9fff') return true;
        }
        return false;
    }

    // ---------- 配置文件扫描 ----------

    private static (ConfigFileFormat Format, string Label, string? ReadOnlyReason)? Classify(string ext, int depth) => ext switch
    {
        ".toml" => (ConfigFileFormat.Toml, "TOML", null),
        ".json5" => (ConfigFileFormat.Json5, "JSON5", null),
        ".json" => (ConfigFileFormat.Json5, "JSON", null),
        ".jsonc" => (ConfigFileFormat.Json5, "JSONC", null),
        ".properties" => (ConfigFileFormat.KeyValue, "属性", null),
        ".cfg" => (ConfigFileFormat.KeyValue, "CFG", null),
        ".conf" => (ConfigFileFormat.KeyValue, "CONF", null),
        ".ini" => (ConfigFileFormat.KeyValue, "INI", null),
        ".yaml" or ".yml" => (ConfigFileFormat.ReadOnly, "YAML", "YAML 仅支持只读预览。"),
        ".txt" when depth == 0 => (ConfigFileFormat.ReadOnly, "文本", "纯文本仅支持只读预览。"),
        _ => null,
    };

    private static bool ExcludedDirectory(string name)
    {
        var lower = name.ToLowerInvariant();
        if (lower is "cache" or "caches" or "logs" or "log" or "tmp" or "temp" or ".git" or "node_modules" or "__pycache__") return true;
        if (lower.StartsWith("backup", StringComparison.Ordinal) || lower.StartsWith(".backup", StringComparison.Ordinal)) return true;
        return false;
    }

    private static bool ExcludedFile(string name)
    {
        var lower = name.ToLowerInvariant();
        if (lower.StartsWith('.')) return true;
        if (lower.EndsWith('~')) return true;
        return lower.Contains(".bak") || lower.Contains(".tmp") || lower.Contains(".disabled") ||
               lower.Contains(".migrated") || lower.Contains(".old") || lower.Contains(".orig");
    }

    private static void CollectConfigFiles(string directory, int depth, List<(string Path, int Depth)> output, ref List<string> warnings)
    {
        if (depth > ConfigLimits.MaxScanDepth)
        {
            if (!warnings.Any(w => w.Contains("目录层级超过", StringComparison.Ordinal)))
                warnings.Add($"config 目录层级超过 {ConfigLimits.MaxScanDepth} 层，更深的内容未列出。");
            return;
        }
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(file);
                if (ExcludedFile(name)) continue;
                output.Add((file, depth));
                if (output.Count >= ConfigLimits.MaxConfigFiles * 3) return;
            }
        }
        catch (Exception ex)
        {
            warnings.Add("读取 config 目录失败：" + ex.Message);
        }
        try
        {
            foreach (var sub in Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly))
            {
                var info = new DirectoryInfo(sub);
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (ExcludedDirectory(info.Name)) continue;
                CollectConfigFiles(sub, depth + 1, output, ref warnings);
            }
        }
        catch (Exception ex)
        {
            warnings.Add("读取 config 子目录失败：" + ex.Message);
        }
    }

    // ---------- 归属匹配 ----------

    private sealed class ModRecord
    {
        public string PrimaryId { get; set; } = "";
        public List<string> Ids { get; } = [];
        public string DisplayName { get; set; } = "";
        public string? ChineseName { get; set; }
        public string? BracketName { get; set; }
        public string? FileNameToken { get; set; }
        public string JarFileName { get; set; } = "";
        public bool Enabled { get; set; }
        public ConfigLanguagePack Language { get; set; } = new();
    }

    private sealed class AttributionCandidate
    {
        public ConfigOwnerInfo Owner { get; set; }
        public string CompactId { get; }
        public string RawId { get; }

        public AttributionCandidate(ConfigOwnerInfo owner, string compactId, string rawId)
        {
            Owner = owner;
            CompactId = compactId;
            RawId = rawId;
        }
    }

    private static string Compact(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    private static int RawPositionAfterCompact(string raw, int compactCount)
    {
        var count = 0;
        for (var i = 0; i < raw.Length; i++)
        {
            if (!char.IsLetterOrDigit(raw[i])) continue;
            count++;
            if (count == compactCount) return i + 1;
        }
        return -1;
    }

    private static ConfigOwnerInfo? Attribute(string relativeToConfig, string leafStem, List<AttributionCandidate> candidates)
    {
        if (candidates.Count == 0) return null;
        var leafLower = leafStem.ToLowerInvariant();
        var leafCompact = Compact(leafLower);
        if (leafCompact.Length == 0) return null;
        var directory = Path.GetDirectoryName(relativeToConfig) ?? "";
        var folderCompacts = new List<string>();
        foreach (var segment in directory.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            var compact = Compact(segment);
            if (compact.Length > 0) folderCompacts.Add(compact);
            // 反向域名式目录（如 com.yuushya）用最后一段再尝试匹配 Mod id。
            if (segment.Contains('.'))
            {
                var parts = segment.Split('.', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && parts[0].ToLowerInvariant() is "com" or "org" or "net" or "io" or "me" or "dev")
                {
                    var domainLeaf = Compact(parts[^1]);
                    if (domainLeaf.Length > 0 && !folderCompacts.Contains(domainLeaf)) folderCompacts.Add(domainLeaf);
                }
            }
        }

        ConfigOwnerInfo? bestOwner = null;
        var bestScore = 0;
        foreach (var candidate in candidates)
        {
            var id = candidate.CompactId;
            if (id.Length == 0) continue;
            var score = 0;
            if (leafCompact == id)
            {
                score = 10000 + id.Length;
            }
            else if (id.Length >= 3 && leafCompact.StartsWith(id, StringComparison.Ordinal))
            {
                var rawPos = RawPositionAfterCompact(leafLower, id.Length);
                if (rawPos >= 0)
                {
                    var next = rawPos < leafLower.Length ? leafLower[rawPos] : '\0';
                    if (next is '\0' or '-' or '_' or '.' or '+' or ' ' || char.IsDigit(next))
                        score = 6000 + id.Length * 10 - Math.Min(150, leafLower.Length - rawPos);
                }
            }
            foreach (var folder in folderCompacts)
            {
                if (folder == id) score = Math.Max(score, 8000 + id.Length * 10);
            }
            if (score > bestScore)
            {
                bestScore = score;
                bestOwner = candidate.Owner;
            }
        }
        return bestOwner;
    }

    // ---------- Mod 读取 ----------

    private static readonly Regex LangEntryPattern = new(
        @"^assets/(?<ns>[^/]+)/lang/(?<lang>zh_cn|zh_tw|en_us)\.(?<ext>json|lang)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex BracketPattern = new(@"\[([^\[\]]+)\]|【([^【】]+)】", RegexOptions.Compiled);

    private static readonly HashSet<string> TagNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "服务端必须", "客户端选装", "服务端", "客户端", "必需", "可选", "仅客户端", "仅服务端", "客户端必须", "服务端可选",
        "client", "server", "both", "required", "optional",
    };

    private static ModRecord ReadModRecord(string jarPath)
    {
        var fileName = Path.GetFileName(jarPath);
        var enabled = fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);
        var record = new ModRecord
        {
            JarFileName = fileName,
            Enabled = enabled,
            FileNameToken = DeriveFileNameToken(fileName),
            BracketName = ExtractBracketName(fileName),
        };

        string? tomlDisplay = null;
        try
        {
            using var archive = ZipFile.OpenRead(jarPath);
            ReadForgeMetadata(archive, record, ref tomlDisplay);
            ReadFabricMetadata(archive, record, ref tomlDisplay);
            ReadLanguages(archive, record);
        }
        catch
        {
            // 损坏的 jar 不阻断扫描：退回文件名推导。
        }

        record.DisplayName = tomlDisplay ?? "";
        if (record.Ids.Count == 0)
        {
            var fallback = record.FileNameToken;
            if (string.IsNullOrWhiteSpace(fallback))
                fallback = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(fileName));
            if (!string.IsNullOrWhiteSpace(fallback)) record.Ids.Add(fallback!);
        }
        if (record.Ids.Count == 0) record.Ids.Add("unknown-" + Guid.NewGuid().ToString("N")[..8]);
        record.PrimaryId = record.Ids[0];

        // 中文名：先查语言包里的 Mod 名称键，再看文件名方括号；两者都没有时使用元数据名。
        string? chinese = null;
        foreach (var id in record.Ids.Append(record.PrimaryId))
        {
            foreach (var prefix in new[] { "modmenu.nameTranslation.", "fml.menu.mods.info.displayname.", "fml.menu.mods.info.displayName." })
            {
                if (record.Language.TryLookupChinese(prefix + id, out var value) && ContainsCjk(value))
                {
                    chinese = value.Trim();
                    break;
                }
            }
            if (chinese != null) break;
        }
        if (chinese == null && !string.IsNullOrWhiteSpace(record.BracketName) && ContainsCjk(record.BracketName!))
            chinese = record.BracketName!.Trim();
        record.ChineseName = chinese;
        if (string.IsNullOrWhiteSpace(record.DisplayName)) record.DisplayName = record.BracketName ?? "";
        return record;
    }

    private static void ReadForgeMetadata(ZipArchive archive, ModRecord record, ref string? displayName)
    {
        ZipArchiveEntry? entry = null;
        foreach (var entryName in new[] { "META-INF/neoforge.mods.toml", "META-INF/mods.toml" })
        {
            entry = archive.Entries.FirstOrDefault(e => e.FullName.Equals(entryName, StringComparison.OrdinalIgnoreCase));
            if (entry != null) break;
        }
        if (entry == null || entry.Length <= 0 || entry.Length > 2_000_000) return;
        string text;
        using (var reader = new StreamReader(entry.Open(), Encoding.UTF8, true))
            text = reader.ReadToEnd();

        var blocks = new List<(string? Id, string? Name)>();
        string? modId = null, name = null;
        var inMods = false;
        void Commit()
        {
            if (inMods && (modId != null || name != null)) blocks.Add((modId, name));
            modId = null;
            name = null;
            inMods = false;
        }
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith("[["))
            {
                Commit();
                inMods = Regex.IsMatch(line, @"^\[\[\s*mods\s*\]\]");
                continue;
            }
            if (line.StartsWith('['))
            {
                Commit();
                continue;
            }
            if (!inMods) continue;
            var equals = line.IndexOf('=');
            if (equals <= 0) continue;
            var key = line[..equals].Trim();
            var rawValue = line[(equals + 1)..].Trim();
            if (key == "modId") modId ??= ParseSimpleTomlString(rawValue);
            else if (key == "displayName") name ??= ParseSimpleTomlString(rawValue);
        }
        Commit();

        foreach (var block in blocks)
        {
            if (!string.IsNullOrWhiteSpace(block.Id) && !record.Ids.Contains(block.Id!, StringComparer.OrdinalIgnoreCase))
                record.Ids.Add(block.Id!);
            if (string.IsNullOrWhiteSpace(displayName) && !string.IsNullOrWhiteSpace(block.Name)) displayName = block.Name;
        }
    }

    private static string? ParseSimpleTomlString(string raw)
    {
        raw = raw.Trim();
        if (raw.Length == 0) return null;
        if (raw[0] == '"')
        {
            var sb = new StringBuilder();
            for (var i = 1; i < raw.Length; i++)
            {
                var c = raw[i];
                if (c == '"') return sb.ToString();
                if (c == '\\' && i + 1 < raw.Length)
                {
                    var e = raw[++i];
                    sb.Append(e switch { 'n' => '\n', 't' => '\t', 'r' => '\r', _ => e });
                }
                else sb.Append(c);
            }
            return sb.ToString();
        }
        if (raw[0] == '\'')
        {
            var close = raw.IndexOf('\'', 1);
            return close > 0 ? raw[1..close] : raw[1..];
        }
        var end = raw.IndexOfAny([' ', '\t', '#']);
        return end >= 0 ? raw[..end] : raw;
    }

    private static void ReadFabricMetadata(ZipArchive archive, ModRecord record, ref string? displayName)
    {
        var fabric = archive.Entries.FirstOrDefault(e => e.FullName.Equals("fabric.mod.json", StringComparison.OrdinalIgnoreCase));
        if (fabric != null && fabric.Length > 0 && fabric.Length <= 1_000_000)
        {
            try
            {
                using var reader = new StreamReader(fabric.Open(), Encoding.UTF8, true);
                using var document = JsonDocument.Parse(reader.ReadToEnd(), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                var root = document.RootElement;
                var id = root.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String ? idElement.GetString() : null;
                var name = root.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String ? nameElement.GetString() : null;
                if (!string.IsNullOrWhiteSpace(id) && !record.Ids.Contains(id!, StringComparer.OrdinalIgnoreCase)) record.Ids.Add(id!);
                if (string.IsNullOrWhiteSpace(displayName) && !string.IsNullOrWhiteSpace(name)) displayName = name;
            }
            catch { }
        }
        var quilt = archive.Entries.FirstOrDefault(e => e.FullName.Equals("quilt.mod.json", StringComparison.OrdinalIgnoreCase));
        if (quilt != null && quilt.Length > 0 && quilt.Length <= 1_000_000)
        {
            try
            {
                using var reader = new StreamReader(quilt.Open(), Encoding.UTF8, true);
                using var document = JsonDocument.Parse(reader.ReadToEnd(), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                if (document.RootElement.TryGetProperty("quilt_loader", out var loader) && loader.ValueKind == JsonValueKind.Object)
                {
                    var id = loader.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String ? idElement.GetString() : null;
                    string? name = null;
                    if (loader.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object &&
                        metadata.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String)
                        name = nameElement.GetString();
                    if (!string.IsNullOrWhiteSpace(id) && !record.Ids.Contains(id!, StringComparer.OrdinalIgnoreCase)) record.Ids.Add(id!);
                    if (string.IsNullOrWhiteSpace(displayName) && !string.IsNullOrWhiteSpace(name)) displayName = name;
                }
            }
            catch { }
        }
        var mcmod = archive.Entries.FirstOrDefault(e => e.FullName.Equals("mcmod.info", StringComparison.OrdinalIgnoreCase));
        if (mcmod != null && mcmod.Length > 0 && mcmod.Length <= 1_000_000)
        {
            try
            {
                using var reader = new StreamReader(mcmod.Open(), Encoding.UTF8, true);
                using var document = JsonDocument.Parse(reader.ReadToEnd(), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                var root = document.RootElement;
                var list = root.ValueKind == JsonValueKind.Array
                    ? root
                    : root.TryGetProperty("modList", out var modList) && modList.ValueKind == JsonValueKind.Array ? modList : default;
                if (list.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in list.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        var id = item.TryGetProperty("modid", out var idElement) && idElement.ValueKind == JsonValueKind.String ? idElement.GetString() : null;
                        var name = item.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String ? nameElement.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(id) && !record.Ids.Contains(id!, StringComparer.OrdinalIgnoreCase)) record.Ids.Add(id!);
                        if (string.IsNullOrWhiteSpace(displayName) && !string.IsNullOrWhiteSpace(name)) displayName = name;
                    }
                }
            }
            catch { }
        }
    }

    private static void ReadLanguages(ZipArchive archive, ModRecord record)
    {
        foreach (var entry in archive.Entries)
        {
            var match = LangEntryPattern.Match(entry.FullName);
            if (!match.Success) continue;
            if (entry.Length <= 0 || entry.Length > ConfigLimits.MaxLangEntryBytes) continue;
            var language = match.Groups["lang"].Value.ToLowerInvariant();
            try
            {
                using var stream = entry.Open();
                var filter = ConfigLanguageFiles.IsConfigRelevantKey;
                if (match.Groups["ext"].Value.Equals("json", StringComparison.OrdinalIgnoreCase))
                    ConfigLanguageFiles.ReadJson(stream, record.Language, language, filter);
                else
                    ConfigLanguageFiles.ReadLang(stream, record.Language, language, filter);
            }
            catch
            {
                // 单个语言文件失败不影响其他来源。
            }
        }
    }

    private static string DeriveFileNameToken(string fileName)
    {
        var name = fileName;
        if (name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)) name = name[..^".disabled".Length];
        if (name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) name = name[..^".jar".Length];
        name = BracketPattern.Replace(name, " ").Trim();
        if (name.Length == 0) return "";
        var match = Regex.Match(name, @"-(?=\d|[vV]\d|mc\d|neoforge|forge|fabric|quilt|neo)", RegexOptions.IgnoreCase);
        if (match.Success && match.Index > 0) name = name[..match.Index];
        name = Regex.Replace(name, @"\s+", " ").Trim();
        return name;
    }

    private static string? ExtractBracketName(string fileName)
    {
        var matches = BracketPattern.Matches(fileName);
        for (var i = matches.Count - 1; i >= 0; i--)
        {
            var match = matches[i];
            var text = (match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value).Trim();
            if (text.Length == 0 || TagNames.Contains(text)) continue;
            return text;
        }
        return null;
    }

    // ---------- 全局语言（原版 assets + config/lang + kubejs） ----------

    private static void LoadGlobalLanguage(ConfigLanguagePack global, string dataDir, string? root, string? versionJsonPath)
    {
        AddDirectoryLanguage(Path.Combine(dataDir, "config", "lang"), global);
        try
        {
            var kubeAssets = Path.Combine(dataDir, "kubejs", "assets");
            if (Directory.Exists(kubeAssets))
            {
                foreach (var namespaceDir in Directory.EnumerateDirectories(kubeAssets, "*", SearchOption.TopDirectoryOnly))
                    AddDirectoryLanguage(Path.Combine(namespaceDir, "lang"), global);
            }
        }
        catch { }

        try
        {
            if (root == null || versionJsonPath == null || !File.Exists(versionJsonPath)) return;
            using var versionDoc = JsonDocument.Parse(File.ReadAllBytes(versionJsonPath));
            if (!versionDoc.RootElement.TryGetProperty("assetIndex", out var assetIndex) ||
                !assetIndex.TryGetProperty("id", out var idElement)) return;
            var indexId = idElement.GetString();
            if (string.IsNullOrWhiteSpace(indexId) || indexId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return;
            var indexFile = Path.Combine(root, "assets", "indexes", indexId + ".json");
            if (!File.Exists(indexFile)) return;
            using var indexDoc = JsonDocument.Parse(File.ReadAllBytes(indexFile));
            if (!indexDoc.RootElement.TryGetProperty("objects", out var objects)) return;
            foreach (var language in new[] { "zh_cn", "en_us" })
            {
                var key = "minecraft/lang/" + language + ".json";
                if (!objects.TryGetProperty(key, out var obj) || !obj.TryGetProperty("hash", out var hashElement)) continue;
                var hash = hashElement.GetString();
                if (string.IsNullOrWhiteSpace(hash) || hash.Length != 40 || hash.Any(c => !Uri.IsHexDigit(c))) continue;
                var objectPath = Path.Combine(root, "assets", "objects", hash[..2], hash);
                if (File.Exists(objectPath))
                    ConfigLanguageFiles.ReadJsonFile(objectPath, global, language, ConfigLanguageFiles.IsConfigRelevantKey);
            }
        }
        catch
        {
            // 原版语言索引缺失或损坏时安全回退到原始键。
        }
    }

    private static void AddDirectoryLanguage(string directory, ConfigLanguagePack pack)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var (name, language) in new[] { ("zh_cn", "zh_cn"), ("zh_tw", "zh_tw"), ("en_us", "en_us") })
        {
            foreach (var ext in new[] { "json", "lang" })
            {
                try
                {
                    var file = Path.Combine(directory, name + "." + ext);
                    if (!File.Exists(file)) continue;
                    if (new FileInfo(file).Length > ConfigLimits.MaxLangEntryBytes) continue;
                    if (ext == "json") ConfigLanguageFiles.ReadJsonFile(file, pack, language, ConfigLanguageFiles.IsConfigRelevantKey);
                    else
                    {
                        using var stream = File.OpenRead(file);
                        ConfigLanguageFiles.ReadLang(stream, pack, language, ConfigLanguageFiles.IsConfigRelevantKey);
                    }
                }
                catch { }
            }
        }
    }

    /// <summary>扫描 resourcepacks 中的显式 lang/*.json（zip 或文件夹），作为覆盖翻译层。</summary>
    private static void LoadResourcePackLanguage(ConfigLanguagePack overrides, string dataDir)
    {
        var root = Path.Combine(dataDir, "resourcepacks");
        if (!Directory.Exists(root)) return;
        List<string> zips;
        try
        {
            zips = Directory.EnumerateFiles(root, "*.zip", SearchOption.TopDirectoryOnly)
                .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase).Take(48).ToList();
        }
        catch
        {
            zips = [];
        }
        foreach (var zip in zips)
        {
            try
            {
                using var archive = ZipFile.OpenRead(zip);
                foreach (var entry in archive.Entries)
                {
                    var match = LangEntryPattern.Match(entry.FullName);
                    if (!match.Success) continue;
                    if (entry.Length <= 0 || entry.Length > ConfigLimits.MaxLangEntryBytes) continue;
                    var language = match.Groups["lang"].Value.ToLowerInvariant();
                    using var stream = entry.Open();
                    if (match.Groups["ext"].Value.Equals("json", StringComparison.OrdinalIgnoreCase))
                        ConfigLanguageFiles.ReadJson(stream, overrides, language, ConfigLanguageFiles.IsConfigRelevantKey);
                    else
                        ConfigLanguageFiles.ReadLang(stream, overrides, language, ConfigLanguageFiles.IsConfigRelevantKey);
                }
            }
            catch
            {
                // 资源包损坏时忽略，不影响其他语言来源。
            }
        }
        try
        {
            foreach (var packDir in Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly).Take(48))
            {
                var assets = Path.Combine(packDir, "assets");
                if (!Directory.Exists(assets)) continue;
                foreach (var namespaceDir in Directory.EnumerateDirectories(assets, "*", SearchOption.TopDirectoryOnly))
                    AddDirectoryLanguage(Path.Combine(namespaceDir, "lang"), overrides);
            }
        }
        catch
        {
        }
    }
}
