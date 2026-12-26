using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SweetPotatoManager.Services;

namespace SweetPotatoManager.Views;

public sealed partial class OverviewPage
{
    private sealed record JavaChoice(string Label, string Path)
    {
        public override string ToString() => Label;
    }

    private Flyout? _quickFlyout;
    private Button? _applyIdentity;
    private bool _memorySaveFailed;
    private bool _identityPending;
    private TextBox? _quickIdentity;
    private TextBlock? _quickIdentityHint;
    private Slider? _quickMemory;
    private TextBox? _quickMemoryBox;
    private TextBlock? _quickMemoryText;
    private ComboBox? _quickJava;
    private ToggleSwitch? _quickProxy;
    private ToggleSwitch? _quickMinimize;
    private bool _quickSync;

    private void InitializeQuickSettings()
    {
        var panel = new StackPanel { Spacing = 10, Padding = new Thickness(16), Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        panel.Children.Add(Label("快捷设置", 16, true));

        panel.Children.Add(Caption("游戏身份"));
        _quickIdentity = new TextBox { PlaceholderText = "Minecraft 玩家名", MaxLength = 16 };
        var apply = _applyIdentity = new Button { Content = "应用", MinWidth = 58 };
        _quickIdentity.LostFocus += (_, _) => SaveQuickIdentity();
        apply.Click += (_, _) => SaveQuickIdentity();
        _quickIdentity.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) SaveQuickIdentity();
        };
        var identityRow = new Grid { ColumnSpacing = 6 };
        identityRow.ColumnDefinitions.Add(new ColumnDefinition());
        identityRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        identityRow.Children.Add(_quickIdentity);
        Grid.SetColumn(apply, 1);
        identityRow.Children.Add(apply);
        panel.Children.Add(identityRow);
        _quickIdentityHint = Caption("独立于管理器登录身份；修改离线名称会改变离线 UUID。");
        panel.Children.Add(_quickIdentityHint);

