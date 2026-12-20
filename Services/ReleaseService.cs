using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SweetPotatoManager.Services;

public static class ReleaseService
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(10),
    };

    private static readonly Regex VersionPattern =
        new(@"^v?(\d+)\.(\d+)\.(\d+)(?:-(\d+))?.*$", RegexOptions.Compiled);

    public static async Task<ManagerSnapshot> FetchLatestAsync(CancellationToken cancellationToken = default)
    {
        var errors = new List<string>();

        // 主仓库：GitHub。允许 GitHub API 被墙时通过 gh-proxy 再试一次。
        foreach (var api in new[]
                 {
                     AppInfo.ManagerMainReleaseApi,
                     AppInfo.GhProxyPrefix + AppInfo.ManagerMainReleaseApi,
                 })
        {
            try
            {
                var snapshot = await FetchFromApiAsync(api, cancellationToken);
                if (!string.IsNullOrWhiteSpace(snapshot.LatestTag))
                {
                    await AttachBackupAssetAsync(snapshot, cancellationToken);
                    return snapshot;
                }
                errors.Add("主仓库返回空 Release");
            }
            catch (Exception e)
            {
                errors.Add($"{api}：{e.Message}");
            }
        }

        // 备用仓库：Forgejo。
        try
        {
            var fallback = await FetchFromApiAsync(AppInfo.ManagerBackupReleaseApi, cancellationToken);
            if (!string.IsNullOrWhiteSpace(fallback.LatestTag)) return fallback;
            errors.Add("备用仓库返回空 Release");
        }
        catch (Exception e)
        {
            errors.Add("备用仓库：" + e.Message);
        }

        return new ManagerSnapshot
        {
            CurrentVersion = AppInfo.Version,
            Error = string.Join(Environment.NewLine, errors),
        };
    }

    private static async Task<ManagerSnapshot> FetchFromApiAsync(string api, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, api);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.UserAgent.ParseAdd("SweetPotatoClient-Manager/0.2");
        using var response = await Http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new IOException($"Release 接口 HTTP {(int)response.StatusCode}");
        }

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var root = json.RootElement;
        var tag = root.TryGetProperty("tag_name", out var tagNode) ? tagNode.GetString() ?? "" : "";
        var body = root.TryGetProperty("body", out var bodyNode) ? bodyNode.GetString() ?? "" : "";

        string assetName = "", assetUrl = "", sha = "";
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            var list = assets.EnumerateArray().Select(a =>
            {
                var name = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                var url = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? "" : "";
                return (Name: name, Url: url);
            }).ToList();

            var zip = list.FirstOrDefault(a =>
                a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                a.Name.Contains("manager", StringComparison.OrdinalIgnoreCase));
            var exe = list.FirstOrDefault(a =>
                a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                (a.Name.Contains("manager", StringComparison.OrdinalIgnoreCase) ||
                 a.Name.Contains("update", StringComparison.OrdinalIgnoreCase)));
            var selected = zip.Name != null ? zip : exe;
            assetName = selected.Name ?? "";
            assetUrl = selected.Url ?? "";

            var shaAsset = list.FirstOrDefault(a =>
                a.Name.Equals(assetName + ".sha256", StringComparison.OrdinalIgnoreCase));
            if (shaAsset.Url != null)
            {
                try
                {
                    var text = await Http.GetStringAsync(shaAsset.Url, ct);
                    sha = ParseSha256(text);
                }
                catch
                {
                    // SHA 资产不是必需，但存在时尽量读取
                }
            }
        }

        var snapshot = new ManagerSnapshot
        {
            CurrentVersion = AppInfo.Version,
            LatestTag = tag,
            Body = body,
            AssetName = assetName,
            AssetUrl = assetUrl,
            Sha256 = sha,
            UpdateAvailable = IsNewer(tag, AppInfo.Version),
        };
        if (!string.IsNullOrWhiteSpace(assetUrl))
        {
            snapshot.AssetUrls.Add(assetUrl);
            snapshot.AssetUrls.Add(AppInfo.GhProxyPrefix + assetUrl);
        }
        return snapshot;
    }

    /// <summary>主仓库检查成功后，再补一个备用仓库同 tag 的资产候选。</summary>
    private static async Task AttachBackupAssetAsync(ManagerSnapshot snapshot, CancellationToken ct)
    {
        try
        {
            var backup = await FetchFromApiAsync(AppInfo.ManagerBackupReleaseApi, ct);
            if (!string.Equals(backup.LatestTag, snapshot.LatestTag, StringComparison.OrdinalIgnoreCase))
                return;
            if (string.IsNullOrWhiteSpace(backup.AssetUrl)) return;
            if (!snapshot.AssetUrls.Contains(backup.AssetUrl))
                snapshot.AssetUrls.Add(backup.AssetUrl);
        }
        catch
        {
            // 备用仓库不可用时保持主仓库候选
        }
    }

    public static async Task<string> DownloadAsync(
        string url,
        string target,
        IProgress<(long Done, long Total)>? progress,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target) ?? AppEnvironment.TempRoot);
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new IOException($"下载失败：HTTP {(int)response.StatusCode}");
        }
        var total = response.Content.Headers.ContentLength ?? -1;
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var output = File.Create(target);
        using var sha = SHA256.Create();
        var buffer = new byte[64 * 1024];
        long done = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            sha.TransformBlock(buffer, 0, read, null, 0);
            done += read;
            progress?.Report((done, total));
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha.Hash ?? Array.Empty<byte>()).ToLowerInvariant();
    }

    public static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    public static string ParseSha256(string text)
    {
        var match = Regex.Match(text, @"\b([0-9a-fA-F]{64})\b");
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() : "";
    }

    public static bool IsNewer(string candidate, string current) => Compare(candidate, current) > 0;

    public static int Compare(string left, string right)
    {
        static int[] Parse(string value)
        {
            var match = VersionPattern.Match(value ?? "");
            if (!match.Success) return new[] { 0, 0, 0, 0 };
            return new[]
            {
                int.Parse(match.Groups[1].Value),
                int.Parse(match.Groups[2].Value),
                int.Parse(match.Groups[3].Value),
                match.Groups[4].Success ? int.Parse(match.Groups[4].Value) : 0,
            };
        }
        var a = Parse(left);
        var b = Parse(right);
        for (var i = 0; i < 4; i++)
        {
            if (a[i] != b[i]) return a[i].CompareTo(b[i]);
        }
        return 0;
    }

    /// <summary>
    /// 尝试主仓库直连、gh-proxy 加速、备用仓库；失败自动切换下一个 URL。
    /// </summary>
    public static async Task<bool> ApplyFolderUpdateAsync(
        ManagerSnapshot snapshot,
        IProgress<(long Done, long Total)>? progress,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(snapshot.AssetName) ||
            !snapshot.AssetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("当前 Release 没有 WinUI 目录 zip 资产，无法自动更新。");
        }

        Directory.CreateDirectory(AppEnvironment.TempRoot);
        var zip = Path.Combine(AppEnvironment.TempRoot, snapshot.AssetName);
        IEnumerable<string> urls = snapshot.AssetUrls.Count > 0
            ? snapshot.AssetUrls
            : new[] { snapshot.AssetUrl };
        Exception? last = null;
        foreach (var url in urls.Where(u => !string.IsNullOrWhiteSpace(u)))
        {
            try
            {
                if (File.Exists(zip)) File.Delete(zip);
                AppEnvironment.Log("Manager 更新下载：" + url);
                var hash = await DownloadAsync(url, zip, progress, cancellationToken);
                if (!string.IsNullOrWhiteSpace(snapshot.Sha256) &&
                    !hash.Equals(snapshot.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(zip);
                    throw new InvalidOperationException("SHA-256 校验失败。");
                }
                if (InstallZip(zip, snapshot.LatestTag)) return true;
            }
            catch (Exception e)
            {
                last = e;
                AppEnvironment.Log("Manager 更新源失败：" + url + "：" + e.Message);
            }
        }

        throw new IOException("所有 Manager 更新源均失败：" + (last?.Message ?? "无可用 URL"));
    }

    private static bool InstallZip(string zip, string tag)
    {
        var staging = Path.Combine(AppEnvironment.TempRoot, "extract-" + Guid.NewGuid().ToString("N"));
        ZipFile.ExtractToDirectory(zip, staging, true);
        var extractedExe = Path.Combine(staging, "SweetPotato Manager.exe");
        if (!File.Exists(extractedExe))
        {
            throw new InvalidOperationException("更新 zip 根目录缺少 SweetPotato Manager.exe。");
        }

        var currentExe = AppEnvironment.SelfExe;
        var currentDir = Path.GetDirectoryName(currentExe) ?? AppContext.BaseDirectory;
        var script = Path.Combine(AppEnvironment.TempRoot, "apply-winui-update.ps1");
        var pid = Environment.ProcessId;
        var log = AppEnvironment.LogPath;
        File.WriteAllText(script, $$"""
            $ErrorActionPreference = 'Stop'
            Start-Sleep -Milliseconds 700
            try {
                Wait-Process -Id {{pid}} -Timeout 120 -ErrorAction SilentlyContinue
                Start-Sleep -Milliseconds 300
                robocopy "{{staging}}" "{{currentDir}}" /MIR /XD "{{currentDir}}\Config" /NFL /NDL /NJH /NJS /NC /NS | Out-Null
                Start-Process -FilePath "{{currentExe}}" -WorkingDirectory "{{currentDir}}"
                Add-Content -LiteralPath "{{log}}" -Value "[{{DateTime.Now:yyyy-MM-dd HH:mm:ss}}] WinUI update applied: {{tag}}"
            } catch {
                Add-Content -LiteralPath "{{log}}" -Value "[{{DateTime.Now:yyyy-MM-dd HH:mm:ss}}] WinUI update failed: $_"
            }
            """, Encoding.UTF8);

        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{script}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        return true;
    }
}
