using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using SweetPotatoManager.Services.Diagnostics;

namespace SweetPotatoManager.Services;

public sealed class PlayerAccount
{
    internal PlayerAccount Copy() => (PlayerAccount)MemberwiseClone();
    public string Mode { get; set; } = "offline";
    public string Name { get; set; } = "";
    public string Uuid { get; set; } = "";
    public string AccessToken { get; set; } = "";
    public string ClientToken { get; set; } = "";
    public string Server { get; set; } = "";
    public string ServerName { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public DateTimeOffset? ExpiresAt { get; set; }
    public string SkinUrl { get; set; } = "";
    public string SkinVariant { get; set; } = "classic";
    public string CapeUrl { get; set; } = "";
    public string SkinFile { get; set; } = "";
    public string AvatarFile { get; set; } = "";
    public string CapeFile { get; set; } = "";

    [JsonIgnore]
    public bool LoggedIn => !string.IsNullOrWhiteSpace(Name);
}

/// <summary>
/// 玩家身份的持久化与统一入口。登录信息保存在 Config/account.json（不写入日志）。
/// 参考 PCL-CE 的 ProfileService + 各认证 Provider 分工：OAuth/兑换/第三方协议在 Auth* 服务里，
/// 这里负责保存、刷新令牌、重试 401、更新皮肤缓存以及给界面提供友好方法。
/// </summary>
public static class PlayerAccountService
{
    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static PlayerAccount? _current;
    private static string AccountFile => Path.Combine(ConfigStore.ConfigDirectory, "account.json");

    public static PlayerAccount Current
    {
        get
        {
            lock (Sync) return _current ??= Load();
        }
    }

    private static string Clean(string? value) => value?.Trim() ?? "";

    private static string NormalizeMode(string? mode) => Clean(mode).ToLowerInvariant() switch
    {
        "microsoft" => "microsoft",
        "thirdparty" => "thirdparty",
        _ => "offline",
    };

    private static PlayerAccount Load()
    {
        try
        {
            if (File.Exists(AccountFile))
            {
                var loaded = JsonSerializer.Deserialize<PlayerAccount>(File.ReadAllText(AccountFile), JsonOptions);
                if (loaded != null)
                {
                    loaded.Mode = NormalizeMode(loaded.Mode);
                    loaded.Name = Clean(loaded.Name);
                    loaded.Uuid = Clean(loaded.Uuid);
                    loaded.AccessToken = Clean(loaded.AccessToken);
                    loaded.ClientToken = Clean(loaded.ClientToken);
                    loaded.Server = Clean(loaded.Server);
                    loaded.ServerName = Clean(loaded.ServerName);
                    loaded.RefreshToken = Clean(loaded.RefreshToken);
                    loaded.SkinUrl = Clean(loaded.SkinUrl);
                    loaded.SkinVariant = Clean(loaded.SkinVariant).Equals("slim", StringComparison.OrdinalIgnoreCase)
                        ? "slim"
                        : "classic";
                    loaded.CapeUrl = Clean(loaded.CapeUrl);
                    loaded.SkinFile = Clean(loaded.SkinFile);
                    loaded.AvatarFile = Clean(loaded.AvatarFile);
                    loaded.CapeFile = Clean(loaded.CapeFile);
                    return loaded;
                }
            }
        }
        catch (Exception ex)
        {
            AppEnvironment.Log("读取账号信息失败：" + ex.Message);
        }
        // 仅首次初始化沿用原玩家名。主动退出的空账号应保持空白，不再回退到管理器身份。
        var config = ConfigStore.Current;
        var name = Clean(config.GamePlayerName);
        if (name.Length == 0 && !File.Exists(AccountFile)) name = Clean(config.PlayerName);
        return new PlayerAccount { Mode = "offline", Name = name, Uuid = name.Length == 0 ? "" : OfflineUuid(name) };
    }

    public static void Save()
    {
        lock (Sync) SaveCore(Current);
    }

