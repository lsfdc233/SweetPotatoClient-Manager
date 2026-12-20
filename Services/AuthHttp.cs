using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace SweetPotatoManager.Services;

/// <summary>
/// 认证相关外部服务地址。默认值即正式地址；自测时可通过这些属性指向本地模拟服务，
/// 不改变正式登录流程。
/// </summary>
public static class AuthEndpoints
{
    public static string MicrosoftLogin { get; set; } = "https://login.microsoftonline.com/consumers/oauth2/v2.0";
    public static string XboxLiveAuthenticate { get; set; } = "https://user.auth.xboxlive.com/user/authenticate";
    public static string XstsAuthorize { get; set; } = "https://xsts.auth.xboxlive.com/xsts/authorize";
    public static string MinecraftServices { get; set; } = "https://api.minecraftservices.com";
}

public readonly record struct AuthHttpResponse(HttpStatusCode StatusCode, string Body)
{
    public bool IsSuccess => (int)StatusCode is >= 200 and < 300;
}

/// <summary>认证 HTTP 请求的公共方法：统一超时、User-Agent 与错误正文提取。</summary>
internal static class AuthHttp
{
    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SweetPotatoClient-Manager/1.0");
        return client;
    }

    public static async Task<AuthHttpResponse> SendAsync(HttpMethod method, string url, HttpContent? content,
        string? bearer, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.Accept.ParseAdd("application/json");
        if (!string.IsNullOrWhiteSpace(bearer))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var response = await Client
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
            .ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return new AuthHttpResponse(response.StatusCode, body);
    }

    public static Task<AuthHttpResponse> GetAsync(string url, string? bearer, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, url, null, bearer, ct);

    public static Task<AuthHttpResponse> SendJsonAsync(HttpMethod method, string url, object payload, string? bearer,
        CancellationToken ct) =>
        SendAsync(method, url,
            new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"), bearer, ct);

    public static Task<AuthHttpResponse> PostJsonAsync(string url, object payload, string? bearer,
        CancellationToken ct) =>
        SendJsonAsync(HttpMethod.Post, url, payload, bearer, ct);

    public static Task<AuthHttpResponse> PostFormAsync(string url, IEnumerable<KeyValuePair<string, string>> fields,
        CancellationToken ct) =>
        SendAsync(HttpMethod.Post, url, new FormUrlEncodedContent(fields), null, ct);

    /// <summary>下载二进制资源（皮肤、披风），同时限制最大体积，避免异常响应占满内存。</summary>
    public static async Task<byte[]> DownloadBytesAsync(string url, int maxBytes, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await Client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new AuthHttpException(response.StatusCode, $"下载贴图失败（{(int)response.StatusCode}）。");
        if (response.Content.Headers.ContentLength is { } length && length > maxBytes)
            throw new AuthException("file_too_large", "下载的贴图文件过大。");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                throw new AuthException("file_too_large", "下载的贴图文件过大。");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    public static string Truncate(string? value, int max = 300)
    {
        var text = (value ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return text.Length <= max ? text : text[..max] + "…";
    }

    /// <summary>从 JSON 或纯文本错误响应中提取一段可读的错误说明。</summary>
    public static string ExtractErrorMessage(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in new[] { "errorMessage", "error_description", "message", "Message", "detail", "error" })
                {
                    if (!document.RootElement.TryGetProperty(key, out var node)) continue;
                    if (node.ValueKind == JsonValueKind.String)
                    {
                        var text = node.GetString();
                        if (!string.IsNullOrWhiteSpace(text)) return Truncate(text);
                    }
                }
            }
        }
        catch (JsonException)
        {
            // 非 JSON 响应按纯文本截断
        }
        return Truncate(body);
    }
}
