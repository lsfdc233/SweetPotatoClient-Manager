using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SweetPotatoManager.Services;
using SweetPotatoManager.Views;
using SweetPotatoManager.Services.Updates;
using Microsoft.UI.Xaml.Navigation;
using Windows.Graphics;

namespace SweetPotatoManager;

public sealed partial class MainWindow : Window
{
    private readonly ManagerContext _context;
    private bool _initialized;
    private string _currentTag = "";

    public MainWindow()
    {
        InitializeComponent();
        AppServices.MainWindow = this;
        _context = new ManagerContext(DispatcherQueue);
        AppServices.Context = _context;
        _context.StateChanged += UpdateChrome;

        Title = "SweetPotatoClient Manager";
        PaneVersion.Text = AppInfo.Version;
        ResizeAndCenter(1280, 820);
        ApplyBackdrop();
        ConfigureCaption();

        RootGrid.SizeChanged += (_, e) =>
        {
            if (_currentTag == "home" && (e.NewSize.Width < 1200) != (e.PreviousSize.Width < 1200))
                HomePane();
        };
        RootGrid.Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (_initialized) return;
        _initialized = true;
        var explicitClient = Environment.GetCommandLineArgs()
            .FirstOrDefault(a => a.StartsWith("--client=", StringComparison.OrdinalIgnoreCase))
            ?.Substring("--client=".Length);

        await _context.InitializeAsync(explicitClient);
        UpdateChrome();

        if (ConfigStore.IsNewConfig)
        {
            await ShowFirstRunSetupAsync();
        }

        if (string.IsNullOrWhiteSpace(_context.State.ClientPath))
        {
            NavView.SelectedItem = null;
            ContentFrame.Navigate(typeof(InstallPage));
            ShowInfo("没有找到 SweetPotatoClient，请先安装或选择已有客户端。", InfoBarSeverity.Warning);
        }
        else
        {
            ForceHome();
            DispatcherQueue.TryEnqueue(ForceHome);
        }

        if (string.IsNullOrWhiteSpace(_context.State.PlayerName) && !ConfigStore.IsNewConfig)
        {
            await PromptPlayerNameAsync();
        }
        if (ContentFrame.Content is OverviewPage home) home.WelcomeToday();
        await _context.CheckReleaseAsync();
    }

