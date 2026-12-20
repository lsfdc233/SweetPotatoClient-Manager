using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SweetPotatoManager.Services;

namespace SweetPotatoManager.Views;

public sealed partial class GameOptionsPage : Page
{
    private readonly ManagerContext _context = AppServices.RequireContext();
    private sealed record Option(string Name, string Hint, string RelativePath, string Mode);
    private static readonly Option[] Options =
    [
        new("设置", "游戏本体设置、窗口与渲染选项。", ".", "options"),
        new("修改", "已安装的 Mod 与配置修改入口。", "mods", "list"),
        new("导出", "将当前整合包导出为整合包压缩包或清单。", ".", "export"),
        new("存档", "本地世界存档。", "saves", "list"),
        new("截图", "游戏截图。", "screenshots", "list"),
        new("模组", "mods 目录中的 Mod 文件。", "mods", "list"),
        new("资源包", "resourcepacks 目录。", "resourcepacks", "list"),
        new("光影包", "shaderpacks 目录。", "shaderpacks", "list"),
    ];
    public GameOptionsPage()
    {
        InitializeComponent();
        Loaded += (_, _) => { Categories.ItemsSource = Options.Select(o => o.Name).ToList(); Categories.SelectedIndex = 0; };
    }

    private string GameDir => MinecraftLauncher.GetClientVersion(_context.State.ClientPath)?.Directory ?? "";

    private void CategoryChanged(object sender, SelectionChangedEventArgs e) => Refresh();
    private void RefreshClicked(object sender, RoutedEventArgs e) => Refresh();

    private void Refresh()
    {
        ItemsHost.Children.Clear();
        if (Categories.SelectedIndex < 0) return;
        var option = Options[Categories.SelectedIndex];
        PageTitle.Text = option.Name;
        PageHint.Text = option.Hint;
        var dir = GameDir;
        if (string.IsNullOrWhiteSpace(dir)) { ItemsHost.Children.Add(new TextBlock { Text = "未找到游戏目录" }); return; }
        if (option.Mode == "options")
        {
            var file = Path.Combine(dir, "options.txt");
            ItemsHost.Children.Add(new TextBlock { Text = File.Exists(file) ? "options.txt · 在「配置文件」页编辑" : "没有 options.txt", Opacity = 0.7 });
            return;
        }
        if (option.Mode == "export")
        {
            ItemsHost.Children.Add(new TextBlock { Text = "导出功能将在后续版本提供；当前可打开客户端目录手动打包。", TextWrapping = TextWrapping.Wrap, Opacity = 0.75 });
            return;
        }
        var folder = Path.Combine(dir, option.RelativePath);
        if (!Directory.Exists(folder)) { ItemsHost.Children.Add(new TextBlock { Text = "目录不存在：" + folder, Opacity = 0.7, TextWrapping = TextWrapping.Wrap }); return; }
        var files = Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Take(200).ToArray();
        if (files.Length == 0) { ItemsHost.Children.Add(new TextBlock { Text = "这个目录是空的。", Opacity = 0.7 }); return; }
        foreach (var file in files)
        {
            var info = new FileInfo(file);
            ItemsHost.Children.Add(new TextBlock { Text = info.Name + "    " + FormatSize(info.Length), FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis });
        }
    }

    private static string FormatSize(long bytes) => bytes >= 1024 * 1024 ? $"{bytes / 1024.0 / 1024:F1} MB" : bytes >= 1024 ? $"{bytes / 1024.0:F1} KB" : bytes + " B";

    private async void ImportClicked(object sender, RoutedEventArgs e)
    {
        var dir = GameDir;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            await UiHelpers.ShowAsync(XamlRoot, "导入整合包", "未找到游戏目录，请先选择 SweetPotatoClient 实例。");
            return;
        }
        if (_context.StartingGame || _context.IsGameRunning)
        {
            await UiHelpers.ShowAsync(XamlRoot, "导入整合包", "游戏正在运行或启动中，请退出游戏后再导入整合包。");
            return;
        }
        ModpackImportWindow.Open(dir);
    }

    private void OpenClicked(object sender, RoutedEventArgs e)
    {
        var dir = GameDir;
        if (string.IsNullOrWhiteSpace(dir) || Categories.SelectedIndex < 0) return;
        var option = Options[Categories.SelectedIndex];
        var path = Path.GetFullPath(Path.Combine(dir, option.RelativePath));
        if (!Directory.Exists(path)) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true }); } catch { }
    }
}
