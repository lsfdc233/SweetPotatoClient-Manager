using System.Globalization;
using System.Text;

namespace SweetPotatoManager.Services;

/// <summary>配置文件使用的解析/呈现方式。</summary>
public enum ConfigFileFormat
{
    /// <summary>options.txt 等 Minecraft 冒号分隔的游戏选项。</summary>
    Options,
    /// <summary>TOML 1.0 子集（保留原始文本，只替换被修改字面量）。</summary>
    Toml,
    /// <summary>JSON5（兼容 JSON/JSONC：注释、尾随逗号、无引号键、单引号字符串）。</summary>
    Json5,
    /// <summary>.properties / .cfg / .conf / .ini 的行式键值对。</summary>
    KeyValue,
    /// <summary>仅只读预览的文本格式（YAML、普通文本等）。</summary>
    ReadOnly,
}

public enum ConfigValueKind
{
    String,
    Integer,
    Float,
    Boolean,
    Null,
    Complex,
}

public static class ConfigOwnerIds
{
    public const string Minecraft = "minecraft";
}

/// <summary>配置归属：Minecraft 或某个 Mod。</summary>
public sealed class ConfigOwnerInfo
{
    public string Id { get; init; } = ConfigOwnerIds.Minecraft;
    public string Name { get; init; } = "Minecraft";
    public string SecondaryName { get; init; } = "";
    public bool IsMod { get; init; }
    public bool Enabled { get; init; } = true;
    public string? ModId { get; init; }
    public string? ModFileName { get; init; }
    public IReadOnlyList<string> ModIds { get; init; } = [];

    public string Caption => IsMod
        ? (string.IsNullOrWhiteSpace(SecondaryName) ? "Mod" : "Mod · " + SecondaryName) + (Enabled ? "" : " · 已禁用")
        : (string.IsNullOrWhiteSpace(SecondaryName) ? "Minecraft" : "Minecraft · " + SecondaryName);

    public string FilterLabel => IsMod
        ? Name + (string.IsNullOrWhiteSpace(ModId) || string.Equals(Name, ModId, StringComparison.OrdinalIgnoreCase) ? "" : " · " + ModId)
          + (Enabled ? "" : "（已禁用）")
        : "Minecraft（原版与未归属配置）";
}

/// <summary>扫描得到的一个配置文件条目；不持有解析结果。</summary>
public sealed class ConfigFileEntry
{
    public string FullPath { get; init; } = "";
    /// <summary>相对游戏/实例目录，例如 config\appleskin-client.toml 或 options.txt。</summary>
    public string RelativePath { get; init; } = "";
    public string FileName { get; init; } = "";
    /// <summary>文件名所在的配置子目录（空表示 config 顶层或实例根）。</summary>
    public string FolderLabel { get; init; } = "";
    public ConfigFileFormat Format { get; init; }
    public string FormatLabel { get; init; } = "";
    public string OwnerId { get; init; } = ConfigOwnerIds.Minecraft;
    public string OwnerName { get; init; } = "Minecraft";
    public bool IsModOwner { get; init; }
    public long Size { get; init; }
    /// <summary>已知的只读原因（文件过大、格式仅支持预览等）；解析期原因由文档给出。</summary>
    public string? ReadOnlyReason { get; init; }
    public bool IsEditableFormat => Format is ConfigFileFormat.Options or ConfigFileFormat.Toml or ConfigFileFormat.Json5 or ConfigFileFormat.KeyValue;

    public override string ToString() => RelativePath;
}

public sealed class ConfigGroup
{
    public string Key { get; init; } = "";
    /// <summary>可见的分组路径（TOML section / AOT 序号，如 servers[0]；JSON 层级如 kitchen.millstone）。</summary>
    public string Path { get; init; } = "";
    /// <summary>不带数组序号的路径，用于查语言文件。</summary>
    public string LangPath { get; init; } = "";
    public string? DisplayName { get; set; }
    public List<ConfigField> Fields { get; } = [];

    public string Title => string.IsNullOrEmpty(Path)
        ? "根级别"
        : string.IsNullOrWhiteSpace(DisplayName) ? Path : DisplayName!;
    public bool HasTranslatedTitle => !string.IsNullOrEmpty(Path) && !string.IsNullOrWhiteSpace(DisplayName);
}

/// <summary>一个可搜索/可编辑的配置字段（叶子值）。</summary>
public sealed class ConfigField
{
    public int Index { get; init; }
    public string GroupKey { get; init; } = "";
    public string GroupPath { get; init; } = "";
    public string GroupLangPath { get; init; } = "";
    public string Key { get; init; } = "";
    /// <summary>带层级的完整路径（TOML: section.key；JSON: a.b[0].c）。</summary>
    public string FullPath { get; init; } = "";
    /// <summary>不带数组序号的完整路径，用于匹配语言文件；空字符串表示不参与翻译。</summary>
    public string LangPath { get; init; } = "";
    public ConfigValueKind Kind { get; init; }
    /// <summary>原文中的值字面量（不含前后空白与行尾注释）。</summary>
    public string RawLiteral { get; init; } = "";
    /// <summary>解码后的当前值：字符串为原文，数值为规范化的文本，用于控件与比较。</summary>
    public string Value { get; init; } = "";
    public int ValueStart { get; init; }
    public int ValueEnd { get; init; }
    public char Quote { get; init; }
    public bool IsMultiline { get; init; }
    public bool IsSpecialNumber { get; init; }
    public bool IsReadOnly { get; init; }
    public string? ReadOnlyReason { get; init; }
    /// <summary>注释/描述（TOML 前置注释、JSON5 注释）。</summary>
    public string? Comment { get; set; }

