using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using SweetPotatoManager.Services;

namespace SweetPotatoManager.Views;

/// <summary>
/// 「截图」页：本地 screenshots 图片墙，缩略图通过 StorageFile 流解码（读完即释放文件句柄），
/// 支持点击预览大图、用默认看图程序打开、确认后移入回收站。
/// </summary>
public sealed partial class GameContentScreenshotsPage : Page
{
    private readonly ManagerContext _context = AppServices.RequireContext();
    private List<GameContentScreenshotRow> _rows = [];
    private string _gameDirectory = "";
    private string _folder = "";
    private string? _loadError;
    private bool _ready;
    private bool _busy;
    private bool _subscribed;
    private bool _instanceMissing;
    private bool _folderMissing;
    private int _loadVersion;

    public GameContentScreenshotsPage()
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
        UpdateRunState();
        var canModify = CanModifyNow;
        foreach (var row in _rows) row.CanModify = canModify;
    }

    private async Task ReloadAsync()
    {
        if (_busy) return;
        Notice.IsOpen = false;
        var version = ++_loadVersion;
        var minecraft = MinecraftLauncher.GetClientVersion(_context.State.ClientPath);
        _gameDirectory = minecraft?.Directory ?? "";
        _instanceMissing = _gameDirectory.Length == 0;
        _folder = _instanceMissing ? "" : GameContentScreenshots.Folder(_gameDirectory);
        _folderMissing = !_instanceMissing && !Directory.Exists(_folder);
        _loadError = null;
        PathText.Text = _folder.Length == 0 ? "截图目录：未找到实例" : "截图目录：" + _folder;
        SetBusy(true, "正在读取截图…");

        var shots = new List<GameScreenshotInfo>();
        var error = "";
        if (!_instanceMissing && !_folderMissing)
        {
            var gameDir = _gameDirectory;
            try
            {
                var list = await Task.Run(() => GameContentScreenshots.List(gameDir));
                shots = list.ToList();
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
        }
        if (version != _loadVersion || !_ready) return;
        _loadError = error.Length > 0 ? error : null;
        var canModify = CanModifyNow;
        _rows = shots.Select(info => new GameContentScreenshotRow
        {
            Info = info,
            Name = info.FileName,
            Subtitle = BuildSubtitle(info),
            ThumbnailNote = "正在生成预览…",
            CanModify = canModify,
        }).ToList();
        ShotsGrid.ItemsSource = _rows;
        SetBusy(false, "");
        ApplyEmptyState();
        _ = LoadThumbnailsAsync(_rows, version);
    }

    private async Task LoadThumbnailsAsync(List<GameContentScreenshotRow> rows, int version)
    {
        try
        {
            foreach (var row in rows)
            {
                if (version != _loadVersion || !_ready) return;
                var image = await GameContentUi.LoadImageAsync(row.Info.FullPath, 280);
                if (version != _loadVersion || !_ready) return;
                row.Thumbnail = image;
                row.ThumbnailNote = image == null ? "无法生成预览，仍可尝试打开" : "";
            }
        }
        catch
        {
            // 缩略图失败不影响列表和删除/打开操作。
        }
    }

    private static string BuildSubtitle(GameScreenshotInfo info)
    {
        var extension = Path.GetExtension(info.FileName).TrimStart('.').ToUpperInvariant();
        if (extension.Length == 0) extension = "图片";
        return $"{extension} · {GameContentText.FormatSize(info.SizeBytes)} · {GameContentText.FormatTime(info.ModifiedAt)}";
    }

    private void ApplyEmptyState()
    {
        CountText.Text = _rows.Count == 0 ? "共 0 张截图" : $"共 {_rows.Count} 张截图";
        if (_rows.Count > 0)
        {
            EmptyState.Visibility = Visibility.Collapsed;
            ShotsGrid.Visibility = Visibility.Visible;
            return;
        }
        ShotsGrid.Visibility = Visibility.Collapsed;
        EmptyState.Visibility = Visibility.Visible;
        if (_instanceMissing)
        {
            EmptyTitle.Text = "未找到游戏实例";
            EmptyMessage.Text = "请先在「启动」页确认 SweetPotatoClient 实例，再回来查看截图。";
        }
        else if (_loadError != null)
        {
            EmptyTitle.Text = "读取截图失败";
            EmptyMessage.Text = _loadError;
        }
        else if (_folderMissing)
        {
            EmptyTitle.Text = "screenshots 目录还不存在";
            EmptyMessage.Text = _folder + "\n在游戏内按 F2 截图后，点击「刷新」；也可以点击「打开截图目录」创建它。";
        }
        else
        {
            EmptyTitle.Text = "还没有截图";
            EmptyMessage.Text = _folder + "\n在游戏内按 F2 截图后，点击「刷新」即可在这里预览。";
        }
    }

    private void UpdateRunState()
    {
        var running = !CanModifyNow;
        RunNotice.IsOpen = running;
        OpenFolderButton.IsEnabled = !_busy && !_instanceMissing;
        RefreshButton.IsEnabled = !_busy;
        BusyRing.IsActive = _busy;
        BusyRing.Visibility = _busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetBusy(bool value, string text)
    {
        _busy = value;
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

    private async void PreviewClicked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not GameScreenshotInfo info) return;
        if (!File.Exists(info.FullPath))
        {
            ShowNotice(InfoBarSeverity.Warning, "截图已不存在", "文件可能已被移动或删除，请点击「刷新」。");
            return;
        }
        var bitmap = await GameContentUi.LoadImageAsync(info.FullPath);
        if (bitmap == null)
        {
            ShowNotice(InfoBarSeverity.Error, "无法预览", "无法解码这张图片，请尝试用「打开」交给系统看图程序。");
            return;
        }
        var image = new Image
        {
            Source = bitmap,
            Stretch = Stretch.Uniform,
            MaxWidth = 900,
            MaxHeight = 580,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        var body = new StackPanel { Spacing = 8, MaxWidth = 920 };
        body.Children.Add(image);
        body.Children.Add(new TextBlock
        {
            Text = $"{info.FileName} · {GameContentText.FormatSize(info.SizeBytes)} · {GameContentText.FormatTime(info.ModifiedAt)}",
            FontSize = 11,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
        });
        var dialog = new ContentDialog
        {
            Title = "截图预览",
            Content = body,
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 1000d;
        try { await dialog.ShowAsync(); }
        catch { }
    }

    private void OpenClicked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not GameScreenshotInfo info) return;
        if (!GameContentUi.OpenFile(info.FullPath))
            ShowNotice(InfoBarSeverity.Warning, "无法打开截图", "文件可能已被移动或删除，请点击「刷新」。");
    }

    private async void DeleteClicked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not GameScreenshotInfo info || _busy) return;
        if (!CanModifyNow)
        {
            ShowNotice(InfoBarSeverity.Warning, "游戏运行中", "请先退出游戏，再删除截图。");
            return;
        }
        var confirmed = await UiHelpers.ConfirmAsync(XamlRoot, "删除截图",
            $"确定要删除截图「{info.FileName}」吗？\n\n{GameContentText.FormatSize(info.SizeBytes)} · {GameContentText.FormatTime(info.ModifiedAt)}\n\n" +
            "删除不会直接永久清除：会优先移入系统回收站，系统回收站不可用时移入管理器回收站。", "移入回收站");
        if (!confirmed) return;
        if (!CanModifyNow)
        {
            ShowNotice(InfoBarSeverity.Warning, "游戏运行中", "请先退出游戏，再删除截图。");
            return;
        }
        if (_folder.Length == 0 || !GameContentStorage.IsWithin(_folder, info.FullPath))
        {
            ShowNotice(InfoBarSeverity.Error, "无法删除", "只能删除当前实例 screenshots 目录下的截图。");
            return;
        }
        try
        {
            var outcome = await GameContentTrash.DeleteAsync(info.FullPath);
            _context.AddLog($"删除截图：{info.FileName}");
            await ReloadAsync();
            ShowNotice(InfoBarSeverity.Success, "已移入回收站", outcome.Message);
        }
        catch (Exception ex)
        {
            ShowNotice(InfoBarSeverity.Error, "删除失败", ex.Message);
        }
    }

    private async void OpenFolderClicked(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_instanceMissing || _folder.Length == 0)
        {
            ShowNotice(InfoBarSeverity.Warning, "未找到实例", "请先在「启动」页确认 SweetPotatoClient 实例。");
            return;
        }
        if (!Directory.Exists(_folder))
        {
            if (!CanModifyNow)
            {
                ShowNotice(InfoBarSeverity.Warning, "游戏运行中", "screenshots 目录还不存在；退出游戏后会创建它。");
                return;
            }
            try { Directory.CreateDirectory(_folder); }
            catch (Exception ex)
            {
                ShowNotice(InfoBarSeverity.Error, "无法创建目录", ex.Message);
                return;
            }
            await ReloadAsync();
        }
        if (!GameContentUi.OpenInExplorer(_folder))
            ShowNotice(InfoBarSeverity.Warning, "无法打开目录", _folder);
    }

    private async void RefreshClicked(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        await ReloadAsync();
    }
}

public sealed class GameContentScreenshotRow : INotifyPropertyChanged
{
    private BitmapImage? _thumbnail;
    private string _thumbnailNote = "";
    private bool _canModify;

    public GameScreenshotInfo Info { get; init; } = null!;
    public string Name { get; init; } = "";
    public string Subtitle { get; init; } = "";

    public BitmapImage? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (ReferenceEquals(_thumbnail, value)) return;
            _thumbnail = value;
            OnPropertyChanged();
        }
    }

    public string ThumbnailNote
    {
        get => _thumbnailNote;
        set
        {
            if (_thumbnailNote == value) return;
            _thumbnailNote = value;
            OnPropertyChanged();
        }
    }

    public bool CanModify
    {
        get => _canModify;
        set
        {
            if (_canModify == value) return;
            _canModify = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
