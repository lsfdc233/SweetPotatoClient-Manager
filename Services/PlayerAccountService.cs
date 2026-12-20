using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace SweetPotatoManager.Services;

public sealed class PlayerAccount
{
    public string Mode { get; set; } = "offline";
    public string Name { get; set; } = "";
    public string Uuid { get; set; } = "";
    public string AccessToken { get; set; } = "";
    public string ClientToken { get; set; } = "";
    public string Server { get; set; } = "";
    public bool LoggedIn => !string.IsNullOrWhiteSpace(Name);
}

public static class PlayerAccountService
{
    private static PlayerAccount? _current;
    private static string AccountFile => Path.Combine(ConfigStore.ConfigDirectory, "account.json");
    public static PlayerAccount Current => _current ??= Load();

    private static PlayerAccount Load()
    {
        try
        {
            if (File.Exists(AccountFile))
            {
                var loaded = JsonSerializer.Deserialize<PlayerAccount>(File.ReadAllText(AccountFile));
                if (loaded != null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.Name)) loaded.Name = ConfigStore.Current.GamePlayerName;
                    return loaded;
                }
            }
        }
        catch { }
        return new PlayerAccount { Mode = "offline", Name = ConfigStore.Current.GamePlayerName };
    }

    public static void Save()
    {
        Directory.CreateDirectory(ConfigStore.ConfigDirectory);
        File.WriteAllText(AccountFile, JsonSerializer.Serialize(Current, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        if (!string.IsNullOrWhiteSpace(Current.Name)) ConfigStore.Update(c => c.GamePlayerName = Current.Name);
    }

    public static void SetOffline(string name)
    {
        name = name.Trim();
        Current.Mode = "offline";
        Current.Name = name;
        Current.Uuid = OfflineUuid(name);
        Current.AccessToken = "";
        Current.ClientToken = "";
        Current.Server = "";
        Save();
    }

    public static void Logout()
    {
        Current.Mode = "offline";
        Current.Name = "";
        Current.Uuid = "";
        Current.AccessToken = "";
        Current.ClientToken = "";
        Current.Server = "";
        Save();
    }

    public static async Task<string> LoginThirdPartyAsync(string server, string username, string password, CancellationToken ct = default)
    {
        var root = server.Trim().TrimEnd('/');
        if (root.EndsWith("/authserver", StringComparison.OrdinalIgnoreCase)) root = root[..^"/authserver".Length];
        if (!Uri.TryCreate(root, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException("请输入 http(s) 验证服务器地址。");
        var clientToken = Guid.NewGuid().ToString("N");
        var payload = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["agent"] = new Dictionary<string, object> { ["name"] = "Minecraft", ["version"] = 1 },
            ["username"] = username.Trim(), ["password"] = password, ["clientToken"] = clientToken, ["requestUser"] = true,
        });
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        using var response = await http.PostAsync(root + "/authserver/authenticate", new StringContent(payload, Encoding.UTF8, "application/json"), ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("验证服务器返回 " + (int)response.StatusCode + "：" + (text.Length > 200 ? text[..200] : text));
        using var doc = JsonDocument.Parse(text);
        var r = doc.RootElement;
        if (r.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
            throw new InvalidOperationException(err.GetString() + (r.TryGetProperty("errorMessage", out var msg) ? "：" + msg.GetString() : ""));
        if (!r.TryGetProperty("selectedProfile", out var profile))
            throw new InvalidOperationException("验证服务器没有返回已选择的角色。");
        Current.Mode = "thirdparty";
        Current.Server = root;
        Current.Name = profile.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
        Current.Uuid = profile.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "";
        Current.AccessToken = r.TryGetProperty("accessToken", out var at) ? at.GetString() ?? "" : "";
        Current.ClientToken = r.TryGetProperty("clientToken", out var ctok) ? ctok.GetString() ?? clientToken : clientToken;
        Save();
        return Current.Name;
    }

    public static string OfflineUuid(string name)
    {
        var bytes = System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + name));
        bytes[6] = (byte)((bytes[6] & 0x0f) | 0x30);
        bytes[8] = (byte)((bytes[8] & 0x3f) | 0x80);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
