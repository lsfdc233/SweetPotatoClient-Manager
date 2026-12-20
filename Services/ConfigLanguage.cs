using System.Text;
using System.Text.Json;

namespace SweetPotatoManager.Services;

/// <summary>某个 Mod（或全局）从语言文件提取的键值表：简体中文优先，繁体补充，英文兜底。</summary>
public sealed class ConfigLanguagePack
{
    private readonly Dictionary<string, string> _zh = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _en = new(StringComparer.Ordinal);

    public int Count => _zh.Count + _en.Count;

    public void AddZh(string key, string value, bool overwrite)
    {
        if (string.IsNullOrEmpty(key) || string.IsNullOrWhiteSpace(value)) return;
        value = Normalize(value);
        if (value.Length == 0 || value.Length > 400) return;
        if (overwrite || !_zh.ContainsKey(key)) _zh[key] = value;
    }

    public void AddEn(string key, string value, bool overwrite)
    {
        if (string.IsNullOrEmpty(key) || string.IsNullOrWhiteSpace(value)) return;
        value = Normalize(value);
        if (value.Length == 0 || value.Length > 400) return;
        if (overwrite || !_en.ContainsKey(key)) _en[key] = value;
    }

    public void MergeFrom(ConfigLanguagePack other)
    {
        foreach (var pair in other._zh) if (!_zh.ContainsKey(pair.Key)) _zh[pair.Key] = pair.Value;
        foreach (var pair in other._en) if (!_en.ContainsKey(pair.Key)) _en[pair.Key] = pair.Value;
    }

    private static string Normalize(string value) => ConfigFormatting.CleanDescription(value);

    public bool TryLookup(string key, out string value, out string source)
    {
        if (_zh.TryGetValue(key, out var zh))
        {
            value = zh;
            source = "zh_cn";
            return true;
        }
        if (_en.TryGetValue(key, out var en))
        {
            value = en;
            source = "en_us";
            return true;
        }
        value = "";
        source = "";
        return false;
    }

    public bool TryLookupChinese(string key, out string value)
    {
        if (_zh.TryGetValue(key, out var zh))
        {
            value = zh;
            return true;
        }
        value = "";
        return false;
    }
}

public sealed class ConfigLanguageCatalog
{
    private readonly Dictionary<string, ConfigLanguagePack> _owners = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>资源包提供的显式翻译，优先于 Mod 内置语言文件。</summary>
    public ConfigLanguagePack Overrides { get; } = new();
    public ConfigLanguagePack Global { get; } = new();

    public void SetOwnerPack(string ownerId, ConfigLanguagePack pack) => _owners[ownerId] = pack;

    public ConfigLanguagePack? GetOwnerPack(string ownerId) =>
        _owners.TryGetValue(ownerId, out var pack) ? pack : null;

    public bool TryLookup(ConfigOwnerInfo owner, string key, out string value, out string source)
    {
        if (Overrides.TryLookup(key, out value, out source)) return true;
        if (_owners.TryGetValue(owner.Id, out var pack) && pack.TryLookup(key, out value, out source)) return true;
        if (Global.TryLookup(key, out value, out source)) return true;
        value = "";
        source = "";
        return false;
    }
}

