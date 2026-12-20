using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace SweetPotatoManager.Services;

/// <summary>
/// Microsoft 账号的 Minecraft Services 操作（参考 PCL-CE 的 MicrosoftAccountService）：
/// 读取档案/皮肤/披风、上传皮肤、设置披风、检查并修改玩家名。
/// 所有方法接收现成的 Minecraft 访问令牌；401 刷新重试由 PlayerAccountService 统一处理。
/// </summary>
public static class MicrosoftAccountService
{
    private static string ServicesRoot => AuthEndpoints.MinecraftServices.TrimEnd('/');

    public static async Task<MinecraftProfileInfo> GetProfileAsync(string accessToken, CancellationToken ct = default)
    {
        var response = await AuthHttp.GetAsync(ServicesRoot + "/minecraft/profile", accessToken, ct)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new AuthException("profile_not_created",
                "该 Microsoft 账户尚未创建 Minecraft Java 版档案，请先在官方启动器或 minecraft.net 创建玩家名。");
        EnsureSuccess(response, "获取 Minecraft 档案");
        return ParseProfile(response.Body);
    }

    public static async Task UploadSkinAsync(string accessToken, byte[] pngContent, string fileName, bool slim,
        CancellationToken ct = default)
    {
        using var multipart = new MultipartFormDataContent();
        multipart.Add(new StringContent(slim ? "slim" : "classic"), "variant");
        var file = new ByteArrayContent(pngContent);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        multipart.Add(file, "file", fileName);
        var response = await AuthHttp.SendAsync(HttpMethod.Post, ServicesRoot + "/minecraft/profile/skins",
                multipart, accessToken, ct)
            .ConfigureAwait(false);
        EnsureSuccess(response, "上传 Minecraft 皮肤");
    }

    /// <summary>设置当前披风；capeId 为 null 或空时移除披风。</summary>
    public static async Task SetCapeAsync(string accessToken, string? capeId, CancellationToken ct = default)
    {
        var url = ServicesRoot + "/minecraft/profile/capes/active";
        var response = string.IsNullOrWhiteSpace(capeId)
            ? await AuthHttp.SendAsync(HttpMethod.Delete, url, null, accessToken, ct).ConfigureAwait(false)
            : await AuthHttp.SendJsonAsync(HttpMethod.Put, url, new { capeId = capeId!.Trim() }, accessToken, ct)
                .ConfigureAwait(false);
        EnsureSuccess(response, string.IsNullOrWhiteSpace(capeId) ? "移除 Minecraft 披风" : "设置 Minecraft 披风");
    }

    /// <summary>查询玩家名是否可用，返回服务端状态字符串（AVAILABLE / DUPLICATE / NOT_ALLOWED）。</summary>
    public static async Task<string?> CheckNameAvailableAsync(string accessToken, string name,
        CancellationToken ct = default)
    {
        var response = await AuthHttp.GetAsync(
                ServicesRoot + "/minecraft/profile/name/" + Uri.EscapeDataString(name) + "/available",
                accessToken, ct)
            .ConfigureAwait(false);
        EnsureSuccess(response, "检查 Minecraft 玩家名");
        try
        {
            using var document = JsonDocument.Parse(response.Body);
            return document.RootElement.TryGetProperty("status", out var status) &&
                   status.ValueKind == JsonValueKind.String
                ? status.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>修改 Minecraft 玩家名，返回服务端确认后的名称。</summary>
    public static async Task<string> RenameAsync(string accessToken, string name, CancellationToken ct = default)
    {
        var response = await AuthHttp.SendJsonAsync(HttpMethod.Put,
                ServicesRoot + "/minecraft/profile/name/" + Uri.EscapeDataString(name), new { }, accessToken, ct)
            .ConfigureAwait(false);
        EnsureSuccess(response, "修改 Minecraft 玩家名");
        try
        {
            using var document = JsonDocument.Parse(response.Body);
            return document.RootElement.TryGetProperty("name", out var value) &&
                   value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
                ? value.GetString()!
                : name;
        }
        catch (JsonException)
        {
            return name;
        }
    }

    private static void EnsureSuccess(AuthHttpResponse response, string action)
    {
        if (response.IsSuccess) return;
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new AuthHttpException(response.StatusCode,
                "Minecraft 登录凭据已失效，请刷新登录或退出后重新登录。");
        var detail = AuthHttp.ExtractErrorMessage(response.Body);
        var message = $"{action}失败（{(int)response.StatusCode}）" +
                      (string.IsNullOrWhiteSpace(detail) ? "。" : "：" + detail);
        throw new AuthHttpException(response.StatusCode, message);
    }

    private static MinecraftProfileInfo ParseProfile(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var profile = new MinecraftProfileInfo
            {
                Id = GetString(root, "id") ?? "",
                Name = GetString(root, "name") ?? "",
            };
            if (root.TryGetProperty("skins", out var skins) && skins.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in skins.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var variant = GetString(item, "variant");
                    profile.Skins.Add(new MinecraftSkinInfo
                    {
                        Id = GetString(item, "id") ?? "",
                        State = GetString(item, "state") ?? "",
                        Url = GetString(item, "url") ?? "",
                        Variant = string.Equals(variant, "slim", StringComparison.OrdinalIgnoreCase)
                            ? "slim"
                            : "classic",
                    });
                }
            }
            if (root.TryGetProperty("capes", out var capes) && capes.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in capes.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    profile.Capes.Add(new MinecraftCapeInfo
                    {
                        Id = GetString(item, "id") ?? "",
                        State = GetString(item, "state") ?? "",
                        Url = GetString(item, "url") ?? "",
                        Alias = GetString(item, "alias") ?? "",
                    });
                }
            }
            return profile;
        }
        catch (JsonException ex)
        {
            throw new AuthException("invalid_response", "Minecraft 档案响应无法解析。", ex);
        }
    }

    private static string? GetString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
