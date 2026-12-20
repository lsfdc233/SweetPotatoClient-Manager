using System.Text.Json.Serialization;
using SweetPotatoManager.Services.Updates;

namespace SweetPotatoManager.Services.Modpacks;

/// <summary>
/// 整合包导入的统一清单。Modrinth .mrpack 与 CurseForge ZIP 都规范化为同一个结构：
/// 每个可安装条目都带目标相对路径、来源平台、精确版本/文件标识、哈希、大小、环境与必选性。
/// 管理器自己的归属与选择策略另存于 ModpackState / UpdatePlan，不改写上游格式。
/// </summary>
public sealed class ModpackManifest
{
    public string Format { get; set; } = "";
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string? Summary { get; set; }
    public string? Author { get; set; }
    public string SourceFile { get; set; } = "";
    public string SourceSha256 { get; set; } = "";
    public string SourceRevision { get; set; } = "";
    public string Minecraft { get; set; } = "";
    public Dictionary<string, string> Loaders { get; set; } = new();
    public List<ModpackFile> Files { get; set; } = [];
    public List<ModpackPending> Pending { get; set; } = [];
    public List<ModpackSkip> Skipped { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    public int IgnoredServerOverrides { get; set; }
    public DateTimeOffset ImportedAt { get; set; }

    [JsonIgnore] public bool IsModrinth => string.Equals(Format, "modrinth", StringComparison.OrdinalIgnoreCase);
    [JsonIgnore] public string FormatLabel => IsModrinth ? "Modrinth .mrpack" : "CurseForge ZIP";
    [JsonIgnore] public string LoaderSummary => Loaders.Count == 0
        ? "未声明加载器"
        : string.Join(" · ", Loaders.Select(x => $"{x.Key} {x.Value}".Trim()));
}

/// <summary>统一清单中的一个可安装目标。</summary>
public sealed class ModpackFile
{
    public string Path { get; set; } = "";
    /// <summary>modrinth / curseforge / archive（整合包覆盖层）</summary>
    public string Platform { get; set; } = "";
    /// <summary>modrinth / curseforge / overrides / client-overrides</summary>
    public string Origin { get; set; } = "";
    public string? ProjectId { get; set; }
    public string? FileId { get; set; }
    public string? VersionId { get; set; }
    public string? Version { get; set; }
    public string? DisplayName { get; set; }
    public string? FileName { get; set; }
    public List<string> Downloads { get; set; } = [];
    public string? Sha1 { get; set; }
    public string? Sha512 { get; set; }
    public string? Sha256 { get; set; }
    public long? Size { get; set; }
    /// <summary>required / optional / unsupported（客户端侧，决定是否默认导入）</summary>
    public string ClientEnv { get; set; } = "required";
    public string ServerEnv { get; set; } = "required";
    public bool Required { get; set; } = true;
    /// <summary>CurseForge 未给出直链（作者限制分发）时需要从官方页面手动获取并校验。</summary>
    public bool ManualOnly { get; set; }
    public string? SourcePage { get; set; }

    [JsonIgnore] public bool Optional => ClientEnv == "optional" || !Required;
    [JsonIgnore] public bool FromArchive => Platform == "archive";
    [JsonIgnore] public string FileNameOrPath => string.IsNullOrEmpty(FileName) ? System.IO.Path.GetFileName(Path) : FileName!;
    [JsonIgnore] public string CacheKey => ModpackPaths.CacheKey(this);
}

/// <summary>CurseForge 清单中无法解析为可安装条目的引用（缺少接口信息、重名冲突等）。</summary>
public sealed class ModpackPending
{
    public string ProjectId { get; set; } = "";
    public string FileId { get; set; } = "";
    public bool Required { get; set; } = true;
    public string? FileName { get; set; }
    public string? Reason { get; set; }
    public string? SourcePage { get; set; }
    [JsonIgnore] public string Label => $"{ProjectId}/{FileId}" + (string.IsNullOrEmpty(FileName) ? "" : $" · {FileName}");
}

/// <summary>解析阶段按策略跳过的条目（受保护路径、客户端不支持等）。</summary>
public sealed class ModpackSkip
{
    public string Path { get; set; } = "";
    public string Reason { get; set; } = "";
}

/// <summary>管理器记录的整合包归属：路径、内容、来源与最近应用。</summary>
public sealed class ModpackState
{
    public int Version { get; set; } = 1;
    public Dictionary<string, ModpackOwnedFile> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? LastManifestId { get; set; }
    public string? LastName { get; set; }
    public DateTimeOffset? LastApplied { get; set; }
}

public sealed class ModpackOwnedFile
{
    public string Path { get; set; } = "";
    public string Blob { get; set; } = "";
    public long Size { get; set; }
    public string? Sha256 { get; set; }
    public string ManifestId { get; set; } = "";
    public string Platform { get; set; } = "";
    public string? ProjectId { get; set; }
    public string? FileId { get; set; }
    public string? Version { get; set; }
    public DateTimeOffset Time { get; set; }

    public Artifact ToArtifact() => new(Blob, Path, "", Size, ProjectId, null, null, Sha256, Version);
}

/// <summary>
/// 归属记录的预写日志：先写入待提交状态，UpdateStore 提交成功后提升为正式归属；
/// 进程在两步之间退出时，下次读取按事务修订与文件内容核对后补全。
/// </summary>
public sealed class ModpackPendingState
{
    public string BaselineRevision { get; set; } = "";
    public ModpackState State { get; set; } = new();
    public Dictionary<string, string?> Expected { get; set; } = new();
}

/// <summary>差异预览中的一行，复用 UpdateItem 的选择/确认模型并附带整合包来源信息。</summary>
public sealed class ModpackRow
{
    public required UpdateItem Item { get; init; }
    public ModpackFile? Entry { get; init; }
    public string ActionLabel { get; init; } = "";
    public bool Optional { get; init; }
    public bool Conflict { get; init; }
    public bool Cached { get; init; }
    public string SourceLabel { get; init; } = "";
    public string VersionLabel { get; init; } = "";
    public string HashLabel { get; init; } = "";
    public string? OfficialUrl { get; init; }
}

public sealed record ModpackMatch(string Path, ModpackFile Entry, bool ReusedLocal);

public sealed class ModpackPlan
{
    public ModpackManifest Manifest { get; init; } = null!;
    public UpdatePlan Plan { get; init; } = null!;
    public string BaselineRevision { get; init; } = "";
    public List<ModpackRow> Rows { get; } = [];
    public List<ModpackMatch> Matched { get; } = [];
    public List<string> Issues { get; } = [];

    public ModpackRow? Row(UpdateItem item) => Rows.FirstOrDefault(x => ReferenceEquals(x.Item, item));
}
