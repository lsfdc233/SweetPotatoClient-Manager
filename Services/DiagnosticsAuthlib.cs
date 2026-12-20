using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SweetPotatoManager.Services.Diagnostics;

/// <summary>authlib-injector 下载/配置参数。默认使用官方 latest.json 与镜像，自动下载到管理器配置目录。</summary>
public sealed class AuthlibInjectorOptions
{
    /// <summary>自动下载时的目标 JAR 路径（Config/authlib-injector/authlib-injector.jar）。</summary>
    public string ManagedJarPath { get; init; } = "";
    /// <summary>用户指定的本地 JAR；非空时不再自动下载（显式配置不回退）。</summary>
    public string? JarPath { get; init; }
    public string? Sha256 { get; init; }
    /// <summary>覆盖 latest.json 地址（自测/私有镜像）；为空时使用官方 + 镜像。</summary>
    public string? ArtifactInfoUrl { get; init; }
    /// <summary>直接指定下载地址（必须同时提供 sha256）。</summary>
    public string? DownloadUrl { get; init; }
    public bool AutoDownload { get; init; } = true;
    public string? ConfigError { get; init; }
}

public static class AuthlibInjectorDefaults
{
    public const string ArtifactInfoUrl = "https://authlib-injector.yushi.moe/artifact/latest.json";
    public const string MirrorArtifactInfoUrl = "https://bmclapi2.bangbang93.com/mirrors/authlib-injector/artifact/latest.json";
}

/// <summary>
/// 读取 Config/authlib-injector.json（可选）：jarPath / sha256 / artifactInfoUrl / downloadUrl / autoDownload。
/// 所有字段都可省略；配置无效时返回 ConfigError，由启动预检报告而不是忽略。
/// </summary>
public static class AuthlibInjectorSettings
{
    public const string ConfigFileName = "authlib-injector.json";

