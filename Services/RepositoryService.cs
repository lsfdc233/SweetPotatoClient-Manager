using System.Net.Http;
using System.Text.Json;
using SweetPotatoManager.Services.Git;
using SweetPotatoManager.Services.Updates;

namespace SweetPotatoManager.Services;

public interface IUpdateSource
{
    Task<string> LatestAsync(CancellationToken ct);
    Task<Dictionary<string, Artifact>> TreeAsync(string commit, CancellationToken ct);
    Task DownloadAsync(Artifact file, string output, int attempt, Action<long, long?> report, CancellationToken ct);
}

public sealed class RepositoryService : IUpdateSource, IReleaseNotes
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(40) };

    public Task<string> LatestAsync(CancellationToken ct) => new GitStreamingService().GetLatestHashAsync(ct: ct);

    public async Task<IReadOnlyList<GitNote>> NotesAsync(string from, string target, CancellationToken ct)
    {
        if (!UpdateStore.IsOid(target)) throw new InvalidDataException("发布编号无效");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var compare = UpdateStore.IsOid(from) && !target.Equals(from, StringComparison.OrdinalIgnoreCase);
        var path = compare ? $"compare/{from}...{target}" : $"git/commits/{target}";
        using var doc = JsonDocument.Parse(await Http.GetByteArrayAsync(
            $"{AppInfo.ClientRepositoryApiFor(AppInfo.ActiveClientRepository)}/{path}", timeout.Token));
        var json = doc.RootElement;
        if (!compare) return GitNote.Read(json) is { } note ? [note] : [];
        return json.GetProperty("commits").EnumerateArray().Reverse().Select(GitNote.Read).OfType<GitNote>().ToArray();
    }

    public async Task<Dictionary<string, Artifact>> TreeAsync(string commit, CancellationToken ct)
    {
        var client = new GitSmartHttpClient(AppInfo.ActiveClientRepository);
        await client.DiscoverAsync(ct);
        if (!client.SupportsFilter)
            throw new IOException("上游未提供 Git 目录树过滤能力，已停止本次检查以避免全量下载。");

        var temp = Directory.CreateTempSubdirectory("sp-tree-");
        try
        {
            var fetch = await client.FetchAsync(commit, null, false, true, temp.FullName,
                filterBlobNone: true, ct: ct);
            using var store = fetch.Store;
            if (!store.TryGet(commit, out var head) || head.Type != GitObjectType.Commit)
                throw new MissingGitObjectException(commit);
            var resolver = new GitTreeResolver(store, temp.FullName);
            var tree = resolver.Resolve(GitCommitParser.ReadTreeSha(head.ReadBytes()));
            var result = tree.Values.Where(x => x.Mode is "100644" or "100755")
                .ToDictionary(x => x.Path, x => new Artifact(x.BlobSha, x.Path, commit), StringComparer.OrdinalIgnoreCase);
            if (result.TryGetValue("sweetpotato-release.json", out var descriptor))
            {
                var path = Path.Combine(temp.FullName, "release.json");
                await DownloadAsync(descriptor, path, 0, (_, _) => { }, ct);
                if (UpdateStore.Hash(path) != descriptor.Blob) throw new InvalidDataException("发布清单校验失败");
                var meta = JsonSerializer.Deserialize<Artifact[]>(await File.ReadAllTextAsync(path, ct), JsonSerializerOptions.Web)
                    ?? throw new InvalidDataException("发布清单为空");
                foreach (var item in meta)
                {
                    if (!result.TryGetValue(item.SourcePath, out var entry) || item.Blob != entry.Blob)
                        throw new InvalidDataException("发布清单与 Git 不一致 " + item.SourcePath);
                    result[item.SourcePath] = item with { Commit = commit, SourcePath = entry.SourcePath };
                }
            }
            if (resolver.Directories.TryGetValue("mods", out var mods))
                await FillModSizesAsync(result, mods, ct);
            return result;
        }
        finally { temp.Delete(true); }
    }

    // Only enrich known Git entries. An incomplete API page must never imply a deletion.
    private static async Task FillModSizesAsync(Dictionary<string, Artifact> files, string tree, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var json = JsonDocument.Parse(await Http.GetByteArrayAsync(
                $"{AppInfo.ClientRepositoryApiFor(AppInfo.ActiveClientRepository)}/git/trees/{tree}?per_page=1000", timeout.Token));
            foreach (var entry in json.RootElement.GetProperty("tree").EnumerateArray())
            {
                var key = "mods/" + entry.GetProperty("path").GetString();
                if (files.TryGetValue(key, out var file) && entry.GetProperty("sha").GetString() == file.Blob &&
                    entry.TryGetProperty("size", out var size) && size.TryGetInt64(out var bytes))
                    files[key] = file with { Size = bytes };
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            AppEnvironment.Log("未获取到 Mod 大小，下载时再确认 " + ex.Message);
        }
    }

    public static string RawUrl(Artifact file) => $"{AppInfo.ClientRepositoryApiFor(AppInfo.ActiveClientRepository)}/raw/" +
        string.Join("/", file.SourcePath.Split('/').Select(Uri.EscapeDataString)) + "?ref=" + file.Commit;

    public async Task DownloadAsync(Artifact file, string output, int attempt,
        Action<long, long?> report, CancellationToken ct)
    {
        if (!UpdateStore.IsOid(file.Commit)) throw new IOException("历史原件已丢失，无法从上游恢复");
        var url = RawUrl(file);
        if (attempt > 0 && file.Mirrors is { Length: > 0 } mirrors &&
            Uri.TryCreate(mirrors[(attempt - 1) % mirrors.Length], UriKind.Absolute, out var mirror)
            && mirror.Scheme == Uri.UriSchemeHttps) url = mirror.AbsoluteUri;
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? file.Size;
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var stream = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var buffer = new byte[131072];
        while (true)
        {
            idle.CancelAfter(TimeSpan.FromSeconds(45));
            var count = await input.ReadAsync(buffer, idle.Token);
            if (count == 0) break;
            await stream.WriteAsync(buffer.AsMemory(0, count), ct);
            report(stream.Position, total);
        }
        report(stream.Position, total);
    }
}