    private async Task ShowFirstRunSetupAsync()
    {
        var playerBox = new TextBox
        {
            Text = _context.State.PlayerName,
            PlaceholderText = "Minecraft 玩家名，例如 Notch",
            MaxLength = 32,
        };
        var pathBox = new TextBox
        {
            Text = _context.State.ClientPath,
            PlaceholderText = @"例如 D:\minecraft\.minecraft\versions\SweetPotatoClient",
        };
        var errorText = new TextBlock
        {
            Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 185, 28, 28)),
            FontSize = 12,
            Visibility = Visibility.Collapsed,
            TextWrapping = TextWrapping.Wrap,
        };
        var browse = new Button { Content = "浏览..." };
        browse.Click += async (_, _) =>
        {
            var folder = await UiHelpers.PickFolderAsync();
            if (!string.IsNullOrWhiteSpace(folder)) pathBox.Text = folder;
        };

        var pathRow = new Grid { ColumnSpacing = 8 };
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pathRow.Children.Add(pathBox);
        Grid.SetColumn(browse, 1);
        pathRow.Children.Add(browse);

        var panel = new StackPanel { Spacing = 10, MinWidth = 460 };
        panel.Children.Add(new TextBlock
        {
            Text = "首次启动需要保存玩家名和客户端位置。",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock
        {
            Text = "玩家名",
            FontSize = 12,
            Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 100, 116, 139)),
        });
        panel.Children.Add(playerBox);
        panel.Children.Add(new TextBlock
        {
            Text = "客户端目录",
            FontSize = 12,
            Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 100, 116, 139)),
        });
        panel.Children.Add(pathRow);
        var developerMode = new CheckBox
        {
            Content = "开发人员模式（写入配置，保留调试与高级入口）",
            IsChecked = ConfigStore.Current.DeveloperMode,
            Margin = new Thickness(0, 4, 0, 0),
        };
        panel.Children.Add(developerMode);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = "首次启动设置",
            Content = panel,
            PrimaryButtonText = "保存并进入",
            CloseButtonText = "稍后",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(playerBox.Text),
            XamlRoot = RootGrid.XamlRoot,
        };
        playerBox.TextChanged += (_, _) =>
            dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(playerBox.Text);

        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary)
        {
            ConfigStore.MarkConfigured();
            return;
        }

        var player = playerBox.Text.Trim();
        var client = pathBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(client) && Directory.Exists(client))
        {
            LegacyMigrator.MigrateClient(client);
        }

        ConfigStore.Update(c =>
        {
            c.PlayerName = player;
            c.ClientPath = client;
            c.DeveloperMode = developerMode.IsChecked == true;
        });
        ConfigStore.MarkConfigured();
        _context.State.PlayerName = player;
        _context.State.ClientPath = client;
        await _context.LoadAvatarAsync();
        await _context.RefreshClientAsync();
        _context.AddLog("首次配置已保存：" + ConfigStore.ConfigFile);
    }

    internal Grid HomeOverlay => RootGrid;

    private void HomePane()
    {
        bool compact = RootGrid.ActualWidth is > 0 and < 1200;
        NavView.PaneDisplayMode = compact ? NavigationViewPaneDisplayMode.LeftCompact : NavigationViewPaneDisplayMode.Left;
        NavView.IsPaneOpen = !compact;
    }

    private void ForceHome()
    {
        if (NavView.MenuItems.Count == 0) return;
        var overview = NavView.MenuItems[0] as NavigationViewItem;
        if (overview == null) return;
        NavView.SelectedItem = overview;
        _currentTag = "home";
        if (ContentFrame.CurrentSourcePageType != typeof(OverviewPage))
        {
            ContentFrame.Navigate(typeof(OverviewPage));
        }
    }

    private void ApplyBackdrop()
    {
        try
        {
            SystemBackdrop = new MicaBackdrop();
        }
        catch
        {
            // Windows 10 / 不支持 Mica 时使用默认背景
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    private void ResizeAndCenter(int width, int height)
    {
        try
        {
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var scale = Math.Max(1, GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96d);
            width = Math.Min((int)(width * scale), area.WorkArea.Width - 32);
            height = Math.Min((int)(height * scale), area.WorkArea.Height - 32);
            AppWindow.Resize(new SizeInt32(width, height));
            AppWindow.Move(new PointInt32(
                area.WorkArea.X + (area.WorkArea.Width - width) / 2,
                area.WorkArea.Y + (area.WorkArea.Height - height) / 2));
        }
        catch
        {
            // 原型不因窗口 API 失败而退出
        }
    }

    public void Navigate(string tag)
    {
        var item = NavView.MenuItems
            .OfType<NavigationViewItem>()
            .FirstOrDefault(i => string.Equals(i.Tag as string, tag, StringComparison.OrdinalIgnoreCase));
        if (item == null) return;
        NavView.SelectedItem = item;
        NavigateTag(tag);
    }

    private void NavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (!_initialized) return;
        if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag)
        {
            NavigateTag(tag);
        }
    }

    private HistoryEntry? _restore;
    private string? _versionPath;

    internal void ShowVersions(string path)
    {
        _versionPath = path;
        try { Navigate("history"); }
        finally { _versionPath = null; }
    }
    private readonly List<Page> _updatePages = [];

    internal void PreviewRestore(HistoryEntry entry)
    {
        _restore = entry;
        try { Navigate("client"); }
        finally { _restore = null; }
    }

    private void NavigateTag(string tag)
    {
        if (string.Equals(_currentTag, tag, StringComparison.OrdinalIgnoreCase) &&
            ContentFrame.Content != null)
        {
            return;
        }
        _currentTag = tag;
        var pageType = tag switch
        {
            "client" => typeof(ClientPage),
            "history" => typeof(HistoryPage),
            "launch" => typeof(LaunchPage),
            "install" => typeof(InstallPage),
            "tools" => typeof(ToolsPage),
            "about" => typeof(AboutPage),
            _ => typeof(OverviewPage),
        };
        // Keep the list wide enough for the item, state and actions at desktop scaling.
        var updates = tag is "client" or "history";
        if (!updates) ResetUpdatePages();
        NavView.PaneDisplayMode = updates ? NavigationViewPaneDisplayMode.LeftCompact : NavigationViewPaneDisplayMode.Left;
        NavView.IsPaneOpen = !updates;
        if (tag == "home") HomePane();
        ContentFrame.Navigate(pageType, tag == "client" ? _restore : tag == "history" ? (_homeBackup ? (object)true : _versionPath) : null);
        if (updates && ContentFrame.Content is Page current && !_updatePages.Contains(current))
        {
            _updatePages.Add(current);
        }
    }

    internal void CreateHomeBackup()
    {
        _homeBackup = true;
        try { Navigate("history"); }
        finally { _homeBackup = false; }
    }
    private bool _homeBackup;

    public void ShowHome()
    {
        Navigate("home");
    }

    private void ResetUpdatePages()
    {
        foreach (var page in _updatePages) page.NavigationCacheMode = NavigationCacheMode.Disabled;
        _updatePages.Clear();
    }

    public void ShowInstall()
    {
        ResetUpdatePages();
        NavView.SelectedItem = null;
        NavView.PaneDisplayMode = NavigationViewPaneDisplayMode.Left;
        NavView.IsPaneOpen = true;
        _currentTag = "";
        ContentFrame.Navigate(typeof(InstallPage));
    }

    public void ShowInfo(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        GlobalInfo.Severity = severity;
        GlobalInfo.Message = message;
        GlobalInfo.IsOpen = true;
    }

    private void ProfileSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width < 110;
        CompactPlayer.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        PlayerCard.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateChrome()
    {
        PanePlayerName.Text = string.IsNullOrWhiteSpace(_context.State.PlayerName)
            ? "未设置"
            : _context.State.PlayerName;
        PaneVersion.Text = AppInfo.Version;
        CompactPlayer.DisplayName = _context.State.PlayerName;
        ToolTipService.SetToolTip(CompactPlayer, PanePlayerName.Text);
        var updates = _currentTag is "client" or "history";
        foreach (var item in NavView.MenuItems.OfType<NavigationViewItem>())
            item.IsEnabled = !_context.State.Busy || !updates || item.Tag as string == _currentTag;
        if (_context.State.Busy && !updates)
        {
            GlobalInfo.Severity = InfoBarSeverity.Informational;
            GlobalInfo.Message = $"{_context.State.Phase} · {_context.State.Progress}%";
            GlobalInfo.IsOpen = true;
        }
        else if (GlobalInfo.Message?.StartsWith("没有找到", StringComparison.Ordinal) == true)
        {
            // 保留安装提示
        }
        else
        {
            GlobalInfo.IsOpen = false;
            GlobalInfo.Message = "";
        }
    }

    private async Task PromptPlayerNameAsync()
    {
        var input = new TextBox
        {
            PlaceholderText = "Minecraft 玩家名，例如 Notch",
            Text = _context.State.PlayerName,
            MaxLength = 32,
        };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = "未检测到 SweetPotatoClient_PlayerName。玩家名将用于欢迎语、官方皮肤头像和 Git 兜底身份。",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(input);

        var dialog = new ContentDialog
        {
            Title = "设置玩家名",
            Content = panel,
            PrimaryButtonText = "保存",
            CloseButtonText = "稍后",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot,
        };
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            if (string.IsNullOrWhiteSpace(input.Text))
            {
                await UiHelpers.ShowAsync(RootGrid.XamlRoot, "玩家名不能为空", "请输入玩家名，或稍后在路径页设置。");
                return;
            }
            await _context.SavePlayerAsync(input.Text.Trim());
        }
    }
}
