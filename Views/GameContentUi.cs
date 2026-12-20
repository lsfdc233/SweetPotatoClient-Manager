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
    /// 跳转到同一「游戏设置」页里的「配置文件」Pivot，并可在搜索框填入 options.txt。
    /// 不修改配置编辑器的任何代码，只通过现有 Pivot 与搜索框完成跳转。
    /// </summary>
    public static async Task<bool> OpenConfigEditorAsync(FrameworkElement page, string? searchText = null)
    {
        try
        {
            var root = FindAncestor<Page>(page);
            if (root == null) return false;
            var pivot = FindAncestor<Pivot>(page) ?? FindFirstDescendant<Pivot>(root);
            if (pivot == null || pivot.Items.Count < 3) return false;
            pivot.SelectedIndex = 2;
            if (string.IsNullOrEmpty(searchText)) return true;
            await Task.Delay(400);
            var search = root.FindName("SearchBox") as TextBox ?? FindFirstDescendant<TextBox>(root, box => box.Name == "SearchBox");
            if (search == null) return true;
            search.Text = searchText;
            search.Focus(FocusState.Programmatic);
            return true;
        }
        catch
        {
            return false;
        }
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

    private static T? FindFirstDescendant<T>(DependencyObject root, Func<T, bool>? predicate = null, int depth = 0) where T : DependencyObject
    {
        if (depth > 40) return null;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && (predicate == null || predicate(match))) return match;
            var nested = FindFirstDescendant(child, predicate, depth + 1);
            if (nested != null) return nested;
        }
        return null;
    }
}