    private static void SaveCore(PlayerAccount account)
    {
        Directory.CreateDirectory(ConfigStore.ConfigDirectory);
        var json = JsonSerializer.Serialize(account, JsonOptions);
        var file = AccountFile;
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var backup = File.Exists(file) ? temp + ".previous" : null;
        try
        {
            File.WriteAllText(temp, json, new UTF8Encoding(false));
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    if (backup == null) File.Move(temp, file);
                    else File.Replace(temp, file, backup);
                    break;
                }
                catch (IOException) when (attempt < 4)
                {
                    Thread.Sleep(60);
                }
            }
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
        // account.json is authoritative. Retain its previous bytes until the YAML mirror commits.
        try
        {
            if (ConfigStore.Current.GamePlayerName != account.Name)
                ConfigStore.Update(config => config.GamePlayerName = account.Name);
        }
        catch (Exception saveError)
        {
            try
            {
                if (backup == null) File.Delete(file);
                else File.Move(backup, file, true);
            }
            catch (Exception rollbackError)
            {
                _current = null;
                throw new AggregateException("配置保存失败，账号回滚失败，请检查配置目录。", saveError, rollbackError);
            }
            throw;
        }
        _current = account;
        if (backup != null)
        {
            try { File.Delete(backup); }
            catch (Exception ex) { AppEnvironment.Log("清理账号临时备份失败：" + ex.Message); }
        }
    }

