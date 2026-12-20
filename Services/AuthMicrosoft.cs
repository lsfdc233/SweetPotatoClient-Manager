using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;

namespace SweetPotatoManager.Services;

/// <summary>
/// Microsoft 消费者账号 OAuth 2.0 登录：授权码 + PKCE 回环回调（RFC 6749 / RFC 7636 / RFC 8252）、
/// 设备代码（RFC 8628）、刷新令牌（RFC 6749 §6），以及 Xbox Live → XSTS → Minecraft Services 兑换链。
/// 逻辑参考 PCL-CE 的 MicrosoftProvider / XboxMinecraftTokenExchanger / LoopbackAuthorizationCodeReceiver。
/// </summary>
public static class MicrosoftAuthService
{
    public const string MicrosoftPasswordUrl = "https://account.live.com/password/Change";
    private static readonly string[] OAuthScopes = ["XboxLive.signin", "offline_access"];

    public static string ClientId => (Environment.GetEnvironmentVariable("MS_CLIENT_ID") ?? "").Trim();
    public static bool HasClientId => ClientId.Length > 0;

    private static string Authority => AuthEndpoints.MicrosoftLogin.TrimEnd('/') + "/";

    private static string RequireClientId()
    {
        var clientId = ClientId;
        if (clientId.Length == 0)
            throw new AuthException("missing_client_id",
                "未配置 Microsoft OAuth 客户端 ID。请设置环境变量 MS_CLIENT_ID（参考 PCL-CE）并重启管理器。");
        return clientId;
    }

    // ---------------- PKCE ----------------

    /// <summary>生成 RFC 7636 S256 校验码对：32 字节随机 verifier（43 字符）与其 BASE64URL(SHA256) challenge。</summary>
    public static (string Verifier, string Challenge) CreatePkce()
    {
        var verifier = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return (verifier, challenge);
    }

    public static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string CreateState() => Base64UrlEncode(RandomNumberGenerator.GetBytes(16));