/// <summary>语言文件读取：JSON（.json）与旧式 key=value（.lang）。失败只返回已解析部分，不抛异常。</summary>
public static class ConfigLanguageFiles
{
    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
        MaxDepth = 16,
    };

    /// <summary>
    /// 只保留与配置界面可能相关的语言键（配置/选项/设置/Mod 名称，以及 options.txt 的原版键），
    /// 避免把 17MB+ 的物品/任务翻译全部装进内存。所有字段名候选模板都落在这个范围内。
    /// </summary>
    public static bool IsConfigRelevantKey(string key) =>
        key.StartsWith("options.", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("soundCategory.", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("key.", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("modmenu.nameTranslation.", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("fml.menu.mods.info.", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("config", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("option", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("setting", StringComparison.OrdinalIgnoreCase);

    /// <summary>读取 JSON 语言字典到包。language 取 zh_cn / zh_tw / en_us。</summary>
    public static int ReadJson(Stream stream, ConfigLanguagePack pack, string language, Func<string, bool>? keyFilter = null)
    {
        try
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, true, 16384, leaveOpen: true);
            var text = reader.ReadToEnd();
            return ReadJsonText(text, pack, language, keyFilter);
        }
        catch
        {
            return 0;
        }
    }

    public static int ReadJsonFile(string path, ConfigLanguagePack pack, string language, Func<string, bool>? keyFilter = null)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return ReadJson(stream, pack, language, keyFilter);
        }
        catch
        {
            return 0;
        }
    }

    public static int ReadJsonText(string text, ConfigLanguagePack pack, string language, Func<string, bool>? keyFilter = null)
    {
        var added = 0;
        try
        {
            using var document = JsonDocument.Parse(text, JsonOptions);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return 0;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (keyFilter != null && !keyFilter(property.Name)) continue;
                if (property.Value.ValueKind != JsonValueKind.String) continue;
                var value = property.Value.GetString();
                if (string.IsNullOrWhiteSpace(value)) continue;
                switch (language)
                {
                    case "zh_cn":
                        pack.AddZh(property.Name, value, true);
                        break;
                    case "zh_tw":
                        pack.AddZh(property.Name, value, false);
                        break;
                    case "en_us":
                        pack.AddEn(property.Name, value, true);
                        break;
                    default:
                        continue;
                }
                added++;
            }
        }
        catch
        {
            // 损坏的语言文件安全跳过。
        }
        return added;
    }

    public static int ReadLang(Stream stream, ConfigLanguagePack pack, string language, Func<string, bool>? keyFilter = null)
    {
        var added = 0;
        try
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, true, 16384, leaveOpen: true);
            while (reader.ReadLine() is { } line)
            {
                var text = line.Trim();
                if (text.Length == 0 || text.StartsWith('#')) continue;
                var equals = text.IndexOf('=');
                if (equals <= 0) continue;
                var key = text[..equals].Trim();
                if (keyFilter != null && !keyFilter(key)) continue;
                var value = text[(equals + 1)..].Trim();
                if (value.Length == 0) continue;
                switch (language)
                {
                    case "zh_cn": pack.AddZh(key, value, true); break;
                    case "zh_tw": pack.AddZh(key, value, false); break;
                    case "en_us": pack.AddEn(key, value, true); break;
                    default: continue;
                }
                added++;
            }
        }
        catch
        {
            // 忽略损坏的 .lang。
        }
        return added;
    }
}

