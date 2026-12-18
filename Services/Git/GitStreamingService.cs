namespace SweetPotatoManager.Services.Git;

public sealed class GitSnapshotResult
{
    public string Commit { get; init; } = "";
    public string Tree { get; init; } = "";
    public int Objects { get; init; }
    public int Files { get; init; }
    public bool Shallow { get; init; }
}

/// <summary>
/// 仅对空目录安装完整 Git 快照。每次操作只在内存/临时目录保留当前 pack，
/// 工作区通过 manifest + tree 缓存判断未变更文件，不创建 .git 对象库。
/// </summary>
public sealed class GitStreamingService
{
    private readonly string? _gitUrl;

    private string GitUrl => string.IsNullOrWhiteSpace(_gitUrl)
        ? AppInfo.ActiveClientRepository
        : _gitUrl;

    public GitStreamingService(string? gitUrl = null)
    {
        _gitUrl = string.IsNullOrWhiteSpace(gitUrl) ? null : gitUrl.Trim();
    }

    public async Task<string> GetLatestHashAsync(string branch = "main", CancellationToken ct = default)
    {
        var client = new GitSmartHttpClient(GitUrl);
        await client.DiscoverAsync(ct);
        var reference = await client.GetMainRefAsync(branch, ct);
        return reference.Sha;
    }

    /// <summary>仅供恢复/测试：把指定提交作为完整浅快照写入空目录。</summary>
    public async Task<GitSnapshotResult> InstallCommitAsync(
        string target,
        string want,
        Action<string> log,
        Action<int, string> progress,
        CancellationToken ct = default)
    {
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
        {
            throw new IOException("目标目录不是空目录：" + target);
        }
        progress(5, "连接 Git 仓库");
        var client = new GitSmartHttpClient(GitUrl);
        await client.DiscoverAsync(ct);
        return await FetchAndCheckoutAsync(
            client,
            target,
            want,
            log,
            progress,
            ct);
    }

    /// <summary>空目录首版本安装；调用方负责 options/PCL 外层保护。</summary>
    public async Task<GitSnapshotResult> InstallAsync(
        string target,
        Action<string> log,
        Action<int, string> progress,
        CancellationToken ct = default)
    {
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
        {
            throw new IOException("目标目录不是空目录：" + target);
        }

        progress(5, "连接 Git 仓库");
        var client = new GitSmartHttpClient(GitUrl);
        await client.DiscoverAsync(ct);
        var reference = await client.GetMainRefAsync("main", ct);
        log("Git 最新提交：" + reference.Sha);

        return await FetchAndCheckoutAsync(
            client,
            target,
            reference.Sha,
            log,
            progress,
            ct);
    }

    private async Task<GitSnapshotResult> FetchAndCheckoutAsync(
        GitSmartHttpClient client,
        string target,
        string want,
        Action<string> log,
        Action<int, string> progress,
        CancellationToken ct)
    {
        var root = Path.Combine(AppEnvironment.TempRoot, "git-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        GitFetchResult? fetch = null;
        try
        {
            progress(10, "下载 Git pack");
            var downloadProgress = new Progress<(long Done, long Total)>(p =>
            {
                var percent = p.Total > 0
                    ? 10 + (int)(p.Done * 75 / p.Total)
                    : 10;
                progress(Math.Min(85, percent), $"解析 pack 对象 {p.Done}/{p.Total}");
            });

            fetch = await client.FetchAsync(want, null, false, true, root, downloadProgress, ct: ct);

            var commitObject = fetch.Store.Objects.Values.FirstOrDefault(
                o => o.Type == GitObjectType.Commit && o.Sha.Equals(want, StringComparison.OrdinalIgnoreCase));
            if (commitObject == null)
            {
                throw new MissingGitObjectException(want);
            }

            var treeSha = GitCommitParser.ReadTreeSha(commitObject.ReadBytes());
            progress(85, "解析 tree");
            var treeResolver = new GitTreeResolver(
                fetch.Store,
                new ManifestStore(target).TreesDirectory);
            var files = treeResolver.Resolve(treeSha);
            log($"Git tree：{files.Count} 个文件，tree={treeSha}");

            progress(90, "写入工作区");
            Checkout(target, files, fetch.Store);

            var manifest = new SweetPotatoManifest
            {
                Commit = want,
                Tree = treeSha,
                // 客户端只保留当前快照，不保存历史；下一次 fetch 需要把当前
                // 提交声明为 shallow 边界。
                Shallow = true,
                Files = files.ToDictionary(
                    pair => pair.Key,
                    pair => new ManifestFile { Blob = pair.Value.BlobSha, Mode = pair.Value.Mode },
                    StringComparer.OrdinalIgnoreCase),
            };
            var manifestStore = new ManifestStore(target);
            manifestStore.WriteCommit(want, commitObject.ReadBytes());
            manifestStore.Save(manifest);
            manifestStore.PruneTrees(treeResolver.UsedTrees);
            manifestStore.PruneCommits(new[] { want });
            AppEnvironment.WriteVersion(target, want);
            progress(99, "Git 快照完成");
            return new GitSnapshotResult
            {
                Commit = want,
                Tree = treeSha,
                Objects = fetch.Store.Objects.Count,
                Files = files.Count,
                Shallow = true,
            };
        }
        finally
        {
            fetch?.Store.Dispose();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static void Checkout(
        string target,
        IReadOnlyDictionary<string, GitTreeEntry> files,
        GitObjectStore store)
    {
        foreach (var (path, entry) in files)
        {
            var full = SafePath(target, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full) ?? target);

            if (store.TryGet(entry.BlobSha, out var blob) && blob.Type == GitObjectType.Blob)
            {
                var data = blob.ReadBytes();
                var temp = full + ".sweetpotato-new";
                File.WriteAllBytes(temp, data);
                File.Move(temp, full, true);
                ApplyMode(full, entry.Mode);
                continue;
            }

            throw new MissingGitObjectException(entry.BlobSha);
        }
    }

    private static void ApplyMode(string path, string mode)
    {
        if (mode == "100755")
        {
            try
            {
                var attributes = File.GetAttributes(path);
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            }
            catch
            {
                // Windows 没有 POSIX 执行位
            }
        }
    }

    private static string SafePath(string root, string relative)
    {
        var normalized = relative.Replace('/', Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(root, normalized));
        var fullRoot = Path.GetFullPath(root);
        if (!full.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(full, fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("Git 路径越界：" + relative);
        }
        return full;
    }
}