    public static AuthlibInjectorOptions Load(string configDirectory)
    {
        var managed = Path.Combine(configDirectory, "authlib-injector", "authlib-injector.jar");
        var file = Path.Combine(configDirectory, ConfigFileName);
        if (!File.Exists(file)) return new AuthlibInjectorOptions { ManagedJarPath = managed };
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException("根节点不是 JSON 对象。");
            string? Read(string name)
            {
                if (!root.TryGetProperty(name, out var value)) return null;
                if (value.ValueKind == JsonValueKind.String) return value.GetString();
                if (value.ValueKind == JsonValueKind.Null) return null;
                throw new JsonException("字段 " + name + " 应为字符串。");
            }
            var autoDownload = true;
            if (root.TryGetProperty("autoDownload", out var autoNode))
            {
                if (autoNode.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    autoDownload = autoNode.GetBoolean();
                else
                    throw new JsonException("字段 autoDownload 应为布尔值。");
            }
            var jar = (Read("jarPath") ?? "").Trim();
            if (jar.Length > 0 && !Path.IsPathRooted(jar)) jar = Path.Combine(configDirectory, jar);
            if (jar.Length > 0) jar = Path.GetFullPath(jar);
            return new AuthlibInjectorOptions
            {
                ManagedJarPath = managed,
                JarPath = jar.Length > 0 ? jar : null,
                Sha256 = Clean(Read("sha256")),
                ArtifactInfoUrl = Clean(Read("artifactInfoUrl")),
                DownloadUrl = Clean(Read("downloadUrl")),
                AutoDownload = autoDownload,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                       or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            return new AuthlibInjectorOptions
            {
                ManagedJarPath = managed,
                ConfigError = "读取 " + ConfigFileName + " 失败：" + ex.Message,
            };
        }
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>authlib-injector JAR 的 SHA-256 与结构校验。</summary>
public static class AuthlibInjectorInspector
{
    public static string Sha256Hex(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>校验文件是可读的 JAR（ZIP 且包含非空 META-INF/MANIFEST.MF）；有效返回 null。</summary>
    public static string? ValidateJarFile(string path)
    {
        var info = new FileInfo(path);
        if (info.Length > 32L * 1024 * 1024) return "JAR 文件过大（" + info.Length + " 字节）";
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return ValidateJarBytes(memory.ToArray());
    }

    public static string? ValidateJarBytes(byte[] bytes)
    {
        try
        {
            using var archive = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
            var manifest = archive.Entries.FirstOrDefault(entry =>
                string.Equals(entry.FullName, "META-INF/MANIFEST.MF", StringComparison.OrdinalIgnoreCase));
            if (manifest is null) return "JAR 缺少 META-INF/MANIFEST.MF";
            using var reader = new StreamReader(manifest.Open(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var buffer = new char[64 * 1024];
            var count = reader.ReadBlock(buffer, 0, buffer.Length);
            var text = new string(buffer, 0, count);
            return string.IsNullOrWhiteSpace(text) ? "JAR 的 META-INF/MANIFEST.MF 为空" : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
        {
            return "不是有效的 JAR/ZIP 文件（" + ex.Message + "）";
        }
    }
}

public sealed class AuthlibInjectorProvision
{
    public string JarPath { get; init; } = "";
    public string Sha256 { get; init; } = "";
    public string ExpectedSha256 { get; init; } = "";
    public string Version { get; init; } = "";
    public bool Downloaded { get; init; }
    public string? ErrorKind { get; init; }
    public string? ErrorMessage { get; init; }
    public string? ErrorPath { get; init; }
    public bool Ok => ErrorKind == null;

    public static AuthlibInjectorProvision Fail(string kind, string message, string? path = null) =>
        new() { ErrorKind = kind, ErrorMessage = message, ErrorPath = path };
}

/// <summary>
/// 获取并校验 authlib-injector JAR：支持显式本地 JAR（可选 SHA-256）、自动下载（latest.json → download_url，
/// 官方失败回退镜像）与 SHA-256/结构校验。下载或校验失败返回明确错误，绝不写入或使用未校验的 JAR。
/// 目标大小与流程参考 PCL-CE 的 authlib-injector 下载逻辑。
/// </summary>
public static class AuthlibInjectorProvisioner
{
    private static readonly HttpClient Http = CreateClient();
    private const int MaxMetadataBytes = 1024 * 1024;
    private const int MaxJarBytes = 16 * 1024 * 1024;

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

    public static async Task<AuthlibInjectorProvision> EnsureAsync(AuthlibInjectorOptions options,
        CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(options.ConfigError))
            return AuthlibInjectorProvision.Fail(LaunchAuthIssueKinds.AuthlibConfigInvalid, options.ConfigError!, null);
        if (!string.IsNullOrWhiteSpace(options.JarPath))
            return await EnsureExplicitAsync(options.JarPath!, options.Sha256, ct).ConfigureAwait(false);
        var managed = (options.ManagedJarPath ?? "").Trim();
        if (managed.Length == 0)
            return AuthlibInjectorProvision.Fail(LaunchAuthIssueKinds.AuthlibConfigInvalid,
                "未配置 authlib-injector JAR 路径（authlib-injector.json 无效）。", null);
        if (File.Exists(managed)) return await VerifyManagedAsync(managed, options.Sha256, ct).ConfigureAwait(false);
        if (!options.AutoDownload)
            return AuthlibInjectorProvision.Fail(LaunchAuthIssueKinds.AuthlibJarMissing,
                "缺少 authlib-injector JAR：" + managed +
                "（已禁用自动下载；请将 JAR 放到该位置，或在 Config/authlib-injector.json 中配置 jarPath）", managed);
        return await DownloadManagedAsync(managed, options, ct).ConfigureAwait(false);
    }

    private static async Task<AuthlibInjectorProvision> EnsureExplicitAsync(string path, string? sha256,
        CancellationToken ct)
    {
        if (!File.Exists(path))
            return AuthlibInjectorProvision.Fail(LaunchAuthIssueKinds.AuthlibJarMissing,
                "找不到配置的 authlib-injector JAR：" + path, path);
        if (new FileInfo(path).Length > MaxJarBytes)
            return AuthlibInjectorProvision.Fail(LaunchAuthIssueKinds.AuthlibJarInvalid,
                "authlib-injector JAR 文件过大：" + path, path);
        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return AuthlibInjectorProvision.Fail(LaunchAuthIssueKinds.AuthlibJarUnreadable,
                "无法读取 authlib-injector JAR：" + path + "（" + ex.Message + "）", path);
        }
        var actual = AuthlibInjectorInspector.Sha256Hex(bytes);
        var expected = (sha256 ?? "").Trim();
        if (expected.Length > 0 && !actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            return AuthlibInjectorProvision.Fail(LaunchAuthIssueKinds.AuthlibJarHashMismatch,
                $"authlib-injector JAR SHA-256 不匹配：{path}（期望 {expected}，实际 {actual}）", path);
        var invalid = AuthlibInjectorInspector.ValidateJarBytes(bytes);
        if (invalid != null)
            return AuthlibInjectorProvision.Fail(LaunchAuthIssueKinds.AuthlibJarInvalid,
                "authlib-injector JAR 无效：" + path + "（" + invalid + "）", path);
        return new AuthlibInjectorProvision
        {
            JarPath = path,
            Sha256 = actual,
            ExpectedSha256 = expected.Length > 0 ? expected : actual,
            Downloaded = false,
        };
    }

    private static async Task<AuthlibInjectorProvision> VerifyManagedAsync(string path, string? sha256,
        CancellationToken ct)
    {
        if (new FileInfo(path).Length > MaxJarBytes)
            return AuthlibInjectorProvision.Fail(LaunchAuthIssueKinds.AuthlibJarInvalid,
                "authlib-injector JAR 文件过大：" + path, path);
        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return AuthlibInjectorProvision.Fail(LaunchAuthIssueKinds.AuthlibJarUnreadable,
                "无法读取 authlib-injector JAR：" + path + "（" + ex.Message + "）", path);
        }
        var actual = AuthlibInjectorInspector.Sha256Hex(bytes);
        var installed = ReadInstalledInfo(path);
        var expected = (sha256 ?? "").Trim();
        if (expected.Length == 0) expected = installed?.Sha256 ?? "";
        if (expected.Length > 0 && !actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            return AuthlibInjectorProvision.Fail(LaunchAuthIssueKinds.AuthlibJarHashMismatch,
                $"本地 authlib-injector JAR 校验失败：{path}（记录 {expected}，实际 {actual}）。文件可能已损坏或被修改，请删除后重新下载。",
                path);
        var invalid = AuthlibInjectorInspector.ValidateJarBytes(bytes);
        if (invalid != null)
            return AuthlibInjectorProvision.Fail(LaunchAuthIssueKinds.AuthlibJarInvalid,
                "authlib-injector JAR 无效：" + path + "（" + invalid + "）", path);
        return new AuthlibInjectorProvision
        {
            JarPath = path,
            Sha256 = actual,
            ExpectedSha256 = expected.Length > 0 ? expected : actual,
            Version = installed?.Version ?? "",
            Downloaded = false,
        };
    }

    private static async Task<AuthlibInjectorProvision> DownloadManagedAsync(string managed,
        AuthlibInjectorOptions options, CancellationToken ct)
    {
        string downloadUrl;
        string expectedSha;
        string version;
        if (!string.IsNullOrWhiteSpace(options.DownloadUrl))
        {
            downloadUrl = options.DownloadUrl!.Trim();
            expectedSha = (options.Sha256 ?? "").Trim();
            if (expectedSha.Length == 0)
                return AuthlibInjectorProvision.Fail(LaunchAuthIssueKinds.AuthlibConfigInvalid,
                    "配置了 downloadUrl 但没有配置 sha256，无法校验下载的 authlib-injector JAR。", managed);
            if (!IsHttpUrl(downloadUrl))
                return AuthlibInjectorProvision.Fail(LaunchAuthIssueKinds.AuthlibConfigInvalid,
                    "downloadUrl 必须是 http(s) 地址：" + downloadUrl, managed);
            version = "";
        }
        else
        {
            var infoUrls = string.IsNullOrWhiteSpace(options.ArtifactInfoUrl)
                ? new List<string> { AuthlibInjectorDefaults.ArtifactInfoUrl, AuthlibInjectorDefaults.MirrorArtifactInfoUrl }
                : new List<string> { options.ArtifactInfoUrl!.Trim() };
            var infoErrors = new List<string>();
            downloadUrl = "";
            expectedSha = "";
            version = "";
            foreach (var infoUrl in infoUrls)
            {
                try
                {
                    if (!IsHttpUrl(infoUrl)) throw new InvalidDataException("不是 http(s) 地址。");
                    var infoJson = await GetTextAsync(infoUrl, MaxMetadataBytes, ct).ConfigureAwait(false);
                    using var document = JsonDocument.Parse(infoJson);
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("latest.json 不是对象。");
                    downloadUrl = root.TryGetProperty("download_url", out var downloadNode) &&
                                  downloadNode.ValueKind == JsonValueKind.String
                        ? (downloadNode.GetString() ?? "").Trim()
                        : "";
                    expectedSha = root.TryGetProperty("checksums", out var checksums) &&
                                  checksums.ValueKind == JsonValueKind.Object &&
                                  checksums.TryGetProperty("sha256", out var shaNode) &&
                                  shaNode.ValueKind == JsonValueKind.String
                        ? (shaNode.GetString() ?? "").Trim()
                        : "";
                    version = root.TryGetProperty("version", out var versionNode) &&
                              versionNode.ValueKind == JsonValueKind.String
                        ? (versionNode.GetString() ?? "").Trim()
                        : "";
                    if (downloadUrl.Length == 0 || expectedSha.Length == 0)
                        throw new InvalidDataException("latest.json 缺少 download_url 或 checksums.sha256。");
                    break;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                                           (ex is HttpRequestException or IOException or JsonException
                                               or InvalidDataException or TaskCanceledException))
                {
                    infoErrors.Add(infoUrl + "：" + ex.Message);
                    downloadUrl = "";
                }
            }
            if (downloadUrl.Length == 0)
                return AuthlibInjectorProvision.Fail(LaunchAuthIssueKinds.AuthlibJarDownloadFailed,
                    "获取 authlib-injector 下载信息失败（已尝试 " + string.Join("、", infoUrls) + "）：" +
                    string.Join("；", infoErrors), managed);
        }

        var candidates = new List<string> { downloadUrl };
        if (string.IsNullOrWhiteSpace(options.ArtifactInfoUrl))
        {
            var mirror = downloadUrl.Replace("authlib-injector.yushi.moe",
                "bmclapi2.bangbang93.com/mirrors/authlib-injector", StringComparison.OrdinalIgnoreCase);
            if (!mirror.Equals(downloadUrl, StringComparison.OrdinalIgnoreCase)) candidates.Add(mirror);
        }
        var downloadErrors = new List<string>();
        byte[]? bytes = null;
        foreach (var url in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!IsHttpUrl(url)) throw new InvalidDataException("不是 http(s) 地址。");
                bytes = await GetBytesAsync(url, MaxJarBytes, ct).ConfigureAwait(false);
                break;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                                       (ex is HttpRequestException or IOException or InvalidDataException
                                           or TaskCanceledException))
            {
                downloadErrors.Add(url + "：" + ex.Message);
            }
        }
        if (bytes == null)
            return AuthlibInjectorProvision.Fail(LaunchAuthIssueKinds.AuthlibJarDownloadFailed,
                "下载 authlib-injector JAR 失败：" + string.Join("；", downloadErrors), managed);
        var actual = AuthlibInjectorInspector.Sha256Hex(bytes);
        if (!actual.Equals(expectedSha, StringComparison.OrdinalIgnoreCase))
            return AuthlibInjectorProvision.Fail(LaunchAuthIssueKinds.AuthlibJarHashMismatch,
                $"下载的 authlib-injector JAR SHA-256 不匹配：期望 {expectedSha}，实际 {actual}。已放弃安装。", managed);
        var invalid = AuthlibInjectorInspector.ValidateJarBytes(bytes);
        if (invalid != null)
            return AuthlibInjectorProvision.Fail(LaunchAuthIssueKinds.AuthlibJarInvalid,
                "下载的 authlib-injector JAR 无效：" + invalid, managed);

        try
        {
            var directory = Path.GetDirectoryName(managed);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var temp = managed + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temp, bytes, ct).ConfigureAwait(false);
                File.Move(temp, managed, true);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
            WriteInstalledInfo(managed, new InstalledInfo
            {
                Sha256 = actual,
                Version = version,
                Source = downloadUrl,
                InstalledAt = DateTimeOffset.Now.ToString("O"),
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return AuthlibInjectorProvision.Fail(LaunchAuthIssueKinds.AuthlibJarDownloadFailed,
                "写入 authlib-injector JAR 失败：" + ex.Message, managed);
        }
        return new AuthlibInjectorProvision
        {
            JarPath = managed,
            Sha256 = actual,
            ExpectedSha256 = expectedSha,
            Version = version,
            Downloaded = true,
        };
    }

    private static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static async Task<string> GetTextAsync(string url, int maxBytes, CancellationToken ct)
    {
        var bytes = await GetBytesAsync(url, maxBytes, ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(bytes);
    }

    private static async Task<byte[]> GetBytesAsync(string url, int maxBytes, CancellationToken ct)
    {
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException("HTTP " + (int)response.StatusCode);
        if (response.Content.Headers.ContentLength is { } length && length > maxBytes)
            throw new InvalidDataException("响应过大。");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes) throw new InvalidDataException("响应过大。");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static string SidecarPath(string jarPath) => jarPath + ".meta.json";

    private static InstalledInfo? ReadInstalledInfo(string jarPath)
    {
        try
        {
            var file = SidecarPath(jarPath);
            if (!File.Exists(file)) return null;
            return JsonSerializer.Deserialize<InstalledInfo>(File.ReadAllText(file),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static void WriteInstalledInfo(string jarPath, InstalledInfo info)
    {
        try
        {
            File.WriteAllText(SidecarPath(jarPath),
                JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 记录文件只是加速/版本信息；JAR 本身已通过 SHA-256 校验。缺失时下次只做结构校验。
        }
    }

    private sealed class InstalledInfo
    {
        public string Sha256 { get; set; } = "";
        public string Version { get; set; } = "";
        public string Source { get; set; } = "";
        public string InstalledAt { get; set; } = "";
    }
}
