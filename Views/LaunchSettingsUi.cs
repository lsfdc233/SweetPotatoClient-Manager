using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SweetPotatoManager.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using WinRT.Interop;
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
    private bool _identityBusy;
    private bool _avatarFetching;
    private string? _avatarAttemptKey;

    private void BuildIdentity()
    {
        IdentityHost.Children.Clear();
        var body = new Grid { ColumnSpacing = 24, VerticalAlignment = VerticalAlignment.Center };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var modes = new StackPanel { Orientation = Orientation.Vertical, Spacing = 0, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        _modeMs = new RadioButton { Content = "正版", GroupName = "IdentityMode" };
        _modeThird = new RadioButton { Content = "第三方", GroupName = "IdentityMode" };
        _modeOffline = new RadioButton { Content = "离线", GroupName = "IdentityMode" };
        foreach (var mode in new[] { _modeMs, _modeThird, _modeOffline })
        {
            modes.Children.Add(mode);
            mode.Checked += (_, _) => { if (!_identitySync) UpdateIdentity(); };
        }
        var avatarArea = new StackPanel { Spacing = 4, Width = 192, HorizontalAlignment = HorizontalAlignment.Center };
        var avatarHost = new Border { HorizontalAlignment = HorizontalAlignment.Center, Width = 76, Height = 76, CornerRadius = new CornerRadius(14), Background = new SolidColorBrush(Windows.UI.Color.FromArgb(40, 128, 128, 128)), BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(80, 128, 128, 128)), BorderThickness = new Thickness(1) };
        var avatarGrid = new Grid();
        _identityAvatar = new Image { Stretch = Stretch.UniformToFill };
        avatarGrid.Children.Add(_identityAvatar);
        _identityPlus = new Button { Content = "+", FontSize = 34, Width = 76, Height = 76, Padding = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0), Foreground = new SolidColorBrush(Microsoft.UI.Colors.Gray) };
        ToolTipService.SetToolTip(_identityPlus, "登录玩家身份");
        _identityPlus.Click += (_, _) => { _ = BeginLoginAsync(); };
        avatarGrid.Children.Add(_identityPlus);
        var menu = new MenuFlyout();
        var account = new MenuFlyoutSubItem { Text = "账号" };
        account.Items.Add(MenuItem("修改密码", () => { _ = RunIdentityActionAsync(ChangePasswordAsync); }));
        account.Items.Add(MenuItem("修改玩家名", () => { _ = RunIdentityActionAsync(ChangePlayerNameAsync); }));
        account.Items.Add(MenuItem("刷新玩家名", () => { _ = RunIdentityActionAsync(RefreshAccountAsync); }));
        account.Items.Add(MenuItem("退出登录", () => { _ = RunIdentityActionAsync(LogoutAsync); }));
        var skin = new MenuFlyoutSubItem { Text = "皮肤" };
        skin.Items.Add(MenuItem("修改皮肤", () => { _ = RunIdentityActionAsync(ChangeSkinAsync); }));
        skin.Items.Add(MenuItem("修改披风", () => { _ = RunIdentityActionAsync(ChangeCapeAsync); }));
        skin.Items.Add(MenuItem("刷新皮肤", () => { _ = RunIdentityActionAsync(RefreshSkinAsync); }));
        skin.Items.Add(MenuItem("刷新披风", () => { _ = RunIdentityActionAsync(RefreshCapeAsync); }));
        menu.Items.Add(account);
        menu.Items.Add(skin);
        avatarHost.ContextFlyout = menu;
        avatarGrid.ContextFlyout = menu;
        avatarHost.Child = avatarGrid;
        avatarArea.Children.Add(avatarHost);
        _identityName = new Button { Padding = new Thickness(2), HorizontalAlignment = HorizontalAlignment.Center, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0) };
        _identityName.ContextFlyout = menu;
        _identityName.Click += (_, _) =>
        {
            if (!PlayerAccountService.Current.LoggedIn || PlayerAccountService.Current.Mode != SelectedMode)
                _ = BeginLoginAsync();
            else if (SelectedMode == "offline") EditOfflineName();
            else menu.ShowAt(_identityName);
        };
        var nameSlot = new Grid { MinHeight = 36 };
        nameSlot.Children.Add(_identityName);
        _offlineBox = new TextBox { MaxLength = 16, Visibility = Visibility.Collapsed, PlaceholderText = "离线玩家名", FontSize = 12 };
        _offlineBox.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) SaveOfflineName(); };
        _offlineBox.LostFocus += (_, _) => SaveOfflineName();
        nameSlot.Children.Add(_offlineBox);
        avatarArea.Children.Add(nameSlot);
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

    /// <summary>所有账号/皮肤菜单动作的统一守护：同一时间只执行一个异步操作，并兜底展示错误。</summary>
    private async Task RunIdentityActionAsync(Func<Task> action)
    {
        if (_identityBusy || _context.SessionActive || _context.State.Busy) return;
        _identityBusy = true;
        _context.State.Busy = true;
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            IdentityNotice("操作已取消。");
        }
        catch (Exception ex)
        {
            IdentityNotice(ex is AuthException or AuthHttpException ? ex.Message : "操作失败：" + ex.Message);
        }
        finally
        {
            _identityBusy = false;
            _context.State.Busy = false;
            UpdateIdentity();
        }
    }

    private void EditOfflineName()
    {
        _identityName!.Visibility = Visibility.Collapsed;
        _offlineBox!.Visibility = Visibility.Visible;
        _offlineBox.Text = PlayerAccountService.Current.Mode == "offline" ? PlayerAccountService.Current.Name : ConfigStore.Current.GamePlayerName;
        _offlineBox.Focus(FocusState.Programmatic);
        _offlineBox.SelectAll();
    }

    private void SaveOfflineName()
    {
        if (_context.SessionActive || _offlineBox?.Visibility != Visibility.Visible) return;
        _offlineBox.Visibility = Visibility.Collapsed;
        _identityName!.Visibility = Visibility.Visible;
        var name = _offlineBox.Text.Trim();
        if (name.Length == 0) return;
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z0-9_]{1,16}$"))
        {
            RuntimeError("游戏身份需为 1–16 位字母、数字或下划线。");
            return;
        }
        try { PlayerAccountService.SetOffline(name); }
        catch (Exception ex) { RuntimeError("游戏身份未能保存：" + ex.Message); return; }
        _avatarAttemptKey = null;
        UpdateIdentity();
        RefreshPage();
        RuntimeSaved();
    }

    // ---------------- 登录入口 ----------------

    private async Task BeginLoginAsync()
    {
        if (_identityBusy) return;
        var mode = SelectedMode;
        if (mode == "offline")
        {
            EditOfflineName();
            return;
        }
        await RunIdentityActionAsync(async () =>
        {
            if (mode == "microsoft") await LoginMicrosoftFlowAsync();
            else await LoginThirdPartyAsync();
        });
    }

    private async Task LoginMicrosoftFlowAsync()
    {
        if (!MicrosoftAuthService.HasClientId)
        {
            IdentityNotice("正版登录需要配置 Microsoft OAuth 客户端 ID：请设置环境变量 MS_CLIENT_ID（参考 PCL-CE）后重启管理器。");
            return;
        }

        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = "请选择 Microsoft 登录方式：", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock
        {
            Text = "浏览器登录会打开系统浏览器，并通过本机回环地址接收授权回调（PKCE）。设备码登录适合在另一台设备或浏览器中手动输入代码完成授权。",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.75,
            FontSize = 12,
        });
        var choice = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Microsoft 登录",
            Content = panel,
            PrimaryButtonText = "浏览器登录",
            SecondaryButtonText = "设备码登录",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };
        var result = await choice.ShowAsync();
        if (result == ContentDialogResult.Primary) await LoginMicrosoftBrowserAsync();
        else if (result == ContentDialogResult.Secondary) await LoginMicrosoftDeviceCodeAsync();
    }

    private async Task LoginMicrosoftBrowserAsync()
    {
        using var cts = new CancellationTokenSource();
        var status = new TextBlock { Text = "正在打开系统浏览器，请在浏览器中完成 Microsoft 登录…", TextWrapping = TextWrapping.Wrap };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Microsoft 浏览器登录",
            Content = status,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        Task<string>? loginTask = null;
        dialog.CloseButtonClick += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
            status.Text = "正在取消登录…";
        };
        dialog.Opened += (_, _) =>
        {
            loginTask = PlayerAccountService.LoginMicrosoftWithBrowserAsync(null,
                new Progress<string>(text => status.Text = text), cts.Token);
            _ = HideDialogWhenDoneAsync(dialog, loginTask);
        };
        await dialog.ShowAsync();
        if (loginTask is null) return;
        try
        {
            var name = await loginTask;
            ReloadIdentityVisuals();
            IdentityNotice("已登录：" + name);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            IdentityNotice("已取消 Microsoft 登录。");
        }
    }

    private async Task LoginMicrosoftDeviceCodeAsync()
    {
        IdentityNotice("正在向 Microsoft 请求设备代码…");
        using var cts = new CancellationTokenSource();
        var info = await PlayerAccountService.RequestMicrosoftDeviceCodeAsync(cts.Token);

        var codeBlock = new TextBlock
        {
            Text = info.UserCode,
            FontSize = 30,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            IsTextSelectionEnabled = true,
            HorizontalAlignment = HorizontalAlignment.Center,
            CharacterSpacing = 120,
        };
        var codeBorder = new Border
        {
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(20, 128, 128, 128)),
            Child = codeBlock,
        };
        var urlText = new TextBlock
        {
            Text = info.VerificationUrl,
            FontSize = 12,
            IsTextSelectionEnabled = true,
            TextWrapping = TextWrapping.Wrap,
        };
        var status = new TextBlock { Text = "正在打开验证页面…", TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.8 };
        var panel = new StackPanel { Spacing = 10, Width = 400 };
        panel.Children.Add(new TextBlock { Text = "请在浏览器中打开下面的验证页面，并输入以下设备代码完成 Microsoft 登录：", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(codeBorder);
        panel.Children.Add(urlText);
        panel.Children.Add(new TextBlock { Text = $"代码约 {Math.Max(1, info.ExpiresIn / 60)} 分钟内有效。", FontSize = 12, Opacity = 0.7 });
        panel.Children.Add(status);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Microsoft 设备码登录",
            Content = panel,
            PrimaryButtonText = "复制代码",
            SecondaryButtonText = "打开验证页面",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };
        Task<string>? loginTask = null;
        dialog.PrimaryButtonClick += (_, e) =>
        {
            e.Cancel = true;
            CopyToClipboard(info.UserCode);
            status.Text = "已复制设备代码。请在浏览器中完成授权…";
        };
        dialog.SecondaryButtonClick += (_, e) =>
        {
            e.Cancel = true;
            status.Text = OpenExternal(info.VerificationUrl)
                ? "已打开验证页面，请在浏览器中完成授权…"
                : "无法自动打开浏览器，请手动复制上面的网址到浏览器打开。";
        };
        dialog.CloseButtonClick += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
            status.Text = "正在取消登录…";
        };
        dialog.Opened += (_, _) =>
        {
            CopyToClipboard(info.UserCode);
            var opened = OpenExternal(info.VerificationUrl);
            status.Text = opened
                ? "验证页面已打开，设备代码已复制。请在浏览器中完成授权…"
                : "无法自动打开浏览器，请手动复制上面的网址到浏览器打开。";
            loginTask = PlayerAccountService.LoginMicrosoftWithDeviceCodeAsync(info,
                new Progress<string>(text => status.Text = text), cts.Token);
            _ = HideDialogWhenDoneAsync(dialog, loginTask);
        };
        await dialog.ShowAsync();
        if (loginTask is null) return;
        try
        {
            var name = await loginTask;
            ReloadIdentityVisuals();
            IdentityNotice("已登录：" + name);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            IdentityNotice("已取消 Microsoft 登录。");
        }
    }

    private static async Task HideDialogWhenDoneAsync(ContentDialog dialog, Task task)
    {
        try { await task; } catch { }
        try { dialog.Hide(); } catch { }
    }

    private async Task LoginThirdPartyAsync()
    {
        var server = new TextBox { PlaceholderText = "验证服务器，例如 https://littleskin.cn/api/yggdrasil", Text = PlayerAccountService.Current.Mode == "thirdparty" ? PlayerAccountService.Current.Server : "" };
        var user = new TextBox { PlaceholderText = "账户（邮箱或用户名）" };
        var password = new PasswordBox { PlaceholderText = "密码" };
        var panel = new StackPanel { Spacing = 8, Width = 340 };
        panel.Children.Add(new TextBlock { Text = "验证服务器" }); panel.Children.Add(server);
        panel.Children.Add(new TextBlock { Text = "账户" }); panel.Children.Add(user);
        panel.Children.Add(new TextBlock { Text = "密码" }); panel.Children.Add(password);
        panel.Children.Add(new TextBlock
        {
            Text = "将按 Yggdrasil /authserver/authenticate 登录验证服务器；密码仅用于本次请求，不会保存。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.7,
        });
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "第三方登录", Content = panel, PrimaryButtonText = "登录", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (string.IsNullOrWhiteSpace(server.Text) || string.IsNullOrWhiteSpace(user.Text) || string.IsNullOrEmpty(password.Password))
        {
            IdentityNotice("请填写验证服务器、账户和密码。");
            return;
        }
        IdentityNotice("正在连接验证服务器…");
        var name = await PlayerAccountService.LoginThirdPartyAsync(server.Text, user.Text, password.Password);
        ReloadIdentityVisuals();
        IdentityNotice("已登录：" + name);
    }

    // ---------------- 账号菜单 ----------------

    private async Task ChangePasswordAsync()
    {
        var account = PlayerAccountService.Current;
        if (!account.LoggedIn) { IdentityNotice("请先登录玩家身份。"); return; }
        if (account.Mode == "offline") { IdentityNotice("离线身份没有账户密码。"); return; }
        var url = PlayerAccountService.GetPasswordManagementUrl();
        if (string.IsNullOrWhiteSpace(url)) { IdentityNotice("无法推导验证服务器的账户页面地址。"); return; }
        if (!OpenExternal(url)) { IdentityNotice("无法打开浏览器，请手动访问：" + url); return; }
        IdentityNotice(account.Mode == "microsoft"
            ? "已打开 Microsoft 账户密码修改页面，请在浏览器中完成修改。"
            : "已打开验证服务器账户页面，请在网页中修改密码（与 PCL-CE 一致跳转网页）。");
        await Task.CompletedTask;
    }

    private async Task ChangePlayerNameAsync()
    {
        var account = PlayerAccountService.Current;
        if (!account.LoggedIn) { IdentityNotice("请先登录玩家身份。"); return; }
        if (account.Mode == "offline")
        {
            EditOfflineName();
            return;
        }
        if (account.Mode == "thirdparty")
        {
            var url = PlayerAccountService.GetPasswordManagementUrl();
            if (!string.IsNullOrWhiteSpace(url) && OpenExternal(url))
                IdentityNotice("已打开验证服务器账户页面，请在网页中修改玩家名。");
            else IdentityNotice("请在验证服务器的账户网页中修改玩家名。");
            return;
        }

        var input = new TextBox { Text = account.Name, PlaceholderText = "3-16 位字母、数字或下划线", MaxLength = 16 };
        var panel = new StackPanel { Spacing = 8, Width = 360 };
        panel.Children.Add(new TextBlock { Text = "修改正版玩家名会消耗改名机会，并可能触发冷却，请确认新名称可用后再继续。", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(input);
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "修改玩家名", Content = panel, PrimaryButtonText = "继续", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var name = (input.Text ?? "").Trim();
        if (!IsValidMinecraftName(name)) { IdentityNotice("玩家名须为 3-16 位字母、数字或下划线。"); return; }
        if (string.Equals(name, account.Name, StringComparison.Ordinal)) { IdentityNotice("玩家名没有变化。"); return; }
        if (!await UiHelpers.ConfirmAsync(XamlRoot, "确认修改玩家名",
                $"确定将正版玩家名修改为 {name} 吗？此操作可能消耗改名机会。", "确认修改")) return;

        IdentityNotice("正在检查玩家名是否可用…");
        var status = await PlayerAccountService.GetMicrosoftNameStatusAsync(name);
        if (status is "DUPLICATE" or "NOT_ALLOWED")
        {
            IdentityNotice(status == "DUPLICATE" ? "该玩家名已被占用。" : "该玩家名不被允许使用。");
            return;
        }
        try
        {
            var updated = await PlayerAccountService.ChangeMicrosoftNameAsync(name);
            ReloadIdentityVisuals();
            IdentityNotice("玩家名已修改为：" + updated);
        }
        catch (AuthHttpException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
        {
            IdentityNotice("无法修改玩家名：可能仍在改名冷却期，或该名称当前不可用。");
        }
    }

    private async Task RefreshAccountAsync()
    {
        var account = PlayerAccountService.Current;
        if (!account.LoggedIn) { IdentityNotice("请先登录玩家身份。"); return; }
        if (account.Mode == "offline")
        {
            PlayerAccountService.SetOffline(account.Name);
            UpdateIdentity();
            IdentityNotice("离线玩家名已刷新。");
            return;
        }
        IdentityNotice(account.Mode == "microsoft"
            ? "正在刷新 Microsoft 登录令牌与玩家档案…"
            : "正在刷新第三方登录令牌与玩家档案…");
        var name = await PlayerAccountService.RefreshAccountAsync();
        ReloadIdentityVisuals();
        IdentityNotice("已刷新玩家档案：" + name);
    }

    private async Task LogoutAsync()
    {
        if (!PlayerAccountService.Current.LoggedIn) { IdentityNotice("当前未登录。"); return; }
        await PlayerAccountService.LogoutAsync();
        _avatarAttemptKey = null;
        ReloadIdentityVisuals();
        IdentityNotice("已退出登录。");
    }

    // ---------------- 皮肤/披风菜单 ----------------

    private async Task ChangeSkinAsync()
    {
        var account = PlayerAccountService.Current;
        if (!account.LoggedIn) { IdentityNotice("请先登录玩家身份。"); return; }
        if (account.Mode == "offline") { IdentityNotice("离线身份不支持在线皮肤。"); return; }
        if (account.Mode == "thirdparty")
        {
            var url = PlayerAccountService.GetSkinManagementUrl();
            if (!string.IsNullOrWhiteSpace(url) && OpenExternal(url))
                IdentityNotice("已打开验证服务器衣柜页面，请在网页中修改皮肤与披风。");
            else IdentityNotice("请在验证服务器的账户网页（衣柜）中修改皮肤。");
            return;
        }

        var path = await PickImageFileAsync();
        if (string.IsNullOrWhiteSpace(path)) return;
        var slim = await AskSkinModelAsync(account.SkinVariant);
        if (slim is null) return;
        IdentityNotice("正在上传皮肤，请稍候…");
        await PlayerAccountService.ChangeMicrosoftSkinAsync(path, slim.Value);
        ReloadIdentityVisuals();
        IdentityNotice("皮肤已更新。");
    }

    private async Task ChangeCapeAsync()
    {
        var account = PlayerAccountService.Current;
        if (!account.LoggedIn) { IdentityNotice("请先登录玩家身份。"); return; }
        if (account.Mode == "offline") { IdentityNotice("离线身份不支持在线披风。"); return; }
        if (account.Mode == "thirdparty")
        {
            var url = PlayerAccountService.GetSkinManagementUrl();
            if (!string.IsNullOrWhiteSpace(url) && OpenExternal(url))
                IdentityNotice("已打开验证服务器衣柜页面，请在网页中修改披风。");
            else IdentityNotice("请在验证服务器的账户网页（衣柜）中修改披风。");
            return;
        }

        IdentityNotice("正在获取披风列表…");
        var profile = await PlayerAccountService.GetProfileAsync();
        if (profile.Capes.Count == 0)
        {
            IdentityNotice(profile.ActiveCape is null ? "该账户没有可用披风。" : "该账户当前没有可用披风列表。");
            return;
        }

        var groupName = "CapeChoice_" + Guid.NewGuid().ToString("N");
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new RadioButton { Content = "不使用披风", GroupName = groupName, IsChecked = profile.ActiveCape is null, Tag = null });
        foreach (var cape in profile.Capes)
        {
            var preview = await AuthSkinService.GetCapeFrontAsync(cape);
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
            var image = UiHelpers.LoadBitmap(preview);
            if (image != null)
                content.Children.Add(new Image { Source = image, Width = 42, Height = 60, Stretch = Stretch.Uniform });
            content.Children.Add(new TextBlock
            {
                Text = AuthSkinService.GetCapeDisplayName(cape.Alias) + (cape.IsActive ? "（当前）" : ""),
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            });
            panel.Children.Add(new RadioButton { Content = content, GroupName = groupName, IsChecked = cape.IsActive, Tag = cape.Id });
        }
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "选择披风",
            Content = new ScrollViewer { Content = panel, MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = "应用",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var selected = panel.Children.OfType<RadioButton>().FirstOrDefault(button => button.IsChecked == true);
        if (selected is null) return;
        var capeId = selected.Tag as string;
        IdentityNotice("正在应用披风…");
        await PlayerAccountService.ChangeMicrosoftCapeAsync(capeId);
        ReloadIdentityVisuals();
        IdentityNotice(capeId is null ? "已移除披风。" : "披风已更新。");
    }

    private async Task RefreshSkinAsync()
    {
        var account = PlayerAccountService.Current;
        if (!account.LoggedIn) { IdentityNotice("请先登录玩家身份。"); return; }
        if (account.Mode == "offline") { IdentityNotice("离线身份没有在线皮肤。"); return; }
        IdentityNotice("正在刷新皮肤…");
        await PlayerAccountService.RefreshSkinAsync();
        ReloadIdentityVisuals();
        IdentityNotice("皮肤已刷新。");
    }

    private async Task RefreshCapeAsync()
    {
        var account = PlayerAccountService.Current;
        if (!account.LoggedIn) { IdentityNotice("请先登录玩家身份。"); return; }
        if (account.Mode == "offline") { IdentityNotice("离线身份没有在线披风。"); return; }
        IdentityNotice("正在刷新披风…");
        var profile = await PlayerAccountService.RefreshCapeAsync();
        ReloadIdentityVisuals();
        var cape = profile.ActiveCape;
        IdentityNotice(cape is null ? "已刷新披风：当前未使用披风。" : "已刷新披风：" + AuthSkinService.GetCapeDisplayName(cape.Alias));
    }

    private void ReloadIdentityVisuals()
    {
        if (_identityAvatar != null) _identityAvatar.Source = null;
        UpdateIdentity();
        RefreshPage();
    }

    private async Task<bool?> AskSkinModelAsync(string currentVariant)
    {
        var isSlim = string.Equals(currentVariant, "slim", StringComparison.OrdinalIgnoreCase);
        var classic = new RadioButton { Content = "经典（Steve，4 像素手臂）", GroupName = "SkinModel", IsChecked = !isSlim };
        var slim = new RadioButton { Content = "纤细（Alex，3 像素手臂）", GroupName = "SkinModel", IsChecked = isSlim };
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new TextBlock { Text = "请选择皮肤模型：", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(classic);
        panel.Children.Add(slim);
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "皮肤模型", Content = panel, PrimaryButtonText = "上传", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
        return slim.IsChecked == true;
    }

    private static async Task<string?> PickImageFileAsync()
    {
        var window = AppServices.MainWindow;
        if (window == null) return null;
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".bmp");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
            var file = await picker.PickSingleFileAsync();
            return file?.Path;
        }
        catch (Exception ex)
        {
            AppEnvironment.Log("选择皮肤文件失败：" + ex.Message);
            return null;
        }
    }

    private static bool IsValidMinecraftName(string name) =>
        name.Length is >= 3 and <= 16 && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    private static bool OpenExternal(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            AppEnvironment.Log("打开浏览器失败：" + ex.Message);
            return false;
        }
    }

    private static void CopyToClipboard(string text)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            Clipboard.Flush();
        }
        catch
        {
            // 剪贴板不可用时用户仍可手动选择设备代码
        }
    }

    private void UpdateIdentity()
    {
        var mode = SelectedMode;
        var account = PlayerAccountService.Current;
        var active = account.LoggedIn && account.Mode == mode;
        if (_identityPlus != null) _identityPlus.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        if (_identityAvatar != null)
        {
            ImageSource? source = null;
            if (active)
            {
                var cached = account.Mode == "offline" ? null : PlayerAccountService.GetCachedAvatarPath(account);
                source = UiHelpers.LoadBitmap(cached)
                         ?? UiHelpers.LoadBitmap(_context.AvatarPath)
                         ?? UiHelpers.LoadBitmap(IOPath.Combine(AppContext.BaseDirectory, "Assets", "HomeAvatar.png"));
            }
            _identityAvatar.Source = source;
            _identityAvatar.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        }
        if (_offlineBox != null && mode != "offline") _offlineBox.Visibility = Visibility.Collapsed;
        if (_identityName != null)
        {
            _identityName.Content = active ? (mode == "offline" ? $"{account.Name}  ·  编辑" : account.Name)
                : mode == "offline" ? "设置离线名称" : "登录账号";
            _identityName.Visibility = _offlineBox?.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        }
        if (active && mode != "offline") QueueAvatarLoad(account);
    }

    /// <summary>已登录账号缺少头像缓存时，后台从线上拉取皮肤并生成头像（失败则保留默认头像）。</summary>
    private void QueueAvatarLoad(PlayerAccount account)
    {
        if (_avatarFetching || _identityBusy) return;
        if (PlayerAccountService.GetCachedAvatarPath(account) is not null) return;
        var key = account.Mode + "|" + account.Uuid + "|" + account.Name + "|" + account.SkinUrl + "|" + account.AvatarFile;
        if (string.Equals(_avatarAttemptKey, key, StringComparison.Ordinal)) return;
        _avatarAttemptKey = key;
        _avatarFetching = true;
        _ = LoadAvatarInBackgroundAsync();
    }

    private async Task LoadAvatarInBackgroundAsync()
    {
        try
        {
            await PlayerAccountService.EnsureSkinCacheAsync();
            if (PlayerAccountService.GetCachedAvatarPath(PlayerAccountService.Current) is not null)
                DispatcherQueue.TryEnqueue(() => { if (!_identityBusy) UpdateIdentity(); });
        }
        catch (Exception ex)
        {
            AppEnvironment.Log("加载账号头像失败：" + ex.Message);
        }
        finally
        {
            _avatarFetching = false;
        }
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
        PlayerAvatar.Source = UiHelpers.LoadBitmap(IOPath.Combine(AppContext.BaseDirectory, "Assets", "HomeAvatar.png"));
        PlayerAvatar.Visibility = Visibility.Visible;
        PackGlyph.Text = "";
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

    private void MonitorChanged(Expander sender, object args)
    {
        if (IsLoaded) StartPerformance();
    }

    private void StartPerformance()
    {
        if (!PerformanceExpander.IsExpanded && !SessionExpander.IsExpanded)
        {
            StopPerformance();
            return;
        }
        _perfTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _perfTimer.Tick -= PerformanceTick;
        _perfTimer.Tick += PerformanceTick;
        _perfTimer.Start();
        PerformanceTick(this, null!);
    }

    private void StopPerformance() => _perfTimer?.Stop();

    private void PerformanceTick(object? sender, object e)
    {
        RefreshLaunchLog();
        if (!PerformanceExpander.IsExpanded) return;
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

    internal static void SampleMemory(out ulong used, out ulong total)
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
