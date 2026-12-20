using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SweetPotatoManager.Services;

namespace SweetPotatoManager.Views;

/// <summary>
/// 「游戏设置 → 设置」Pivot 的宿主页：左侧实例功能列表，右侧按分类导航到真实的游戏内容页面
/// （设置、修改、导出、存档、截图、模组、资源包、光影包）。
/// </summary>
public sealed partial class GameOptionsPage : Page
{
    private readonly ManagerContext _context = AppServices.RequireContext();
    private readonly List<GameOptionsCategoryItem> _categories =
    [
        new("settings", "设置", "\uE713"),
        new("mods", "修改", "\uE70F"),
        new("export", "导出", "\uE792"),
        new("saves", "存档", "\uE74E"),
        new("screenshots", "截图", "\uE91B"),
        new("modlist", "模组", "\uE74C"),
        new("resourcepacks", "资源包", "\uE7B8"),
        new("shaderpacks", "光影包", "\uE706"),
    ];
    private bool _subscribed;
    private string? _lastDirectory;

    public GameOptionsPage()
    {
        InitializeComponent();
        Categories.ItemsSource = _categories;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribed)
        {
            _context.GameChanged += OnGameChanged;
            _context.StateChanged += OnStateChanged;
            _subscribed = true;
        }
        RefreshChrome();
        if (Categories.SelectedIndex < 0)
        {
            var wanted = _categories.FindIndex(item => item.Key == "settings");
            Categories.SelectedIndex = wanted >= 0 ? wanted : 0;
        }
        else
        {
            NavigateSelected();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribed) return;
        _context.GameChanged -= OnGameChanged;
        _context.StateChanged -= OnStateChanged;
        _subscribed = false;
    }

    private void OnGameChanged()
    {
        if (!DispatcherQueue.HasThreadAccess) { DispatcherQueue.TryEnqueue(RefreshChrome); return; }
        if (_subscribed) RefreshChrome();
    }

    private void OnStateChanged()
    {
        if (!DispatcherQueue.HasThreadAccess) { DispatcherQueue.TryEnqueue(OnStateChanged); return; }
        if (!_subscribed) return;
        var before = _lastDirectory;
        RefreshChrome();
        if (!string.Equals(before, _lastDirectory, StringComparison.OrdinalIgnoreCase))
            NavigateSelected();
    }

    private void CategoryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_subscribed) return;
        NavigateSelected();
    }

    private void RefreshChrome()
    {
        var version = MinecraftLauncher.GetClientVersion(_context.State.ClientPath);
        var directory = version?.Directory ?? "";
        _lastDirectory = directory;
        InstanceNameText.Text = version?.Name ??
            (string.IsNullOrWhiteSpace(_context.State.ClientPath) ? "未选择实例" : Path.GetFileName(_context.State.ClientPath));
        InstancePathText.Text = directory.Length == 0
            ? "未找到 SweetPotatoClient 实例目录，请先在「启动」中确认实例。"
            : directory;
        var starting = _context.StartingGame;
        var running = _context.IsGameRunning;
        GameStateText.Text = starting ? "游戏启动中 · 修改已禁用" : running ? "游戏运行中 · 修改已禁用" : "就绪 · 可编辑内容";
        RunNotice.IsOpen = starting || running;
    }

    private void NavigateSelected()
    {
        var index = Categories.SelectedIndex;
        if (index < 0 || index >= _categories.Count) return;
        var key = _categories[index].Key;
        switch (key)
        {
            case "settings":
                ContentFrame.Navigate(typeof(GameContentSettingsPage));
                break;
            case "mods":
                ContentFrame.Navigate(typeof(GameContentFilesPage), new GameContentFilesRequest(
                    GameContentKind.Mods,
                    ShowConfigLink: true,
                    Title: "修改",
                    Hint: "管理 Mod 的启用状态与文件；需要调整 Mod 配置时，可前往「配置文件」页的完整配置编辑器。"));
                break;
            case "export":
                ContentFrame.Navigate(typeof(GameContentExportPage));
                break;
            case "saves":
                ContentFrame.Navigate(typeof(GameContentSavesPage));
                break;
            case "screenshots":
                ContentFrame.Navigate(typeof(GameContentScreenshotsPage));
                break;
            case "modlist":
                ContentFrame.Navigate(typeof(GameContentFilesPage), new GameContentFilesRequest(
                    GameContentKind.Mods,
                    Title: "模组",
                    Hint: "mods 目录中的 Mod 文件：启用、禁用、打开文件位置或移入回收站。"));
                break;
            case "resourcepacks":
                ContentFrame.Navigate(typeof(GameContentFilesPage), new GameContentFilesRequest(
                    GameContentKind.ResourcePacks,
                    Title: "资源包",
                    Hint: "resourcepacks 目录中的资源包。启用/禁用与 PCL 一致，通过文件名后缀 .disabled 切换。"));
                break;
            case "shaderpacks":
                ContentFrame.Navigate(typeof(GameContentFilesPage), new GameContentFilesRequest(
                    GameContentKind.ShaderPacks,
                    Title: "光影包",
                    Hint: "shaderpacks 目录中的光影包。启用/禁用与 PCL 一致，通过文件名后缀 .disabled 切换。"));
                break;
        }
        ContentFrame.BackStack.Clear();
    }
}

public sealed class GameOptionsCategoryItem(string key, string name, string glyph)
{
    public string Key { get; } = key;
    public string Name { get; } = name;
    public string Glyph { get; } = glyph;
}
