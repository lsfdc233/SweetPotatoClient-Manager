using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SweetPotatoManager.Services;

namespace SweetPotatoManager.Views;

public sealed partial class LaunchPage : Page
{
    private readonly ManagerContext _context;
    private MinecraftVersion? _version;
    private bool _identityBuilt;
    private bool _perfBuilt;
    private bool _readingRuntime;
    private int _javaRequest;

    internal void FocusSetting(string section)
    {
        if (section == "java") JavaDetails.IsExpanded = true;
        if (section == "identity") IdentityExpander.IsExpanded = true;
        Control? target = section switch
        {
            "java" => JavaInput,
            "memory" => MemoryInput,
            "fullscreen" => Fullscreen,
            "size" => OverrideSize,
            "proxy" => ProxyOnStart,
            "identity" => IdentityExpander,
            _ => null
        };
        if (target == null) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            target.StartBringIntoView();
            target.Focus(FocusState.Programmatic);
        });
    }

    private void RuntimeSaved()
    {
        RuntimeStatus.Text = "已保存 · 下次启动生效";
        if (LaunchInfo.Message == _runtimeError) LaunchInfo.IsOpen = false;
    }

    private string? _runtimeError;

    private void RuntimeError(string message)
    {
        _runtimeError = message;
        RuntimeStatus.Text = "未保存";
        LaunchInfo.Severity = InfoBarSeverity.Error;
        LaunchInfo.Message = message;
        LaunchInfo.IsOpen = true;
    }

    private void JvmLostFocus(object sender, RoutedEventArgs e) => SaveAdvanced();

    private void MemoryKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        MemoryLostFocus(sender, e);
    }

    private void MemoryLostFocus(object sender, RoutedEventArgs e)
    {
        if (!_readingRuntime && IsLoaded && !_context.SessionActive) CommitMemory();
    }

    private bool CommitMemory()
    {
        try
        {
            ConfigStore.SetLaunchMemory(ConfigStore.ParseLaunchMemory(MemoryInput.Text));
            RuntimeSaved();
            return true;
        }
        catch (Exception ex)
        {
            RuntimeError($"上次有效内存为 {ConfigStore.Current.MemoryMb} MB。{ex.Message}");
            return false;
        }
    }

    private void AdvancedChanged(NumberBox sender, NumberBoxValueChangedEventArgs e) => SaveAdvanced();
    private void AdvancedToggled(object sender, RoutedEventArgs e) => SaveAdvanced();

    private bool SaveAdvanced()
    {
        if (_readingRuntime || !IsLoaded || _context.SessionActive) return false;
        var old = ConfigStore.Current.LaunchOptions();
        try
        {
            static int Integer(double value) => double.IsFinite(value) && value == Math.Truncate(value)
                ? checked((int)value) : throw new ArgumentException("请输入整数。");
            ConfigStore.SetLaunchOptions(new(Integer(InitialMemory.Value), OverrideSize.IsOn,
                Integer(GameWidth.Value), Integer(GameHeight.Value), Fullscreen.IsOn, ExtraJvmBox.Text));
            GameWidth.IsEnabled = GameHeight.IsEnabled = OverrideSize.IsOn;
            if (old != ConfigStore.Current.LaunchOptions()) RuntimeSaved();
            return true;
        }
        catch (Exception ex)
        {
            RuntimeError("高级设置未保存，请修正输入或刷新以恢复上次有效值。" + ex.Message);
            return false;
        }
    }

    private void RuntimeToggled(object sender, RoutedEventArgs e)
    {
        if (_readingRuntime || !IsLoaded || (_context.SessionActive && !ReferenceEquals(sender, MinimizeOnStart))) return;
        try
        {
            ConfigStore.Update(c => { c.ProxyOnGameLaunch = ProxyOnStart.IsOn; c.MinimizeOnLaunch = MinimizeOnStart.IsOn; });
            RuntimeSaved();
        }
        catch (Exception ex)
        {
            RefreshPage();
            RuntimeError("启动选项未保存：" + ex.Message);
        }
    }

    private async void PickJavaClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            picker.FileTypeFilter.Add(".exe");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(AppServices.MainWindow!));
            var file = await picker.PickSingleFileAsync();
            if (file == null || !IsLoaded || _context.SessionActive) return;
            if (!new[] { "java.exe", "javaw.exe" }.Contains(file.Name, StringComparer.OrdinalIgnoreCase))
            {
                RuntimeError("请选择 Java 安装目录 bin 下的 java.exe 或 javaw.exe。");
                return;
            }
            SetJava(file.Path);
        }
        catch (Exception ex) { RuntimeError(ex.Message); }
    }

    private void AutoJavaClicked(object sender, RoutedEventArgs e) => SetJava("");

    private void SetJava(string path)
    {
        if (_context.SessionActive) return;
        try { ConfigStore.Update(c => c.GameJavaPath = path); }
        catch (Exception ex) { RuntimeError(ex.Message); return; }
        RefreshPage();
        RuntimeSaved();
    }

    private async void ShowJava(MinecraftVersion? version, string path)
    {
        var request = ++_javaRequest;
        JavaSummary.Text = JavaHint.Text = version == null ? "选择客户端后可检测 Java。" : "正在检测 Java…";
        if (version == null) return;
        try
        {
            var selection = await Task.Run(() =>
            {
                using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(version.JsonPath));
                int? min = json.RootElement.TryGetProperty("javaVersion", out var j) &&
                    j.TryGetProperty("majorVersion", out var m) && m.TryGetInt32(out var value) ? value : null;
                return Services.Diagnostics.JavaDiagnostics.Detect(version.Directory, version.Root, min, path, persist: false);
            });
            if (request != _javaRequest) return;
            if (selection is { Available: true })
            {
                var mode = string.IsNullOrEmpty(path) ? "自动选择" : "手动指定";
                JavaSummary.Text = $"{selection.Version} · {selection.Architecture} · {mode}";
                JavaInput.Text = selection.Path;
                JavaHint.Text = $"{selection.Source} · {selection.Reason}";
            }
            else
            {
                JavaSummary.Text = "未检测到兼容版本";
                JavaHint.Text = selection?.Error ?? "请手动选择 Java。";
            }
        }
        catch (Exception ex)
        {
            if (request != _javaRequest) return;
            JavaSummary.Text = "检测失败";
            JavaHint.Text = ex.Message;
        }
    }

    public LaunchPage()
    {
        InitializeComponent();
        _context = AppServices.RequireContext();
        Loaded += (_, _) =>
        {
            _context.GameChanged += SyncLaunch;
            if (!LaunchInfo.IsOpen) RuntimeStatus.Text = "自动保存";
            if (!_identityBuilt) { BuildIdentity(); _identityBuilt = true; }
            if (!_perfBuilt) { BuildPerformance(); _perfBuilt = true; }
            RefreshPage();
            SyncLaunch();
            StartPerformance();
        };
        Unloaded += (_, _) => { _context.GameChanged -= SyncLaunch; StopPerformance(); };
    }

    private void RefreshPage()
    {
        var config = ConfigStore.Current;
        var account = PlayerAccountService.Current;
        var mode = account.Mode switch { "microsoft" => "正版", "thirdparty" => "第三方", _ => "离线" };
        PlayerText.Text = account.LoggedIn ? $"游戏身份  {account.Name} · {mode}" : "游戏身份  未登录";
        _version = MinecraftLauncher.GetClientVersion(_context.State.ClientPath);
        SelectedVersionText.Text = _version?.Name ?? "未找到客户端，请先安装";
        _readingRuntime = true;
        try
        {
            MemoryInput.Text = config.MemoryMb.ToString();
            ExtraJvmBox.Text = config.ExtraJvm ?? "";
            InitialMemory.Value = config.InitialMemoryMb;
            OverrideSize.IsOn = config.OverrideGameSize;
            GameWidth.Value = config.GameWidth;
            GameHeight.Value = config.GameHeight;
            Fullscreen.IsOn = config.GameFullscreen;
            GameWidth.IsEnabled = GameHeight.IsEnabled = config.OverrideGameSize;
            JavaInput.Text = config.GameJavaPath;
            ProxyOnStart.IsOn = config.ProxyOnGameLaunch;
            MinimizeOnStart.IsOn = config.MinimizeOnLaunch;
        }
        finally { _readingRuntime = false; }
        ShowJava(_version, config.GameJavaPath);
        ApplyPackIcon();
        UpdateIdentity();
    }

    private void RefreshClicked(object sender, RoutedEventArgs e) => RefreshPage();

    private async void LaunchClicked(object sender, RoutedEventArgs e)
    {
        if (_context.StartingGame) { _context.CancelGameLaunch(); SyncLaunch(); return; }
        if (_context.IsGameRunning)
        {
            LaunchInfo.Severity = InfoBarSeverity.Warning;
            LaunchInfo.Message = _context.ActivateGameWindow() ? "已切换到游戏窗口。" : "游戏正在运行，但暂未找到游戏窗口。";
            LaunchInfo.IsOpen = true;
            return;
        }
        var version = _version;
        if (version == null)
        {
            LaunchInfo.Severity = InfoBarSeverity.Warning;
            LaunchInfo.Message = "没有找到 SweetPotatoClient 整合包。";
            LaunchInfo.IsOpen = true;
            return;
        }
        if (!PlayerAccountService.Current.LoggedIn)
        {
            LaunchInfo.Severity = InfoBarSeverity.Warning;
            LaunchInfo.Message = "请先登录玩家身份。";
            LaunchInfo.IsOpen = true;
            return;
        }
        if (!CommitMemory() || !SaveAdvanced()) return;
        LogBox.Text = "";
        LaunchInfo.Severity = InfoBarSeverity.Informational;
        LaunchInfo.Message = "正在准备启动…";
        LaunchInfo.IsOpen = true;
        try
        {
            await _context.StartAsync(version, PlayerAccountService.Current.Name, ConfigStore.Current.MemoryMb);
            LaunchInfo.Message = _context.PhaseText;
            LaunchInfo.Severity = InfoBarSeverity.Informational;
        }
        catch (Exception ex)
        {
            LaunchInfo.Severity = InfoBarSeverity.Error;
            LaunchInfo.Message = ex.Message;
        }
        finally { SyncLaunch(); }
    }

    private void SyncLaunch()
    {
        var locked = _context.SessionActive;
        IdentityOptions.IsEnabled = InstallAction.IsEnabled = MemoryInput.IsEnabled = JavaDetails.IsEnabled =
            ProxyOnStart.IsEnabled = !locked;
        ExtraJvmBox.IsReadOnly = locked;
        InitialMemory.IsEnabled = OverrideSize.IsEnabled = Fullscreen.IsEnabled = !locked;
        GameWidth.IsEnabled = GameHeight.IsEnabled = !locked && OverrideSize.IsOn;
        SessionLock.IsOpen = locked;
        LaunchLabel.Text = _context.StartingGame ? "取消启动" : _context.IsGameRunning ? "返回游戏" : "启动游戏";
        LaunchButton.IsEnabled = _version != null && _context.Phase != GameRunPhase.Cancelling;
        StageTimes.Text = _context.SessionSummary;
        RefreshLaunchLog();
        LaunchProgress.IsActive = _context.StartingGame;
        LaunchProgress.Visibility = _context.StartingGame ? Visibility.Visible : Visibility.Collapsed;
        if (_context.StartingGame) { LaunchInfo.Severity = InfoBarSeverity.Informational; LaunchInfo.Message = _context.PhaseText; LaunchInfo.IsOpen = true; }
        else if (_context.IsGameRunning)
        {
            LaunchInfo.Message = _context.PhaseText;
            LaunchInfo.Severity = InfoBarSeverity.Success;
        }
        else if (LaunchInfo.Severity != InfoBarSeverity.Error && _context.LastGameMessage.Length > 0)
        {
            LaunchInfo.Message = _context.LastGameMessage;
            LaunchInfo.Severity = InfoBarSeverity.Informational;
            LaunchInfo.IsOpen = true;
        }
    }

    private void OpenFolderClicked(object sender, RoutedEventArgs e)
    {
        var path = _context.State.ClientPath;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true }); }
        catch { }
    }

    private void InstallClicked(object sender, RoutedEventArgs e) => AppServices.Navigate("install");
}
