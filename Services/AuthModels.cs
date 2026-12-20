using System.Net;

namespace SweetPotatoManager.Services;

/// <summary>认证流程中可直接展示给用户的错误。</summary>
public sealed class AuthException : Exception
{
    public string Code { get; }

    public AuthException(string code, string message, Exception? inner = null) : base(message, inner)
    {
        Code = code;
    }
}

/// <summary>Microsoft 服务返回了非成功 HTTP 状态码（401 用于触发刷新令牌后重试）。</summary>
public sealed class AuthHttpException : Exception
{
    public HttpStatusCode StatusCode { get; }

    public AuthHttpException(HttpStatusCode statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }
}

/// <summary>OAuth 2.0 令牌响应（授权码、设备码、刷新令牌共用）。</summary>
public sealed class OAuthToken
{
    public string AccessToken { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public string TokenType { get; set; } = "";
    public int? ExpiresIn { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public string? IdToken { get; set; }
    public string Scope { get; set; } = "";
    public string? Error { get; set; }
    public string? ErrorDescription { get; set; }
    public bool IsError => !string.IsNullOrEmpty(Error);
}

/// <summary>Microsoft 设备代码授权响应（RFC 8628）。</summary>
public sealed class MicrosoftDeviceCode
{
    public string DeviceCode { get; init; } = "";
    public string UserCode { get; init; } = "";
    public string VerificationUri { get; init; } = "";
    public string? VerificationUriComplete { get; init; }
    public int ExpiresIn { get; init; } = 900;
    public int Interval { get; init; } = 5;
    public string? Message { get; init; }

    /// <summary>验证页面地址：优先使用带自动填充代码的完整地址。</summary>
    public string VerificationUrl => string.IsNullOrWhiteSpace(VerificationUriComplete) ? VerificationUri : VerificationUriComplete!;
}

/// <summary>Minecraft 档案中的皮肤项。</summary>
public sealed class MinecraftSkinInfo
{
    public string Id { get; set; } = "";
    public string State { get; set; } = "";
    public string Url { get; set; } = "";
    public string Variant { get; set; } = "classic";

    public bool IsActive => string.Equals(State, "ACTIVE", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Minecraft 档案中的披风项。</summary>
public sealed class MinecraftCapeInfo
{
    public string Id { get; set; } = "";
    public string State { get; set; } = "";
    public string Url { get; set; } = "";
    public string Alias { get; set; } = "";

    public bool IsActive => string.Equals(State, "ACTIVE", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Minecraft Services 档案及第三方 sessionserver 贴图统一表示。</summary>
public sealed class MinecraftProfileInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<MinecraftSkinInfo> Skins { get; set; } = [];
    public List<MinecraftCapeInfo> Capes { get; set; } = [];

    /// <summary>仅 state=ACTIVE 的皮肤才视为当前皮肤（与 PCL-CE 一致）。</summary>
    public MinecraftSkinInfo? ActiveSkin =>
        Skins.FirstOrDefault(skin => skin.IsActive && !string.IsNullOrWhiteSpace(skin.Url));

    /// <summary>仅 state=ACTIVE 的披风才视为当前披风；全部 INACTIVE 表示未使用披风。</summary>
    public MinecraftCapeInfo? ActiveCape =>
        Capes.FirstOrDefault(cape => cape.IsActive && !string.IsNullOrWhiteSpace(cape.Url));
}

/// <summary>Microsoft 完整登录链（OAuth → Xbox Live → XSTS → Minecraft Services）的结果。</summary>
public sealed class MinecraftLoginResult
{
    public string Name { get; init; } = "";
    public string Uuid { get; init; } = "";
    public string AccessToken { get; init; } = "";
    public string RefreshToken { get; init; } = "";
    public string TokenType { get; init; } = "Bearer";
    public DateTimeOffset? ExpiresAt { get; init; }
    public MinecraftProfileInfo? Profile { get; init; }
}

/// <summary>第三方 Yggdrasil（Authlib-Injector）登录或刷新后的账户信息。</summary>
public sealed class ThirdPartyAccountInfo
{
    public string Server { get; init; } = "";
    public string ServerName { get; init; } = "";
    public string Name { get; init; } = "";
    public string Uuid { get; init; } = "";
    public string AccessToken { get; init; } = "";
    public string ClientToken { get; init; } = "";
}
