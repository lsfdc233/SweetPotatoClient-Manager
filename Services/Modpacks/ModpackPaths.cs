using System.Security.Cryptography;

namespace SweetPotatoManager.Services.Modpacks;

public readonly record struct ModpackDigests(long Size, string Sha1, string Sha256, string Sha512);

/// <summary>整合包路径规范化与安全检查。任何写入目标都必须先通过这里，再交给 UpdateStore.Resolve。</summary>
public static class ModpackPaths
{
    private const int MaxRelativeLength = 512;
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    // 玩家数据、运行环境与管理器自身数据不接受整合包覆盖；options.txt 单独作为冲突处理。
    private static readonly HashSet<string> ProtectedRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".sweetpotato", "saves", "logs", "screenshots", "backups", "cache", "PCL",
        "libraries", "versions", "crash-reports", "natives", "assets", "jvm", "server-overrides"
    };

    public static string Normalize(string? raw, string what = "目标路径")
    {
        var text = raw ?? "";
        if (text.Length == 0) throw new InvalidDataException($"{what}为空");
        if (text.Length > MaxRelativeLength) throw new InvalidDataException($"{what}过长：{text}");
        if (text.Contains('\\')) throw new InvalidDataException($"{what}必须使用 / 分隔：{text}");
        if (text.StartsWith('/')) throw new InvalidDataException($"{what}必须是相对路径：{text}");
        if (text.IndexOfAny([':', '*', '?', '"', '<', '>', '|']) >= 0 || text.Any(c => c < 32))
            throw new InvalidDataException($"{what}包含不支持的字符：{text}");
        var segments = text.Split('/');
        foreach (var part in segments)
        {
            if (part.Length == 0) throw new InvalidDataException($"{what}包含空路径段：{text}");
            if (part is "." or "..") throw new InvalidDataException($"{what}越出实例目录：{text}");
            if (part.EndsWith(' ') || part.EndsWith('.')) throw new InvalidDataException($"{what}包含以空格或点结尾的名称：{text}");
            if (part.Length > 240) throw new InvalidDataException($"{what}的路径段过长：{text}");
            var stem = part.Split('.')[0];
            if (Reserved.Contains(stem)) throw new InvalidDataException($"{what}使用了 Windows 保留名称：{text}");
        }
        return string.Join('/', segments);
    }

    /// <summary>ZIP 条目名来自归档本身，允许 Windows 打包工具写入的反斜杠；去掉开头的 ./ 后再统一检查。</summary>
    public static string NormalizeEntryName(string? raw)
    {
        var text = (raw ?? "").Replace('\\', '/');
        while (text.StartsWith("./", StringComparison.Ordinal)) text = text[2..];
        return text;
    }

    public static bool IsProtected(string path)
    {
        if (path.Length == 0) return true;
        var root = path.Split('/')[0];
        return ProtectedRoots.Contains(root) ||
               path.Equals("version.txt", StringComparison.OrdinalIgnoreCase) ||
               path.Equals("sweetpotato-release.json", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsJunk(string path)
    {
        var parts = path.Split('/');
        if (parts.Any(x => x.Equals("__MACOSX", StringComparison.OrdinalIgnoreCase))) return true;
        var name = parts[^1];
        return name.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>内容地址键：优先 SHA-512，其次 SHA-1，最后 SHA-256（覆盖层文件自带 SHA-256）。</summary>
    public static string CacheKey(ModpackFile file)
    {
        if (!string.IsNullOrWhiteSpace(file.Sha512)) return "sha512:" + file.Sha512!.ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(file.Sha1)) return "sha1:" + file.Sha1!.ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(file.Sha256)) return "sha256:" + file.Sha256!.ToLowerInvariant();
        throw new InvalidDataException("文件没有可用的校验值：" + file.Path);
    }

    public static string? TryCacheKey(ModpackFile file)
    {
        try { return CacheKey(file); }
        catch (InvalidDataException) { return null; }
    }

    public static string HashText(ModpackFile file)
    {
        if (!string.IsNullOrWhiteSpace(file.Sha512)) return "SHA-512 " + file.Sha512![..Math.Min(16, file.Sha512.Length)] + "…";
        if (!string.IsNullOrWhiteSpace(file.Sha1)) return "SHA-1 " + file.Sha1![..Math.Min(16, file.Sha1.Length)] + "…";
        if (!string.IsNullOrWhiteSpace(file.Sha256)) return "SHA-256 " + file.Sha256![..Math.Min(16, file.Sha256.Length)] + "…";
        return "";
    }

    /// <summary>只允许 HTTPS 下载地址；回环 HTTP 仅用于本地镜像/自测。</summary>
    public static bool IsAllowedDownload(string? url, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var parsed)) return false;
        if (parsed.Scheme == Uri.UriSchemeHttps ||
            (parsed.Scheme == Uri.UriSchemeHttp &&
             (parsed.IsLoopback || parsed.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))))
        {
            uri = parsed;
            return true;
        }
        return false;
    }

    public static string SizeText(long bytes) => bytes >= 1048576 ? $"{bytes / 1048576d:0.##} MB" :
        bytes >= 1024 ? $"{bytes / 1024d:0.#} KB" : $"{bytes} B";

    public static bool PathEquals(string? left, string? right) => Paths.Equals(left ?? "", right ?? "");
}

public static class ModpackHashes
{
    public static ModpackDigests Read(string path, CancellationToken ct = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16,
            FileOptions.SequentialScan);
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        var buffer = new byte[1 << 16];
        long size = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            size += read;
            sha1.AppendData(buffer, 0, read);
            sha256.AppendData(buffer, 0, read);
            sha512.AppendData(buffer, 0, read);
        }
        return new(size,
            Convert.ToHexStringLower(sha1.GetHashAndReset()),
            Convert.ToHexStringLower(sha256.GetHashAndReset()),
            Convert.ToHexStringLower(sha512.GetHashAndReset()));
    }

    public static string? Check(ModpackFile file, ModpackDigests digest)
    {
        if (file.Size is long expected && digest.Size != expected)
            return $"大小不符（应为 {expected}，实际 {digest.Size}）";
        if (!string.IsNullOrEmpty(file.Sha1) && !digest.Sha1.Equals(file.Sha1, StringComparison.OrdinalIgnoreCase))
            return "SHA-1 不匹配";
        if (!string.IsNullOrEmpty(file.Sha512) && !digest.Sha512.Equals(file.Sha512, StringComparison.OrdinalIgnoreCase))
            return "SHA-512 不匹配";
        if (!string.IsNullOrEmpty(file.Sha256) && !digest.Sha256.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
            return "SHA-256 不匹配";
        if (string.IsNullOrEmpty(file.Sha1) && string.IsNullOrEmpty(file.Sha512) && string.IsNullOrEmpty(file.Sha256))
            return "清单没有可用的哈希";
        return null;
    }

    public static bool IsHex(string? value, int length) =>
        value is { Length: > 0 } && value.Length == length && value.All(Uri.IsHexDigit);
}
