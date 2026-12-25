using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using SweetPotatoManager.Services;

namespace SweetPotatoManager.Views;

/// <summary>
/// Mod / 资源包 / 光影包共用的本地内容管理页。启停与 PCL 一致，只在同目录内重命名 .disabled / .old 后缀；
/// 删除先确认，然后优先移入系统回收站。游戏运行期间只读。
/// </summary>
public sealed partial class GameContentFilesPage : Page
{
    private readonly ManagerContext _context = AppServices.RequireContext();
    private GameContentFilesRequest _request = new(GameContentKind.Mods);
    private List<GameContentItem> _all = [];
    private string _gameDirectory = "";
    private string _lastFolder = "";
    private bool _subscribed;
    private bool _ready;
    private bool _loading;
    private bool _instanceMissing;
    private bool _folderMissing;
    private string? _loadError;
    private int _loadVersion;

    public GameContentFilesPage()
    {
        InitializeComponent();
        FilterBox.ItemsSource = new[] { "全部", "已启用", "已禁用" };
        FilterBox.SelectedIndex = 0;
    }

    private bool CanModifyNow => !(_context.StartingGame || _context.IsGameRunning);

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _request = e.Parameter as GameContentFilesRequest ?? new GameContentFilesRequest(GameContentKind.Mods);
        ApplyRequestCopy();
        if (!_subscribed)
        {
            _context.GameChanged += OnGameChanged;
            _subscribed = true;
        }
        _ready = false;
        Notice.IsOpen = false;
        SearchBox.Text = "";
        FilterBox.SelectedIndex = 0;
        _ready = true;
        UpdateRunState();
        await ReloadAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _ready = false;
        _loadVersion++;
        if (_subscribed)
        {
            _context.GameChanged -= OnGameChanged;
            _subscribed = false;
        }
        base.OnNavigatedFrom(e);
    }

    private void ApplyRequestCopy()
    {
        var kind = _request.Kind;
        var label = GameContentText.KindLabel(kind);
        TitleText.Text = _request.Title ?? (kind == GameContentKind.Mods ? "模组" : label);
        PageHint.Text = _request.Hint ?? kind switch
        {
            GameContentKind.ResourcePacks => "resourcepacks 目录中的资源包：启用、禁用、打开文件位置或移入回收站。启用/禁用通过文件名后缀 .disabled 切换，与 PCL 一致；游戏内选中哪些资源包在 options.txt 的 resourcePacks 中设置。",
            GameContentKind.ShaderPacks => "shaderpacks 目录中的光影包：启用、禁用、打开文件位置或移入回收站。启用/禁用通过文件名后缀 .disabled 切换，与 PCL 一致；.txt 光影设置不会列为光影包。",
            _ => "mods 目录中的 Mod 文件：启用、禁用、打开文件位置或移入回收站。启用/禁用通过文件名后缀 .disabled 切换，与 PCL 一致。",
        };
        EmptyGlyph.Glyph = GameContentText.KindGlyph(kind);
        ConfigEditorButton.Visibility = _request.ShowConfigLink ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnGameChanged()
    {
        if (!DispatcherQueue.HasThreadAccess) { DispatcherQueue.TryEnqueue(OnGameChanged); return; }
        if (!_ready) return;
        UpdateRunState();
        ApplyFilter();
    }

    private async Task ReloadAsync()
    {
        var version = ++_loadVersion;
        var kind = _request.Kind;
        var folderName = GameContentText.FolderName(kind);
        var minecraft = MinecraftLauncher.GetClientVersion(_context.State.ClientPath);
        _gameDirectory = minecraft?.Directory ?? "";
        _instanceMissing = _gameDirectory.Length == 0;
        _lastFolder = _instanceMissing ? "" : Path.Combine(_gameDirectory, folderName);
        _folderMissing = !_instanceMissing && !Directory.Exists(_lastFolder);
        PathText.Text = _lastFolder.Length == 0 ? "未找到实例目录" : "目录：" + _lastFolder;
        _loadError = null;
        SetLoading(true);

        IReadOnlyList<GameContentItem> items = [];
        var error = "";
        if (!_instanceMissing && !_folderMissing)
        {
            var gameDir = _gameDirectory;
            try { items = await Task.Run(() => GameContentService.List(gameDir, kind)); }
            catch (Exception ex) { error = ex.Message; }
        }
        if (version != _loadVersion || !_ready) return;
        _all = items.ToList();
        _loadError = error.Length > 0 ? error : null;
        SetLoading(false);
        UpdateRunState();
        ApplyFilter();
    }

    private void SetLoading(bool value)
    {
        _loading = value;
        BusyRing.IsActive = value;
        BusyRing.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        UpdateRunState();
    }

    private void UpdateRunState()
    {
        var running = !CanModifyNow;
        RunNotice.IsOpen = running;
        RefreshButton.IsEnabled = !_loading;
        OpenFolderButton.IsEnabled = !_loading && !_instanceMissing;
        ConfigEditorButton.IsEnabled = !_loading;
    }

    private void ApplyFilter()
    {
        if (!_ready) return;
        var kind = _request.Kind;
        var label = GameContentText.KindLabel(kind);
        var keyword = SearchBox.Text?.Trim() ?? "";
        var filter = Math.Max(0, FilterBox.SelectedIndex);
        IEnumerable<GameContentItem> filtered = _all;
        if (keyword.Length > 0)
            filtered = filtered.Where(item =>
                item.DisplayName.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                item.RawName.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        if (filter == 1) filtered = filtered.Where(item => item.IsEnabled);
        else if (filter == 2) filtered = filtered.Where(item => !item.IsEnabled);

        var canModify = CanModifyNow;
        var rows = filtered.Select(item => new GameContentFileRow
        {
            Item = item,
            Title = item.DisplayName,
            Glyph = GameContentText.KindGlyph(kind),
            StateLabel = item.IsEnabled ? "已启用" : "已禁用",
            ToggleLabel = item.IsEnabled ? "禁用" : "启用",
            Subtitle = (string.Equals(item.RawName, item.DisplayName, StringComparison.Ordinal) ? "" : item.RawName + " · ") +
                       GameContentText.FormatSize(item.SizeBytes) + " · " + GameContentText.FormatTime(item.ModifiedAt) +
                       (item.IsDirectory ? " · 文件夹" : ""),
            CanModify = canModify,
        }).ToList();
        FilesList.ItemsSource = rows;

        var enabledCount = _all.Count(item => item.IsEnabled);
        CountText.Text = _all.Count == 0
            ? $"共 0 个{label}"
            : $"显示 {rows.Count} / 共 {_all.Count} 个 · 已启用 {enabledCount} · 已禁用 {_all.Count - enabledCount}";

        if (rows.Count > 0)
        {
            EmptyState.Visibility = Visibility.Collapsed;
            FilesList.Visibility = Visibility.Visible;
            return;
        }
        FilesList.Visibility = Visibility.Collapsed;
        EmptyState.Visibility = Visibility.Visible;
        if (_instanceMissing)
        {
            EmptyTitle.Text = "未找到游戏实例";
            EmptyMessage.Text = "请先在「启动」页确认 SweetPotatoClient 实例，再回来管理内容。";
        }
        else if (_loadError != null)
        {
            EmptyTitle.Text = "读取目录失败";
            EmptyMessage.Text = _loadError;
        }
        else if (_folderMissing)
        {
            EmptyTitle.Text = "目录还不存在";
            EmptyMessage.Text = _lastFolder + "\n启动一次游戏，或点击「打开目录」创建文件夹后再放入内容。";
        }
        else if (_all.Count == 0)
        {
            EmptyTitle.Text = "还没有" + label;
            EmptyMessage.Text = "在 " + _lastFolder + " 中放入" + label + "后，点击「刷新」即可在这里管理。";
        }
        else
        {
            EmptyTitle.Text = "没有匹配的" + label;
            EmptyMessage.Text = keyword.Length > 0 ? "试试清空搜索框或切换筛选条件。" : "试试切换上方的启用状态筛选。";
        }
    }

    private void ShowNotice(InfoBarSeverity severity, string title, string message)
    {
        Notice.Severity = severity;
        Notice.Title = title;
        Notice.Message = message;
        Notice.IsOpen = true;
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (_ready) ApplyFilter();
    }

    private void FilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ready) ApplyFilter();
    }

    private async void RefreshClicked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        await ReloadAsync();
    }

    private async void OpenFolderClicked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var kind = _request.Kind;
        if (_instanceMissing || _lastFolder.Length == 0)
        {
            ShowNotice(InfoBarSeverity.Warning, "未找到实例", "请先在「启动」页确认 SweetPotatoClient 实例。");
            return;
        }
        if (!Directory.Exists(_lastFolder))
        {
            if (!CanModifyNow)
            {
                ShowNotice(InfoBarSeverity.Warning, "游戏运行中", "目录还不存在，退出游戏后会创建它；现在无法修改目录。");
                return;
            }
            try { Directory.CreateDirectory(_lastFolder); }
            catch (Exception ex)
            {
                ShowNotice(InfoBarSeverity.Error, "无法创建目录", ex.Message);
                return;
            }
            await ReloadAsync();
        }
        if (!GameContentUi.OpenInExplorer(_lastFolder))
            ShowNotice(InfoBarSeverity.Warning, "无法打开目录", _lastFolder);
    }

    private void OpenClicked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not GameContentItem item) return;
        if (!GameContentUi.OpenInExplorer(item.FullPath, select: true))
            ShowNotice(InfoBarSeverity.Warning, "无法打开位置", "条目可能已被移动或删除，请点击「刷新」。");
    }

    private async void ToggleClicked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not GameContentItem item || _loading || _instanceMissing) return;
        if (!CanModifyNow)
        {
            ShowNotice(InfoBarSeverity.Warning, "游戏运行中", "请先退出游戏，再启用或禁用内容。");
            return;
        }
        var kind = _request.Kind;
        var wasEnabled = item.IsEnabled;
        var label = GameContentText.KindLabel(kind);
        try
        {
            await Task.Run(() => GameContentService.Toggle(_gameDirectory, kind, item, true));
            _context.AddLog($"{label}已{(wasEnabled ? "禁用" : "启用")}：{item.RawName}");
            await ReloadAsync();
            ShowNotice(InfoBarSeverity.Success, wasEnabled ? "已禁用" : "已启用",
                $"「{item.DisplayName}」已{(wasEnabled ? "禁用" : "启用")}。" +
                (kind == GameContentKind.Mods ? " 下次启动游戏时生效。" : " 文件状态已通过 .disabled 后缀切换。"));
        }
        catch (GameContentBlockedException ex)
        {
            ShowNotice(InfoBarSeverity.Warning, "游戏运行中", ex.Message);
            ApplyFilter();
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "无法切换启用状态", ex.Message);
            ApplyFilter();
        }
    }

    private async void DeleteClicked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not GameContentItem item || _loading || _instanceMissing) return;
        if (!CanModifyNow)
        {
            ShowNotice(InfoBarSeverity.Warning, "游戏运行中", "请先退出游戏，再删除内容。");
            return;
        }
        var kind = _request.Kind;
        var label = GameContentText.KindLabel(kind);
        var ok = await UiHelpers.ConfirmAsync(XamlRoot, "删除" + label,
            $"确定要删除「{item.DisplayName}」吗？\n\n{item.RawName} · {GameContentText.FormatSize(item.SizeBytes)}\n\n" +
            "删除不会直接永久清除：会优先移入系统回收站，系统回收站不可用时移入管理器回收站。",
            "移入回收站");
        if (!ok) return;
        if (!CanModifyNow)
        {
            ShowNotice(InfoBarSeverity.Warning, "游戏运行中", "请先退出游戏，再删除内容。");
            return;
        }
        try
        {
            var outcome = await GameContentService.DeleteAsync(_gameDirectory, kind, item, true);
            _context.AddLog($"已删除{label}：{item.RawName}");
            await ReloadAsync();
            ShowNotice(InfoBarSeverity.Success, "已移入回收站", outcome.Message);
        }
        catch (GameContentBlockedException ex)
        {
            ShowNotice(InfoBarSeverity.Warning, "游戏运行中", ex.Message);
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "无法删除", ex.Message);
        }
    }

    private async void ConfigEditorClicked(object sender, RoutedEventArgs e)
    {
        var ok = await GameContentUi.OpenConfigEditorAsync(this);
        if (!ok)
            ShowNotice(InfoBarSeverity.Informational, "请手动切换",
                "请在「游戏设置」中选择「Minecraft 与 Mod 配置」，在左侧搜索并打开需要的配置文件。");
    }
}

public sealed class GameContentFileRow
{
    public GameContentItem Item { get; init; } = null!;
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public string StateLabel { get; init; } = "";
    public string ToggleLabel { get; init; } = "";
    public string Glyph { get; init; } = "";
    public bool CanModify { get; init; }
}
