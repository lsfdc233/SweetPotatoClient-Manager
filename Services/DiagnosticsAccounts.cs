using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SweetPotatoManager.Services.Diagnostics;

/// <summary>启动账号模式（与 account.json 的 mode 字符串保持一致）。</summary>
public static class LaunchAccountModes
{
    public const string Offline = "offline";
    public const string Microsoft = "microsoft";
    public const string ThirdParty = "thirdparty";
}

public static class LaunchAccountRules
{
    public static string NormalizeMode(string? mode) => (mode ?? "").Trim().ToLowerInvariant() switch
    {
        "microsoft" => LaunchAccountModes.Microsoft,
        "thirdparty" => LaunchAccountModes.ThirdParty,
        _ => LaunchAccountModes.Offline,
    };

    /// <summary>规范化 UUID 为 32 位小写十六进制（Minecraft 启动参数不带连字符）；无效返回空字符串。</summary>
    public static string NormalizeUuid(string? value)
    {
        var text = (value ?? "").Replace("-", "").Trim().ToLowerInvariant();
        return text.Length == 32 && text.All(Uri.IsHexDigit) ? text : "";
    }

    /// <summary>规范化第三方验证服务器地址为 Yggdrasil API 根（去掉末尾 / 与 /authserver）。</summary>
    public static string NormalizeServer(string? value)
    {
        var text = (value ?? "").Trim().TrimEnd('/');
        if (text.EndsWith("/authserver", StringComparison.OrdinalIgnoreCase))
            text = text[..^"/authserver".Length].TrimEnd('/');
        return text;
    }
}

/// <summary>
/// 启动计划使用的账号快照。与界面/网络层解耦，便于预检测试直接构造；
/// 真实数据由 <see cref="Services.PlayerAccountService"/> 在启动前准备并刷新。
/// </summary>
public sealed record LaunchAccount
{
    public string Mode { get; init; } = LaunchAccountModes.Offline;
    public string Name { get; init; } = "";
    public string Uuid { get; init; } = "";
    public string AccessToken { get; init; } = "";
    public string ClientToken { get; init; } = "";
    public string Server { get; init; } = "";

    [JsonIgnore] public string NormalizedMode => LaunchAccountRules.NormalizeMode(Mode);
    [JsonIgnore] public bool IsOffline => NormalizedMode == LaunchAccountModes.Offline;
    [JsonIgnore] public bool IsMicrosoft => NormalizedMode == LaunchAccountModes.Microsoft;
    [JsonIgnore] public bool IsThirdParty => NormalizedMode == LaunchAccountModes.ThirdParty;

    public static LaunchAccount Offline(string name) => new()
    {
        Mode = LaunchAccountModes.Offline,
        Name = name ?? "",
    };
}

/// <summary>启动账号 / authlib-injector 相关的稳定诊断分类。</summary>
public static class LaunchAuthIssueKinds
{
    public const string AccountUuidInvalid = "account-uuid-invalid";
    public const string AccountAccessTokenMissing = "account-access-token-missing";
    public const string AccountServerMissing = "account-server-missing";
    public const string AuthlibConfigInvalid = "authlib-config-invalid";
    public const string AuthlibJarMissing = "authlib-jar-missing";
    public const string AuthlibJarInvalid = "authlib-jar-invalid";
    public const string AuthlibJarHashMismatch = "authlib-jar-hash-mismatch";
    public const string AuthlibJarUnreadable = "authlib-jar-unreadable";
    public const string AuthlibJarDownloadFailed = "authlib-jar-download-failed";
    public const string AuthlibMetadataMissing = "authlib-metadata-missing";
    public const string AuthlibMetadataInvalid = "authlib-metadata-invalid";
}

/// <summary>
/// 第三方账号启动前准备好的 authlib-injector 资源。
/// 任一准备错误都会成为阻断性诊断，不会伪造 agent 参数或吞掉错误。
/// </summary>
public sealed record LaunchAuthlibAssets
{
    public string Server { get; init; } = "";
    public string JarPath { get; init; } = "";
    public string ExpectedSha256 { get; init; } = "";
    public string ActualSha256 { get; init; } = "";
    public string Version { get; init; } = "";
    public bool Downloaded { get; init; }
    public string PrefetchedBase64 { get; init; } = "";
    public string? JarErrorKind { get; init; }
    public string? JarErrorMessage { get; init; }
    public string? JarErrorPath { get; init; }
    public string? MetadataErrorKind { get; init; }
    public string? MetadataErrorMessage { get; init; }
}

/// <summary>authlib-injector 的 Yggdrasil 预取元数据：验证服务器根响应原文的 base64。</summary>
public static class YggdrasilPrefetch
{
    public static string Encode(string metadataJson) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(metadataJson ?? ""));

    /// <summary>
    /// 校验 base64 解码后是 JSON 对象且至少包含 Yggdrasil 元数据字段（meta 对象或 skinDomains 数组），
    /// 避免把错误页面/空对象当作预取元数据注入。
    /// </summary>
    public static bool IsValid(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64)) return false;
        try
        {
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(base64.Trim()));
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            var hasMeta = document.RootElement.TryGetProperty("meta", out var meta) &&
                          meta.ValueKind == JsonValueKind.Object;
            var hasSkinDomains = document.RootElement.TryGetProperty("skinDomains", out var domains) &&
                                 domains.ValueKind == JsonValueKind.Array;
            return hasMeta || hasSkinDomains;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return false;
        }
    }
}
