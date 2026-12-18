using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SweetPotatoManager.Services;

public sealed class ServerLinkResult
{
    public bool Ok { get; init; }
    public string Status { get; init; } = "";
    public string Reason { get; init; } = "";
    public string Message { get; init; } = "";
    public bool Authenticated { get; init; }
    public bool Registered { get; init; }
    public bool ReloginRequired { get; init; }
    public bool CookieExpired { get; init; }
    public string Cookie { get; init; } = "";
    public string CookieExpiresAt { get; init; } = "";
    public string AuthMode { get; init; } = "";
    public string PlayerName { get; init; } = "";
    public string UserName { get; init; } = "";
    public bool UserCreated { get; init; }
    public string RawJson { get; init; } = "";
    public long ReportNumber { get; init; }
    public long LoginNumber { get; init; }
    public int HttpStatus { get; init; }

    public bool IsNetworkError => HttpStatus == 0;
}

/// <summary>
/// SweetPotatoClient Manager ↔ 服务器 Bukkit 桥接插件的 HTTPS/HTTP 协议。
/// 初始化/重登录为 boot=true，不走 Cookie 强制校验；其余请求同时上报玩家名和 Cookie。
/// </summary>
public sealed class ServerLinkService
{
    public const int DefaultPort = 25555;

    public static bool TryNormalizeAddress(string? input, out string address, out string error)
    {
        address = "";
        error = "";
        var text = input?.Trim() ?? "";
        if (text.Length == 0)
        {
            error = "请填写服务器地址，例如 ce.lsfstudio.top:25555";
            return false;
        }
        var candidate = text.Contains("://", StringComparison.Ordinal) ? text : "https://" + text;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            error = "服务器地址必须是 host:port，或 http(s)://host:port";
            return false;
        }
        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            error = "服务器地址缺少主机名";
            return false;
        }
        if (uri.HostNameType == UriHostNameType.Unknown)
        {
            error = "服务器主机名无效";
            return false;
        }
        if (uri.AbsolutePath is not ("" or "/") || !string.IsNullOrEmpty(uri.Query))
        {
            error = "服务器地址不要包含路径或查询参数";
            return false;
        }
        var port = uri.IsDefaultPort ? DefaultPort : uri.Port;
        if (port is < 1 or > 65535)
        {
            error = "端口必须在 1 到 65535 之间";
            return false;
        }
        address = uri.HostNameType == UriHostNameType.IPv6
            ? $"[{uri.Host}]:{port}"
            : $"{uri.Host}:{port}";
        return true;
    }

    public static bool TryBuildEndpoint(string? address, bool tls, out Uri? endpoint, out string error)
    {
        endpoint = null;
        if (!TryNormalizeAddress(address, out var normalized, out error)) return false;
        var scheme = tls ? Uri.UriSchemeHttps : Uri.UriSchemeHttp;
        if (!Uri.TryCreate($"{scheme}://{normalized}/", UriKind.Absolute, out endpoint))
        {
            error = "无法生成服务器 URL";
            return false;
        }
        return true;
    }

    public static string DisplayUrl(string? address, bool tls)
    {
        if (!TryNormalizeAddress(address, out var normalized, out _)) normalized = AppInfo.ServerAddress;
        return $"{(tls ? "https" : "http")}://{normalized}";
    }

    private static JsonElement DeviceElement(string? deviceJson)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(deviceJson) ? "{}" : deviceJson);
            return document.RootElement.Clone();
        }
        catch
        {
            using var empty = JsonDocument.Parse("{}");
            return empty.RootElement.Clone();
        }
    }

    public async Task<ServerLinkResult> BootReportAsync(string deviceJson, CancellationToken ct = default)
    {
        var config = ConfigStore.Current;
        var payload = new Dictionary<string, object?>
        {
            ["playerName"] = config.PlayerName,
            ["boot"] = true,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
            ["device"] = DeviceElement(deviceJson),
        };
        if (!string.IsNullOrWhiteSpace(config.ServerCookie)) payload["cookie"] = config.ServerCookie;
        return await SendAsync("/api/v1/report", payload, ct);
    }

    public async Task<ServerLinkResult> LoginAsync(string password, string deviceJson, CancellationToken ct = default)
    {
        var config = ConfigStore.Current;
        var payload = new Dictionary<string, object?>
        {
            ["playerName"] = config.PlayerName,
            ["boot"] = true,
            ["password"] = password,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
            ["device"] = DeviceElement(deviceJson),
        };
        return await SendAsync("/api/v1/login", payload, ct);
    }

    public async Task<ServerLinkResult> RegisterAsync(string password, string passwordConfirm, string deviceJson,
        CancellationToken ct = default)
    {
        var config = ConfigStore.Current;
        var payload = new Dictionary<string, object?>
        {
            ["playerName"] = config.PlayerName,
            ["boot"] = true,
            ["password"] = password,
            ["passwordConfirm"] = passwordConfirm,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
            ["device"] = DeviceElement(deviceJson),
        };
        return await SendAsync("/api/v1/register", payload, ct);
    }

    public async Task<ServerLinkResult> SessionAsync(string deviceJson, CancellationToken ct = default)
    {
        var config = ConfigStore.Current;
        var payload = new Dictionary<string, object?>
        {
            ["playerName"] = config.PlayerName,
            ["cookie"] = config.ServerCookie,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
            ["device"] = DeviceElement(deviceJson),
        };
        return await SendAsync("/api/v1/session", payload, ct);
    }

    public async Task<ServerLinkResult> RegisterProxyAsync(string authId, string deviceJson,
        CancellationToken ct = default)
    {
        var config = ConfigStore.Current;
        var payload = new Dictionary<string, object?>
        {
            ["playerName"] = config.PlayerName,
            ["cookie"] = config.ServerCookie,
            ["authId"] = authId,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
            ["device"] = DeviceElement(deviceJson),
        };
        // SSH 需要连接 Headscale 主机执行两次 CLI，给足超时但仍保留 Cookie 失效处理。
        return await SendAsync("/api/v1/proxy/register", payload, ct, TimeSpan.FromSeconds(110));
    }

    private async Task<ServerLinkResult> SendAsync(
        string path,
        Dictionary<string, object?> payload,
        CancellationToken ct,
        TimeSpan? timeout = null)
    {
        var config = ConfigStore.Current;
        if (string.IsNullOrWhiteSpace(config.PlayerName))
            return new ServerLinkResult { Status = "no_player", Message = "尚未配置玩家名" };
        if (!TryBuildEndpoint(config.ServerAddress, config.ServerTls, out var endpoint, out var error))
            return new ServerLinkResult { Status = "invalid_address", Message = error };
        var pin = (config.ServerCertificateSha256 ?? "").Replace(":", "").Trim();
        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, certificate, _, errors) =>
            {
                if (errors == SslPolicyErrors.None) return true;
                if (certificate == null || string.IsNullOrWhiteSpace(pin)) return false;
                try
                {
                    var actual = Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));
                    return CryptographicOperations.FixedTimeEquals(
                        Encoding.ASCII.GetBytes(actual),
                        Encoding.ASCII.GetBytes(pin.ToUpperInvariant()));
                }
                catch
                {
                    return false;
                }
            },
        };
        using var client = new HttpClient(handler)
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(20),
        };
        var url = new Uri(endpoint!, path);
        try
        {
            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var response = await client.PostAsync(url, content, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            var result = Parse(response.StatusCode, text);
            UpdateCookie(result);
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ServerLinkResult { Status = "timeout", Message = "连接服务器超时，请检查地址、TLS 和网络。" };
        }
        catch (HttpRequestException e)
        {
            return new ServerLinkResult
            {
                Status = "network_error",
                Message = "无法连接服务器：" + e.Message,
            };
        }
        catch (Exception e)
        {
            return new ServerLinkResult { Status = "network_error", Message = "服务器连接失败：" + e.Message };
        }
    }

    private static ServerLinkResult Parse(HttpStatusCode httpStatus, string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new ServerLinkResult
                {
                    HttpStatus = (int)httpStatus,
                    Status = "invalid_response",
                    Message = "服务器返回了非 JSON 对象。",
                    RawJson = text,
                };
            string Str(string name) => root.TryGetProperty(name, out var n) && n.ValueKind == JsonValueKind.String
                ? n.GetString() ?? ""
                : "";
            bool Bool(string name) => root.TryGetProperty(name, out var n) &&
                                       n.ValueKind is JsonValueKind.True or JsonValueKind.False &&
                                       n.GetBoolean();
            long Long(string name) => root.TryGetProperty(name, out var n) && n.TryGetInt64(out var value) ? value : 0;
            return new ServerLinkResult
            {
                HttpStatus = (int)httpStatus,
                Ok = Bool("ok"),
                Status = Str("status"),
                Reason = Str("reason"),
                Message = Str("message"),
                Authenticated = Bool("authenticated"),
                Registered = Bool("registered"),
                ReloginRequired = Bool("relogin_required"),
                CookieExpired = Bool("cookieExpired"),
                Cookie = Str("cookie"),
                CookieExpiresAt = Str("cookieExpiresAt"),
                AuthMode = Str("authMode"),
                PlayerName = Str("playerName"),
                UserName = Str("userName"),
                UserCreated = Bool("userCreated"),
                ReportNumber = Long("reportNumber"),
                LoginNumber = Long("loginNumber"),
                RawJson = text,
            };
        }
        catch (Exception)
        {
            return new ServerLinkResult
            {
                HttpStatus = (int)httpStatus,
                Status = "invalid_response",
                Message = "服务器返回内容无法解析。",
                RawJson = text,
            };
        }
    }

    private static void UpdateCookie(ServerLinkResult result)
    {
        if (result.Authenticated && !string.IsNullOrWhiteSpace(result.Cookie))
        {
            ConfigStore.Update(c =>
            {
                c.ServerCookie = result.Cookie;
                c.ServerCookieExpiresAt = result.CookieExpiresAt;
            });
            return;
        }

        if (result.HttpStatus == 401 || result.Status == "cookie_expired" || result.ReloginRequired ||
            result.Status is "login_required" or "registration_required" or "failed")
        {
            ConfigStore.Update(c =>
            {
                if (!string.IsNullOrEmpty(c.ServerCookie))
                {
                    c.ServerCookie = "";
                    c.ServerCookieExpiresAt = "";
                }
            });
        }
    }
}
