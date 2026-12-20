using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using SweetPotatoManager.Services;

namespace SweetPotatoManager.Views;

/// <summary>
/// 「存档」页：列出 saves 目录，支持逐个备份为 ZIP、从备份选择恢复、打开和移入回收站。
/// 恢复由 GameContentSaves 在临时目录完整解压成功后原子替换，旧存档优先进入系统回收站。
/// </summary>
public sealed partial class GameContentSavesPage : Page
{
    private readonly ManagerContext _context = AppServices.RequireContext();
    private List<GameSaveInfo> _saves = [];
    private Dictionary<string, BitmapImage> _icons = new(StringComparer.OrdinalIgnoreCase);
    private string _gameDirectory = "";
    private string _savesDirectory = "";
    private string? _loadError;
    private bool _ready;
    private bool _busy;
    private bool _subscribed;
    private bool _instanceMissing;
    private bool _folderMissing;
    private int _dataVersion;

    public GameContentSavesPage()
    {
        InitializeComponent();
    }

    private bool CanModifyNow => !(_context.StartingGame || _context.IsGameRunning);

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (!_subscribed)
        {
            _context.GameChanged += OnGameChanged;
            _subscribed = true;
        }
        _ready = true;
        await ReloadAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _ready = false;
        _dataVersion++;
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
        UpdateRunState();
        ApplySaves();
    }

    private async Task ReloadAsync(bool clearNotice = true)
    {
        if (_busy) return;
        if (clearNotice) Notice.IsOpen = false;
        SetBusy(true, "正在读取存档…");
        try { await LoadDataAsync(); }
        finally { SetBusy(false, ""); }
    }

    private async Task LoadDataAsync()
    {
        var version = ++_dataVersion;
        var minecraft = MinecraftLauncher.GetClientVersion(_context.State.ClientPath);
        _gameDirectory = minecraft?.Directory ?? "";
        _instanceMissing = _gameDirectory.Length == 0;
        _savesDirectory = _instanceMissing ? "" : GameContentSaves.SavesDirectory(_gameDirectory);
        _folderMissing = !_instanceMissing && !Directory.Exists(_savesDirectory);
        PathText.Text = _savesDirectory.Length == 0 ? "存档目录：未找到实例" : "存档目录：" + _savesDirectory;
        BackupsPathText.Text = "备份目录：" + GameContentStorage.SaveBackupsRoot;
        _loadError = null;

        var saves = new List<GameSaveInfo>();
        var error = "";
        if (!_instanceMissing && !_folderMissing)
        {
            var gameDir = _gameDirectory;
            try
            {
                var list = await Task.Run(() => GameContentSaves.List(gameDir));
                saves = list.ToList();
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
        }
        if (version != _dataVersion || !_ready) return;

        var icons = new Dictionary<string, BitmapImage>(StringComparer.OrdinalIgnoreCase);
        foreach (var save in saves)
        {
            if (save.IconPath == null) continue;
            var image = await GameContentUi.LoadImageAsync(save.IconPath, 64);
            if (version != _dataVersion || !_ready) return;
            if (image != null) icons[save.FolderPath] = image;
        }
        if (version != _dataVersion || !_ready) return;

        _saves = saves;
        _icons = icons;
        _loadError = error.Length > 0 ? error : null;
        ApplySaves();
    }

    private void ApplySaves()
    {
        if (!_ready) return;
        var canModify = CanModifyNow;
        var rows = _saves.Select(save => new GameContentSaveRow
        {
            Save = save,
            Title = save.DisplayName,
            Icon = _icons.GetValueOrDefault(save.FolderPath),
            Subtitle = BuildSubtitle(save),
            CanModify = canModify,
        }).ToList();
        SavesList.ItemsSource = rows;
        CountText.Text = _saves.Count == 0
            ? "共 0 个存档"
            : $"共 {_saves.Count} 个存档 · 备份 {_saves.Sum(save => save.BackupCount)} 个（备份目录会保留已删除存档的备份）";

        if (rows.Count > 0)
        {
            EmptyState.Visibility = Visibility.Collapsed;
            SavesList.Visibility = Visibility.Visible;
            return;
        }
        SavesList.Visibility = Visibility.Collapsed;
        EmptyState.Visibility = Visibility.Visible;
        if (_instanceMissing)
        {
            EmptyTitle.Text = "未找到游戏实例";
            EmptyMessage.Text = "请先在「启动」页确认 SweetPotatoClient 实例，再回来管理存档。";
        }
        else if (_loadError != null)
        {
            EmptyTitle.Text = "读取存档失败";
            EmptyMessage.Text = _loadError;
        }
        else if (_folderMissing)
        {
            EmptyTitle.Text = "saves 目录还不存在";
            EmptyMessage.Text = _savesDirectory + "\n启动一次游戏并创建世界后，存档会自动出现在这里；也可以点击「打开存档目录」创建它。";
        }
        else
        {
            EmptyTitle.Text = "还没有存档";
            EmptyMessage.Text = _savesDirectory + "\n启动游戏并创建或进入一个世界后，存档会显示在这里。";
        }
    }

    private static string BuildSubtitle(GameSaveInfo save)
    {
        var text = $"{save.FolderName} · {GameContentText.FormatSize(save.SizeBytes)} · 最后修改 {GameContentText.FormatTime(save.LastModified)}";
        text += save.BackupCount > 0 ? $" · 已有 {save.BackupCount} 个备份" : " · 尚无备份";
        if (!save.HasLevel) text += " · 未找到 level.dat";
        return text;
    }

    private void UpdateRunState()
    {
        var running = !CanModifyNow;
        RunNotice.IsOpen = running;
        RestoreAnyButton.IsEnabled = !_busy;
        OpenSavesButton.IsEnabled = !_busy && !_instanceMissing;
        OpenBackupsButton.IsEnabled = !_busy;
        RefreshButton.IsEnabled = !_busy;
        SavesList.IsEnabled = !_busy;
    }

    private void SetBusy(bool value, string text)
    {
        _busy = value;
        BusyRing.IsActive = value;
        BusyRing.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        BusyText.Text = text;
        UpdateRunState();
    }

    private void ShowNotice(InfoBarSeverity severity, string title, string message)
    {
        Notice.Severity = severity;
        Notice.Title = title;
        Notice.Message = message;
        Notice.IsOpen = true;
    }

    private static string FormatBackupLabel(GameSaveBackup backup) =>
        $"{backup.DisplayName} · {GameContentText.FormatTime(backup.CreatedAt)} · {backup.SaveFolderName} · {GameContentText.FormatSize(backup.SizeBytes)}";

    private async void RestoreAnyClicked(object sender, RoutedEventArgs e) => await ShowRestoreDialogAsync(null);

    private async void RestoreSaveClicked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is GameSaveInfo save) await ShowRestoreDialogAsync(save);
    }

    private async Task ShowRestoreDialogAsync(GameSaveInfo? save)
    {
        if (_busy || _instanceMissing)
        {
            if (_instanceMissing) ShowNotice(InfoBarSeverity.Warning, "未找到实例", "请先在「启动」页确认 SweetPotatoClient 实例。");
            return;
        }
        List<GameSaveBackup> backups;
        try
        {
            backups = (save == null ? GameContentSaves.ListBackups() : GameContentSaves.ListBackups(save.FolderName)).ToList();
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "无法读取备份列表", ex.Message);
            return;
        }
        if (backups.Count == 0)
        {
            await UiHelpers.ShowAsync(XamlRoot, "从备份恢复",
                save == null
                    ? "还没有任何存档备份。请先对要保护的存档点击「备份」创建备份。"
                    : $"「{save.DisplayName}」还没有备份。请先点击该存档的「备份」。");
            return;
        }

        var combo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = backups.Select(FormatBackupLabel).ToList(),
            SelectedIndex = 0,
            MaxDropDownHeight = 360,
        };
        var body = new StackPanel { Spacing = 10, MinWidth = 430, MaxWidth = 600 };
        body.Children.Add(new TextBlock { Text = "选择要恢复的备份：", FontSize = 12 });
        body.Children.Add(combo);
        body.Children.Add(new TextBlock
        {
            Text = "如果目标存档已存在，会先完整解压备份到 saves 下的临时目录，再替换现有存档并把旧存档优先移入系统回收站。恢复后的存档在下次启动游戏时生效。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.78,
        });
        var dialog = new ContentDialog
        {
            Title = "从备份恢复",
            Content = body,
            PrimaryButtonText = "恢复所选备份",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        ContentDialogResult result;
        try { result = await dialog.ShowAsync(); }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "无法打开恢复对话框", ex.Message);
            return;
        }
        if (result != ContentDialogResult.Primary) return;
        var backup = backups[Math.Clamp(combo.SelectedIndex, 0, backups.Count - 1)];
        var target = Path.Combine(_savesDirectory, backup.SaveFolderName);
        if (Directory.Exists(target))
        {
            var confirmed = await UiHelpers.ConfirmAsync(XamlRoot, "覆盖现有存档？",
                $"将用备份「{backup.DisplayName}」（{GameContentText.FormatTime(backup.CreatedAt)}）覆盖现有存档文件夹：\n{backup.SaveFolderName}\n\n" +
                "当前存档会先被移入回收站；只有备份完整解压成功后才替换。", "覆盖并恢复");
            if (!confirmed) return;
        }
        await RestoreBackupAsync(backup);
    }

    private async Task RestoreBackupAsync(GameSaveBackup backup)
    {
        if (_busy) return;
        if (!CanModifyNow)
        {
            ShowNotice(InfoBarSeverity.Warning, "游戏运行中", "请先退出游戏，再恢复存档。");
            return;
        }
        SetBusy(true, $"正在恢复「{backup.DisplayName}」…");
        try
        {
            var result = await GameContentSaves.RestoreAsync(_gameDirectory, backup, true);
            _context.AddLog($"恢复存档备份：{backup.DisplayName}（{backup.SaveFolderName}）");
            await LoadDataAsync();
            ShowNotice(result.RetainedPath != null ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
                result.RetainedPath != null ? "存档已恢复（旧存档未移入回收站）" : "存档已恢复", result.Message);
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "恢复失败", ex.Message);
        }
        finally
        {
            SetBusy(false, "");
        }
    }

    private async void BackupClicked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not GameSaveInfo save || _busy) return;
        if (!CanModifyNow)
        {
            ShowNotice(InfoBarSeverity.Warning, "游戏运行中", "请先退出游戏，再备份存档。");
            return;
        }
        SetBusy(true, $"正在备份「{save.DisplayName}」…（世界较大时需要一些时间）");
        try
        {
            var backup = await GameContentSaves.BackupAsync(_gameDirectory, save, true);
            _context.AddLog($"创建存档备份：{save.DisplayName}（{backup.SaveFolderName}）-> {backup.ZipPath}");
            await LoadDataAsync();
            ShowNotice(InfoBarSeverity.Success, "备份完成",
                $"已创建存档备份：\n{backup.ZipPath}\n{GameContentText.FormatSize(backup.SizeBytes)} · {GameContentText.FormatTime(backup.CreatedAt)}");
        }
        catch (GameContentBlockedException ex)
        {
            ShowNotice(InfoBarSeverity.Warning, "游戏运行中", ex.Message);
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "备份失败", ex.Message);
        }
        finally
        {
            SetBusy(false, "");
        }
    }

    private void OpenSaveClicked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not GameSaveInfo save) return;
        if (!GameContentUi.OpenInExplorer(save.FolderPath))
            ShowNotice(InfoBarSeverity.Warning, "无法打开存档", "存档文件夹可能已被移动或删除，请点击「刷新」。");
    }

    private async void DeleteSaveClicked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not GameSaveInfo save || _busy) return;
        if (!CanModifyNow)
        {
            ShowNotice(InfoBarSeverity.Warning, "游戏运行中", "请先退出游戏，再删除存档。");
            return;
        }
        var confirmed = await UiHelpers.ConfirmAsync(XamlRoot, "删除存档",
            $"确定要删除存档「{save.DisplayName}」吗？\n\n文件夹：{save.FolderName}\n{GameContentText.FormatSize(save.SizeBytes)}" +
            (save.BackupCount > 0 ? $" · {save.BackupCount} 个已有备份仍保留在备份目录" : "") + "\n\n" +
            "删除不会直接永久清除：会优先移入系统回收站，系统回收站不可用时移入管理器回收站。", "移入回收站");
        if (!confirmed) return;
        if (!CanModifyNow)
        {
            ShowNotice(InfoBarSeverity.Warning, "游戏运行中", "请先退出游戏，再删除存档。");
            return;
        }
        if (_savesDirectory.Length == 0 || !GameContentStorage.IsWithin(_savesDirectory, save.FolderPath) ||
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(save.FolderPath))
                .Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(_savesDirectory)), StringComparison.OrdinalIgnoreCase))
        {
            ShowNotice(InfoBarSeverity.Error, "无法删除", "只能删除当前实例 saves 目录下的存档文件夹。");
            return;
        }
        SetBusy(true, $"正在删除「{save.DisplayName}」…");
        try
        {
            var outcome = await GameContentTrash.DeleteAsync(save.FolderPath);
            _context.AddLog($"删除存档：{save.DisplayName}（{save.FolderName}）");
            await LoadDataAsync();
            ShowNotice(InfoBarSeverity.Success, "已移入回收站", outcome.Message);
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "删除失败", ex.Message);
        }
        finally
        {
            SetBusy(false, "");
        }
    }

    private async void OpenSavesClicked(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_instanceMissing || _savesDirectory.Length == 0)
        {
            ShowNotice(InfoBarSeverity.Warning, "未找到实例", "请先在「启动」页确认 SweetPotatoClient 实例。");
            return;
        }
        if (!Directory.Exists(_savesDirectory))
        {
            if (!CanModifyNow)
            {
                ShowNotice(InfoBarSeverity.Warning, "游戏运行中", "saves 目录还不存在；退出游戏后会创建它。");
                return;
            }
            try { Directory.CreateDirectory(_savesDirectory); }
            catch (Exception ex)
            {
                ShowNotice(InfoBarSeverity.Error, "无法创建存档目录", ex.Message);
                return;
            }
            await ReloadAsync(clearNotice: false);
        }
        if (!GameContentUi.OpenInExplorer(_savesDirectory))
            ShowNotice(InfoBarSeverity.Warning, "无法打开目录", _savesDirectory);
    }

    private void OpenBackupsClicked(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        try { Directory.CreateDirectory(GameContentStorage.SaveBackupsRoot); } catch { }
        if (!GameContentUi.OpenInExplorer(GameContentStorage.SaveBackupsRoot))
            ShowNotice(InfoBarSeverity.Warning, "无法打开备份目录", GameContentStorage.SaveBackupsRoot);
    }

    private async void RefreshClicked(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        await ReloadAsync();
    }
}

public sealed class GameContentSaveRow
{
    public GameSaveInfo Save { get; init; } = null!;
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public BitmapImage? Icon { get; init; }
    public bool CanModify { get; init; }
}
