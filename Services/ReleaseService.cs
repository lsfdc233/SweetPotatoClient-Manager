using System.Security.Cryptography;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Velopack;
using Velopack.Logging;
using Velopack.Sources;

namespace SweetPotatoManager.Services;

// The hosts discover releases. Only a signed index can authorize a package.
internal sealed class ReleaseService : Velopack.Sources.IUpdateSource
{
    internal const string Key = "MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEAqBlqsCWkg6eLZeU/KEI4l5jAdj66uGOC3CQqKy3NOqpak+r96vEW+81zR4F5dwufRlBwWvRGrPVb1ZdYfNKKMOcMpo2XuzlYWVtSqXuFrwGAeyLfR02pKw5vZfyvQXaLLSBnU0KX5lOWV27C2Kx4Ix9vMPce0SrSfhxZaE+LZ1zVGJibf8Qkqzao72GhWOwa2HhoQStFmeRffUY/AQo3tT03ISycVNbMUQMG/bo80Ny/xBPecuEs4XSAVPMosf7UHKXHDvHMVl0/YZ9iSYweVimegh+F5u5FJkTCaZ95mWmB58rfXAtqQex6V1tAa6b1G0Z5fSLOD/+UaOD8NG0jaxcxnFjE08tASUUcBj4Q3AelTIe64SjtiOU4hXK34MqEUQ5lMt1CCFnd69F/FZJpxhBOdF7U+bkFQtmJBFYNVPprlG14tyITcXqnm6D+r9trqjZjXAjSzVax/F/qEnTc6DOcTOSuQZ3a4wdeNK66qDkSkz1HPAa9f91c6LbGdUVZAgMBAAE=";
    internal const string Id = "SPCM";
    internal const string Index = "releases.win-x64.json";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(12) };
    static ReleaseService() => Http.DefaultRequestHeaders.UserAgent.ParseAdd("SPCM/" + AppInfo.Version);
    private readonly string[] _roots;
    private readonly VelopackAssetFeed _feed;
    public VelopackAsset Latest { get; }
    public string Tag { get; }
    public string? DeltaBase { get; private set; }
    private Dictionary<string, string>? _inventory;
    private ReleaseService(string tag, string[] roots, VelopackAssetFeed feed)
    {
        Tag = tag;
        _roots = roots;
        _feed = feed;
        Latest = feed.Assets.Single(a => a.Type == VelopackAssetType.Full);
    }

    internal static ReleaseService Validate(byte[] bytes, byte[] signature, string tag, bool preview,
        string[] roots, string publicKey)
    {
        using var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
        if (!rsa.VerifyData(bytes, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new InvalidDataException("版本索引签名无效");
        using var json = JsonDocument.Parse(bytes);
        if (json.RootElement.GetProperty("SpcmTag").GetString() != tag ||
            !Regex.IsMatch(tag, @"^v\d+\.\d+\.\d+-\d{5}(-preview\.\d+)?\z"))
            throw new InvalidDataException("版本标识不匹配");
        var feed = VelopackAssetFeed.FromJson(Encoding.UTF8.GetString(bytes));
        var source = new ReleaseService(tag, roots, feed);
        if (json.RootElement.TryGetProperty("SpcmFiles", out var files))
            source._inventory = files.Deserialize<Dictionary<string, string>>();
        if (json.RootElement.TryGetProperty("SpcmBase", out var previous))
            source.DeltaBase = previous.GetString();
        var version = source.Latest.Version;
        if (version.IsPrerelease && !preview || version.ToString() != Regex.Replace(tag[1..], @"-\d{5}(?=-|$)", ""))
            throw new InvalidDataException("更新通道或版本不匹配");
        foreach (var a in feed.Assets)
            if (a.PackageId != Id || a.Version != version || !Regex.IsMatch(a.FileName, @"^SPCM-[A-Za-z0-9.-]+\.nupkg\z")
                || a.Size <= 0 || !Regex.IsMatch(a.SHA256, @"\A[0-9a-fA-F]{64}\z"))
                throw new InvalidDataException("更新包元数据无效");
        return source;
    }

    private static async Task<byte[]> Small(string url, CancellationToken ct)
    {
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024, ct);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    internal static async Task<ReleaseService> Discover(bool preview, CancellationToken token)
    {
        var errors = new List<string>();
        async Task<ReleaseService?> Read(string api, string site)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(25));
                var ct = timeout.Token;
                using var list = JsonDocument.Parse(await Small(preview ? api.Replace("/latest", "") : api, ct));
                var releases = preview ? list.RootElement.EnumerateArray().ToArray() : new[] { list.RootElement };
                var choices = new List<ReleaseService>();
                foreach (var release in releases.Where(r => !r.GetProperty("draft").GetBoolean())
                    .Where(r => r.GetProperty("assets").EnumerateArray().Any(a => a.GetProperty("name").GetString() == Index))
                    .GroupBy(r => r.GetProperty("prerelease").GetBoolean()).Select(g => g.First()))
                {
                    var tag = release.GetProperty("tag_name").GetString()!;
                    if (!Regex.IsMatch(tag, @"^v\d+\.\d+\.\d+-\d{5}(-preview\.\d+)?\z")) continue;
                    var root = site + "/releases/download/" + tag + "/";
                    var data = await Small(root + Index, ct);
                    var sig = await Small(root + Index + ".sig", ct);
                    choices.Add(Validate(data, sig, tag, preview, [root], Key));
                }
                return choices.MaxBy(x => x.Latest.Version);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                lock (errors) errors.Add(ex.Message);
                return null;
            }
        }
        var gh = AppInfo.ManagerMainRepo;
        var sources = await Task.WhenAll(Read(AppInfo.ManagerMainReleaseApi, gh),
            Read(AppInfo.ManagerBackupReleaseApi, AppInfo.ManagerRepo[..^4]));
        if (sources[0] == null)
            sources[0] = await Read(AppInfo.GhProxyPrefix + AppInfo.ManagerMainReleaseApi, AppInfo.GhProxyPrefix + gh);
        token.ThrowIfCancellationRequested();
        var best = sources.OfType<ReleaseService>().MaxBy(x => x.Latest.Version)
            ?? throw new IOException("无法获取已签名的版本索引。" + errors.FirstOrDefault());
        var roots = sources.OfType<ReleaseService>().Where(x => x.Tag == best.Tag && x.Latest.SHA256 == best.Latest.SHA256)
            .SelectMany(x => x._roots).ToList();
        if (roots[0].StartsWith(gh, StringComparison.Ordinal)) roots.Add(AppInfo.GhProxyPrefix + roots[0]);
        return new(best.Tag, roots.ToArray(), best._feed) { _inventory = best._inventory, DeltaBase = best.DeltaBase };
    }

    public Task<VelopackAssetFeed> GetReleaseFeed(IVelopackLogger logger, string? appId, string? channel,
        Guid? stagingId, VelopackAsset? latestLocalRelease) => Task.FromResult(_feed);

    internal static async Task Verify(string path, VelopackAsset asset, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);
        if (file.Length != asset.Size || !Convert.ToHexString(await SHA256.HashDataAsync(file, ct))
            .Equals(asset.SHA256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新包 SHA-256 校验失败");
    }

    // A delta reconstruction has different ZIP metadata. Accept only the exact signed file set.
    internal async Task VerifyStaged(string path, CancellationToken ct)
    {
        try { await Verify(path, Latest, ct); return; }
        catch (InvalidDataException) when (_inventory is { Count: > 0 }) { }
        var remaining = new Dictionary<string, string>(_inventory, StringComparer.Ordinal);
        using var zip = ZipFile.OpenRead(path);
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Name.Length == 0 && entry.Length == 0) continue;
            if (!remaining.Remove(entry.FullName.Replace('\\', '/'), out var expected))
                throw new InvalidDataException("重建包文件列表不匹配");
            await using var stream = entry.Open();
            if (Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)) != expected)
                throw new InvalidDataException("重建包文件校验失败");
        }
        if (remaining.Count != 0) throw new InvalidDataException("重建包存在缺失文件");
    }

    public async Task DownloadReleaseEntry(IVelopackLogger logger, VelopackAsset asset, string localFile,
        Action<int> progress, CancellationToken cancelToken)
    {
        Exception? error = null;
        foreach (var root in _roots)
        {
            try
            {
                using var response = await Http.GetAsync(root + asset.FileName, HttpCompletionOption.ResponseHeadersRead, cancelToken);
                response.EnsureSuccessStatusCode();
                await using var input = await response.Content.ReadAsStreamAsync(cancelToken);
                await using (var output = File.Create(localFile))
                {
                    byte[] buffer = new byte[81920];
                    int last = -1;
                    while (await input.ReadAsync(buffer, cancelToken) is int count && count > 0)
                    {
                        if (output.Position + count > asset.Size) throw new InvalidDataException("超出更新包声明大小");
                        await output.WriteAsync(buffer.AsMemory(0, count), cancelToken);
                        int percent = (int)(output.Position * 100 / asset.Size);
                        if (last != percent) progress(last = percent);
                    }
                }
                await Verify(localFile, asset, cancelToken);
                return;
            }
            catch (Exception ex) when (!cancelToken.IsCancellationRequested) { error = ex; }
        }
        throw new IOException("下载失败，请重试。", error);
    }
}
