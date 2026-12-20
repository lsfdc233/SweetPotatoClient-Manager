using System.Net;
using System.Text.Json;

namespace SweetPotatoManager.Services;

/// <summary>
/// 第三方验证服务器（Yggdrasil / Authlib-Injector 传统协议，参考 PCL-CE 的 AuthlibProvider / YggdrasilLegacyClient）：
/// authenticate、refresh、validate、invalidate，以及账户网页地址推导（修改密码/皮肤等按 PCL-CE 引导到服务器网页）。
/// </summary>
public static class ThirdPartyAuthService
{
    /// <summary>把用户输入规范化为 Yggdrasil API 根地址（去掉末尾 / 与 /authserver）。</summary>
    public static string NormalizeServer(string server)
    {
        if (string.IsNullOrWhiteSpace(server))
            throw new AuthException("invalid_server", "请输入验证服务器地址。");
        var text = server.Trim().TrimEnd('/');
        if (text.EndsWith("/authserver", StringComparison.OrdinalIgnoreCase))
            text = text[..^"/authserver".Length].TrimEnd('/');
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrWhiteSpace(uri.Host))
            throw new AuthException("invalid_server", "请输入以 http:// 或 https:// 开头的验证服务器地址。");
        return text;
    }

    /// <summary>
    /// 推导验证服务器的网页地址（与 PCL-CE 的 OpenProfilePage 一致）：
    /// 去掉 /api/yggdrasil 后附加 user/profile（密码、玩家名）或 user/closet（衣柜/皮肤披风）。
    /// </summary>
    public static string GetWebsiteUrl(string server, string subPath)
    {
        var root = NormalizeServer(server);
        var uri = new Uri(root);
        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/api/yggdrasil", StringComparison.OrdinalIgnoreCase))
            path = path[..^"/api/yggdrasil".Length];
        else if (path.EndsWith("/yggdrasil", StringComparison.OrdinalIgnoreCase))
            path = path[..^"/yggdrasil".Length];
        else if (path.EndsWith("/authserver", StringComparison.OrdinalIgnoreCase))
            path = path[..^"/authserver".Length];
        path = path.TrimEnd('/');
        var builder = new UriBuilder(uri)
        {
            Path = path + "/" + subPath.TrimStart('/'),
            Query = "",
            Fragment = "",
        };
        return builder.Uri.ToString();
    }

    public static async Task<ThirdPartyAccountInfo> AuthenticateAsync(string server, string username, string password,
        CancellationToken ct = default)
    {
        var root = NormalizeServer(server);
        username = (username ?? "").Trim();
        if (username.Length == 0)
            throw new AuthException("invalid_credentials", "请输入账户名。");
        if (string.IsNullOrEmpty(password))
            throw new AuthException("invalid_credentials", "请输入密码。");

        var clientToken = Guid.NewGuid().ToString("N");
        var payload = new Dictionary<string, object>
        {
            ["agent"] = new Dictionary<string, object> { ["name"] = "Minecraft", ["version"] = 1 },
            ["username"] = username,
            ["password"] = password,
            ["clientToken"] = clientToken,
            ["requestUser"] = true,
        };
        var response = await AuthHttp.PostJsonAsync(root + "/authserver/authenticate", payload, null, ct)
            .ConfigureAwait(false);
        var session = ParseSession(response, "登录验证服务器", clientToken);
        var selected = session.Selected;

        if (selected is null && session.Available.Count > 0)
        {
            // PCL-CE：服务器未选中角色时用 availableProfiles[0] 调 refresh 选中角色
            var chosen = session.Available[0];
            var refreshed = await SendRefreshAsync(root, session.AccessToken, session.ClientToken, chosen, ct)
                .ConfigureAwait(false);
            selected = refreshed.Selected ?? chosen;
            session = refreshed;
        }

        if (selected is null || string.IsNullOrWhiteSpace(selected.Uuid) || string.IsNullOrWhiteSpace(selected.Name))
            throw new AuthException("invalid_profile", "验证服务器没有返回可用的角色档案。");
        if (string.IsNullOrWhiteSpace(session.AccessToken))
            throw new AuthException("invalid_response", "验证服务器没有返回 accessToken。");

        return new ThirdPartyAccountInfo
        {
            Server = root,
            ServerName = await GetServerNameAsync(root, ct).ConfigureAwait(false),
            Name = selected.Name,
            Uuid = selected.Uuid,
            AccessToken = session.AccessToken,
            ClientToken = string.IsNullOrWhiteSpace(session.ClientToken) ? clientToken : session.ClientToken,
        };
    }

    /// <summary>用 accessToken / clientToken 刷新第三方登录；失败时抛出带服务器 error/errorMessage 的 AuthException。</summary>
    public static async Task<ThirdPartyAccountInfo> RefreshAsync(string server, string accessToken, string clientToken,
        string? uuid = null, string? name = null, CancellationToken ct = default)
    {
        var root = NormalizeServer(server);
        if (string.IsNullOrWhiteSpace(accessToken))
            throw new AuthException("invalid_token", "没有可刷新的访问令牌，请重新登录。");
        ThirdPartyProfileInfo? current = null;
        if (!string.IsNullOrWhiteSpace(uuid) && !string.IsNullOrWhiteSpace(name))
            current = new ThirdPartyProfileInfo(uuid!, name!);

        var session = await SendRefreshAsync(root, accessToken, clientToken ?? "", current, ct).ConfigureAwait(false);
        var selected = session.Selected ?? current;
        if (selected is null || string.IsNullOrWhiteSpace(selected.Uuid) || string.IsNullOrWhiteSpace(selected.Name))
            throw new AuthException("invalid_profile", "验证服务器刷新后没有返回角色档案。");
        if (string.IsNullOrWhiteSpace(session.AccessToken))
            throw new AuthException("invalid_response", "验证服务器刷新后没有返回 accessToken。");

        return new ThirdPartyAccountInfo
        {
            Server = root,
            ServerName = await GetServerNameAsync(root, ct).ConfigureAwait(false),
            Name = selected.Name,
            Uuid = selected.Uuid,
            AccessToken = session.AccessToken,
            ClientToken = string.IsNullOrWhiteSpace(session.ClientToken) ? clientToken ?? "" : session.ClientToken,
        };
    }

    private static async Task<YggdrasilSession> SendRefreshAsync(string root, string accessToken, string clientToken,
        ThirdPartyProfileInfo? selectedProfile, CancellationToken ct)
    {
        var payload = new Dictionary<string, object>
        {
            ["accessToken"] = accessToken,
            ["clientToken"] = clientToken,
            ["requestUser"] = true,
        };
        if (selectedProfile is not null)
        {
            payload["selectedProfile"] = new Dictionary<string, string>
            {
                ["id"] = selectedProfile.Uuid,
                ["name"] = selectedProfile.Name,
            };
        }
        var response = await AuthHttp.PostJsonAsync(root + "/authserver/refresh", payload, null, ct)
            .ConfigureAwait(false);
        return ParseSession(response, "刷新验证服务器令牌", clientToken);
    }

    public static async Task<bool> ValidateAsync(string server, string accessToken, string clientToken,
        CancellationToken ct = default)
    {
        var root = NormalizeServer(server);
        if (string.IsNullOrWhiteSpace(accessToken)) return false;
        var response = await AuthHttp.PostJsonAsync(root + "/authserver/validate",
                new { accessToken, clientToken = clientToken ?? "" }, null, ct)
            .ConfigureAwait(false);
        return response.StatusCode == HttpStatusCode.NoContent;
    }

    /// <summary>注销当前访问令牌（Yggdrasil /invalidate）。退出登录时尽力调用。</summary>
    public static async Task InvalidateAsync(string server, string accessToken, string clientToken,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(accessToken)) return;
        var root = NormalizeServer(server);
        var response = await AuthHttp.PostJsonAsync(root + "/authserver/invalidate",
                new { accessToken, clientToken = clientToken ?? "" }, null, ct)
            .ConfigureAwait(false);
        if (!response.IsSuccess)
            throw new AuthException("invalidate_failed",
                $"注销验证服务器令牌失败（{(int)response.StatusCode}）。");
    }

    /// <summary>读取验证服务器根元数据里的 serverName；不可用时返回空字符串。</summary>
    public static async Task<string> GetServerNameAsync(string root, CancellationToken ct = default)
    {
        try
        {
            var response = await AuthHttp.GetAsync(root, null, ct).ConfigureAwait(false);
            if (!response.IsSuccess || string.IsNullOrWhiteSpace(response.Body)) return "";
            using var document = JsonDocument.Parse(response.Body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("meta", out var meta) && meta.ValueKind == JsonValueKind.Object &&
                meta.TryGetProperty("serverName", out var name) && name.ValueKind == JsonValueKind.String)
                return name.GetString() ?? "";
            return "";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// 读取验证服务器根元数据（Yggdrasil API root 的响应原文），用于 authlib-injector 的
    /// -Dauthlibinjector.yggdrasil.prefetched 参数（与 PCL-CE 一致：base64(响应原文)）。
    /// </summary>
    public static async Task<string> GetRawServerMetadataAsync(string server, CancellationToken ct = default)
    {
        var root = NormalizeServer(server);
        AuthHttpResponse response;
        try
        {
            response = await AuthHttp.GetAsync(root, null, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or IOException)
        {
            throw new AuthException("server_unreachable", "无法连接验证服务器：" + ex.Message, ex);
        }
        if (!response.IsSuccess)
            throw new AuthException("server_metadata_failed",
                $"获取验证服务器元数据失败（{(int)response.StatusCode}）。");
        if (string.IsNullOrWhiteSpace(response.Body))
            throw new AuthException("server_metadata_failed", "验证服务器元数据响应为空。");
        try
        {
            using var document = JsonDocument.Parse(response.Body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new JsonException("验证服务器元数据不是 JSON 对象。");
        }
        catch (JsonException ex)
        {
            throw new AuthException("server_metadata_invalid", "验证服务器元数据不是有效的 JSON 对象。", ex);
        }
        return response.Body;
    }

    private static YggdrasilSession ParseSession(AuthHttpResponse response, string action, string fallbackClientToken)
    {
        JsonDocument document;
        try
        {
            document = string.IsNullOrWhiteSpace(response.Body)
                ? JsonDocument.Parse("{}")
                : JsonDocument.Parse(response.Body);
        }
        catch (JsonException ex)
        {
            throw new AuthException("invalid_response",
                $"{action}失败（{(int)response.StatusCode}）：服务器返回了无法解析的响应。", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new AuthException("invalid_response", $"{action}失败：服务器响应格式无效。");
            var error = GetString(root, "error");
            if (!response.IsSuccess || !string.IsNullOrWhiteSpace(error))
            {
                var code = string.IsNullOrWhiteSpace(error) ? "http_" + (int)response.StatusCode : error!;
                var message = GetString(root, "errorMessage") ?? GetString(root, "message") ??
                              GetString(root, "error_description");
                throw new AuthException(code,
                    $"{action}失败" + (string.IsNullOrWhiteSpace(error) ? "" : $"（{error}）") +
                    (string.IsNullOrWhiteSpace(message) ? "。" : "：" + message));
            }

            var accessToken = GetString(root, "accessToken") ?? "";
            var clientToken = GetString(root, "clientToken");
            var selected = ReadProfile(root, "selectedProfile");
            var available = new List<ThirdPartyProfileInfo>();
            if (root.TryGetProperty("availableProfiles", out var array) &&
                array.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in array.EnumerateArray())
                {
                    var profile = ReadProfileObject(item);
                    if (profile is not null) available.Add(profile);
                }
            }
            return new YggdrasilSession(accessToken, string.IsNullOrWhiteSpace(clientToken) ? fallbackClientToken : clientToken!,
                selected, available);
        }
    }

    private static ThirdPartyProfileInfo? ReadProfile(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value)) return null;
        return ReadProfileObject(value);
    }

    private static ThirdPartyProfileInfo? ReadProfileObject(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return null;
        var id = GetString(value, "id");
        var name = GetString(value, "name");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) return null;
        return new ThirdPartyProfileInfo(id!, name!);
    }

    private static string? GetString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private sealed record ThirdPartyProfileInfo(string Uuid, string Name);

    private sealed record YggdrasilSession(string AccessToken, string ClientToken, ThirdPartyProfileInfo? Selected,
        IReadOnlyList<ThirdPartyProfileInfo> Available);
}