        var memoryHeader = Pair(Label("最大内存", 13, true), new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 });
        _quickMemoryText = (TextBlock)((Grid)memoryHeader).Children[1];
        panel.Children.Add(memoryHeader);
        _quickMemory = new Slider { Minimum = 512, Maximum = 65536, StepFrequency = 512, TickFrequency = 1024 };
        _quickMemory.ValueChanged += (_, e) =>
        {
            if (_quickSync) return;
            var value = (int)Math.Round(e.NewValue / 512) * 512;
            if (_quickMemoryText != null) _quickMemoryText.Text = value + " MB";
            if (!_quickSync && _quickMemoryBox != null) { _quickSync = true; _quickMemoryBox.Text = value.ToString(); _quickSync = false; }
        };
        _quickMemory.PointerReleased += (_, _) => SaveQuickMemory();
        _quickMemory.ManipulationCompleted += (_, _) => SaveQuickMemory();
        _quickMemory.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) => SaveQuickMemory()), true);
        panel.Children.Add(_quickMemory);
        _quickMemory.KeyUp += (_, _) => SaveQuickMemory();
        _quickMemoryBox = new TextBox { PlaceholderText = "512 至 65536 MB", IsSpellCheckEnabled = false };
        _quickMemoryBox.LostFocus += (_, _) => SaveQuickMemoryBox();
        _quickMemoryBox.KeyUp += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) SaveQuickMemoryBox();
        };
        panel.Children.Add(_quickMemoryBox);

        panel.Children.Add(Caption("Java 运行环境"));
        _quickJava = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        _quickJava.SelectionChanged += (_, _) => SaveQuickJava();
        panel.Children.Add(_quickJava);

        _quickProxy = new ToggleSwitch { Header = "随游戏启动网络代理", OnContent = "开", OffContent = "关" };
        _quickProxy.Toggled += (_, _) => SaveQuickToggle(_quickProxy, c => c.ProxyOnGameLaunch = _quickProxy!.IsOn,
            "随游戏启动网络代理", _quickProxy.IsOn ? "已开启" : "已关闭");
        panel.Children.Add(_quickProxy);

        _quickMinimize = new ToggleSwitch { Header = "启动后最小化管理器", OnContent = "开", OffContent = "关" };
        _quickMinimize.Toggled += (_, _) => SaveQuickToggle(_quickMinimize, c => c.MinimizeOnLaunch = _quickMinimize!.IsOn,
            "启动后最小化管理器", _quickMinimize.IsOn ? "已开启" : "已关闭");
        panel.Children.Add(_quickMinimize);

        var more = new Button { Content = "更多游戏设置  ›", HorizontalAlignment = HorizontalAlignment.Stretch };
        more.Click += (_, _) => { _quickFlyout?.Hide(); AppServices.Navigate("settings"); };
        panel.Children.Add(more);

        var viewport = new ScrollViewer
        {
            Content = panel, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        InputFocus.Attach(viewport, viewport);
        // 让弹层宿主与内部控件一起跟随页面主题，避免继承首页横幅的固定主题。
        void SyncQuickTheme()
        {
            GearButton.RequestedTheme = viewport.RequestedTheme = ActualTheme;
            // 弹出层在独立的可视树里，宿主背景也需要切换到同一主题。
            for (DependencyObject? node = viewport; node != null; node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node))
                if (node is FlyoutPresenter presenter) { presenter.RequestedTheme = ActualTheme; break; }
        }
        viewport.Loaded += (_, _) => SyncQuickTheme();
        Loaded += (_, _) => SyncQuickTheme();
        ActualThemeChanged += (_, _) => SyncQuickTheme();
        _quickFlyout = new Flyout
        {
            Content = viewport, FlyoutPresenterStyle = (Style)Resources["QuickPresenter"],
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft
        };
        _quickFlyout.Opening += (_, _) =>
        {
            SyncQuickTheme();
            viewport.Width = Math.Min(368, Math.Max(180, XamlRoot.Size.Width - 48));
            viewport.MaxHeight = Math.Max(128, XamlRoot.Size.Height - 96);
            viewport.ChangeView(null, 0, null, true);
            if (!_memorySaveFailed && !_identityPending) RefreshQuickSettings();
            else if (_memorySaveFailed) _quickMemoryBox?.Focus(FocusState.Programmatic);
        };
        _quickFlyout.Opened += (_, _) =>
        {
            if (_identityPending || string.IsNullOrWhiteSpace(GameIdentity)) _quickIdentity.Focus(FocusState.Programmatic);
        };
        _quickFlyout.Closing += (_, _) =>
        {
            SaveQuickIdentity();
            SaveQuickMemoryBox();
        };
        GearButton.Flyout = _quickFlyout;
    }

    private void GearClicked(object sender, RoutedEventArgs e)
    {
        // Flyout 由 Button.Flyout 自动打开；点击齿轮不会触发 Play。
    }

    private void RefreshQuickSettings()
    {
        _quickSync = true;
        try
        {
            var c = ConfigStore.Current;
            var offline = PlayerAccountService.Current.Mode == "offline";
            if (_quickIdentity != null) { if (!_identityPending) _quickIdentity.Text = GameIdentity; _quickIdentity.IsReadOnly = !offline; }
            if (_applyIdentity != null) _applyIdentity.IsEnabled = offline;
            if (_quickIdentityHint != null) _quickIdentityHint.Text = offline
                ? "仅修改游戏身份，离线 UUID 会随名称改变。"
                : "在线身份请前往「启动设置」切换，管理器登录状态不受影响。";
            if (_quickMemory != null) _quickMemory.Value = Math.Clamp(c.MemoryMb, 512, 65536);
            if (_quickMemoryBox != null) _quickMemoryBox.Text = c.MemoryMb.ToString();
            if (_quickMemoryText != null) _quickMemoryText.Text = Math.Clamp(c.MemoryMb, 512, 65536) + " MB";
            if (_quickProxy != null) _quickProxy.IsOn = c.ProxyOnGameLaunch;
            if (_quickMinimize != null) _quickMinimize.IsOn = c.MinimizeOnLaunch;
            if (_quickJava != null)
            {
                var choices = JavaChoices(c.GameJavaPath);
                _quickJava.ItemsSource = choices;
                var selected = choices.FirstOrDefault(x => x.Path.Equals(c.GameJavaPath, StringComparison.OrdinalIgnoreCase)) ?? choices[0];
                _quickJava.SelectedItem = selected;
            }
        }
        finally { _quickSync = false; }
    }

    private List<JavaChoice> JavaChoices(string selectedPath)
    {
        var result = new List<JavaChoice> { new("自动选择", "") };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string path, string source)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            path = Path.GetFullPath(path);
            if (seen.Add(path)) result.Add(new JavaChoice($"{source} · {Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(path)) ?? "")}", path));
        }
        if (_version != null) Add(_version.JavaPath, "实例随附");
        var root = string.IsNullOrWhiteSpace(Root) ? "" : MinecraftLauncher.ResolveMinecraftRoot(Root) ?? Root;
        foreach (var parent in new[] { Root, root }.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(parent, "jdk*", SearchOption.TopDirectoryOnly))
                {
                    var javaw = Path.Combine(dir, "bin", "javaw.exe");
                    var java = Path.Combine(dir, "bin", "java.exe");
                    Add(File.Exists(javaw) ? javaw : java, "本地");
                }
            }
            catch { }
        }
        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME") ?? "";
        if (!string.IsNullOrWhiteSpace(javaHome)) Add(Path.Combine(javaHome, "bin", "javaw.exe"), "JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(selectedPath) && !seen.Contains(Path.GetFullPath(selectedPath)))
            result.Add(new JavaChoice("手动指定 · " + Path.GetFileName(Path.GetDirectoryName(selectedPath) ?? selectedPath), selectedPath));
        return result;
    }

    private void SaveQuickIdentity()
    {
        if (_quickSync || _context.SessionActive || _quickIdentity == null || _quickIdentity.IsReadOnly) return;
        var name = _quickIdentity.Text.Trim();
        var old = GameIdentity;
        _identityPending = name != old;
        if (!_identityPending) return;
        try { PlayerAccountService.RenameOffline(name); }
        catch (Exception ex) { Warn("游戏身份未能保存：" + ex.Message); return; }
        _identityPending = false;
        _context.AddLog("快捷设置：游戏身份 " + (old == name ? name : old + " → " + name));
        if (old != name) Warn("游戏身份已切换；离线 UUID 将随名称变化，管理器登录身份不受影响。");
        UpdateActions();
    }

    private void SaveQuickMemory()
    {
        if (_quickSync) return;
        SaveMemory(((int)Math.Round((_quickMemory?.Value ?? ConfigStore.Current.MemoryMb) / 512) * 512).ToString());
    }

    private void SaveQuickMemoryBox()
    {
        if (_quickSync) return;
        if (_quickMemoryBox != null) SaveMemory(_quickMemoryBox.Text);
    }

    private void SaveMemory(string input)
    {
        if (_context.SessionActive) return;
        var previous = ConfigStore.Current.MemoryMb;
        int value;
        try
        {
            value = ConfigStore.ParseLaunchMemory(input);
            ConfigStore.SetLaunchMemory(value);
            _memorySaveFailed = false;
        }
        catch (Exception ex)
        {
            _memorySaveFailed = true;
            Warn($"内存未保存，上次有效值为 {previous} MB。{ex.Message}");
            return;
        }
        if (value != previous) _context.AddLog("快捷设置：最大内存 " + value + " MB");
        _quickSync = true;
        try
        {
            if (_quickMemory != null) _quickMemory.Value = value;
            if (_quickMemoryBox != null) _quickMemoryBox.Text = value.ToString();
            if (_quickMemoryText != null) _quickMemoryText.Text = value + " MB";
        }
        finally { _quickSync = false; }
    }

    private void SaveQuickJava()
    {
        if (_quickSync || _quickJava?.SelectedItem is not JavaChoice choice) return;
        if (ConfigStore.Current.GameJavaPath.Equals(choice.Path, StringComparison.OrdinalIgnoreCase)) return;
        if (_context.SessionActive) return;
        try { ConfigStore.Update(c => c.GameJavaPath = choice.Path); }
        catch (Exception ex) { RefreshQuickSettings(); Warn("Java 未保存：" + ex.Message); return; }
        _context.AddLog("快捷设置：Java " + (choice.Path.Length == 0 ? "自动选择" : choice.Path));
        UpdateActions();
    }

    private void SaveQuickToggle(ToggleSwitch? control, Action<AppConfig> update, string name, string value)
    {
        if (_quickSync || control == null) return;
        if (_context.SessionActive) return;
        try { ConfigStore.Update(update); }
        catch (Exception ex)
        {
            RefreshQuickSettings();
            Warn(name + "未保存，已恢复上次有效值。" + ex.Message);
            return;
        }
        _context.AddLog("快捷设置：" + name + " " + value);
    }
}