    public static void RenameOffline(string name)
    {
        lock (Sync)
        {
            if (Current.Mode != "offline") throw new InvalidOperationException("在线账号请在启动设置中切换。");
            if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z0-9_]{1,16}$"))
                throw new ArgumentException("游戏身份需为 1 至 16 位字母、数字或下划线。");
            if (Current.Name != name) SetOffline(name);
        }
    }

    public static void SetOffline(string name)
    {
        name = (name ?? "").Trim();
        lock (Sync)
        {
            // 写入失败时保留原账号（包括原在线凭据）。
            SaveCore(new PlayerAccount { Mode = "offline", Name = name, Uuid = OfflineUuid(name) });
        }
    }

    public static void Logout()
    {
        lock (Sync)
        {
            var account = Current.Copy();
            account.Mode = "offline";
            account.Name = "";
            account.Uuid = "";
            ClearCredentials(account);
            SaveCore(account);
        }
    }

    /// <summary>退出登录；第三方账户会尽力调用 /authserver/invalidate 注销访问令牌。</summary>
    public static async Task LogoutAsync(CancellationToken ct = default)
    {
        var account = Current;
        var mode = account.Mode;
        var server = account.Server;
        var accessToken = account.AccessToken;
        var clientToken = account.ClientToken;
        if (mode == "thirdparty" && !string.IsNullOrWhiteSpace(server) && !string.IsNullOrWhiteSpace(accessToken))
        {
            try
            {
                // 注销只是尽力而为：超时或失败不应阻塞本地退出登录
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                await ThirdPartyAuthService.InvalidateAsync(server, accessToken, clientToken, timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppEnvironment.Log("注销第三方登录令牌失败：" + ex.Message);
            }
        }
        Logout();
    }

    private static void ClearCredentials(PlayerAccount account)
    {
        account.AccessToken = "";
        account.ClientToken = "";
        account.Server = "";
        account.ServerName = "";
        account.RefreshToken = "";
        account.ExpiresAt = null;
        ClearSkin(account);
    }

    private static void ClearSkin(PlayerAccount account)
    {
        account.SkinUrl = "";
        account.SkinVariant = "classic";
        account.CapeUrl = "";
        account.SkinFile = "";
        account.AvatarFile = "";
        account.CapeFile = "";
    }

    // ---------------- 第三方 Yggdrasil ----------------

    public static async Task<string> LoginThirdPartyAsync(string server, string username, string password,
        CancellationToken ct = default)
    {
        var result = await ThirdPartyAuthService.AuthenticateAsync(server, username, password, ct).ConfigureAwait(false);
        ApplyThirdPartyResult(result, resetSkin: true);
        await TryUpdateSkinCacheAsync(Current, null, ct).ConfigureAwait(false);
        return result.Name;
    }

    /// <summary>刷新第三方访问令牌（POST /authserver/refresh），随后重新拉取并缓存皮肤/披风。</summary>
    public static async Task<string> RefreshThirdPartyAsync(CancellationToken ct = default)
    {
        var account = Current;
        if (account.Mode != "thirdparty")
            throw new AuthException("invalid_mode", "当前身份不是第三方验证账户。");
        var result = await ThirdPartyAuthService.RefreshAsync(account.Server, account.AccessToken, account.ClientToken,
            account.Uuid, account.Name, ct).ConfigureAwait(false);
        ApplyThirdPartyResult(result, resetSkin: false);
        await TryUpdateSkinCacheAsync(Current, null, ct).ConfigureAwait(false);
        return result.Name;
    }

    private static void ApplyThirdPartyResult(ThirdPartyAccountInfo result, bool resetSkin)
    {
        lock (Sync)
        {
            var account = Current.Copy();
            account.Mode = "thirdparty";
            account.Server = result.Server;
            account.ServerName = result.ServerName;
            account.Name = result.Name;
            account.Uuid = result.Uuid;
            account.AccessToken = result.AccessToken;
            account.ClientToken = result.ClientToken;
            account.RefreshToken = "";
            account.ExpiresAt = null;
            if (resetSkin) ClearSkin(account);
            SaveCore(account);
        }
    }

    // ---------------- Microsoft OAuth / Xbox / Minecraft ----------------

    public static Task<MicrosoftDeviceCode> RequestMicrosoftDeviceCodeAsync(CancellationToken ct = default) =>
        MicrosoftAuthService.RequestDeviceCodeAsync(ct);

    public static async Task<string> LoginMicrosoftWithBrowserAsync(Func<Uri, Task>? openBrowser = null,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var oauth = await MicrosoftAuthService.AuthorizeWithBrowserAsync(openBrowser, progress, ct).ConfigureAwait(false);
        return await CompleteMicrosoftLoginAsync(oauth, progress, ct).ConfigureAwait(false);
    }

    public static async Task<string> LoginMicrosoftWithDeviceCodeAsync(MicrosoftDeviceCode code,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var oauth = await MicrosoftAuthService.PollDeviceCodeAsync(code, progress, ct).ConfigureAwait(false);
        return await CompleteMicrosoftLoginAsync(oauth, progress, ct).ConfigureAwait(false);
    }

    private static async Task<string> CompleteMicrosoftLoginAsync(OAuthToken oauth, IProgress<string>? progress,
        CancellationToken ct)
    {
        var result = await MicrosoftAuthService.ExchangeToMinecraftAsync(oauth, progress, ct).ConfigureAwait(false);
        progress?.Report("正在保存登录信息…");
        ApplyMicrosoftResult(result, resetSkin: true);
        await TryUpdateSkinCacheAsync(Current, result.Profile, ct).ConfigureAwait(false);
        progress?.Report("登录完成。");
        return result.Name;
    }

    /// <summary>用保存的 refresh_token 静默换取新的 OAuth 令牌并重新走完 Xbox/Minecraft 兑换链。</summary>
    public static async Task<string> RefreshMicrosoftAsync(CancellationToken ct = default)
    {
        var account = Current;
        if (account.Mode != "microsoft")
            throw new AuthException("invalid_mode", "当前身份不是 Microsoft 账户。");
        if (string.IsNullOrWhiteSpace(account.RefreshToken))
            throw new AuthException("invalid_grant", "没有保存 Microsoft 刷新令牌，请退出登录后重新登录。");
        var oauth = await MicrosoftAuthService.RefreshOAuthAsync(account.RefreshToken, ct).ConfigureAwait(false);
        var result = await MicrosoftAuthService.ExchangeToMinecraftAsync(oauth, null, ct).ConfigureAwait(false);
        ApplyMicrosoftResult(result, resetSkin: false);
        await TryUpdateSkinCacheAsync(Current, result.Profile, ct).ConfigureAwait(false);
        return result.Name;
    }

    private static void ApplyMicrosoftResult(MinecraftLoginResult result, bool resetSkin)
    {
        lock (Sync)
        {
            var account = Current.Copy();
            account.Mode = "microsoft";
            account.Name = result.Name;
            account.Uuid = result.Uuid;
            account.AccessToken = result.AccessToken;
            account.ClientToken = result.Uuid;
            account.Server = "";
            account.ServerName = "";
            if (!string.IsNullOrWhiteSpace(result.RefreshToken)) account.RefreshToken = result.RefreshToken;
            account.ExpiresAt = result.ExpiresAt;
            if (resetSkin) ClearSkin(account);
            var activeSkin = result.Profile?.ActiveSkin;
            var activeCape = result.Profile?.ActiveCape;
            account.SkinUrl = activeSkin?.Url ?? "";
            account.SkinVariant = string.Equals(activeSkin?.Variant, "slim", StringComparison.OrdinalIgnoreCase)
                ? "slim"
                : "classic";
            account.CapeUrl = activeCape?.Url ?? "";
            SaveCore(account);
        }
    }

    /// <summary>统一刷新入口：离线重算 UUID，Microsoft 走 refresh_token，第三方走 /authserver/refresh。</summary>
    public static async Task<string> RefreshAccountAsync(CancellationToken ct = default)
    {
        var mode = Current.Mode;
        if (mode == "microsoft") return await RefreshMicrosoftAsync(ct).ConfigureAwait(false);
        if (mode == "thirdparty") return await RefreshThirdPartyAsync(ct).ConfigureAwait(false);
        var name = Current.Name;
        SetOffline(name);
        return name;
    }

    private static async Task<string> EnsureMicrosoftAccessTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        var account = Current;
        if (account.Mode != "microsoft")
            throw new AuthException("invalid_mode", "当前身份不是 Microsoft 账户。");
        var expiring = account.ExpiresAt is { } expiry && expiry <= DateTimeOffset.UtcNow.AddMinutes(2);
        if (!forceRefresh && !string.IsNullOrWhiteSpace(account.AccessToken) && !expiring)
            return account.AccessToken;
        await RefreshMicrosoftAsync(ct).ConfigureAwait(false);
        var token = Current.AccessToken;
        if (string.IsNullOrWhiteSpace(token))
            throw new AuthException("invalid_response", "刷新 Microsoft 登录后没有获得访问令牌。");
        return token;
    }

    /// <summary>执行需要 Minecraft 访问令牌的操作：令牌临近过期先刷新，遇到 401 强制刷新后重试一次。</summary>
    private static async Task<T> WithMicrosoftTokenAsync<T>(Func<string, CancellationToken, Task<T>> action,
        CancellationToken ct)
    {
        var token = await EnsureMicrosoftAccessTokenAsync(false, ct).ConfigureAwait(false);
        try
        {
            return await action(token, ct).ConfigureAwait(false);
        }
        catch (AuthHttpException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            token = await EnsureMicrosoftAccessTokenAsync(true, ct).ConfigureAwait(false);
            return await action(token, ct).ConfigureAwait(false);
        }
    }

    // ---------------- 档案 / 皮肤 / 披风 ----------------

    public static string? GetCachedSkinPath(PlayerAccount account) => AuthSkinService.GetCachedSkinPath(account);
    public static string? GetCachedAvatarPath(PlayerAccount account) => AuthSkinService.GetCachedAvatarPath(account);

    private static Task<MinecraftProfileInfo> FetchProfileAsync(PlayerAccount account, CancellationToken ct)
    {
        if (account.Mode == "microsoft")
            return WithMicrosoftTokenAsync(
                (token, tokenCt) => MicrosoftAccountService.GetProfileAsync(token, tokenCt), ct);
        if (account.Mode == "thirdparty")
            return AuthSkinService.FetchThirdPartyProfileAsync(account.Server, account.Uuid, ct);
        throw new AuthException("offline", "离线身份没有在线皮肤档案。");
    }

    public static Task<MinecraftProfileInfo> GetProfileAsync(CancellationToken ct = default) =>
        FetchProfileAsync(Current, ct);

    /// <summary>首次登录后或缓存缺失时拉取线上皮肤并生成头像缓存；失败时由调用方回退默认头像。</summary>
    public static async Task EnsureSkinCacheAsync(CancellationToken ct = default)
    {
        var account = Current;
        if (account.Mode == "offline" || !account.LoggedIn) return;
        if (account.Mode == "microsoft" && string.IsNullOrWhiteSpace(account.AccessToken) &&
            string.IsNullOrWhiteSpace(account.RefreshToken)) return;
        if (account.Mode == "thirdparty" &&
            (string.IsNullOrWhiteSpace(account.Server) || string.IsNullOrWhiteSpace(account.Uuid))) return;
        if (AuthSkinService.GetCachedAvatarPath(account) is not null) return;
        var profile = await FetchProfileAsync(account, ct).ConfigureAwait(false);
        await AuthSkinService.UpdateCacheAsync(account, profile, skin: true, cape: true, ct).ConfigureAwait(false);
        Save();
    }

    /// <summary>重新向服务器拉取档案并下载皮肤，生成新的皮肤缓存与头像。</summary>
    public static async Task<MinecraftProfileInfo> RefreshSkinAsync(CancellationToken ct = default)
    {
        var account = Current;
        if (account.Mode == "offline")
            throw new AuthException("offline", "离线身份没有在线皮肤。");
        if (account.Mode == "thirdparty") ThirdPartyAuthService.NormalizeServer(account.Server);
        var profile = await FetchProfileAsync(account, ct).ConfigureAwait(false);
        await AuthSkinService.UpdateCacheAsync(account, profile, skin: true, cape: false, ct).ConfigureAwait(false);
        Save();
        return profile;
    }

    /// <summary>重新向服务器拉取档案并下载当前披风纹理与元数据。</summary>
    public static async Task<MinecraftProfileInfo> RefreshCapeAsync(CancellationToken ct = default)
    {
        var account = Current;
        if (account.Mode == "offline")
            throw new AuthException("offline", "离线身份没有在线披风。");
        if (account.Mode == "thirdparty") ThirdPartyAuthService.NormalizeServer(account.Server);
        var profile = await FetchProfileAsync(account, ct).ConfigureAwait(false);
        await AuthSkinService.UpdateCacheAsync(account, profile, skin: false, cape: true, ct).ConfigureAwait(false);
        Save();
        return profile;
    }

    /// <summary>Microsoft 正版：校验皮肤文件，上传到 Minecraft Services，再刷新档案与头像缓存。</summary>
    public static async Task<MinecraftProfileInfo> ChangeMicrosoftSkinAsync(string filePath, bool slim,
        CancellationToken ct = default)
    {
        var account = Current;
        if (account.Mode != "microsoft")
            throw new AuthException("invalid_mode", "只有 Microsoft 正版账户支持在管理器内上传皮肤。");
        var (content, fileName) = AuthSkinService.PrepareSkinUpload(filePath);
        await WithMicrosoftTokenAsync(async (token, tokenCt) =>
        {
            await MicrosoftAccountService.UploadSkinAsync(token, content, fileName, slim, tokenCt).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
        var profile = await FetchProfileAsync(account, ct).ConfigureAwait(false);
        await AuthSkinService.UpdateCacheAsync(account, profile, skin: true, cape: true, ct).ConfigureAwait(false);
        Save();
        return profile;
    }

    /// <summary>Microsoft 正版：设置或移除当前披风（capeId 为 null/空表示移除）。</summary>
    public static async Task<MinecraftProfileInfo> ChangeMicrosoftCapeAsync(string? capeId,
        CancellationToken ct = default)
    {
        var account = Current;
        if (account.Mode != "microsoft")
            throw new AuthException("invalid_mode", "只有 Microsoft 正版账户支持在管理器内修改披风。");
        await WithMicrosoftTokenAsync(async (token, tokenCt) =>
        {
            await MicrosoftAccountService.SetCapeAsync(token, capeId, tokenCt).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
        var profile = await FetchProfileAsync(account, ct).ConfigureAwait(false);
        await AuthSkinService.UpdateCacheAsync(account, profile, skin: false, cape: true, ct).ConfigureAwait(false);
        Save();
        return profile;
    }

    /// <summary>检查 Microsoft 玩家名是否可用（AVAILABLE / DUPLICATE / NOT_ALLOWED）。</summary>
    public static Task<string?> GetMicrosoftNameStatusAsync(string name, CancellationToken ct = default)
    {
        if (Current.Mode != "microsoft")
            throw new AuthException("invalid_mode", "只有 Microsoft 正版账户支持修改正版玩家名。");
        return WithMicrosoftTokenAsync(
            (token, tokenCt) => MicrosoftAccountService.CheckNameAvailableAsync(token, name, tokenCt), ct);
    }

    /// <summary>修改 Microsoft 玩家名并保存服务端返回的名称。</summary>
    public static async Task<string> ChangeMicrosoftNameAsync(string name, CancellationToken ct = default)
    {
        if (Current.Mode != "microsoft")
            throw new AuthException("invalid_mode", "只有 Microsoft 正版账户支持修改正版玩家名。");
        var updated = await WithMicrosoftTokenAsync(
            (token, tokenCt) => MicrosoftAccountService.RenameAsync(token, name, tokenCt), ct).ConfigureAwait(false);
        lock (Sync)
        {
            var account = Current.Copy();
            account.Name = updated;
            SaveCore(account);
        }
        return updated;
    }

    /// <summary>与 PCL-CE 的 EditPassword 一致：正版跳转 Microsoft 密码页，第三方跳转验证服务器账户页。</summary>
    public static string? GetPasswordManagementUrl()
    {
        var account = Current;
        if (account.Mode == "microsoft") return MicrosoftAuthService.MicrosoftPasswordUrl;
        if (account.Mode == "thirdparty" && !string.IsNullOrWhiteSpace(account.Server))
        {
            try { return ThirdPartyAuthService.GetWebsiteUrl(account.Server, "user/profile"); }
            catch { return null; }
        }
        return null;
    }

    /// <summary>与 PCL-CE 的 ChangeSkin/ChangeCape 第三方分支一致：打开验证服务器衣柜页面。</summary>
    public static string? GetSkinManagementUrl()
    {
        var account = Current;
        if (account.Mode == "thirdparty" && !string.IsNullOrWhiteSpace(account.Server))
        {
            try { return ThirdPartyAuthService.GetWebsiteUrl(account.Server, "user/closet"); }
            catch { return null; }
        }
        return null;
    }

    // ---------------- 启动集成 ----------------

    /// <summary>把当前账号转换为启动计划使用的账号快照（不触发网络，不刷新令牌）。</summary>
    public static LaunchAccount CreateLaunchAccount() => CreateLaunchAccount(Current);

    private static LaunchAccount CreateLaunchAccount(PlayerAccount account)
    {
        var mode = account.Mode switch
        {
            "microsoft" => LaunchAccountModes.Microsoft,
            "thirdparty" => LaunchAccountModes.ThirdParty,
            _ => LaunchAccountModes.Offline,
        };
        var server = "";
        if (mode == LaunchAccountModes.ThirdParty)
        {
            try { server = ThirdPartyAuthService.NormalizeServer(account.Server); }
            catch { server = ""; }
        }
        return new LaunchAccount
        {
            Mode = mode,
            Name = account.Name,
            Uuid = mode == LaunchAccountModes.Offline ? "" : account.Uuid,
            AccessToken = mode == LaunchAccountModes.Offline ? "" : account.AccessToken,
            ClientToken = mode == LaunchAccountModes.ThirdParty ? account.ClientToken : "",
            Server = server,
        };
    }

    /// <summary>
    /// 启动前准备登录凭据（对应 PCL-CE 的 ProfileService.AuthenticateAsync）：
    /// Microsoft 在令牌缺失或 1 分钟内过期时用 refresh_token 静默刷新；第三方先用 /validate 校验，
    /// 无效时用 /refresh 刷新。刷新失败会抛出可读的 AuthException，让界面提示重新登录，绝不复用假凭据。
    /// 离线账号直接返回快照；缺少必要字段的在线账号返回缺字段快照，由启动预检给出阻断性诊断。
    /// </summary>
    public static async Task<LaunchAccount> PrepareLaunchAccountAsync(CancellationToken ct = default)
    {
        var account = Current;
        if (account.Mode == "microsoft")
        {
            var tokenUsable = !string.IsNullOrWhiteSpace(account.AccessToken) &&
                              account.ExpiresAt is { } expires &&
                              expires > DateTimeOffset.UtcNow.AddMinutes(1);
            var hasRefreshToken = !string.IsNullOrWhiteSpace(account.RefreshToken);
            // 与 PCL-CE 一致：已知且未过期的令牌直接复用；过期/到期时间未知时优先用 refresh_token 刷新。
            // 旧版 account.json 只有 accessToken 而没有 refresh_token/ExpiresAt 时仍沿用原令牌，不强制重新登录。
            if (tokenUsable || (!hasRefreshToken && !string.IsNullOrWhiteSpace(account.AccessToken)))
                return CreateLaunchAccount(account);
            if (!hasRefreshToken)
                throw new AuthException("invalid_grant",
                    "Microsoft 登录已过期且没有保存的刷新令牌，请在启动页重新登录正版账号。");
            try
            {
                await RefreshMicrosoftAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (AuthException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new AuthException("microsoft_refresh_failed",
                    "刷新 Microsoft 登录失败，请检查网络或在启动页重新登录：" + ex.Message, ex);
            }
            return CreateLaunchAccount(Current);
        }
        if (account.Mode == "thirdparty")
        {
            if (!string.IsNullOrWhiteSpace(account.Server) && !string.IsNullOrWhiteSpace(account.AccessToken))
            {
                var valid = false;
                try
                {
                    valid = await ThirdPartyAuthService.ValidateAsync(account.Server, account.AccessToken,
                        account.ClientToken, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    AppEnvironment.Log("验证第三方登录令牌失败，将尝试刷新：" + ex.Message);
                }
                if (!valid)
                {
                    try
                    {
                        await RefreshThirdPartyAsync(ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (AuthException ex)
                    {
                        throw new AuthException(ex.Code,
                            "第三方登录已失效，请在启动页重新登录验证服务器：" + ex.Message, ex);
                    }
                    catch (Exception ex)
                    {
                        throw new AuthException("thirdparty_refresh_failed",
                            "刷新第三方登录令牌失败，请检查网络或在启动页重新登录：" + ex.Message, ex);
                    }
                }
            }
            return CreateLaunchAccount(Current);
        }
        return CreateLaunchAccount(account);
    }

    private static async Task TryUpdateSkinCacheAsync(PlayerAccount account, MinecraftProfileInfo? profile,
        CancellationToken ct)
    {
        try
        {
            profile ??= await FetchProfileAsync(account, ct).ConfigureAwait(false);
            await AuthSkinService.UpdateCacheAsync(account, profile, skin: true, cape: true, ct).ConfigureAwait(false);
            Save();
        }
        catch (Exception ex)
        {
            AppEnvironment.Log("更新皮肤缓存失败：" + ex.Message);
        }
    }

    public static string OfflineUuid(string name)
    {
        var bytes = System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + name));
        bytes[6] = (byte)((bytes[6] & 0x0f) | 0x30);
        bytes[8] = (byte)((bytes[8] & 0x3f) | 0x80);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
