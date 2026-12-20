namespace SweetPotatoManager.Services;

public sealed record GameScreenshotInfo(
    string FullPath,
    string FileName,
    long SizeBytes,
    DateTimeOffset ModifiedAt);

public static class GameContentScreenshots
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp",
    };

    public static string Folder(string gameDir) => Path.Combine(Path.GetFullPath(gameDir), "screenshots");

    public static IReadOnlyList<GameScreenshotInfo> List(string gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return [];
        var folder = Folder(gameDir);
        if (!Directory.Exists(folder)) return [];
        var result = new List<GameScreenshotInfo>();
        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = false,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };
            foreach (var file in Directory.EnumerateFiles(folder, "*", options))
            {
                try
                {
                    var info = new FileInfo(file);
                    if (!info.Exists || !ImageExtensions.Contains(info.Extension)) continue;
                    result.Add(new GameScreenshotInfo(
                        info.FullName,
                        info.Name,
                        info.Length,
                        new DateTimeOffset(info.LastWriteTime)));
                }
                catch
                {
                    // 单个文件不可读时跳过。
                }
            }
        }
        catch
        {
            return [];
        }
        return result
            .OrderByDescending(item => item.ModifiedAt)
            .ThenBy(item => item.FileName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }
}