    public string? DisplayName { get; set; }
    public string? DisplayNameSource { get; set; }
    public string? Description { get; set; }

    public bool Editable => !IsReadOnly && Kind is ConfigValueKind.String or ConfigValueKind.Integer or ConfigValueKind.Float or ConfigValueKind.Boolean;
    public bool IsNumeric => Kind is ConfigValueKind.Integer or ConfigValueKind.Float;
    public bool IsInteger => Kind == ConfigValueKind.Integer;
    public string Title => string.IsNullOrWhiteSpace(DisplayName) ? Key : DisplayName!;
}

public sealed class ConfigSearchHit
{
    public ConfigFileEntry Entry { get; init; } = new();
    public ConfigField? Field { get; init; }
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public int Score { get; init; }
}

/// <summary>解析 + 语言解析后的完整文档。</summary>
public sealed class ConfigDocument
{
    public ConfigFileEntry Entry { get; init; } = new();
    public ConfigFileFormat Format { get; init; }
    public string Text { get; init; } = "";
    public byte[] Preamble { get; init; } = [];
    public Encoding Encoding { get; init; } = new UTF8Encoding(false);
    /// <summary>读取时的原始文件字节 SHA-256，用于覆盖前冲突检测。</summary>
    public byte[] OriginalHash { get; init; } = [];
    public string HashHex => Convert.ToHexString(OriginalHash);
    public List<ConfigGroup> Groups { get; } = [];
    public List<ConfigField> Fields { get; } = [];
    public List<string> Warnings { get; } = [];
    public string? ReadOnlyReason { get; set; }
    public bool ParseFailed { get; set; }
    /// <summary>解析失败、无字段或只读格式时用原始文本预览代替分组控件。</summary>
    public bool NeedsRawPreview => ParseFailed || Fields.Count == 0;
    public int EditableFieldCount => Fields.Count(f => f.Editable);
    public int TranslatedFieldCount => Fields.Count(f => !string.IsNullOrWhiteSpace(f.DisplayName));
    public bool IsEditable => EditableFieldCount > 0 && ReadOnlyReason == null;

    public ConfigGroup GetOrAddGroup(string key, string path, string langPath)
    {
        foreach (var group in Groups)
        {
            if (string.Equals(group.Key, key, StringComparison.Ordinal)) return group;
        }
        var created = new ConfigGroup { Key = key, Path = path, LangPath = langPath };
        Groups.Add(created);
        return created;
    }

    public ConfigField AddField(ConfigGroup group, string key, string fullPath, string langPath, ConfigValueKind kind,
        string rawLiteral, string value, int valueStart, int valueEnd, char quote = '\0', bool multiline = false,
        bool specialNumber = false, bool readOnly = false, string? readOnlyReason = null, string? comment = null)
    {
        var field = new ConfigField
        {
            Index = Fields.Count,
            GroupKey = group.Key,
            GroupPath = group.Path,
            GroupLangPath = group.LangPath,
            Key = key,
            FullPath = fullPath,
            LangPath = langPath,
            Kind = kind,
            RawLiteral = rawLiteral,
            Value = value,
            ValueStart = valueStart,
            ValueEnd = valueEnd,
            Quote = quote,
            IsMultiline = multiline,
            IsSpecialNumber = specialNumber,
            IsReadOnly = readOnly,
            ReadOnlyReason = readOnlyReason,
            Comment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim(),
        };
        Fields.Add(field);
        group.Fields.Add(field);
        return field;
    }

}

public sealed class ConfigEdit
{
    public ConfigField Field { get; init; } = new();
    public string NewLiteral { get; init; } = "";
    public string Input { get; init; } = "";
}

public sealed class ConfigSaveResult
{
    public bool Success { get; init; }
    public bool NoChanges { get; init; }
    public string Message { get; init; } = "";
    public string? BackupPath { get; init; }
}

public static class ConfigLimits
{
    public const int MaxFieldsPerFile = 1500;
    public const int MaxJsonDepthForFields = 20;
    public const int MaxScanDepth = 6;
    public const int MaxConfigFiles = 4000;
    public const int MaxModJars = 1500;
    public const long MaxLoadBytes = 1_500_000;
    public const long MaxLangEntryBytes = 6_000_000;
    public const int MaxSearchHits = 250;
    public const int MaxDescriptionChars = 600;
}

public static class ConfigFormatting
{
    public static string FormatFloat(double value)
    {
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        return !text.Contains('.') && !text.Contains('E') && !text.Contains('e') ? text + ".0" : text;
    }

    public static string FormatSize(long bytes) => bytes >= 1024 * 1024
        ? (bytes / 1024.0 / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB"
        : bytes >= 1024
            ? (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB"
            : bytes + " B";

    public static string CleanDescription(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var builder = new StringBuilder(Math.Min(text.Length, ConfigLimits.MaxDescriptionChars + 16));
        var pendingSpace = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch) || ch == '\0')
            {
                pendingSpace = builder.Length > 0;
                continue;
            }
            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }
            builder.Append(ch);
            if (builder.Length >= ConfigLimits.MaxDescriptionChars) break;
        }
        var result = builder.ToString().Trim();
        return result.Length >= ConfigLimits.MaxDescriptionChars ? result + "…" : result;
    }

    public static string Truncate(string text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        return text.Length <= max ? text : text[..max] + "…";
    }
}

/// <summary>配置文本解析时抛出的语法错误；只由解析器内部使用。</summary>
public sealed class ConfigSyntaxException : Exception
{
    public ConfigSyntaxException(string message) : base(message) { }
}
