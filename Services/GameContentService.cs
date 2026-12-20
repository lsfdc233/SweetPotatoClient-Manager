namespace SweetPotatoManager.Services;

/// <summary>mods / resourcepacks / shaderpacks 中的一个顶层条目。</summary>
public sealed class GameContentItem
{
    public string FullPath { get; init; } = "";
    public string FolderPath { get; init; } = "";
    public string RawName { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public bool IsEnabled { get; init; }
    public bool IsDirectory { get; init; }
    public long SizeBytes { get; init; }
    public DateTimeOffset ModifiedAt { get; init; }
}

/// <summary>
/// Mod、资源包、光影包的本地管理：参考 PCL 的 .disabled 重命名机制，启用/禁用都只是同一目录内的可逆重命名。
/// 所有写操作都要求 allowWrite（由页面根据游戏运行状态传入），并且只接受目标目录下的顶层条目。
/// </summary>
public static class GameContentService
{
    public static string ResolveFolder(string gameDir, GameContentKind kind)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) throw new ArgumentException("缺少游戏目录。", nameof(gameDir));
        return Path.Combine(Path.GetFullPath(gameDir), GameContentText.FolderName(kind));
    }

    public static IReadOnlyList<GameContentItem> List(string gameDir, GameContentKind kind)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return [];
        var folder = ResolveFolder(gameDir, kind);
        if (!Directory.Exists(folder)) return [];

        var result = new List<GameContentItem>();
        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.TopDirectoryOnly).ToList();
        }
        catch
        {
            return [];
        }

        foreach (var path in entries)
        {
            var raw = Path.GetFileName(path);
            if (string.IsNullOrEmpty(raw) || raw.StartsWith('.')) continue;
            try
            {
                var isDirectory = Directory.Exists(path);
                if (!TryDescribe(raw, isDirectory, kind, out var display, out var enabled)) continue;
                var size = 0L;
                DateTime modified;
                if (isDirectory)
                {
                    modified = Directory.GetLastWriteTime(path);
                    size = MeasureDirectory(path);
                }
                else
                {
                    var info = new FileInfo(path);
                    modified = info.LastWriteTime;
                    size = info.Length;
                }
                result.Add(new GameContentItem
                {
                    FullPath = path,
                    FolderPath = folder,
                    RawName = raw,
                    DisplayName = display,
                    IsEnabled = enabled,
                    IsDirectory = isDirectory,
                    SizeBytes = size,
                    ModifiedAt = new DateTimeOffset(modified),
                });
            }
            catch
            {
                // 单个条目被占用或消失时跳过，不影响整个列表。
            }
        }
        return result
            .OrderBy(item => item.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.RawName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>切换启用状态：启用中的文件/目录追加 .disabled；禁用的去掉 .disabled（或 .old）。</summary>
    public static string Toggle(string gameDir, GameContentKind kind, GameContentItem item, bool allowWrite)
    {
        EnsureWritable(allowWrite);
        var folder = ResolveFolder(gameDir, kind);
        var full = Path.GetFullPath(item.FullPath);
        if (!IsDirectChild(folder, full))
            throw new InvalidOperationException("条目不在当前实例的受管理目录中。");
        var isDirectory = Directory.Exists(full);
        if (!isDirectory && !File.Exists(full))
            throw new FileNotFoundException("条目已经不存在，可能已被移动或删除。", full);
        var raw = Path.GetFileName(full);
        var disabled = IsDisabledName(raw);
        string targetName;
        if (disabled) targetName = StripDisabledName(raw);
        else targetName = raw + ".disabled";
        if (string.IsNullOrEmpty(targetName)) throw new InvalidOperationException("无法计算目标文件名。");
        var target = Path.Combine(folder, targetName);
        if (isDirectory) Directory.Move(full, target);
        else File.Move(full, target);
        return target;
    }

    public static Task<GameContentTrash.DeleteOutcome> DeleteAsync(string gameDir, GameContentKind kind,
        GameContentItem item, bool allowWrite, CancellationToken ct = default)
    {
        EnsureWritable(allowWrite);
        var folder = ResolveFolder(gameDir, kind);
        var full = Path.GetFullPath(item.FullPath);
        if (!IsDirectChild(folder, full))
            throw new InvalidOperationException("条目不在当前实例的受管理目录中。");
        return GameContentTrash.DeleteAsync(full, ct);
    }

    public static void EnsureWritable(bool allowWrite)
    {
        if (!allowWrite)
            throw new GameContentBlockedException("游戏正在运行或启动中，请先退出游戏再修改内容。");
    }

    public static bool IsDisabledName(string name) =>
        name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".old", StringComparison.OrdinalIgnoreCase);

    public static string StripDisabledName(string name)
    {
        if (name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)) return name[..^".disabled".Length];
        if (name.EndsWith(".old", StringComparison.OrdinalIgnoreCase)) return name[..^".old".Length];
        return name;
    }

    private static bool TryDescribe(string raw, bool isDirectory, GameContentKind kind,
        out string display, out bool enabled)
    {
        display = "";
        enabled = true;
        if (isDirectory)
        {
            enabled = !IsDisabledName(raw);
            var name = StripDisabledName(raw);
            if (name.Length == 0) return false;
            display = name;
            return true;
        }

        var extension = kind == GameContentKind.Mods ? ".jar" : ".zip";
        var nameLower = raw.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
            ? raw[..^".disabled".Length]
            : raw.EndsWith(".old", StringComparison.OrdinalIgnoreCase)
                ? raw[..^".old".Length]
                : raw;
        if (!nameLower.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) return false;
        display = nameLower[..^extension.Length];
        enabled = !IsDisabledName(raw);
        return display.Length > 0;
    }

    private static long MeasureDirectory(string path)
    {
        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };
            long total = 0;
            foreach (var file in Directory.EnumerateFiles(path, "*", options))
            {
                try { total += new FileInfo(file).Length; } catch { }
            }
            return total;
        }
        catch
        {
            return 0;
        }
    }

    private static bool IsDirectChild(string folder, string fullPath)
    {
        var folderFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath));
        if (!path.StartsWith(folderFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
        var relative = path[(folderFull.Length + 1)..];
        return relative.Length > 0 && !relative.Contains(Path.DirectorySeparatorChar) && !relative.Contains(Path.AltDirectorySeparatorChar);
    }
}
