using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SweetPotatoManager.Services;
using Windows.Storage.Pickers;
using Windows.UI;
using WinRT.Interop;

namespace SweetPotatoManager;

public static class AppServices
{
    public static ManagerContext? Context { get; set; }
    public static Window? MainWindow { get; set; }

    public static ManagerContext RequireContext() =>
        Context ?? throw new InvalidOperationException("Manager context 尚未初始化");

    public static void Navigate(string tag)
    {
        if (MainWindow is MainWindow window)
        {
            window.Navigate(tag);
        }
    }
}

public static class UiHelpers
{
    public static async Task ShowAsync(XamlRoot? root, string title, string content, string close = "知道了")
    {
        if (root == null) return;
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new ScrollViewer
            {
                Content = new TextBlock
                {
                    Text = content,
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 620,
                },
                MaxHeight = 440,
            },
            CloseButtonText = close,
            XamlRoot = root,
        };
        await dialog.ShowAsync();
    }

    public static async Task<bool> ConfirmAsync(XamlRoot? root, string title, string content, string yes = "继续")
    {
        if (root == null) return false;
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock
            {
                Text = content,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 620,
            },
            PrimaryButtonText = yes,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = root,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    public static async Task<string?> PickFolderAsync()
    {
        var window = AppServices.MainWindow;
        if (window == null) return null;
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        var handle = WindowNative.GetWindowHandle(window);
        InitializeWithWindow.Initialize(picker, handle);
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    public static BitmapImage? LoadBitmap(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            return new BitmapImage(new Uri(path));
        }
        catch
        {
            return null;
        }
    }

    public static string Shorten(string text, int max)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= max) return text;
        return text[..Math.Max(0, max - 1)] + "…";
    }
}