    private static Uri BuildAuthorizeUri(string clientId, string redirectUri, string state, string challenge)
    {
        var values = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["response_type"] = "code",
            ["redirect_uri"] = redirectUri,
            ["response_mode"] = "query",
            ["scope"] = string.Join(' ', OAuthScopes),
            ["state"] = state,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["prompt"] = "select_account",
        };
        return new Uri(Authority + "authorize?" + string.Join("&",
            values.Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value))));
    }

    // ---------------- 浏览器回环授权码 + PKCE ----------------

    /// <summary>
    /// 打开系统浏览器完成授权，等待 127.0.0.1 回环回调（state 校验）后用 PKCE code_verifier 兑换令牌。
    /// </summary>
    public static async Task<OAuthToken> AuthorizeWithBrowserAsync(
        Func<Uri, Task>? openBrowser = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var clientId = RequireClientId();
        progress?.Report("正在准备 Microsoft 登录…");
        using var receiver = new LoopbackAuthorizationCodeReceiver("登录完成。可以关闭此页面并返回 Sweet Potato 管理器。");
        var (verifier, challenge) = CreatePkce();
        var state = CreateState();
        var authorizeUri = BuildAuthorizeUri(clientId, receiver.RedirectUri, state, challenge);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var callbackTask = receiver.ReceiveAsync(timeout.Token);
        try
        {
            progress?.Report("已打开系统浏览器，请在浏览器中完成 Microsoft 登录…");
            await (openBrowser ?? OpenSystemBrowserAsync)(authorizeUri).ConfigureAwait(false);
        }
        catch
        {
            timeout.Cancel();
            try { await callbackTask.ConfigureAwait(false); } catch { }
            throw;
        }

        OAuthCallback callback;
        try
        {
            callback = await callbackTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AuthException("timeout", "等待浏览器授权超时，请重新登录。");
        }

        var code = callback.GetCode(state);
        progress?.Report("已收到授权回调，正在完成 OAuth 兑换…");
        return await ExchangeAuthorizationCodeAsync(clientId, code, receiver.RedirectUri, verifier, ct)
            .ConfigureAwait(false);
    }

    private static Task OpenSystemBrowserAsync(Uri uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            return Task.CompletedTask;
        }
        catch (Exception ex)
        {
            throw new AuthException("browser_failed", "无法打开系统浏览器：" + ex.Message, ex);
        }
    }

    private static async Task<OAuthToken> ExchangeAuthorizationCodeAsync(string clientId, string code,
        string redirectUri, string verifier, CancellationToken ct)
    {
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["code_verifier"] = verifier,
        });
        var response = await AuthHttp.SendAsync(HttpMethod.Post, Authority + "token", form, null, ct)
            .ConfigureAwait(false);
        var token = ParseTokenResponse(response);
        if (token.IsError || !response.IsSuccess) throw CreateOAuthError("Microsoft 登录", token);
        ValidateToken(token, requireRefreshToken: true);
        return token;
    }

    // ---------------- 设备代码 ----------------

    public static async Task<MicrosoftDeviceCode> RequestDeviceCodeAsync(CancellationToken ct = default)
    {
        var clientId = RequireClientId();
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["scope"] = string.Join(' ', OAuthScopes),
        });
        var response = await AuthHttp.SendAsync(HttpMethod.Post, Authority + "devicecode", form, null, ct)
            .ConfigureAwait(false);
        MicrosoftDeviceCode result;
        try
        {
            using var document = JsonDocument.Parse(response.Body);
            var root = document.RootElement;
            var error = GetString(root, "error");
            if (!response.IsSuccess || !string.IsNullOrEmpty(error))
            {
                var description = GetString(root, "error_description") ?? AuthHttp.ExtractErrorMessage(response.Body);
                throw new AuthException(string.IsNullOrWhiteSpace(error) ? "devicecode_failed" : error!,
                    "获取 Microsoft 设备代码失败" + (string.IsNullOrWhiteSpace(description) ? "。" : "：" + description));
            }

            var deviceCode = GetString(root, "device_code") ?? "";
            var userCode = GetString(root, "user_code") ?? "";
            var verificationUri = GetString(root, "verification_uri") ?? GetString(root, "verification_url") ?? "";
            if (deviceCode.Length == 0 || userCode.Length == 0 || verificationUri.Length == 0)
                throw new AuthException("invalid_response", "Microsoft 设备授权响应缺少必须字段。");
            var expiresIn = GetInt(root, "expires_in") ?? 900;
            if (expiresIn <= 0) expiresIn = 900;
            var interval = GetInt(root, "interval") ?? 5;
            interval = Math.Clamp(interval, 1, 60);
            result = new MicrosoftDeviceCode
            {
                DeviceCode = deviceCode,
                UserCode = userCode,
                VerificationUri = verificationUri,
                VerificationUriComplete = GetString(root, "verification_uri_complete"),
                ExpiresIn = expiresIn,
                Interval = interval,
                Message = GetString(root, "message"),
            };
        }
        catch (JsonException ex)
        {
            throw new AuthException("invalid_response", "Microsoft 设备授权响应无法解析。", ex);
        }
        return result;
    }

    /// <summary>按 interval 轮询设备码令牌端点，处理 authorization_pending / slow_down / 过期与拒绝。</summary>
    public static async Task<OAuthToken> PollDeviceCodeAsync(MicrosoftDeviceCode code,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var clientId = RequireClientId();
        using var expiry = CancellationTokenSource.CreateLinkedTokenSource(ct);
        expiry.CancelAfter(TimeSpan.FromSeconds(Math.Max(30, code.ExpiresIn)));
        var delay = TimeSpan.FromSeconds(Math.Clamp(code.Interval, 1, 60));
        progress?.Report("等待在浏览器中完成授权…");
        while (true)
        {
            try
            {
                await Task.Delay(delay, expiry.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new AuthException("expired_token", "设备代码已过期，请重新开始登录。");
            }

            var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                ["device_code"] = code.DeviceCode,
            });
            AuthHttpResponse response;
            try
            {
                response = await AuthHttp.SendAsync(HttpMethod.Post, Authority + "token", form, null, expiry.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && expiry.IsCancellationRequested)
            {
                throw new AuthException("expired_token", "设备代码已过期，请重新开始登录。");
            }

            var token = ParseTokenResponse(response);
            if (!token.IsError && response.IsSuccess)
            {
                ValidateToken(token, requireRefreshToken: true);
                return token;
            }

            switch (token.Error)
            {
                case "authorization_pending":
                    progress?.Report("等待在浏览器中完成授权…");
                    continue;
                case "slow_down":
                    delay += TimeSpan.FromSeconds(5);
                    progress?.Report("Microsoft 要求降低轮询频率，继续等待授权…");
                    continue;
                case "expired_token":
                case "access_denied":
                case "authorization_declined":
                default:
                    throw CreateOAuthError("Microsoft 设备码登录", token);
            }
        }
    }

    // ---------------- 刷新令牌 ----------------

    /// <summary>用 refresh_token 静默换取新的 OAuth 令牌；服务器未轮换刷新令牌时沿用旧值。</summary>
    public static async Task<OAuthToken> RefreshOAuthAsync(string refreshToken, CancellationToken ct = default)
    {
        var clientId = RequireClientId();
        if (string.IsNullOrWhiteSpace(refreshToken))
            throw new AuthException("invalid_grant", "没有保存 Microsoft 刷新令牌，请重新登录。");
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["scope"] = string.Join(' ', OAuthScopes),
        });
        var response = await AuthHttp.SendAsync(HttpMethod.Post, Authority + "token", form, null, ct)
            .ConfigureAwait(false);
        var token = ParseTokenResponse(response);
        if (token.IsError || !response.IsSuccess) throw CreateOAuthError("刷新 Microsoft 登录", token);
        ValidateToken(token, requireRefreshToken: false);
        if (string.IsNullOrWhiteSpace(token.RefreshToken)) token.RefreshToken = refreshToken;
        return token;
    }

    // ---------------- OAuth 令牌响应解析 ----------------

    private static OAuthToken ParseTokenResponse(AuthHttpResponse response)
    {
        var token = new OAuthToken();
        if (string.IsNullOrWhiteSpace(response.Body))
        {
            if (!response.IsSuccess)
            {
                token.Error = "http_" + (int)response.StatusCode;
                token.ErrorDescription = "";
            }
            return token;
        }

        try
        {
            using var document = JsonDocument.Parse(response.Body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException("OAuth 响应不是 JSON 对象。");
            token.Error = GetString(root, "error");
            token.ErrorDescription = GetString(root, "error_description") ?? GetString(root, "errorMessage");
            token.AccessToken = GetString(root, "access_token") ?? "";
            token.RefreshToken = GetString(root, "refresh_token") ?? "";
            token.TokenType = GetString(root, "token_type") ?? GetString(root, "tokenType") ?? "";
            token.IdToken = GetString(root, "id_token");
            token.Scope = GetString(root, "scope") ?? "";
            token.ExpiresIn = GetInt(root, "expires_in");
            if (!response.IsSuccess && string.IsNullOrEmpty(token.Error))
            {
                token.Error = "http_" + (int)response.StatusCode;
                token.ErrorDescription = AuthHttp.ExtractErrorMessage(response.Body);
            }
        }
        catch (JsonException)
        {
            token.Error = response.IsSuccess ? "invalid_response" : "http_" + (int)response.StatusCode;
            token.ErrorDescription = AuthHttp.Truncate(response.Body, 200);
        }
        if (token.IsError && string.IsNullOrWhiteSpace(token.ErrorDescription) && !response.IsSuccess)
            token.ErrorDescription = AuthHttp.ExtractErrorMessage(response.Body);
        return token;
    }

    private static void ValidateToken(OAuthToken token, bool requireRefreshToken)
    {
        if (token.IsError) throw CreateOAuthError("Microsoft 登录", token);
        if (string.IsNullOrWhiteSpace(token.AccessToken))
            throw new AuthException("invalid_response", "OAuth 令牌响应缺少 access_token。");
        if (string.IsNullOrWhiteSpace(token.TokenType))
            throw new AuthException("invalid_response", "OAuth 令牌响应缺少 token_type。");
        if (!string.Equals(token.TokenType, "Bearer", StringComparison.OrdinalIgnoreCase))
            throw new AuthException("invalid_response", "OAuth 令牌响应包含不支持的 token_type：" + token.TokenType);
        if (token.ExpiresIn is null or < 0)
            throw new AuthException("invalid_response", "OAuth 令牌响应缺少 expires_in。");
        if (requireRefreshToken && string.IsNullOrWhiteSpace(token.RefreshToken))
            throw new AuthException("invalid_response", "OAuth 令牌响应缺少 refresh_token（需要 offline_access）。");
        token.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(token.ExpiresIn.Value);
    }

    private static AuthException CreateOAuthError(string action, OAuthToken token, AuthHttpResponse? response = null)
    {
        var code = string.IsNullOrWhiteSpace(token.Error)
            ? response is { } r ? "http_" + (int)r.StatusCode : "invalid_response"
            : token.Error!;
        var friendly = code switch
        {
            "invalid_grant" => "登录凭据无效或已过期，请重新登录。",
            "invalid_client" => "Microsoft OAuth 客户端配置无效，请检查 MS_CLIENT_ID。",
            "access_denied" or "authorization_declined" => "用户拒绝了登录授权。",
            "expired_token" => "授权已过期，请重新开始登录。",
            "interaction_required" or "consent_required" or "login_required" => "需要重新登录 Microsoft 账户。",
            "invalid_request" => "OAuth 请求无效。",
            "invalid_response" => "OAuth 响应无效。",
            _ => action + "失败。",
        };
        var detail = string.IsNullOrWhiteSpace(token.ErrorDescription) ? "" : token.ErrorDescription!.Trim();
        var suffix = detail.Length == 0 ? "" : " " + AuthHttp.Truncate(detail, 220);
        return new AuthException(code, $"{friendly}{suffix}（{code}）");
    }

    // ---------------- Xbox Live → XSTS → Minecraft ----------------

    /// <summary>把 Microsoft OAuth 令牌兑换为 Minecraft 档案与访问令牌，并校验游戏所有权。</summary>
    public static async Task<MinecraftLoginResult> ExchangeToMinecraftAsync(OAuthToken oauth,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (oauth.IsError) throw CreateOAuthError("Microsoft 登录", oauth);
        if (string.IsNullOrWhiteSpace(oauth.AccessToken))
            throw new AuthException("invalid_response", "Microsoft OAuth 访问令牌为空。");

        progress?.Report("正在验证 Xbox Live 身份…");
        var xbl = await XboxLiveAuthenticateAsync(oauth.AccessToken, ct).ConfigureAwait(false);

        progress?.Report("正在获取 XSTS 授权…");
        var xsts = await XstsAuthorizeAsync(xbl.Token, ct).ConfigureAwait(false);
        var userHash = string.IsNullOrWhiteSpace(xsts.UserHash) ? xbl.UserHash : xsts.UserHash;
        if (string.IsNullOrWhiteSpace(userHash))
            throw new AuthException("xsts_missing_user_hash", "XSTS 响应缺少用户哈希。");

        progress?.Report("正在登录 Minecraft Services…");
        var minecraft = await MinecraftLoginAsync(xsts.Token, userHash, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(minecraft.AccessToken))
            throw new AuthException("minecraft_authentication_failed", "Minecraft 访问令牌为空。");

        progress?.Report("正在检查 Minecraft 游戏所有权…");
        if (!await OwnsMinecraftAsync(minecraft.AccessToken, ct).ConfigureAwait(false))
            throw new AuthException("minecraft_not_owned", "该 Microsoft 账户未拥有 Minecraft Java 版。");

        progress?.Report("正在读取 Minecraft 档案与皮肤…");
        var profile = await MicrosoftAccountService.GetProfileAsync(minecraft.AccessToken, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(profile.Id) || string.IsNullOrWhiteSpace(profile.Name))
            throw new AuthException("invalid_profile", "Minecraft 档案缺少玩家名或 UUID。");

        return new MinecraftLoginResult
        {
            Name = profile.Name,
            Uuid = profile.Id,
            AccessToken = minecraft.AccessToken,
            RefreshToken = oauth.RefreshToken ?? "",
            TokenType = string.IsNullOrWhiteSpace(minecraft.TokenType) ? "Bearer" : minecraft.TokenType,
            ExpiresAt = minecraft.ExpiresAt,
            Profile = profile,
        };
    }

    private static async Task<XboxAuthResponse> XboxLiveAuthenticateAsync(string microsoftAccessToken,
        CancellationToken ct)
    {
        var payload = new
        {
            Properties = new
            {
                AuthMethod = "RPS",
                SiteName = "user.auth.xboxlive.com",
                RpsTicket = "d=" + microsoftAccessToken,
            },
            RelyingParty = "http://auth.xboxlive.com",
            TokenType = "JWT",
        };
        var response = await AuthHttp.PostJsonAsync(AuthEndpoints.XboxLiveAuthenticate, payload, null, ct)
            .ConfigureAwait(false);
        if (!response.IsSuccess)
            throw new AuthException("xbox_auth_failed",
                $"Xbox Live 身份验证失败（{(int)response.StatusCode}）：{AuthHttp.ExtractErrorMessage(response.Body)}");
        return ParseXboxResponse(response.Body, "Xbox Live");
    }

    private static async Task<XboxAuthResponse> XstsAuthorizeAsync(string xblToken, CancellationToken ct)
    {
        var payload = new
        {
            Properties = new
            {
                SandboxId = "RETAIL",
                UserTokens = new[] { xblToken },
            },
            RelyingParty = "rp://api.minecraftservices.com/",
            TokenType = "JWT",
        };
        var response = await AuthHttp.PostJsonAsync(AuthEndpoints.XstsAuthorize, payload, null, ct)
            .ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            long xerr = 0;
            string? message = null;
            try
            {
                using var document = JsonDocument.Parse(response.Body);
                var root = document.RootElement;
                if (root.TryGetProperty("XErr", out var xerrNode) &&
                    xerrNode.ValueKind == JsonValueKind.Number) xerr = xerrNode.GetInt64();
                message = GetString(root, "Message");
            }
            catch (JsonException)
            {
                // 忽略无法解析的错误响应，按通用失败处理
            }
            if (xerr != 0)
                throw new AuthException("xsts_" + xerr, DescribeXstsError(xerr, message));
            throw new AuthException("xsts_auth_failed",
                $"XSTS 授权失败（{(int)response.StatusCode}）：{AuthHttp.ExtractErrorMessage(response.Body)}");
        }
        return ParseXboxResponse(response.Body, "XSTS");
    }

    private static string DescribeXstsError(long xerr, string? message)
    {
        var reason = xerr switch
        {
            2148916233 => "该 Microsoft 账户还没有 Xbox 档案，请先登录 Xbox 网站创建档案。",
            2148916235 => "Xbox Live 在所在地区不可用。",
            2148916236 or 2148916237 => "该账户需要完成成人验证。",
            2148916238 => "未成年账户需要加入 Microsoft 家庭组后才能使用。",
            2148916227 => "该账户已被 Xbox Live 封禁。",
            _ => "XSTS 授权失败" + (string.IsNullOrWhiteSpace(message) ? "。" : "：" + message),
        };
        return $"{reason}（XErr {xerr}）";
    }

    private static XboxAuthResponse ParseXboxResponse(string body, string serviceName)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var token = GetString(root, "Token") ?? "";
            if (token.Length == 0)
                throw new AuthException("invalid_response", serviceName + " 响应缺少 Token。");
            string? userHash = null;
            if (root.TryGetProperty("DisplayClaims", out var claims) && claims.ValueKind == JsonValueKind.Object &&
                claims.TryGetProperty("xui", out var xui) && xui.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in xui.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    userHash = GetString(item, "uhs");
                    if (!string.IsNullOrWhiteSpace(userHash)) break;
                }
            }
            return new XboxAuthResponse(token, userHash ?? "");
        }
        catch (JsonException ex)
        {
            throw new AuthException("invalid_response", serviceName + " 响应无法解析。", ex);
        }
    }

    private static async Task<MinecraftToken> MinecraftLoginAsync(string xstsToken, string userHash,
        CancellationToken ct)
    {
        var response = await AuthHttp.PostJsonAsync(
                AuthEndpoints.MinecraftServices.TrimEnd('/') + "/authentication/login_with_xbox",
                new { identityToken = $"XBL3.0 x={userHash};{xstsToken}" }, null, ct)
            .ConfigureAwait(false);
        if (!response.IsSuccess)
            throw new AuthException("minecraft_authentication_failed",
                $"Minecraft 登录失败（{(int)response.StatusCode}）：{AuthHttp.ExtractErrorMessage(response.Body)}");
        try
        {
            using var document = JsonDocument.Parse(response.Body);
            var root = document.RootElement;
            var accessToken = GetString(root, "access_token") ?? "";
            if (accessToken.Length == 0)
                throw new AuthException("invalid_response", "Minecraft 登录响应缺少 access_token。");
            var expiresIn = GetInt(root, "expires_in") ?? 0;
            var tokenType = GetString(root, "token_type") ?? "Bearer";
            return new MinecraftToken(accessToken, tokenType,
                expiresIn > 0 ? DateTimeOffset.UtcNow.AddSeconds(expiresIn) : null);
        }
        catch (JsonException ex)
        {
            throw new AuthException("invalid_response", "Minecraft 登录响应无法解析。", ex);
        }
    }

    private static async Task<bool> OwnsMinecraftAsync(string accessToken, CancellationToken ct)
    {
        var response = await AuthHttp.GetAsync(
                AuthEndpoints.MinecraftServices.TrimEnd('/') + "/entitlements/mcstore", accessToken, ct)
            .ConfigureAwait(false);
        if (!response.IsSuccess)
            throw new AuthException("license_check_failed",
                $"检查 Minecraft 游戏所有权失败（{(int)response.StatusCode}）：{AuthHttp.ExtractErrorMessage(response.Body)}");
        try
        {
            using var document = JsonDocument.Parse(response.Body);
            if (!document.RootElement.TryGetProperty("items", out var items) ||
                items.ValueKind != JsonValueKind.Array) return false;
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var name = GetString(item, "name");
                if (name is "product_minecraft" or "game_minecraft") return true;
            }
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // ---------------- JSON 小工具 ----------------

    private static string? GetString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    private static int? GetInt(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var parsed)) return parsed;
        return null;
    }

    private readonly record struct XboxAuthResponse(string Token, string UserHash);

    private readonly record struct MinecraftToken(string AccessToken, string TokenType, DateTimeOffset? ExpiresAt);
}

