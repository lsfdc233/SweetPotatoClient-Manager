using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using SweetPotatoManager.Services;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace SweetPotatoManager.Views;

/// <summary>
/// 「导出」页：选择实例内容，生成当前导入器可以直接读取的离线整合包（CurseForge ZIP / Modrinth .mrpack），
/// 导出后重新读取 ZIP 并列出实际条目。游戏运行期间禁止导出。
/// </summary>
public sealed partial class GameContentExportPage : Page
{
    private readonly ManagerContext _context = AppServices.RequireContext();
    private readonly HashSet<string> _selection = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(CheckBox Box, string Key, bool Exists)> _contentBoxes = [];
    private Dictionary<string, GameContentExportCategoryStat> _stats = new(StringComparer.OrdinalIgnoreCase);
    private List<GameContentExportCategoryStat> _statList = [];
    private GameContentInstanceInfo _info = new("", null, null);
    private GameContentExportCategoryStat? _modsStat;
    private TextBlock? _modsDetail;
    private GameContentExportResult? _result;
    private string _gameDirectory = "";
    private bool _ready;
    private bool _formReady;
    private bool _loaded;
    private bool _busy;
    private bool _subscribed;
    private int _loadVersion;

    public GameContentExportPage()
    {
        InitializeComponent();
    }

    private GameContentExportFormat SelectedFormat =>
        _formReady && FormatBox.SelectedIndex == 1 ? GameContentExportFormat.ModrinthMrpack : GameContentExportFormat.CurseForgeZip;

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (!_subscribed)
        {
            _context.GameChanged += OnGameChanged;
            _subscribed = true;
        }
        _ready = true;
        _formReady = false;
        FormatBox.ItemsSource = new[]
        {
            GameContentExportCatalog.FormatLabel(GameContentExportFormat.CurseForgeZip),
            GameContentExportCatalog.FormatLabel(GameContentExportFormat.ModrinthMrpack),
        };
        FormatBox.SelectedIndex = 0;
        _formReady = true;
        await ReloadAsync(initial: true);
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

    private void OnGameChanged()
    {
        if (!DispatcherQueue.HasThreadAccess) { DispatcherQueue.TryEnqueue(OnGameChanged); return; }
        if (!_ready) return;
        UpdateButtonStates();
    }

