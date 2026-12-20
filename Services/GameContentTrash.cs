using System.Globalization;
using System.Runtime.InteropServices;

namespace SweetPotatoManager.Services;

/// <summary>
/// 删除游戏内容时的安全兜底：优先调用系统回收站；系统回收站不可用时移入管理器自己的回收站目录，
/// 不会直接永久删除。调用方必须在游戏未运行时调用。
/// </summary>
public static class GameContentTrash
{
    public sealed record DeleteOutcome(bool Recycled, string Location, string Message);

    public static Task<DeleteOutcome> DeleteAsync(string path, CancellationToken ct = default) =>
        Task.Run(() => DeleteCore(path, ct), ct);

    private static DeleteOutcome DeleteCore(string path, CancellationToken ct)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full) && !Directory.Exists(full))
            throw new FileNotFoundException("要删除的条目已经不存在。", full);
        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && Path.TrimEndingDirectorySeparator(full).Equals(
                Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("拒绝删除驱动器根目录。");

        ct.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows() && TryRecycle(full))
            return new DeleteOutcome(true, full, "已移入系统回收站，可在回收站中还原。");

        ct.ThrowIfCancellationRequested();
        var folder = Path.Combine(GameContentStorage.TrashRoot,
            DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, Path.GetFileName(Path.TrimEndingDirectorySeparator(full)));
        for (var i = 1; i < 500 && (File.Exists(target) || Directory.Exists(target)); i++)
            target = Path.Combine(folder, Path.GetFileName(Path.TrimEndingDirectorySeparator(full)) + "-" + i.ToString(CultureInfo.InvariantCulture));
        MoveWithFallback(full, target, ct);
        return new DeleteOutcome(false, target, "系统回收站不可用，已移入管理器回收站：" + target);
    }

    /// <summary>同卷重命名；跨卷或重命名失败时使用“复制完成后删除源”的保守回退。</summary>
    private static void MoveWithFallback(string source, string target, CancellationToken ct)
    {
        var isDirectory = Directory.Exists(source);
        try
        {
            if (isDirectory) Directory.Move(source, target);
            else File.Move(source, target);
            return;
        }
        catch (IOException)
        {
            // 跨卷等情况，走复制后删除。
        }
        catch (UnauthorizedAccessException)
        {
            // 交给复制回退给出更具体的错误。
        }

        try
        {
            if (isDirectory)
            {
                CopyDirectory(source, target, ct);
                Directory.Delete(source, true);
            }
            else
            {
                File.Copy(source, target, true);
                File.Delete(source);
            }
        }
        catch
        {
            try
            {
                if (Directory.Exists(target)) Directory.Delete(target, true);
                else if (File.Exists(target)) File.Delete(target);
            }
            catch
            {
                // 清理失败不覆盖原始错误。
            }
            throw;
        }
    }

    private static void CopyDirectory(string source, string target, CancellationToken ct)
    {
        Directory.CreateDirectory(target);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        foreach (var directory in Directory.EnumerateDirectories(source, "*", options))
        {
            ct.ThrowIfCancellationRequested();
            CopyDirectory(directory, Path.Combine(target, Path.GetFileName(directory)), ct);
        }
        foreach (var file in Directory.EnumerateFiles(source, "*", options))
        {
            ct.ThrowIfCancellationRequested();
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
        }
    }

    // ---------- 系统回收站 ----------

    private const uint FoDelete = 0x0003;
    private const ushort FofSilent = 0x0004;
    private const ushort FofNoConfirmation = 0x0010;
    private const ushort FofAllowUndo = 0x0040;
    private const ushort FofNoErrorUi = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOperationW
    {
        public IntPtr hwnd;
        public uint wFunc;
        public IntPtr pFrom;
        public IntPtr pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    private static extern int SHFileOperation(ref ShFileOperationW operation);

    private static bool TryRecycle(string fullPath)
    {
        IntPtr buffer = IntPtr.Zero;
        try
        {
            var chars = (fullPath + "\0\0").ToCharArray();
            buffer = Marshal.AllocHGlobal(chars.Length * sizeof(char));
            Marshal.Copy(chars, 0, buffer, chars.Length);
            var operation = new ShFileOperationW
            {
                hwnd = IntPtr.Zero,
                wFunc = FoDelete,
                pFrom = buffer,
                pTo = IntPtr.Zero,
                fFlags = FofAllowUndo | FofNoConfirmation | FofNoErrorUi | FofSilent,
                lpszProgressTitle = null,
            };
            return SHFileOperation(ref operation) == 0 && !operation.fAnyOperationsAborted;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
        }
    }
}
