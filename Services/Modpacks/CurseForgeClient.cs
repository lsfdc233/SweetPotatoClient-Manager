using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace SweetPotatoManager.Services.Modpacks;

/// <summary>CurseForge manifest.json 中的一个文件引用。</summary>
public sealed record CurseForgeRef(string ProjectId, string FileId, bool Required);

public sealed class CurseForgeFileInfo
{
    public string Id { get; init; } = "";
    public string ModId { get; init; } = "";
    public string FileName { get; init; } = "";
    public string? DisplayName { get; init; }
    public long? FileLength { get; init; }
    public string? Sha1 { get; init; }
    public string? DownloadUrl { get; init; }
    public bool Available { get; init; } = true;
    public string? ClassId { get; init; }
    public string? WebsiteUrl { get; init; }
    public string? ProjectSlug { get; init; }
    public IReadOnlyList<string> Modules { get; init; } = [];
}

public sealed class CurseForgeResolution
{
    public bool Available { get; init; } = true;
    public string? Reason { get; init; }
    public Dictionary<string, CurseForgeFileInfo> Files { get; } = new(StringComparer.Ordinal);
    public List<string> Warnings { get; } = [];
}

public interface ICurseForgeResolver
{
    Task<CurseForgeResolution> ResolveAsync(IReadOnlyList<CurseForgeRef> refs, CancellationToken ct);
}

/// <summary>
/// CurseForge 官方 REST API v1 客户端：POST /mods/files 解析精确文件，POST /mods 读取项目分类。
/// API Key 只从环境变量 CURSEFORGE_API_KEY（兼容 CF_API_KEY）读取，不写入配置或日志；
/// 接口地址可通过 CURSEFORGE_API_BASE 覆盖（镜像/测试）。
/// </summary>
public sealed class CurseForgeApiClient : ICurseForgeResolver, IDisposable
{
    public const string KeyVariable = "CURSEFORGE_API_KEY";
    public const string BaseVariable = "CURSEFORGE_API_BASE";
    private const string DefaultBase = "https://api.curseforge.com/v1/";

    private readonly string _key;
    private readonly Uri _base;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private bool _disposed;