    private async Task ReloadAsync(bool initial)
    {
        if (_busy) return;
        var version = ++_loadVersion;
        Notice.IsOpen = false;
        SetBusy(true, "正在读取实例信息与内容清单…");
        if (initial)
        {
            _formReady = false;
            _result = null;
            ResultCard.Visibility = Visibility.Collapsed;
            _loaded = false;
            _statList = [];
            _stats = new Dictionary<string, GameContentExportCategoryStat>(StringComparer.OrdinalIgnoreCase);
            _selection.Clear();
            var current = MinecraftLauncher.GetClientVersion(_context.State.ClientPath);
            NameBox.Text = current?.Name ?? "";
            VersionBox.Text = "1.0.0";
            AuthorBox.Text = "";
            FormatBox.SelectedIndex = 0;
            IncludeDisabledBox.IsChecked = false;
            _formReady = true;
        }

        var minecraft = MinecraftLauncher.GetClientVersion(_context.State.ClientPath);
        _gameDirectory = minecraft?.Directory ?? "";
        var gameDir = _gameDirectory;
        GameContentInstanceInfo info = new("", null, null);
        List<GameContentExportCategoryStat> stats = [];
        var error = "";
        if (gameDir.Length > 0)
        {
            try
            {
                (info, stats) = await Task.Run(() =>
                {
                    var instance = GameContentExportService.ReadInstanceInfo(gameDir);
                    var list = GameContentExportService.Inspect(gameDir).ToList();
                    return (instance, list);
                });
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
        }
        if (version != _loadVersion || !_ready) return;

        _info = info;
        _statList = stats;
        _stats = new Dictionary<string, GameContentExportCategoryStat>(StringComparer.OrdinalIgnoreCase);
        foreach (var stat in stats) _stats[stat.Category.Key] = stat;
        _loaded = true;
        if (initial)
        {
            foreach (var stat in stats)
                if (stat.Exists && stat.FileCount > 0) _selection.Add(stat.Category.Key);
        }
        else
        {
            _selection.RemoveWhere(key => !_stats.TryGetValue(key, out var stat) || !stat.Exists);
        }

        BuildOptions();
        UpdateInstanceText();
        UpdatePreview();
        UpdateSummary();
        SetBusy(false, "");
        BusyText.Text = "";
        if (error.Length > 0) ShowNotice(InfoBarSeverity.Error, "读取内容清单失败", error);
        else if (gameDir.Length == 0) ShowNotice(InfoBarSeverity.Warning, "未找到实例", "请先在「启动」页确认 SweetPotatoClient 实例。");
        else if (info.MinecraftVersion.Length == 0) ShowNotice(InfoBarSeverity.Warning, "未识别 Minecraft 版本", "无法从版本 JSON 确定 Minecraft 版本；缺少版本号的整合包无法被导入器识别。");
    }

    private void BuildOptions()
    {
        OptionsHost.Children.Clear();
        _contentBoxes.Clear();
        _modsStat = null;
        _modsDetail = null;
        if (_gameDirectory.Length == 0)
        {
            OptionsHost.Children.Add(new TextBlock
            {
                Text = "没有可打包的内容：未找到游戏实例目录。",
                FontSize = 12,
                Opacity = 0.7,
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }
        if (_statList.Count == 0)
        {
            OptionsHost.Children.Add(new TextBlock { Text = "没有可检查的内容。", FontSize = 12, Opacity = 0.7 });
            return;
        }
        foreach (var stat in _statList)
        {
            var key = stat.Category.Key;
            var check = new CheckBox
            {
                Content = stat.Category.Title,
                IsChecked = _selection.Contains(key),
                IsEnabled = stat.Exists,
                Margin = new Thickness(0, 2, 0, 0),
            };
            check.Checked += (_, _) => { _selection.Add(key); UpdateSummary(); };
            check.Unchecked += (_, _) => { _selection.Remove(key); UpdateSummary(); };
            _contentBoxes.Add((check, key, stat.Exists));
            OptionsHost.Children.Add(check);

            var detail = new TextBlock
            {
                FontSize = 11,
                Opacity = 0.65,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(30, -4, 0, 6),
            };
            if (stat.Category.IsMods)
            {
                _modsStat = stat;
                _modsDetail = detail;
            }
            else
            {
                detail.Text = stat.Category.Description + " ·  " + (stat.Exists
                    ? $"{stat.FileCount} 个文件 / {GameContentText.FormatSize(stat.TotalBytes)}"
                    : "未找到（跳过）");
            }
            OptionsHost.Children.Add(detail);
        }
        UpdateModsDetail();
    }

    private void UpdateModsDetail()
    {
        if (_modsStat == null || _modsDetail == null) return;
        var stat = _modsStat;
        if (!stat.Exists)
        {
            _modsDetail.Text = stat.Category.Description + " ·  未找到（跳过）";
            return;
        }
        var includeDisabled = IncludeDisabledBox.IsChecked == true;
        var count = stat.FileCount - (includeDisabled ? 0 : stat.DisabledFileCount);
        var bytes = stat.TotalBytes - (includeDisabled ? 0 : stat.DisabledBytes);
        _modsDetail.Text = stat.Category.Description + " ·  " + (includeDisabled
            ? $"将打包 {count} 个文件 / {GameContentText.FormatSize(bytes)}（含已禁用 {stat.DisabledFileCount} 个）"
            : $"将打包 {count} 个启用文件 / {GameContentText.FormatSize(bytes)}" +
              (stat.DisabledFileCount > 0 ? $"；另有 {stat.DisabledFileCount} 个已禁用文件未包含" : ""));
    }

    private void UpdateInstanceText()
    {
        if (_gameDirectory.Length == 0)
        {
            InstanceInfoText.Text = "未找到游戏实例。请先在「启动」页确认 SweetPotatoClient 实例。";
            return;
        }
        var mc = _info.MinecraftVersion.Length == 0
            ? "未识别 Minecraft 版本（无法生成可导入清单）"
            : "Minecraft " + _info.MinecraftVersion;
        InstanceInfoText.Text = $"实例内容：{mc} · {_info.LoaderDisplay}。全部内容会放入 overrides/，导入时由现有导入器直接应用。";
    }

    private void UpdatePreview()
    {
        if (!_formReady) return;
        var format = SelectedFormat;
        var stem = GameContentExportService.SuggestedFileName(NameBox.Text, VersionBox.Text);
        FileNameText.Text = "导出文件名预览：" + stem + GameContentExportCatalog.Extension(format) +
                            "  ·  " + GameContentExportCatalog.FormatLabel(format);
    }

    private List<string> ActiveSelectionKeys()
    {
        var keys = new List<string>();
        var includeDisabled = IncludeDisabledBox.IsChecked == true;
        foreach (var key in _selection)
        {
            if (!_stats.TryGetValue(key, out var stat) || !stat.Exists) continue;
            var count = stat.FileCount - (stat.Category.IsMods && !includeDisabled ? stat.DisabledFileCount : 0);
            if (count > 0) keys.Add(key);
        }
        return keys;
    }

    private void UpdateSummary()
    {
        if (!_loaded)
        {
            SelectionSummaryText.Text = "正在读取内容清单…";
            UpdateButtonStates();
            return;
        }
        var includeDisabled = IncludeDisabledBox.IsChecked == true;
        var files = 0;
        long bytes = 0;
        foreach (var key in _selection)
        {
            if (!_stats.TryGetValue(key, out var stat) || !stat.Exists) continue;
            var disabled = stat.Category.IsMods && !includeDisabled;
            var count = stat.FileCount - (disabled ? stat.DisabledFileCount : 0);
            if (count <= 0) continue;
            files += count;
            bytes += stat.TotalBytes - (disabled ? stat.DisabledBytes : 0);
        }
        SelectionSummaryText.Text = files == 0
            ? "没有可打包的文件：请勾选包含内容的类别，或根据需要启用已禁用的 Mod。"
            : $"将打包 {files} 个文件，原始大小 {GameContentText.FormatSize(bytes)}（ZIP 压缩后通常更小）。";
        UpdateButtonStates();
    }

    private void UpdateButtonStates()
    {
        var running = _context.StartingGame || _context.IsGameRunning;
        RunNotice.IsOpen = running;
        var hasSelection = ActiveSelectionKeys().Count > 0;
        var canExport = _ready && _loaded && !_busy && !running && hasSelection && _gameDirectory.Length > 0;
        ExportButton.IsEnabled = canExport;
        QuickExportButton.IsEnabled = canExport;
        RefreshButton.IsEnabled = _ready && !_busy;
        OpenOutputButton.IsEnabled = !_busy;
        IncludeDisabledBox.IsEnabled = !_busy && _modsStat is { Exists: true };
        foreach (var (box, _, exists) in _contentBoxes) box.IsEnabled = !_busy && exists;
    }

    private void SetBusy(bool value, string text)
    {
        _busy = value;
        BusyRing.IsActive = value;
        BusyRing.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        BusyText.Text = text;
        if (!value)
        {
            ExportProgress.Visibility = Visibility.Collapsed;
            ExportProgress.Value = 0;
        }
        UpdateButtonStates();
    }

    private void ShowNotice(InfoBarSeverity severity, string title, string message)
    {
        Notice.Severity = severity;
        Notice.Title = title;
        Notice.Message = message;
        Notice.IsOpen = true;
    }

    private void FormChanged(object sender, TextChangedEventArgs e)
    {
        if (_formReady) UpdatePreview();
    }

    private void FormatChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_formReady) UpdatePreview();
    }

    private void IncludeDisabledChanged(object sender, RoutedEventArgs e)
    {
        if (!_formReady) return;
        UpdateModsDetail();
        UpdateSummary();
    }

    private async void RefreshClicked(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        await ReloadAsync(initial: false);
    }

    private bool ValidateExport(out List<string> keys)
    {
        keys = ActiveSelectionKeys();
        if (_busy || !_loaded || !_ready) return false;
        if (_context.StartingGame || _context.IsGameRunning)
        {
            ShowNotice(InfoBarSeverity.Warning, "游戏运行中", "请先退出游戏再导出整合包，避免打包到不一致的文件。");
            return false;
        }
        if (_gameDirectory.Length == 0)
        {
            ShowNotice(InfoBarSeverity.Warning, "未找到实例", "请先在「启动」页确认 SweetPotatoClient 实例。");
            return false;
        }
        if (_info.MinecraftVersion.Length == 0)
        {
            ShowNotice(InfoBarSeverity.Warning, "无法导出", "无法从版本 JSON 确定 Minecraft 版本；缺少版本号的整合包无法被导入器识别。");
            return false;
        }
        if (keys.Count == 0)
        {
            ShowNotice(InfoBarSeverity.Informational, "未选择内容", "请至少勾选一类包含文件的内容。");
            return false;
        }
        if (string.IsNullOrWhiteSpace(NameBox.Text))
        {
            ShowNotice(InfoBarSeverity.Error, "缺少名称", "请填写整合包名称。");
            return false;
        }
        if (string.IsNullOrWhiteSpace(VersionBox.Text))
        {
            ShowNotice(InfoBarSeverity.Error, "缺少版本", "请填写整合包版本，例如 1.0.0。");
            return false;
        }
        return true;
    }

    private async void ExportClicked(object sender, RoutedEventArgs e)
    {
        if (!ValidateExport(out _)) return;
        var format = SelectedFormat;
        var window = AppServices.MainWindow;
        if (window == null)
        {
            ShowNotice(InfoBarSeverity.Error, "无法打开保存对话框", "主窗口不可用，请使用「保存到管理器导出目录」。");
            return;
        }
        string? path;
        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.Downloads,
                SuggestedFileName = GameContentExportService.SuggestedFileName(NameBox.Text, VersionBox.Text),
            };
            picker.FileTypeChoices.Add(GameContentExportCatalog.FormatLabel(format),
                new List<string> { GameContentExportCatalog.Extension(format) });
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
            var file = await picker.PickSaveFileAsync();
            path = file?.Path;
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "无法打开保存对话框", ex.Message + "\n可以改用「保存到管理器导出目录」按钮。");
            return;
        }
        if (string.IsNullOrWhiteSpace(path)) return;
        await RunExportAsync(format, path);
    }

    private async void QuickExportClicked(object sender, RoutedEventArgs e)
    {
        if (!ValidateExport(out _)) return;
        var format = SelectedFormat;
        var path = GameContentExportService.CreateDefaultOutputPath(NameBox.Text, VersionBox.Text, format);
        await RunExportAsync(format, path);
    }

    private async Task RunExportAsync(GameContentExportFormat format, string outputPath)
    {
        var keys = ActiveSelectionKeys();
        var request = new GameContentExportRequest
        {
            PackName = NameBox.Text,
            PackVersion = VersionBox.Text,
            Author = AuthorBox.Text,
            Format = format,
            Categories = keys,
            IncludeDisabledMods = IncludeDisabledBox.IsChecked == true,
            OutputPath = outputPath,
        };
        Notice.IsOpen = false;
        SetBusy(true, "正在准备导出…");
        ExportProgress.Visibility = Visibility.Visible;
        ExportProgress.IsIndeterminate = true;
        ExportProgress.Value = 0;
        var progress = new Progress<GameContentExportProgress>(item =>
        {
            if (!_busy) return;
            BusyText.Text = $"{item.Phase} · {item.FilesDone}/{item.FilesTotal} 个文件 · " +
                            $"{GameContentText.FormatSize(item.BytesDone)} / {GameContentText.FormatSize(item.BytesTotal)}";
            if (item.BytesTotal > 0)
            {
                ExportProgress.IsIndeterminate = false;
                ExportProgress.Value = Math.Clamp(item.BytesDone * 100.0 / item.BytesTotal, 0, 100);
            }
        });

        GameContentExportResult result;
        try
        {
            result = await GameContentExportService.ExportAsync(_gameDirectory, request, progress);
        }
        catch (Exception ex)
        {
            SetBusy(false, "");
            BusyText.Text = "导出失败，没有生成新的整合包。";
            ShowNotice(InfoBarSeverity.Error, "导出失败", ex.Message);
            UpdateButtonStates();
            return;
        }
        SetBusy(false, "");
        BusyText.Text = "";
        _result = result;
        RenderResult(result);
        _context.AddLog($"导出整合包：{result.OutputPath}（{result.FormatLabel}，{result.ContentFileCount} 个文件，{GameContentText.FormatSize(result.ArchiveBytes)}）");
        ShowNotice(InfoBarSeverity.Success, "导出完成",
            $"{result.PackName} {result.PackVersion} · {result.FormatLabel}\n{result.OutputPath}\n" +
            "可直接在「模组 → 导入整合包…」中选择该文件进行校验与导入。");
    }

    private void RenderResult(GameContentExportResult result)
    {
        ResultCard.Visibility = Visibility.Visible;
        ResultSummary.Text =
            $"{result.PackName} {result.PackVersion} · {result.FormatLabel}\n" +
            result.OutputPath + "\n" +
            $"{GameContentText.FormatSize(result.ArchiveBytes)} · {result.ContentFileCount} 个内容文件 + 1 个清单（{result.ManifestName}）· " +
            $"用时 {result.Duration.TotalSeconds:0.0} 秒\n" +
            $"Minecraft {result.MinecraftVersion} · {result.LoaderDisplay}";
        ResultHash.Text = "SHA-256：" + result.Sha256;
        if (result.Warnings.Count > 0)
        {
            ResultWarnings.Visibility = Visibility.Visible;
            ResultWarnings.Text = $"导出过程中有 {result.Warnings.Count} 条提醒：\n" +
                                  string.Join("\n", result.Warnings.Take(12)) +
                                  (result.Warnings.Count > 12 ? "\n…" : "");
        }
        else
        {
            ResultWarnings.Visibility = Visibility.Collapsed;
            ResultWarnings.Text = "";
        }
        ResultEntries.ItemsSource = result.Entries
            .Select(entry => $"{entry.ArchivePath}    ·    {GameContentText.FormatSize(entry.SizeBytes)} · 压缩后 {GameContentText.FormatSize(entry.CompressedBytes)}")
            .ToList();
    }

    private void OpenOutputClicked(object sender, RoutedEventArgs e)
    {
        var path = _result?.OutputPath ?? "";
        if (path.Length > 0 && File.Exists(path) && GameContentUi.OpenInExplorer(path, select: true)) return;
        try { Directory.CreateDirectory(GameContentStorage.ExportsRoot); } catch { }
        if (!GameContentUi.OpenInExplorer(GameContentStorage.ExportsRoot))
            ShowNotice(InfoBarSeverity.Warning, "无法打开文件夹", GameContentStorage.ExportsRoot);
    }
}
