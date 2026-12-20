using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace SweetPotatoManager.Services;

public sealed record GameSaveInfo
{
    public string FolderName { get; init; } = "";
    public string FolderPath { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public long SizeBytes { get; init; }
    public DateTimeOffset LastModified { get; init; }
    public string? IconPath { get; init; }
    public int BackupCount { get; init; }
    public bool HasLevel { get; init; }
}

public sealed record GameSaveBackup
{
    public string ZipPath { get; init; } = "";
    public string SaveFolderName { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; }
    public long SizeBytes { get; init; }
}

public sealed record GameSaveRestoreResult(string Message, string? RetainedPath = null);

/// <summary>
/// 存档列表与备份恢复。备份为 ZIP（根目录即存档内容）+ 同名 JSON 元数据；恢复先完整解压到
/// saves 下的临时目录，确认成功后才替换现有存档，并把旧存档安全移入回收站。
/// </summary>
public static class GameContentSaves
{
    private sealed class BackupMetadata
    {
        public string SaveFolder { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public DateTimeOffset CreatedAt { get; set; }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly EnumerationOptions TopLevelOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    private static readonly EnumerationOptions RecursiveOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    public static string SavesDirectory(string gameDir) => Path.Combine(Path.GetFullPath(gameDir), "saves");

    public static IReadOnlyList<GameSaveInfo> List(string gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return [];
        var savesDir = SavesDirectory(gameDir);
        if (!Directory.Exists(savesDir)) return [];

        Dictionary<string, int> backupCounts;
        try
        {
            backupCounts = ListBackups()
                .GroupBy(backup => backup.SaveFolderName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            backupCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        }

        var result = new List<GameSaveInfo>();
        IEnumerable<string> directories;
        try
        {
            directories = Directory.EnumerateDirectories(savesDir, "*", TopLevelOptions).ToList();
        }
        catch
        {
            return [];
        }
        foreach (var directory in directories)
        {
            var folder = Path.GetFileName(directory);
            if (string.IsNullOrEmpty(folder) || folder.StartsWith('.')) continue;
            try
            {
                var level = Path.Combine(directory, "level.dat");
                var hasLevel = File.Exists(level);
                var display = hasLevel ? GameContentNbt.TryReadLevelName(level) ?? "" : "";
                if (string.IsNullOrWhiteSpace(display)) display = folder;
                var modified = hasLevel ? File.GetLastWriteTime(level) : Directory.GetLastWriteTime(directory);
                var icon = Path.Combine(directory, "icon.png");
                result.Add(new GameSaveInfo
                {
                    FolderName = folder,
                    FolderPath = directory,
                    DisplayName = display,
                    SizeBytes = MeasureDirectory(directory),
                    LastModified = new DateTimeOffset(modified),
                    IconPath = File.Exists(icon) ? icon : null,
                    BackupCount = backupCounts.GetValueOrDefault(folder),
                    HasLevel = hasLevel,
                });
            }
            catch
            {
                // 被占用/消失的存档目录跳过，其他存档仍可管理。
            }
        }
        return result
            .OrderByDescending(save => save.LastModified)
            .ThenBy(save => save.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static IReadOnlyList<GameSaveBackup> ListBackups(string? saveFolder = null)
    {
        var root = GameContentStorage.SaveBackupsRoot;
        if (!Directory.Exists(root)) return [];
        var result = new List<GameSaveBackup>();
        IEnumerable<string> folders;
        try
        {
            folders = Directory.EnumerateDirectories(root, "*", TopLevelOptions).ToList();
        }
        catch
        {
            return [];
        }
        foreach (var folder in folders)
        {
            IEnumerable<string> zips;
            try
            {
                zips = Directory.EnumerateFiles(folder, "*.zip", TopLevelOptions).ToList();
            }
            catch
            {
                continue;
            }
            foreach (var zip in zips)
            {
                try
                {
                    var info = new FileInfo(zip);
                    if (!info.Exists) continue;
                    BackupMetadata? metadata = null;
                    var sidecar = zip + ".json";
                    if (File.Exists(sidecar))
                    {
                        try { metadata = JsonSerializer.Deserialize<BackupMetadata>(File.ReadAllText(sidecar), JsonOptions); }
                        catch { metadata = null; }
                    }
                    var saveName = NormalizeSegment(metadata?.SaveFolder);
                    var display = string.IsNullOrWhiteSpace(metadata?.DisplayName) ? "" : metadata!.DisplayName.Trim();
                    if (string.IsNullOrWhiteSpace(display)) display = saveName ?? Path.GetFileName(folder);
                    if (string.IsNullOrWhiteSpace(saveName)) saveName = Path.GetFileName(folder);
                    var createdAt = metadata?.CreatedAt is { } stamp && stamp != default
                        ? stamp
                        : new DateTimeOffset(info.LastWriteTime);
                    result.Add(new GameSaveBackup
                    {
                        ZipPath = zip,
                        SaveFolderName = saveName,
                        DisplayName = display,
                        CreatedAt = createdAt,
                        SizeBytes = info.Length,
                    });
                }
                catch
                {
                    // 忽略损坏/不可读的备份文件。
                }
            }
        }
        return result
            .Where(backup => saveFolder == null || string.Equals(backup.SaveFolderName, saveFolder, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(backup => backup.CreatedAt)
            .ThenBy(backup => backup.ZipPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static Task<GameSaveBackup> BackupAsync(string gameDir, GameSaveInfo save, bool allowWrite,
        CancellationToken ct = default) => Task.Run(() => BackupCore(gameDir, save, allowWrite, ct), ct);

    private static GameSaveBackup BackupCore(string gameDir, GameSaveInfo save, bool allowWrite, CancellationToken ct)
    {
        GameContentService.EnsureWritable(allowWrite);
        var savesDir = SavesDirectory(gameDir);
        var source = Path.GetFullPath(save.FolderPath);
        if (!Directory.Exists(source) || !GameContentStorage.IsWithin(savesDir, source) ||
            Path.TrimEndingDirectorySeparator(source).Equals(Path.TrimEndingDirectorySeparator(savesDir), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("只能备份当前实例 saves 目录下的存档文件夹。");
        var folderName = NormalizeSegment(save.FolderName);
        if (folderName == null) throw new InvalidOperationException("存档文件夹名称无效。");

        var files = Directory.EnumerateFiles(source, "*", RecursiveOptions).ToList();
        if (files.Count == 0) throw new InvalidOperationException("存档文件夹里没有可备份的文件。");

        var destination = Path.Combine(GameContentStorage.SaveBackupsRoot, SafeName(folderName));
        Directory.CreateDirectory(destination);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        var zip = GameContentStorage.UniquePath(destination, stamp, ".zip");
        var temp = zip + ".tmp";
        try
        {
            ct.ThrowIfCancellationRequested();
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: Encoding.UTF8))
            {
                foreach (var file in files)
                {
                    ct.ThrowIfCancellationRequested();
                    var relative = Path.GetRelativePath(source, file);
                    if (relative.StartsWith("..", StringComparison.Ordinal)) continue;
                    var entry = archive.CreateEntry(relative.Replace('\\', '/'), CompressionLevel.Optimal);
                    using var input = new FileStream(file, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
                    using var output = entry.Open();
                    input.CopyTo(output, 1 << 16);
                }
            }
            File.Move(temp, zip, true);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }

        var createdAt = DateTimeOffset.Now;
        var metadata = new BackupMetadata { SaveFolder = folderName, DisplayName = save.DisplayName, CreatedAt = createdAt };
        try
        {
            File.WriteAllText(zip + ".json", JsonSerializer.Serialize(metadata, JsonOptions), new UTF8Encoding(false));
        }
        catch
        {
            // 元数据不可写不影响 ZIP 备份本身；恢复时退回存档文件夹名。
        }
        return new GameSaveBackup
        {
            ZipPath = zip,
            SaveFolderName = folderName,
            DisplayName = save.DisplayName,
            CreatedAt = createdAt,
            SizeBytes = new FileInfo(zip).Length,
        };
    }

    public static Task<GameSaveRestoreResult> RestoreAsync(string gameDir, GameSaveBackup backup, bool allowWrite,
        CancellationToken ct = default) => Task.Run(() => RestoreCoreAsync(gameDir, backup, allowWrite, ct), ct);

    private static async Task<GameSaveRestoreResult> RestoreCoreAsync(string gameDir, GameSaveBackup backup, bool allowWrite, CancellationToken ct)
    {
        GameContentService.EnsureWritable(allowWrite);
        var zip = Path.GetFullPath(backup.ZipPath);
        if (!GameContentStorage.IsWithin(GameContentStorage.SaveBackupsRoot, zip) || !File.Exists(zip))
            throw new InvalidOperationException("备份文件不在管理器的存档备份目录中，或已经不存在。");
        var folderName = NormalizeSegment(backup.SaveFolderName);
        if (folderName == null) throw new InvalidDataException("备份记录的存档文件夹名称无效。");

        var savesDir = SavesDirectory(gameDir);
        Directory.CreateDirectory(savesDir);
        var target = Path.GetFullPath(Path.Combine(savesDir, folderName));
        if (!GameContentStorage.IsWithin(savesDir, target) ||
            Path.TrimEndingDirectorySeparator(target).Equals(Path.TrimEndingDirectorySeparator(savesDir), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("备份目标不在当前实例的 saves 目录中。");

        var stage = Path.Combine(savesDir, ".restore-" + Guid.NewGuid().ToString("N"));
        var content = Path.Combine(stage, "content");
        Directory.CreateDirectory(content);
        string? previous = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            ExtractBackup(zip, content, ct);
            ct.ThrowIfCancellationRequested();

            if (Directory.Exists(target))
            {
                previous = Path.Combine(stage, "previous");
                Directory.Move(target, previous);
            }
            else if (File.Exists(target))
            {
                throw new IOException("恢复目标同名位置是一个文件，无法写入存档文件夹：" + target);
            }

            try
            {
                Directory.Move(content, target);
            }
            catch (Exception ex)
            {
                var rollbackFailed = false;
                if (previous != null && !Directory.Exists(target))
                {
                    try { Directory.Move(previous, target); }
                    catch { rollbackFailed = true; }
                }
                if (rollbackFailed)
                    throw new IOException("恢复失败，且原存档未能自动回滚；原存档仍保留在：" + previous, ex);
                throw;
            }

            string? retained = null;
            string? note = null;
            if (previous != null)
            {
                try
                {
                    var outcome = await GameContentTrash.DeleteAsync(previous, CancellationToken.None).ConfigureAwait(false);
                    if (!outcome.Recycled) note = outcome.Message;
                }
                catch (Exception ex)
                {
                    retained = previous;
                    note = "原存档未能移入回收站，已保留在 " + previous + "（" + ex.Message + "）";
                }
            }
            if (retained == null)
            {
                try { if (Directory.Exists(stage)) Directory.Delete(stage, true); } catch { }
            }
            var message = "已从备份恢复「" + backup.DisplayName + "」。";
            if (!string.IsNullOrEmpty(note)) message += " " + note;
            return new GameSaveRestoreResult(message, retained);
        }
        catch
        {
            try
            {
                if (Directory.Exists(content)) Directory.Delete(content, true);
            }
            catch { }
            try
            {
                if (Directory.Exists(stage) && !Directory.Exists(Path.Combine(stage, "previous")))
                    Directory.Delete(stage, true);
            }
            catch { }
            throw;
        }
    }

    private static void ExtractBackup(string zipPath, string destination, CancellationToken ct)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        using var archive = ZipFile.OpenRead(zipPath);
        var count = 0;
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var raw = entry.FullName.Replace('\\', '/');
            if (raw.EndsWith('/')) continue;
            if (raw.Length == 0) continue;
            if (raw.StartsWith('/') || raw.Contains(':'))
                throw new InvalidDataException("备份包含不安全的绝对路径：" + entry.FullName);
            var segments = raw.Split('/');
            if (segments.Any(segment => segment.Length == 0 || segment == "." || segment == ".."))
                throw new InvalidDataException("备份包含不安全的路径：" + entry.FullName);
            var relative = string.Join(Path.DirectorySeparatorChar, segments);
            var target = Path.GetFullPath(Path.Combine(root, relative));
            if (!target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("备份条目越出恢复目录：" + entry.FullName);

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using (var input = entry.Open())
            using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            {
                input.CopyTo(output, 1 << 16);
                count++;
                total += output.Length;
            }
            if (count > 500_000 || total > 256L * 1024 * 1024 * 1024)
                throw new InvalidDataException("备份内容超过安全限制，已停止恢复。");
        }
        if (count == 0) throw new InvalidDataException("备份里没有任何文件，已取消恢复。");
    }

    private static long MeasureDirectory(string path)
    {
        try
        {
            long total = 0;
            foreach (var file in Directory.EnumerateFiles(path, "*", RecursiveOptions))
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

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);
        foreach (var c in name) builder.Append(invalid.Contains(c) || c < 32 ? '_' : c);
        var result = builder.ToString().Trim().TrimEnd('.');
        return result.Length == 0 ? "save" : result;
    }

    private static string? NormalizeSegment(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var value = name.Trim();
        if (value is "." or "..") return null;
        if (value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        if (value.Contains(Path.DirectorySeparatorChar) || value.Contains(Path.AltDirectorySeparatorChar)) return null;
        if (!string.Equals(Path.GetFileName(value), value, StringComparison.Ordinal)) return null;
        return value;
    }
}

/// <summary>最小 NBT 读取器：只从 level.dat 中读取 Data.LevelName，失败时由调用方回退到文件夹名。</summary>
internal static class GameContentNbt
{
    public static string? TryReadLevelName(string levelDatPath)
    {
        try
        {
            if (!File.Exists(levelDatPath)) return null;
            var info = new FileInfo(levelDatPath);
            if (info.Length == 0 || info.Length > 64L * 1024 * 1024) return null;
            using var file = new FileStream(levelDatPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var reader = new BinaryReader(gzip, Encoding.UTF8, leaveOpen: true);
            if (reader.ReadByte() != 10) return null;
            _ = ReadString(reader);
            return ScanRootCompound(reader, 0);
        }
        catch
        {
            return null;
        }
    }

    private static string? ScanRootCompound(BinaryReader reader, int depth)
    {
        if (depth > 32) throw new InvalidDataException("NBT 嵌套过深。");
        while (true)
        {
            var type = reader.ReadByte();
            if (type == 0) return null;
            if (type > 12) throw new InvalidDataException("未知的 NBT 标签类型。");
            var name = ReadString(reader);
            if (type == 10 && name == "Data") return ScanDataCompound(reader, depth + 1);
            SkipPayload(reader, type, depth + 1);
        }
    }

    private static string? ScanDataCompound(BinaryReader reader, int depth)
    {
        if (depth > 32) throw new InvalidDataException("NBT 嵌套过深。");
        while (true)
        {
            var type = reader.ReadByte();
            if (type == 0) return null;
            if (type > 12) throw new InvalidDataException("未知的 NBT 标签类型。");
            var name = ReadString(reader);
            if (type == 8 && name == "LevelName") return ReadString(reader);
            if (type == 10) SkipCompound(reader, depth + 1);
            else SkipPayload(reader, type, depth + 1);
        }
    }

    private static void SkipCompound(BinaryReader reader, int depth)
    {
        if (depth > 32) throw new InvalidDataException("NBT 嵌套过深。");
        while (true)
        {
            var type = reader.ReadByte();
            if (type == 0) return;
            if (type > 12) throw new InvalidDataException("未知的 NBT 标签类型。");
            _ = ReadString(reader);
            SkipPayload(reader, type, depth + 1);
        }
    }

    private static void SkipPayload(BinaryReader reader, int type, int depth)
    {
        switch (type)
        {
            case 1: Skip(reader, 1); return;
            case 2: Skip(reader, 2); return;
            case 3: Skip(reader, 4); return;
            case 4: Skip(reader, 8); return;
            case 5: Skip(reader, 4); return;
            case 6: Skip(reader, 8); return;
            case 7:
            {
                var length = ReadInt32(reader);
                if (length < 0) throw new InvalidDataException("无效的 NBT 数组长度。");
                Skip(reader, length);
                return;
            }
            case 8:
            {
                var length = ReadUInt16(reader);
                Skip(reader, length);
                return;
            }
            case 9:
            {
                if (depth > 32) throw new InvalidDataException("NBT 嵌套过深。");
                var elementType = reader.ReadByte();
                var count = ReadInt32(reader);
                if (count < 0 || count > 50_000_000) throw new InvalidDataException("无效的 NBT 列表长度。");
                for (var i = 0; i < count; i++)
                {
                    if (elementType == 10) SkipCompound(reader, depth + 1);
                    else if (elementType == 0) throw new InvalidDataException("无效的 NBT 列表元素类型。");
                    else SkipPayload(reader, elementType, depth + 1);
                }
                return;
            }
            case 10:
                SkipCompound(reader, depth);
                return;
            case 11:
            {
                var length = ReadInt32(reader);
                if (length < 0) throw new InvalidDataException("无效的 NBT 数组长度。");
                Skip(reader, (long)length * 4);
                return;
            }
            case 12:
            {
                var length = ReadInt32(reader);
                if (length < 0) throw new InvalidDataException("无效的 NBT 数组长度。");
                Skip(reader, (long)length * 8);
                return;
            }
            default:
                throw new InvalidDataException("不支持的 NBT 标签类型。");
        }
    }

    private static string ReadString(BinaryReader reader)
    {
        var length = ReadUInt16(reader);
        var bytes = reader.ReadBytes(length);
        if (bytes.Length != length) throw new EndOfStreamException();
        return Encoding.UTF8.GetString(bytes);
    }

    private static ushort ReadUInt16(BinaryReader reader)
    {
        var high = reader.ReadByte();
        var low = reader.ReadByte();
        return (ushort)((high << 8) | low);
    }

    private static int ReadInt32(BinaryReader reader)
    {
        var b1 = reader.ReadByte();
        var b2 = reader.ReadByte();
        var b3 = reader.ReadByte();
        var b4 = reader.ReadByte();
        return (b1 << 24) | (b2 << 16) | (b3 << 8) | b4;
    }

    private static void Skip(BinaryReader reader, long count)
    {
        if (count < 0 || count > 512L * 1024 * 1024) throw new InvalidDataException("无效的 NBT 数据长度。");
        var buffer = new byte[8192];
        while (count > 0)
        {
            var read = reader.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
            if (read <= 0) throw new EndOfStreamException();
            count -= read;
        }
    }
}
