using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SweetPotatoManager.Services;
using IOPath = System.IO.Path;

namespace SweetPotatoManager.Views;

public sealed partial class LaunchPage
{
    private RadioButton? _modeMs, _modeThird, _modeOffline;
    private Image? _identityAvatar;
    private Button? _identityPlus;
    private Button? _identityName;
    private TextBox? _offlineBox;
    private bool _identitySync;

    private void BuildIdentity()
    {
        IdentityHost.Children.Clear();
        IdentityHost.Children.Add(new TextBlock { Text = "玩家身份", FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        var body = new Grid { ColumnSpacing = 24, VerticalAlignment = VerticalAlignment.Center };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var modes = new StackPanel { Orientation = Orientation.Vertical, Spacing = 0, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        _modeMs = new RadioButton { Content = "正版", GroupName = "IdentityMode" };
        _modeThird = new RadioButton { Content = "第三方", GroupName = "IdentityMode" };
        _modeOffline = new RadioButton { Content = "离线", GroupName = "IdentityMode" };
        foreach (var mode in new[] { _modeMs, _modeThird, _modeOffline })
        {
            modes.Children.Add(mode);
            mode.Checked += (_, _) => { if (!_identitySync) UpdateIdentity(); };
        }
        var avatarArea = new StackPanel { Spacing = 4, Width = 92, HorizontalAlignment = HorizontalAlignment.Center };
        var avatarHost = new Border { Width = 76, Height = 76, CornerRadius = new CornerRadius(14), Background = new SolidColorBrush(Windows.UI.Color.FromArgb(40, 128, 128, 128)), BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(80, 128, 128, 128)), BorderThickness = new Thickness(1) };
        var avatarGrid = new Grid();
        _identityAvatar = new Image { Stretch = Stretch.UniformToFill };
        avatarGrid.Children.Add(_identityAvatar);
        _identityPlus = new Button { Content = "+", FontSize = 34, Width = 76, Height = 76, Padding = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0), Foreground = new SolidColorBrush(Microsoft.UI.Colors.Gray) };
        ToolTipService.SetToolTip(_identityPlus, "登录玩家身份");
        _identityPlus.Click += async (_, _) => await BeginLoginAsync();
        avatarGrid.Children.Add(_identityPlus);
        var menu = new MenuFlyout();
        var account = new MenuFlyoutSubItem { Text = "账号" };
        account.Items.Add(MenuItem("修改密码", () => IdentityNotice("请在验证服务器官网或启动器对应页面修改密码。")));
        account.Items.Add(MenuItem("修改玩家名", () => { if (PlayerAccountService.Current.Mode == "offline") { _offlineBox!.Visibility = Visibility.Visible; _offlineBox.Text = PlayerAccountService.Current.Name; _offlineBox.Focus(FocusState.Programmatic); } else IdentityNotice("第三方/正版玩家名请在验证服务器或官方页面修改。"); }));
        account.Items.Add(MenuItem("刷新玩家名", RefreshAccount));
        account.Items.Add(MenuItem("退出登录", () => { PlayerAccountService.Logout(); UpdateIdentity(); RefreshPage(); }));
        var skin = new MenuFlyoutSubItem { Text = "皮肤" };
        skin.Items.Add(MenuItem("修改皮肤", () => IdentityNotice("皮肤管理需要正版或验证服务器支持；当前版本请打开皮肤目录查看。")));
        skin.Items.Add(MenuItem("修改披风", () => IdentityNotice("披风管理需要正版账户；当前版本请打开披风目录查看。")));
        skin.Items.Add(MenuItem("刷新皮肤", () => IdentityNotice("已保留当前皮肤；下次启动时重新加载。")));
        skin.Items.Add(MenuItem("刷新披风", () => IdentityNotice("已保留当前披风；下次启动时重新加载。")));
        menu.Items.Add(account);
        menu.Items.Add(skin);
        avatarHost.ContextFlyout = menu;
        avatarGrid.ContextFlyout = menu;
        avatarHost.Child = avatarGrid;
        avatarArea.Children.Add(avatarHost);
        _identityName = new Button { Padding = new Thickness(2), HorizontalAlignment = HorizontalAlignment.Center, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0) };
        _identityName.Click += (_, _) => { if (PlayerAccountService.Current.Mode == "offline" && PlayerAccountService.Current.LoggedIn) { _offlineBox!.Visibility = Visibility.Visible; _offlineBox.Text = PlayerAccountService.Current.Name; _offlineBox.Focus(FocusState.Programmatic); } };
        avatarArea.Children.Add(_identityName);
        _offlineBox = new TextBox { MaxLength = 16, Visibility = Visibility.Collapsed, PlaceholderText = "离线玩家名", FontSize = 12 };
        _offlineBox.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) SaveOfflineName(); };
        _offlineBox.LostFocus += (_, _) => SaveOfflineName();
        avatarArea.Children.Add(_offlineBox);
        body.Children.Add(avatarArea);
        Grid.SetColumn(modes, 1);
        body.Children.Add(modes);
        IdentityHost.Children.Add(body);
        SelectMode(PlayerAccountService.Current.Mode);
    }

    private static MenuFlyoutItem MenuItem(string text, Action action)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += (_, _) => action();
        return item;
    }

    private void SelectMode(string mode)
    {
        _identitySync = true;
        try
        {
            if (_modeMs != null) _modeMs.IsChecked = mode == "microsoft";
            if (_modeThird != null) _modeThird.IsChecked = mode == "thirdparty";
            if (_modeOffline != null) _modeOffline.IsChecked = mode == "offline" || string.IsNullOrEmpty(mode);
        }
        finally { _identitySync = false; }
    }

    private string SelectedMode => _modeMs?.IsChecked == true ? "microsoft" : _modeThird?.IsChecked == true ? "thirdparty" : "offline";

    private void IdentityNotice(string message)
    {
        LaunchInfo.Severity = InfoBarSeverity.Informational;
        LaunchInfo.Message = message;
        LaunchInfo.IsOpen = true;
    }

    private async void RefreshAccount()
    {
        var a = PlayerAccountService.Current;
        if (a.Mode == "offline") { PlayerAccountService.SetOffline(a.Name); UpdateIdentity(); IdentityNotice("离线玩家名已刷新。"); return; }
        IdentityNotice("刷新玩家名需要验证服务器/微软令牌；当前版本请重新登录。");
    }

    private void SaveOfflineName()
    {
        if (_offlineBox?.Visibility != Visibility.Visible) return;
        _offlineBox.Visibility = Visibility.Collapsed;
        var name = _offlineBox.Text.Trim();
        if (name.Length == 0) return;
        PlayerAccountService.SetOffline(name);
        UpdateIdentity();
        RefreshPage();
    }

    private async Task BeginLoginAsync()
    {
        var mode = SelectedMode;
        if (mode == "offline")
        {
            _offlineBox!.Visibility = Visibility.Visible;
            _offlineBox.Text = PlayerAccountService.Current.Mode == "offline" ? PlayerAccountService.Current.Name : ConfigStore.Current.GamePlayerName;
            _offlineBox.Focus(FocusState.Programmatic);
            return;
        }
        if (mode == "microsoft")
        {
            var clientId = Environment.GetEnvironmentVariable("MS_CLIENT_ID") ?? "";
            if (string.IsNullOrWhiteSpace(clientId))
            {
                IdentityNotice("正版登录需要配置 Microsoft OAuth Client ID（环境变量 MS_CLIENT_ID，参考 PCL-CE）；当前版本未配置。");
                return;
            }
            var url = "https://login.microsoftonline.com/consumers/oauth2/v2.0/authorize?client_id=" + Uri.EscapeDataString(clientId) +
                      "&response_type=code&redirect_uri=http%3A%2F%2Flocalhost&response_mode=query&scope=XboxLive.signin%20offline_access";
            try { await Windows.System.Launcher.LaunchUriAsync(new Uri(url)); IdentityNotice("已打开浏览器授权；完成回调与 Xbox/Minecraft 兑换将在后续步骤处理。"); }
            catch (Exception ex) { IdentityNotice("打开浏览器失败：" + ex.Message); }
            return;
        }
        var server = new TextBox { PlaceholderText = "验证服务器，例如 https://example.com", Text = PlayerAccountService.Current.Mode == "thirdparty" ? PlayerAccountService.Current.Server : "" };
        var user = new TextBox { PlaceholderText = "账户（邮箱或用户名）" };
        var password = new PasswordBox { PlaceholderText = "密码" };
        var panel = new StackPanel { Spacing = 8, Width = 340 };
        panel.Children.Add(new TextBlock { Text = "验证服务器" }); panel.Children.Add(server);
        panel.Children.Add(new TextBlock { Text = "账户" }); panel.Children.Add(user);
        panel.Children.Add(new TextBlock { Text = "密码" }); panel.Children.Add(password);
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "第三方登录", Content = panel, PrimaryButtonText = "登录", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            IdentityNotice("正在连接验证服务器…");
            var name = await PlayerAccountService.LoginThirdPartyAsync(server.Text, user.Text, password.Password);
            UpdateIdentity(); RefreshPage(); IdentityNotice("已登录：" + name);
        }
        catch (Exception ex) { IdentityNotice("第三方登录失败：" + ex.Message); }
    }

    private void UpdateIdentity()
    {
        var mode = SelectedMode;
        var account = PlayerAccountService.Current;
        var active = account.LoggedIn && account.Mode == mode;
        if (_identityPlus != null) _identityPlus.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        if (_identityAvatar != null)
        {
            _identityAvatar.Source = active ? (UiHelpers.LoadBitmap(_context.AvatarPath) ?? UiHelpers.LoadBitmap(IOPath.Combine(AppContext.BaseDirectory, "Assets", "HomeAvatar.png"))) : null;
            _identityAvatar.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        }
        if (_identityName != null)
        {
            _identityName.Content = active ? account.Name : "";
            _identityName.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        }
        if (_offlineBox != null && (!active || mode != "offline")) _offlineBox.Visibility = Visibility.Collapsed;
        if (PlayerAvatar != null) PlayerAvatar.Source = UiHelpers.LoadBitmap(_context.AvatarPath) ?? UiHelpers.LoadBitmap(IOPath.Combine(AppContext.BaseDirectory, "Assets", "HomeAvatar.png"));
    }

    private void ApplyPackIcon()
    {
        if (_version == null) { PlayerAvatar.Visibility = Visibility.Collapsed; PackGlyph.Text = "❔"; return; }
        foreach (var name in new[] { "icon.png", "pack.png", "logo.png" })
        {
            var file = IOPath.Combine(_version.Directory, name);
            if (File.Exists(file))
            {
                PlayerAvatar.Source = UiHelpers.LoadBitmap(file);
                PlayerAvatar.Visibility = Visibility.Visible;
                PackGlyph.Text = "";
                return;
            }
        }
        PlayerAvatar.Visibility = Visibility.Collapsed;
        var id = (_version.JsonId + " " + _version.Name).ToLowerInvariant();
        PackGlyph.Text = id.Contains("neo") ? "🦊" : id.Contains("forge") ? "🔨" : id.Contains("fabric") ? "🧵" : id.Contains("quilt") ? "🧶" : PlayerAccountService.Current.Mode == "microsoft" ? "🧱" : "📦";
    }

    // ---------- 性能监视器 ----------
    private DispatcherTimer? _perfTimer;
    private TextBlock? _cpuText, _ramText;
    private Polyline? _cpuLine, _ramLine;
    private Canvas? _cpuCanvas, _ramCanvas;
    private readonly double[] _cpuHistory = new double[60];
    private readonly double[] _ramHistory = new double[60];
    private ulong _lastIdle, _lastKernel, _lastUser;
    private bool _hasCpuSample;
    private int _perfTick;

    private void BuildPerformance()
    {
        PerformanceHost.Children.Clear();
        PerformanceHost.Children.Add(new TextBlock { Text = "性能监视器", FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        _cpuText = new TextBlock { Text = "CPU: --%", FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        _ramText = new TextBlock { Text = "RAM: -- / -- GB · --%", FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        PerformanceHost.Children.Add(_cpuText);
        _cpuCanvas = new Canvas { Height = 68, HorizontalAlignment = HorizontalAlignment.Stretch };
        _cpuCanvas.SizeChanged += (_, _) => DrawPerformance();
        _cpuLine = new Polyline { Stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 37, 99, 235)), StrokeThickness = 2 };
        _ramLine = new Polyline { Stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 16, 185, 129)), StrokeThickness = 2 };
        _cpuCanvas.Children.Add(_cpuLine);
        PerformanceHost.Children.Add(_cpuCanvas);
        PerformanceHost.Children.Add(_ramText);
        _ramCanvas = new Canvas { Height = 68, HorizontalAlignment = HorizontalAlignment.Stretch };
        _ramCanvas.SizeChanged += (_, _) => DrawPerformance();
        _ramCanvas.Children.Add(_ramLine);
        PerformanceHost.Children.Add(_ramCanvas);
    }

    private void StartPerformance()
    {
        _perfTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _perfTimer.Tick -= PerformanceTick;
        _perfTimer.Tick += PerformanceTick;
        _perfTimer.Start();
        PerformanceTick(this, null!);
    }

    private void StopPerformance() => _perfTimer?.Stop();

    private void PerformanceTick(object? sender, object e)
    {
        var cpu = SampleCpu();
        SampleMemory(out var used, out var total);
        for (int i = 0; i < 59; i++) { _cpuHistory[i] = _cpuHistory[i + 1]; _ramHistory[i] = _ramHistory[i + 1]; }
        _cpuHistory[59] = cpu; _ramHistory[59] = total > 0 ? used / total * 100 : 0;
        if (_cpuText != null) _cpuText.Text = $"CPU: {cpu:F0}%";
        var ramPercent = total > 0 ? used * 100.0 / total : 0;
        if (_ramText != null) _ramText.Text = $"RAM: {used / 1024.0 / 1024 / 1024:F1} / {total / 1024.0 / 1024 / 1024:F1} GB · {ramPercent:F0}%";
        _perfTick++;
        DrawPerformance();
    }

    private void DrawPerformance()
    {
        if (_cpuCanvas == null || _ramCanvas == null || _cpuLine == null || _ramLine == null) return;
        _cpuLine.Points.Clear(); _ramLine.Points.Clear();
        for (int i = 0; i < 60; i++)
        {
            if (_cpuCanvas.ActualWidth > 1)
                _cpuLine.Points.Add(new Windows.Foundation.Point(_cpuCanvas.ActualWidth * i / 59, _cpuCanvas.ActualHeight - Math.Clamp(_cpuHistory[i], 0, 100) / 100 * _cpuCanvas.ActualHeight));
            if (_ramCanvas.ActualWidth > 1)
                _ramLine.Points.Add(new Windows.Foundation.Point(_ramCanvas.ActualWidth * i / 59, _ramCanvas.ActualHeight - Math.Clamp(_ramHistory[i], 0, 100) / 100 * _ramCanvas.ActualHeight));
        }
    }

    private double SampleCpu()
    {
        try
        {
            if (!GetSystemTimes(out var idle, out var kernel, out var user)) return 0;
            ulong idleT = ToUlong(idle), kernelT = ToUlong(kernel), userT = ToUlong(user);
            if (!_hasCpuSample || kernelT <= _lastKernel || userT <= _lastUser) { _lastIdle = idleT; _lastKernel = kernelT; _lastUser = userT; _hasCpuSample = true; return 0; }
            var idleD = idleT - _lastIdle; var total = (kernelT - _lastKernel) + (userT - _lastUser);
            _lastIdle = idleT; _lastKernel = kernelT; _lastUser = userT;
            return total == 0 ? 0 : Math.Clamp((1.0 - (double)idleD / total) * 100, 0, 100);
        }
        catch { return 0; }
    }

    private static void SampleMemory(out ulong used, out ulong total)
    {
        used = 0; total = 0;
        try
        {
            var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (!GlobalMemoryStatusEx(ref status)) return;
            total = status.ullTotalPhys; used = total - status.ullAvailPhys;
        }
        catch { }
    }

    private static ulong ToUlong(FileTime ft) => ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;
    [StructLayout(LayoutKind.Sequential)] private struct FileTime { public uint dwLowDateTime, dwHighDateTime; }
    [StructLayout(LayoutKind.Sequential)] private struct MemoryStatusEx
    {
        public uint dwLength, dwMemoryLoad; public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
}
