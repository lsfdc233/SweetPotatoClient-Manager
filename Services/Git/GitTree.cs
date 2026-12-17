using System.Text;

namespace SweetPotatoManager.Services.Git;

public sealed class GitTreeEntry
{
    public string Path { get; init; } = "";
    public string Mode { get; init; } = "";
    public string BlobSha { get; init; } = "";
    public bool IsSymbolicLink => Mode == "120000";
}

public sealed class MissingGitObjectException : Exception
{
    public MissingGitObjectException(string sha)
        : base("Git 对象不在 pack/缓存中：" + sha)
    {
    }
}

/// <summary>
/// 只遍历当前提交的 tree，不构建 Git index，也不保存 blob 历史。
/// 未变更的子树在增量 pack 中可能被省略，因此读取 .sweetpotato/trees 缓存。
/// </summary>
public sealed class GitTreeResolver
{
    private readonly GitObjectStore _store;
    private readonly string _treeCacheDir;
    private readonly HashSet<string> _usedTrees = new(StringComparer.OrdinalIgnoreCase);

    public GitTreeResolver(GitObjectStore store, string treeCacheDir)
    {
        _store = store;
        _treeCacheDir = treeCacheDir;
        Directory.CreateDirectory(_treeCacheDir);
    }

    public IReadOnlyDictionary<string, GitTreeEntry> Resolve(string rootTreeSha)
    {
        var result = new Dictionary<string, GitTreeEntry>(StringComparer.OrdinalIgnoreCase);
        Walk(rootTreeSha, "", result);
        return result;
    }

    public Dictionary<string, string> Directories { get; } = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyCollection<string> UsedTrees => _usedTrees;

    private void Walk(string treeSha, string prefix, Dictionary<string, GitTreeEntry> result)
    {
        var data = ReadTreeObject(treeSha);
        Directories.Add(prefix, treeSha);
        _usedTrees.Add(treeSha);
        var offset = 0;
        while (offset < data.Length)
        {
            var space = Array.IndexOf(data, (byte)' ', offset);
            if (space < 0) throw new InvalidDataException("非法 Git tree：缺少 mode 分隔符");
            var nul = Array.IndexOf(data, (byte)0, space + 1);
            if (nul < 0 || nul + 21 > data.Length)
            {
                throw new InvalidDataException("非法 Git tree：缺少路径/SHA");
            }

            var mode = Encoding.ASCII.GetString(data, offset, space - offset);
            var name = Encoding.UTF8.GetString(data, space + 1, nul - space - 1);
            var blobSha = Convert.ToHexString(data.AsSpan(nul + 1, 20)).ToLowerInvariant();
            offset = nul + 21;

            if (!IsSafeSegment(name))
            {
                throw new InvalidDataException("Git tree 包含非法路径：" + name);
            }
            var path = string.IsNullOrEmpty(prefix) ? name : prefix + "/" + name;
            if (mode == "40000")
            {
                Walk(blobSha, path, result);
            }
            else if (mode == "160000")
            {
                // submodule/gitlink 不写入工作区。
            }
            else
            {
                result.Add(path, new GitTreeEntry { Path = path, Mode = mode, BlobSha = blobSha });
            }
        }
    }

    private byte[] ReadTreeObject(string sha)
    {
        if (_store.TryGet(sha, out var cached) && cached.Type == GitObjectType.Tree)
        {
            var data = cached.ReadBytes();
            WriteCache(sha, data);
            return data;
        }

        var path = Path.Combine(_treeCacheDir, sha + ".tree");
        if (File.Exists(path)) return File.ReadAllBytes(path);
        throw new MissingGitObjectException(sha);
    }

    private void WriteCache(string sha, byte[] data)
    {
        Directory.CreateDirectory(_treeCacheDir);
        var path = Path.Combine(_treeCacheDir, sha + ".tree");
        if (!File.Exists(path)) File.WriteAllBytes(path, data);
    }

    private static bool IsSafeSegment(string name)
    {
        return !string.IsNullOrEmpty(name) &&
               name != "." &&
               name != ".." &&
               name.IndexOfAny(new[] { '/', '\\', ':' }) < 0 &&
               !name.Equals(".sweetpotato", StringComparison.OrdinalIgnoreCase);
    }
}

public static class GitCommitParser
{
    public static string ReadTreeSha(byte[] commit)
    {
        var text = Encoding.UTF8.GetString(commit);
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.StartsWith("tree ", StringComparison.Ordinal))
            {
                var sha = line[5..].Trim();
                if (sha.Length == 40) return sha;
            }
            if (line.Length == 0) break;
        }
        throw new InvalidDataException("提交对象缺少 tree");
    }
}
