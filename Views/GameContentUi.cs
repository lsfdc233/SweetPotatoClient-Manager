using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SweetPotatoManager.Services;
using Windows.Storage;

namespace SweetPotatoManager.Views;

/// <summary>传给内容管理页面的参数。</summary>
public sealed record GameContentFilesRequest(
    GameContentKind Kind,
    bool ShowConfigLink = false,
    string? Title = null,
    string? Hint = null);

internal static class GameContentUi
{
    /// <summary>
    /// 通过 StorageFile 流解码图片，解码完成后立即关闭文件流，避免 BitmapImage 长期占用文件而阻止删除。
    /// decodePixelWidth &lt;= 0 表示按原尺寸解码。
    /// </summary>
    public static async Task<BitmapImage?> LoadImageAsync(string? path, int decodePixelWidth = 0)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var stream = await file.OpenReadAsync();
            var image = new BitmapImage();
            if (decodePixelWidth > 0) image.DecodePixelWidth = decodePixelWidth;
            await image.SetSourceAsync(stream);
            return image;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>用系统默认程序打开文件（例如用照片应用打开截图）。</summary>
    public static bool OpenFile(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
            Process.Start(new ProcessStartInfo(Path.GetFullPath(path)) { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>在资源管理器中打开目录；select=true 时选中文件/文件夹本身。</summary>
    public static bool OpenInExplorer(string path, bool select = false)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var full = Path.GetFullPath(path);
            if (!File.Exists(full) && !Directory.Exists(full)) return false;
            if (select)
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + full + "\"") { UseShellExecute = true });
                return true;
            }
            var directory = Directory.Exists(full) ? full : Path.GetDirectoryName(full) ?? "";
            if (!Directory.Exists(directory)) return false;
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + directory + "\"") { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 通过设置页的显式入口跳转，避免依赖 Pivot 序号与加载延迟。
    /// </summary>
    public static Task<bool> OpenConfigEditorAsync(FrameworkElement page, string? searchText = null)
    {
        var settings = FindAncestor<GameSettingsPage>(page);
        if (settings == null) return Task.FromResult(false);
        settings.OpenEditor(searchText);
        return Task.FromResult(true);
    }

    private static T? FindAncestor<T>(DependencyObject? start) where T : DependencyObject
    {
        var current = start;
        var guard = 0;
        while (current != null && guard++ < 80)
        {
            if (current is T match && !ReferenceEquals(current, start)) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }
}