/// <summary>授权回调参数（RFC 6749 §4.1.2）。</summary>
public sealed record OAuthCallback(string? Code, string? State, string? Error, string? ErrorDescription)
{
    /// <summary>校验 state 与错误后返回授权码。</summary>
    public string GetCode(string expectedState)
    {
        if (!string.Equals(State, expectedState, StringComparison.Ordinal))
            throw new AuthException("invalid_state", "授权回调的 state 与请求不一致，可能存在跨站请求伪造，请重新登录。");
        if (!string.IsNullOrEmpty(Error))
            throw new AuthException(Error!, $"Microsoft 授权失败：{ErrorDescription ?? Error}");
        return string.IsNullOrEmpty(Code)
            ? throw new AuthException("invalid_request", "授权回调缺少 code。")
            : Code;
    }
}

/// <summary>
/// RFC 8252 §7.3 回环重定向：在 127.0.0.1 由系统分配端口，用 TcpListener 直接等待浏览器带回授权结果。
/// 使用裸套接字而不是 HttpListener，端口在监听时原子分配且不需要 URL ACL / 管理员权限。
/// </summary>
public sealed class LoopbackAuthorizationCodeReceiver : IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly byte[] _successPage;
    private bool _disposed;

    public LoopbackAuthorizationCodeReceiver(string completionMessage)
    {
        _successPage = BuildResponse("200 OK", OAuthCompletionPageHtml(completionMessage, success: true));
        _listener.Start();
        RedirectUri = $"http://localhost:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
    }

    public string RedirectUri { get; }

    public async Task<OAuthCallback> ReceiveAsync(CancellationToken token)
    {
        while (true)
        {
            using var client = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            var stream = client.GetStream();
            string target;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(RequestTimeout);
                try
                {
                    target = await ReadRequestTargetAsync(stream, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!token.IsCancellationRequested &&
                                           ex is OperationCanceledException or IOException)
                {
                    continue; // 空闲或中断的连接（例如浏览器预连接）
                }
            }

            var query = string.Empty;
            var questionMark = target.IndexOf('?');
            if (questionMark >= 0) query = target[(questionMark + 1)..];
            var values = HttpUtility.ParseQueryString(query);
            var code = values["code"];
            var error = values["error"];
            var isCallback = code is not null || error is not null;
            try
            {
                var response = error is not null
                    ? BuildResponse("200 OK",
                        OAuthCompletionPageHtml(values["error_description"] ?? error, success: false))
                    : isCallback
                        ? _successPage
                        : BuildResponse("404 Not Found", "<!doctype html><html><body>Not Found</body></html>");
                await stream.WriteAsync(response, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // 浏览器已断开，不影响回调结果
            }

            if (isCallback)
                return new OAuthCallback(code, values["state"], error, values["error_description"]);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _listener.Stop();
    }

    private static async Task<string> ReadRequestTargetAsync(NetworkStream stream, CancellationToken token)
    {
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        var requestLine = await reader.ReadLineAsync(token).ConfigureAwait(false);
        while (!string.IsNullOrEmpty(await reader.ReadLineAsync(token).ConfigureAwait(false))) { }
        var parts = (requestLine ?? "").Split(' ');
        return parts.Length >= 2 ? parts[1] : "/";
    }

    private static string OAuthCompletionPageHtml(string message, bool success)
    {
        var title = success ? "登录完成" : "登录未完成";
        var safeMessage = WebUtility.HtmlEncode(message ?? "");
        return "<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">" +
               "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">" +
               $"<title>{title}</title><style>" +
               "body{margin:0;min-height:100vh;display:flex;align-items:center;justify-content:center;background:#f5f7fb;color:#1f2937;font-family:'Segoe UI','Microsoft YaHei',sans-serif}" +
               ".card{max-width:440px;margin:24px;padding:32px 36px;border-radius:18px;background:#fff;box-shadow:0 12px 40px rgba(15,23,42,.12);text-align:center}" +
               "h1{margin:0 0 12px;font-size:22px}p{margin:0;line-height:1.7;color:#4b5563}" +
               $".mark{{font-size:44px;line-height:1;margin-bottom:14px}}</style></head><body><div class=\"card\">" +
               $"<div class=\"mark\">{(success ? "&#10003;" : "&#9888;")}</div><h1>{title}</h1><p>{safeMessage}</p>" +
               "</div></body></html>";
    }

    private static byte[] BuildResponse(string status, string html)
    {
        var body = Encoding.UTF8.GetBytes(html);
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\nConnection: close\r\n\r\n");
        var response = new byte[head.Length + body.Length];
        Buffer.BlockCopy(head, 0, response, 0, head.Length);
        Buffer.BlockCopy(body, 0, response, head.Length, body.Length);
        return response;
    }
}
