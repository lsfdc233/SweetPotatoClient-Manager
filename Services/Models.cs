using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace SweetPotatoManager.Services;

public sealed class ClientSnapshot
{
    public string Path { get; init; } = "";
    public bool Exists { get; init; }
    public string LocalVersion { get; init; } = "";
    public string LatestVersion { get; init; } = "";
    public int Pending { get; init; }
    public bool PclExists { get; init; }
    public bool PclReadOnly { get; init; }
    public string Error { get; init; } = "";
    public bool Loading { get; init; }
}

public sealed class ManagerSnapshot
{
    public string CurrentVersion { get; init; } = "";
    public string LatestTag { get; init; } = "";
    public string Body { get; init; } = "";
    public string AssetName { get; init; } = "";
    public string AssetUrl { get; init; } = "";
    public List<string> AssetUrls { get; init; } = new();
    public string Sha256 { get; init; } = "";
    public bool UpdateAvailable { get; init; }
    public string Error { get; init; } = "";
}

public sealed class CommandResult
{
    public int ExitCode { get; init; }
    public string Output { get; init; } = "";
    public bool Ok => ExitCode == 0;
}

public sealed class ManagerState : INotifyPropertyChanged
{
    private string _playerName = "";
    private string _clientPath = "";
    private bool _busy;
    private int _progress;
    private string _phase = "就绪";
    private ClientSnapshot _client = new() { Loading = true };
    private ManagerSnapshot _manager = new() { CurrentVersion = AppInfo.Version };

    public string PlayerName
    {
        get => _playerName;
        set => Set(ref _playerName, value);
    }

    public string ClientPath
    {
        get => _clientPath;
        set => Set(ref _clientPath, value);
    }

    public bool Busy
    {
        get => _busy;
        set => Set(ref _busy, value);
    }

    public int Progress
    {
        get => _progress;
        set => Set(ref _progress, value);
    }

    public string Phase
    {
        get => _phase;
        set => Set(ref _phase, value);
    }

    public ClientSnapshot Client
    {
        get => _client;
        set => Set(ref _client, value);
    }

    public ManagerSnapshot Manager
    {
        get => _manager;
        set => Set(ref _manager, value);
    }

    public ObservableCollection<string> Logs { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    public void AddLog(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        foreach (var line in message.Replace("\r\n", "\n").Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            Logs.Add(line.TrimEnd());
        }
        while (Logs.Count > 500) Logs.RemoveAt(0);
    }

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public static class AppInfo
{
    /// <summary>运行中的 Manager 由 ConfigStore 同步；测试/独立工具默认使用官方地址。</summary>
    public static string ActiveClientRepository { get; set; } = ClientRepositoryGit;

    public const string Version = "v0.3.2-03222";
    public const string ClientRepositoryApi =
        "https://git.lsfstudio.top:21619/api/v1/repos/LiSFeDCo/SweetPotatoClient";
    public const string ClientRepositoryGit =
        "https://git.lsfstudio.top:21619/LiSFeDCo/SweetPotatoClient.git";
    public const string ManagerRepo = "https://git.lsfstudio.top:21619/LiSFeDCo/SweetPotatoClient-Updater.git";
    public const string ManagerMainRepo = "https://github.com/lsfdc233/SweetPotatoClient-Manager";
    public const string ManagerBackupRepo = ManagerRepo;
    public const string ManagerMainReleaseApi =
        "https://api.github.com/repos/lsfdc233/SweetPotatoClient-Manager/releases/latest";
    public const string ManagerBackupReleaseApi =
        "https://git.lsfstudio.top:21619/api/v1/repos/LiSFeDCo/SweetPotatoClient-Updater/releases/latest";
    public const string GhProxyPrefix = "https://gh-proxy.com/";
    public const string ServerAddress = "ce.lsfstudio.top:25555";
    public const string ServerCertificateSha256 =
        "CEFB9FAE45D8A534C8C3A1F100BFA2515F51AE95F78FC18BEE4A2A276A78825C";
    public const string ProxyLoginServer = "https://ily.lsfstudio.top:10226";
    public const string ProxyDnsHost = "ce.lsfstudio.top";
    public const string ProxyDnsIp = "100.64.0.1";
    public const string ProxyEmbeddedHostsIp = "127.0.0.1";
    public const string ProxyEmbeddedRelays = "25555=25555,25565=25565";

    /// <summary>配置中的客户端 Git 地址；兼容旧版本的 API 地址。</summary>
    public static string NormalizeClientRepository(string? value)
    {
        var text = value?.Trim() ?? "";
        if (text.Length == 0 || text.Contains("/api/v1/repos/", StringComparison.OrdinalIgnoreCase))
            return ClientRepositoryGit;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return ClientRepositoryGit;
        return text.TrimEnd('/');
    }

    public static string ClientRepositoryApiFor(string? repository)
    {
        var git = NormalizeClientRepository(repository);
        if (!Uri.TryCreate(git, UriKind.Absolute, out var uri))
            return ClientRepositoryApi;
        var relative = uri.AbsolutePath.Trim('/');
        if (relative.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            relative = relative[..^4];
        var parts = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return ClientRepositoryApi;
        var owner = Uri.EscapeDataString(parts[^2]);
        var repo = Uri.EscapeDataString(parts[^1]);
        if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            return $"https://api.github.com/repos/{owner}/{repo}";
        return $"{uri.Scheme}://{uri.Authority}/api/v1/repos/{owner}/{repo}";
    }
}
