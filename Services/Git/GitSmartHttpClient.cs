using System.Net.Http;
using System.Text;

namespace SweetPotatoManager.Services.Git;

public sealed class GitRefInfo
{
    public string Sha { get; init; } = "";
    public string Name { get; init; } = "";
    public string SymrefTarget { get; init; } = "";
}

public sealed class GitFetchResult
{
    public string Commit { get; init; } = "";
    public GitObjectStore Store { get; init; } = null!;
}

/// <summary>
/// 最小 Git smart HTTP v2 客户端：
/// GET /info/refs?service=git-upload-pack
/// POST /git-upload-pack   command=ls-refs / command=fetch
/// 只处理安装/更新所需的 ref 与 pack，不实现 push、完整历史或 reflog。
/// </summary>
public sealed class GitSmartHttpClient
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(30),
    };

    private readonly string _gitBaseUrl;

    public GitSmartHttpClient(string gitBaseUrl)
    {
        _gitBaseUrl = gitBaseUrl.TrimEnd('/');
    }

    public bool SupportsFilter { get; private set; }
    public bool IsProtocolV2 { get; private set; }
    public HashSet<string> Capabilities { get; } = new(StringComparer.OrdinalIgnoreCase);

    public async Task DiscoverAsync(CancellationToken ct = default)
    {
        var url = _gitBaseUrl + "/info/refs?service=git-upload-pack";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Git-Protocol", "version=2");
        request.Headers.Accept.ParseAdd("application/x-git-upload-pack-advertisement");
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new IOException($"Git 服务发现失败：HTTP {(int)response.StatusCode}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var reader = new PktLineReader(stream);

        // 普通 smart HTTP 会先发 "# service=..." 和 flush，再进入 v2 协议。
        var packet = reader.Read();
        if (packet.Kind == PktLineKind.Flush)
        {
            packet = reader.Read();
        }
        if (packet.Kind == PktLineKind.Data && packet.Text.StartsWith("# service=", StringComparison.Ordinal))
        {
            var next = reader.Read();
            if (next.Kind != PktLineKind.Flush)
            {
                throw new InvalidDataException("Git smart HTTP 服务声明后缺少 flush");
            }
            packet = reader.Read();
        }

        if (packet.Kind != PktLineKind.Data || packet.Text.Trim() != "version 2")
        {
            throw new InvalidDataException("Git 服务器未返回 protocol v2：" + packet.Text.Trim());
        }

        IsProtocolV2 = true;
        while (true)
        {
            var cap = reader.Read();
            if (cap.Kind == PktLineKind.Flush) break;
            if (cap.Kind != PktLineKind.Data) continue;
            var text = cap.Text.TrimEnd('\n', '\r');
            if (string.IsNullOrWhiteSpace(text)) continue;
            if (text.StartsWith("fetch=", StringComparison.Ordinal))
                SupportsFilter = text[6..].Split(' ').Contains("filter");
            Capabilities.Add(text.Split('=', 2)[0]);
        }
    }

    public async Task<GitRefInfo> GetMainRefAsync(string branch = "main", CancellationToken ct = default)
    {
        var body = PktLineWriter.Build(w =>
        {
            w.Data("command=ls-refs\n");
            w.Data("agent=SweetPotatoClient-Manager/0.1\n");
            w.Data("object-format=sha1\n");
            w.Delimiter();
            w.Data("peel\n");
            w.Data("symrefs\n");
            w.Data("unborn\n");
            w.Flush();
        });

        using var request = CreateRequest(body, _gitBaseUrl + "/git-upload-pack");
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new IOException($"Git ls-refs 失败：HTTP {(int)response.StatusCode}");
        }

        var refs = new List<GitRefInfo>();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var reader = new PktLineReader(stream);
        while (true)
        {
            var packet = reader.Read();
            if (packet.Kind == PktLineKind.Flush) break;
            if (packet.Kind != PktLineKind.Data) continue;
            var line = packet.Text.TrimEnd('\n', '\r');
            if (string.IsNullOrWhiteSpace(line)) continue;
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            var sha = parts[0];
            if (sha.Length != 40) continue;
            var symref = parts.Skip(2)
                .FirstOrDefault(p => p.StartsWith("symref-target:", StringComparison.Ordinal))?["symref-target:".Length..] ?? "";
            refs.Add(new GitRefInfo { Sha = sha, Name = parts[1], SymrefTarget = symref });
        }

        var main = refs.FirstOrDefault(r => r.Name == $"refs/heads/{branch}");
        if (main != null) return main;
        var head = refs.FirstOrDefault(r => r.Name == "HEAD");
        if (head != null && head.Sha.Length == 40) return head;
        throw new InvalidDataException("Git ls-refs 没有找到分支：" + branch);
    }

    public async Task<GitFetchResult> FetchAsync(
        string want,
        string? have,
        bool shallowHave,
        bool deepenOne,
        string tempDir,
        IProgress<(long Done, long Total)>? packProgress = null,
        bool allowThinPack = false,
        Func<string, GitObjectRecord?>? localObjects = null,
        bool filterBlobNone = false,
        CancellationToken ct = default)
    {
        var body = PktLineWriter.Build(w =>
        {
            w.Data("command=fetch\n");
            w.Data("agent=SweetPotatoClient-Manager/0.1\n");
            w.Data("object-format=sha1\n");
            w.Delimiter();
            w.Data($"want {want}\n");
            if (!string.IsNullOrWhiteSpace(have))
            {
                w.Data($"have {have}\n");
                if (shallowHave) w.Data($"shallow {have}\n");
            }
            if (deepenOne) w.Data("deepen 1\n");
            if (filterBlobNone) w.Data("filter blob:none\n");
            w.Data("ofs-delta\n");
            if (allowThinPack) w.Data("thin-pack\n");
            w.Data("done\n");
            w.Flush();
        });

        using var request = CreateRequest(body, _gitBaseUrl + "/git-upload-pack");
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new IOException($"Git fetch 失败：HTTP {(int)response.StatusCode}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var reader = new PktLineReader(stream);
        while (true)
        {
            var packet = reader.Read();
            if (packet.Kind == PktLineKind.Flush)
            {
                throw new InvalidDataException("Git fetch 没有返回 packfile");
            }
            if (packet.Kind != PktLineKind.Data) continue;
            var line = packet.Text.TrimEnd('\n', '\r');
            if (line == "packfile")
            {
                break;
            }
            // acknowledgments / shallow-info / wanted-refs 等 section 内容忽略。
        }

        var sideband = new SidebandPackStream(reader);
        var checksum = new PackChecksumStream(sideband);
        var store = new GitObjectStore(tempDir, localObjects);
        try
        {
            var pack = new GitPackReader(checksum, store);
            await Task.Run(() => pack.Read(packProgress), ct);
            checksum.Verify();
            sideband.Drain();
            return new GitFetchResult { Commit = want, Store = store };
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    private static HttpRequestMessage CreateRequest(byte[] body, string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(
            "application/x-git-upload-pack-request");
        request.Headers.Accept.ParseAdd("application/x-git-upload-pack-result");
        request.Headers.TryAddWithoutValidation("Git-Protocol", "version=2");
        return request;
    }
}
