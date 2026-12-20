using System.Globalization;

namespace SweetPotatoManager.Services;

/// <summary>可本地管理的实例资源类型。</summary>
public enum GameContentKind
{
    Mods,
    ResourcePacks,
    ShaderPacks,
}

/// <summary>游戏正在启动/运行时，修改类操作会被拒绝。</summary>
public sealed class GameContentBlockedException : Exception
{
    public GameContentBlockedException(string message) : base(message) { }
}

/// <summary>管理器用于保存回收站、存档备份、导出包等数据的位置。</summary>
public static class GameContentStorage
{
    public static string Root { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SweetPotatoClient-Manager");

    public static string TrashRoot => Path.Combine(Root, "trash", "game-content");
    public static string SaveBackupsRoot => Path.Combine(Root, "save-backups");
    public static string ExportsRoot => Path.Combine(Root, "exports");
    public static string OptionsBackupsRoot => Path.Combine(Root, "options-backup", "game-options");

    /// <summary>路径必须位于 root 之下（或等于 root），否则返回 false。</summary>
    public static bool IsWithin(string root, string path)
    {
        try
        {
            var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var pathFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (pathFull.Equals(rootFull, StringComparison.OrdinalIgnoreCase)) return true;
            return pathFull.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>生成同一目录下不会覆盖已有条目的时间戳文件名。</summary>
    public static string UniquePath(string directory, string stem, string extension)
    {
        var path = Path.Combine(directory, stem + extension);
        for (var i = 1; i < 500 && (File.Exists(path) || Directory.Exists(path)); i++)
            path = Path.Combine(directory, stem + "-" + i.ToString(CultureInfo.InvariantCulture) + extension);
        return path;
    }
}

public static class GameContentText
{
    public static string FormatSize(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024 / 1024).ToString("0.00", CultureInfo.InvariantCulture) + " GB";
        if (bytes >= 1024L * 1024) return (bytes / 1024.0 / 1024).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
        if (bytes >= 1024) return (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB";
        return bytes.ToString(CultureInfo.InvariantCulture) + " B";
    }

    public static string FormatTime(DateTimeOffset time) =>
        time.LocalDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    public static string FolderName(GameContentKind kind) => kind switch
    {
        GameContentKind.Mods => "mods",
        GameContentKind.ResourcePacks => "resourcepacks",
        GameContentKind.ShaderPacks => "shaderpacks",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static string KindLabel(GameContentKind kind) => kind switch
    {
        GameContentKind.Mods => "Mod",
        GameContentKind.ResourcePacks => "资源包",
        GameContentKind.ShaderPacks => "光影包",
        _ => "内容",
    };

    public static string KindGlyph(GameContentKind kind) => kind switch
    {
        GameContentKind.Mods => "\uE74C",
        GameContentKind.ResourcePacks => "\uE7B8",
        GameContentKind.ShaderPacks => "\uE706",
        _ => "\uE7B8",
    };

    public const string RunningMessage = "游戏正在运行或启动中，修改、删除、备份、恢复与导出已暂时禁用；浏览和打开目录仍可使用。";
}