    public CurseForgeApiClient(string? apiKey = null, string? baseUrl = null, HttpMessageHandler? handler = null)
    {
        _key = (apiKey ?? Environment.GetEnvironmentVariable(KeyVariable) ??
            Environment.GetEnvironmentVariable("CF_API_KEY") ?? "").Trim();
        var configured = (baseUrl ?? Environment.GetEnvironmentVariable(BaseVariable) ?? "").Trim();
        var address = configured.Length == 0 ? DefaultBase : configured.TrimEnd('/') + "/";
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new InvalidOperationException($"{BaseVariable} 不是有效的 HTTP(S) 地址");
        _base = uri;
        _http = handler == null
            ? new HttpClient { Timeout = TimeSpan.FromSeconds(45) }
            : new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(45) };
        _ownsHttp = true;
    }

    public bool HasKey => _key.Length > 0;

    public async Task<CurseForgeResolution> ResolveAsync(IReadOnlyList<CurseForgeRef> refs, CancellationToken ct)
    {
        if (refs.Count == 0) return new();
        if (_key.Length == 0)
            return new()
            {
                Available = false,
                Reason = $"未设置 {KeyVariable}，无法通过 CurseForge 官方接口解析精确文件；可打开官方页面查看，或设置环境变量后重新解析"
            };

        var result = new CurseForgeResolution();
        var files = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var chunks = refs.Select(x => x.FileId).Where(x => long.TryParse(x, out _))
            .Select(long.Parse).Distinct().Chunk(100).ToArray();
        foreach (var chunk in chunks)
        {
            ct.ThrowIfCancellationRequested();
            using var document = await PostJsonAsync("mods/files",
                JsonSerializer.Serialize(new { fileIds = chunk }), ct).ConfigureAwait(false);
            if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                throw new IOException("CurseForge 接口返回了无法识别的文件列表");
            foreach (var item in data.EnumerateArray())
            {
                var id = Text(item, "id");
                if (id != null) files[id] = item.Clone();
            }
        }

        var modIds = files.Values.Select(x => Text(x, "modId")).OfType<string>()
            .Distinct(StringComparer.Ordinal).ToArray();
        var projects = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (modIds.Length > 0)
        {
            try
            {
                foreach (var chunk in modIds.Chunk(100))
                {
                    ct.ThrowIfCancellationRequested();
                    using var document = await PostJsonAsync("mods",
                        JsonSerializer.Serialize(new { modIds = chunk.Select(long.Parse).ToArray() }), ct).ConfigureAwait(false);
                    if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                        continue;
                    foreach (var item in data.EnumerateArray())
                    {
                        var id = Text(item, "id");
                        if (id != null) projects[id] = item.Clone();
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is IOException or HttpRequestException or JsonException)
            {
                // 项目信息只用于更准确地判断目标目录；失败时退回文件模块/扩展名判断。
                result.Warnings.Add("读取 CurseForge 项目分类失败：" + ex.Message);
            }
        }

        foreach (var (id, file) in files)
        {
            var modId = Text(file, "modId") ?? "";
            projects.TryGetValue(modId, out var project);
            var hashes = new List<KeyValuePair<int, string>>();
            if (file.TryGetProperty("hashes", out var array) && array.ValueKind == JsonValueKind.Array)
                foreach (var hash in array.EnumerateArray())
                {
                    var value = Text(hash, "value");
                    if (value == null) continue;
                    if (hash.TryGetProperty("algo", out var algo) && algo.TryGetInt32(out var a))
                        hashes.Add(new(a, value));
                }
            var modules = new List<string>();
            if (file.TryGetProperty("modules", out var moduleArray) && moduleArray.ValueKind == JsonValueKind.Array)
                foreach (var module in moduleArray.EnumerateArray())
                {
                    var name = Text(module, "name");
                    if (!string.IsNullOrWhiteSpace(name)) modules.Add(name);
                }
            var fileName = Text(file, "fileName") ?? "";
            result.Files[id] = new CurseForgeFileInfo
            {
                Id = id,
                ModId = modId,
                FileName = fileName,
                DisplayName = Text(file, "displayName"),
                FileLength = Number(file, "fileLength"),
                Sha1 = hashes.FirstOrDefault(x => x.Key == 1).Value,
                DownloadUrl = Text(file, "downloadUrl"),
                Available = !(file.TryGetProperty("isAvailable", out var available) && available.ValueKind == JsonValueKind.False),
                ClassId = project.ValueKind == JsonValueKind.Object ? Text(project, "classId") : null,
                WebsiteUrl = project.ValueKind == JsonValueKind.Object &&
                             project.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Object
                    ? Text(links, "websiteUrl") : null,
                ProjectSlug = project.ValueKind == JsonValueKind.Object ? Text(project, "slug") : null,
                Modules = modules
            };
        }
        return result;
    }

    private async Task<JsonDocument> PostJsonAsync(string relative, string body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_base, relative));
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("x-api-key", _key);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new IOException("无法连接 CurseForge 接口：" + ex.Message, ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new IOException("CurseForge 接口请求超时", ex);
        }
        using (response)
        {
            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var hint = (int)response.StatusCode switch
                {
                    401 or 403 => "，请检查 CURSEFORGE_API_KEY 是否有效",
                    404 => "，接口或文件不存在",
                    429 => "，请求过于频繁，请稍后重试",
                    _ => ""
                };
                throw new IOException($"CurseForge 接口返回 {(int)response.StatusCode}{hint}");
            }
            try
            {
                return JsonDocument.Parse(bytes);
            }
            catch (JsonException ex)
            {
                throw new IOException("CurseForge 接口返回了无法解析的数据：" + ex.Message, ex);
            }
        }
    }

    private static string? Text(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private static long? Number(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsHttp) _http.Dispose();
    }
}
