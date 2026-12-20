using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinRT.Interop;

namespace SweetPotatoManager.Views;

/// <summary>独立的整合包导入窗口，承载 ModpackImportPage；每次打开只保留一个窗口。</summary>
public sealed partial class ModpackImportWindow : Window
{
    internal static ModpackImportWindow? Active { get; private set; }

    public ModpackImportWindow(string gameDir)
    {
        InitializeComponent();
        Title = "导入整合包";
        try { SystemBackdrop = new MicaBackdrop(); } catch { /* Windows 10 等不支持时使用默认背景 */ }
        try
        {
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var width = Math.Min(1180, Math.Max(780, area.WorkArea.Width - 100));
            var height = Math.Min(900, Math.Max(640, area.WorkArea.Height - 100));
            AppWindow.Resize(new SizeInt32(width, height));
        }
        catch
        {
            // 调整窗口大小失败不影响导入。
        }
        RootFrame.Navigate(typeof(ModpackImportPage), gameDir);
        Closed += (_, _) =>
        {
            if (ReferenceEquals(Active, this)) Active = null;
        };
    }

    public static void Open(string gameDir)
    {
        if (Active != null)
        {
            try { Active.Activate(); return; } catch { /* 旧窗口已关闭 */ }
        }
        Active = new ModpackImportWindow(gameDir);
        try { Active.Activate(); } catch { /* 允许在后台打开 */ }
    }

    internal static nint ActiveHandle => Active is { } window ? WindowNative.GetWindowHandle(window) : 0;

    internal static void CloseCurrent() => Active?.Close();
}