/// <summary>
/// 字段中文名解析：只从可信的语言键模板查表，找不到就回退到原始键与注释，不做模糊匹配。
/// </summary>
public static class ConfigLanguageResolver
{
    public static void Apply(ConfigDocument doc, ConfigOwnerInfo owner, ConfigLanguageCatalog catalog)
    {
        foreach (var field in doc.Fields)
        {
            var candidates = field.LangPath.Length > 0 && !field.Key.StartsWith('[')
                ? LabelCandidates(doc.Format, owner, field.LangPath)
                : [];
            if (candidates.Count > 0)
            {
                foreach (var candidate in candidates)
                {
                    if (!catalog.TryLookup(owner, candidate, out var label, out var source)) continue;
                    var clean = ConfigFormatting.CleanDescription(label);
                    if (!IsUsefulLabel(clean, candidate, field)) continue;
                    field.DisplayName = clean;
                    field.DisplayNameSource = source;
                    break;
                }
                foreach (var candidate in candidates)
                {
                    if (TryTooltip(catalog, owner, candidate, out var hint))
                    {
                        field.Description = hint;
                        break;
                    }
                }
            }
            if (string.IsNullOrWhiteSpace(field.Description) && !string.IsNullOrWhiteSpace(field.Comment))
                field.Description = ConfigFormatting.CleanDescription(field.Comment);
        }

        foreach (var group in doc.Groups)
        {
            if (string.IsNullOrEmpty(group.LangPath)) continue;
            foreach (var candidate in GroupCandidates(owner, group.LangPath))
            {
                if (!catalog.TryLookup(owner, candidate, out var label, out _)) continue;
                var clean = ConfigFormatting.CleanDescription(label);
                if (clean.Length > 0 && clean.Length <= 160 &&
                    !string.Equals(clean, candidate, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(clean, group.LangPath, StringComparison.OrdinalIgnoreCase))
                {
                    group.DisplayName = clean;
                    break;
                }
            }
        }
    }

    private static bool IsUsefulLabel(string label, string candidate, ConfigField field)
    {
        if (label.Length == 0 || label.Length > 220) return false;
        if (string.Equals(label, candidate, StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(label, field.LangPath, StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(label, field.Key, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private static bool TryTooltip(ConfigLanguageCatalog catalog, ConfigOwnerInfo owner, string candidate, out string hint)
    {
        foreach (var suffix in new[] { ".tooltip", ".@Tooltip", ".description", ".comment", ".desc" })
        {
            if (catalog.TryLookup(owner, candidate + suffix, out var value, out _))
            {
                hint = ConfigFormatting.CleanDescription(value);
                if (hint.Length > 0) return true;
            }
        }
        hint = "";
        return false;
    }

    /// <summary>字段名的候选语言键（按可靠性排序），不会模糊匹配。</summary>
    public static List<string> LabelCandidates(ConfigFileFormat format, ConfigOwnerInfo owner, string langPath)
    {
        var result = new List<string>();
        void Add(string? key)
        {
            if (!string.IsNullOrWhiteSpace(key) && !result.Contains(key, StringComparer.Ordinal)) result.Add(key);
        }

        var path = langPath;
        var dot = path.LastIndexOf('.');
        var leaf = dot >= 0 ? path[(dot + 1)..] : path;

        if (format == ConfigFileFormat.Options)
        {
            Add("options." + path);
            if (path.StartsWith("soundCategory_", StringComparison.Ordinal))
                Add("soundCategory." + path["soundCategory_".Length..]);
            if (path.StartsWith("key_", StringComparison.Ordinal))
            {
                Add("key." + path[4..]);
                Add("options.key_" + path[4..]);
            }
            if (path.StartsWith("modelPart_", StringComparison.Ordinal))
                Add("options.modelPart." + path["modelPart_".Length..]);
            Add(path);
            return result;
        }

        if (owner.IsMod && !string.IsNullOrEmpty(owner.ModId))
        {
            var id = owner.ModId!;
            Add($"{id}.configuration.{path}");
            Add($"{id}.config.{path}");
            Add($"{id}.config.option.{path}");
            Add($"config.{id}.{path}");
            Add($"text.autoconfig.{id}.option.{path}");
            Add($"{id}.option.{path}");
            Add($"{id}.options.{path}");
            Add($"midnightconfig.{id}.{path}");
            Add($"{id}.{path}");
            if (!string.Equals(leaf, path, StringComparison.Ordinal))
            {
                Add($"{id}.configuration.{leaf}");
                Add($"{id}.config.{leaf}");
                Add($"{id}.config.option.{leaf}");
                Add($"text.autoconfig.{id}.option.{leaf}");
                Add($"{id}.option.{leaf}");
                Add($"{id}.options.{leaf}");
                Add($"midnightconfig.{id}.{leaf}");
            }
        }
        Add(path);
        return result;
    }

    public static List<string> GroupCandidates(ConfigOwnerInfo owner, string groupPath)
    {
        var result = new List<string>();
        if (owner.IsMod && !string.IsNullOrEmpty(owner.ModId))
        {
            var id = owner.ModId!;
            result.Add($"{id}.configuration.{groupPath}");
            result.Add($"{id}.config.{groupPath}");
            result.Add($"config.{id}.{groupPath}");
            result.Add($"text.autoconfig.{id}.category.{groupPath}");
            result.Add($"text.autoconfig.{id}.option.{groupPath}");
            result.Add($"{id}.option.{groupPath}");
            result.Add($"midnightconfig.{id}.{groupPath}");
        }
        result.Add(groupPath);
        return result;
    }
}
