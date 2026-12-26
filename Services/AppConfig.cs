using System.Diagnostics;
using System.Text;
using Microsoft.Win32;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace SweetPotatoManager.Services;

public sealed class AppConfig
{
    internal AppConfig Copy() => (AppConfig)MemberwiseClone();
    public string PlayerName { get; set; } = "";
    public string ClientPath { get; set; } = "";
    public string Repository { get; set; } = AppInfo.ClientRepositoryGit;
    public string Branch { get; set; } = "main";
    public bool DeveloperMode { get; set; }
    public string LaunchVersion { get; set; } = "";
    public int MemoryMb { get; set; } = 4096;
    public int InitialMemoryMb { get; set; }
    public bool OverrideGameSize { get; set; }
    public int GameWidth { get; set; } = 1280;
    public int GameHeight { get; set; } = 720;
    public string ExtraJvm { get; set; } = "";
    public bool GameFullscreen { get; set; }

    public Diagnostics.LaunchOptions LaunchOptions() =>
        new(InitialMemoryMb, OverrideGameSize, GameWidth, GameHeight, GameFullscreen, ExtraJvm ?? "");

    public string ServerAddress { get; set; } = AppInfo.ServerAddress;
    public bool ServerTls { get; set; } = true;
    public string ServerCookie { get; set; } = "";
    public string ServerCookieExpiresAt { get; set; } = "";
    public string DeviceId { get; set; } = Guid.NewGuid().ToString("N");
    public string ServerCertificateSha256 { get; set; } = AppInfo.ServerCertificateSha256;
    public string ProxyLoginServer { get; set; } = AppInfo.ProxyLoginServer;
    public bool ProxyEnabled { get; set; }
    public string ProxyDnsIp { get; set; } = AppInfo.ProxyDnsIp;
    public string ProxyEmbeddedRelays { get; set; } = AppInfo.ProxyEmbeddedRelays;
    public string ProxyEmbeddedBindIp { get; set; } = AppInfo.ProxyDnsIp;
    public bool ProxyPreferEmbedded { get; set; }
    public string GamePlayerName { get; set; } = "";
    public string GameJavaPath { get; set; } = "";
    public bool ProxyOnGameLaunch { get; set; }
    public string LastQuickServer { get; set; } = "";
    public bool MinimizeOnLaunch { get; set; }
}

public static class ConfigStore
{
    private static readonly object Sync = new();
    private static AppConfig? _config;
    private static string? _configDirectory;

    public static bool IsNewConfig { get; private set; }

    public static string ConfigDirectory
    {
        get
        {
            lock (Sync)
            {
                return _configDirectory ??= ResolveConfigDirectory();
            }
        }
    }

    public static string ConfigFile => Path.Combine(ConfigDirectory, "config.yaml");

    /// <summary>
    /// 便携目录可写时使用程序目录下的 Config；安装到 Program Files 等只读目录时
    /// 自动回退到 %LOCALAPPDATA%\SweetPotatoClient-Manager\Config。
    /// </summary>
    private static string ResolveConfigDirectory()
    {
        var portable = Path.Combine(AppContext.BaseDirectory, "Config");
        if (CanWriteDirectory(portable))
        {
            return portable;
        }

        var local = Path.Combine(AppEnvironment.LocalAppData, "SweetPotatoClient-Manager", "Config");
        try
        {
            Directory.CreateDirectory(local);
            var portableFile = Path.Combine(portable, "config.yaml");
            var localFile = Path.Combine(local, "config.yaml");
            if (File.Exists(portableFile) && !File.Exists(localFile))
            {
                File.Copy(portableFile, localFile);
            }
            return local;
        }
        catch
        {
            return portable;
        }
    }

    private static bool CanWriteDirectory(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, ".write-test-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "1");
            File.Delete(probe);
            var config = Path.Combine(directory, "config.yaml");
            if (File.Exists(config))
            {
                var attributes = File.GetAttributes(config);
                if (attributes.HasFlag(FileAttributes.ReadOnly)) return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static AppConfig Current
    {
        get
        {
            lock (Sync)
            {
                return _config ??= LoadOrCreate();
            }
        }
    }

    private static void Persist(AppConfig candidate)
    {
        Directory.CreateDirectory(ConfigDirectory);
        var yaml = new SerializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
            .Build()
            .Serialize(candidate);
        var temp = ConfigFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, yaml, new UTF8Encoding(false));
            File.Move(temp, ConfigFile, true);
        }
        finally { try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    public static void Save()
    {
        lock (Sync)
        {
            if (_config == null) return;
            Persist(_config);
            AppInfo.ActiveClientRepository = _config.Repository;
        }
    }

    public static int ParseLaunchMemory(string text)
    {
        if (!int.TryParse(text.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
            out var value) || value is < 512 or > 65536)
            throw new ArgumentException("最大内存需为 512 至 65536 之间的整数。");
        return value;
    }

    public static void SetLaunchMemory(double value)
    {
        if (!double.IsFinite(value) || value < 512 || value > 65536 || value != Math.Truncate(value))
            throw new ArgumentException("最大内存需为 512 至 65536 之间的整数。");
        lock (Sync)
        {
            if (Current.LaunchOptions().Validate((int)value) is { } error) throw new ArgumentException(error);
            if (Current.MemoryMb != (int)value) Update(c => c.MemoryMb = (int)value);
        }
    }

    public static void SetLaunchOptions(Diagnostics.LaunchOptions options)
    {
        lock (Sync)
        {
            if (options.Validate(Current.MemoryMb) is { } error) throw new ArgumentException(error);
            if (options == Current.LaunchOptions()) return;
            Update(c =>
            {
                c.InitialMemoryMb = options.InitialMemoryMb;
                c.OverrideGameSize = options.OverrideSize;
                c.GameWidth = options.Width;
                c.GameHeight = options.Height;
                c.GameFullscreen = options.Fullscreen;
                c.ExtraJvm = options.ExtraJvm;
            });
        }
    }

    public static void MarkConfigured()
    {
        IsNewConfig = false;
    }

    public static void Update(Action<AppConfig> update)
    {
        lock (Sync)
        {
            // AppConfig contains only strings and value types. Publish the snapshot after disk commit.
            var next = Current.Copy();
            update(next);
            Persist(next);
            _config = next;
            AppInfo.ActiveClientRepository = next.Repository;
        }
    }

    private static AppConfig LoadOrCreate()
    {
        IsNewConfig = !File.Exists(ConfigFile);
        try
        {
            if (!IsNewConfig)
            {
                var yaml = new DeserializerBuilder()
                    .WithNamingConvention(CamelCaseNamingConvention.Instance)
                    .IgnoreUnmatchedProperties()
                    .Build()
                    .Deserialize<AppConfig>(File.ReadAllText(ConfigFile)) ?? new AppConfig();
                Normalize(yaml);
                AppInfo.ActiveClientRepository = yaml.Repository;
                return yaml;
            }
        }
        catch (Exception e)
        {
            AppEnvironment.Log("读取 config.yaml 失败，将使用默认配置：" + e.Message);
        }

        var legacyPlayer = LegacyEnvironment.Read("SweetPotatoClient_PlayerName");
        var legacyClient = LegacyEnvironment.Read("SweetPotatoClient_PATH");
        var config = new AppConfig
        {
            PlayerName = legacyPlayer,
            ClientPath = legacyClient,
            Repository = AppInfo.ClientRepositoryGit,
            Branch = "main",
            ServerAddress = AppInfo.ServerAddress,
            ServerTls = true,
            DeviceId = Guid.NewGuid().ToString("N"),
            ServerCertificateSha256 = AppInfo.ServerCertificateSha256,
            ProxyLoginServer = AppInfo.ProxyLoginServer,
            ProxyDnsIp = AppInfo.ProxyDnsIp,
            ProxyEmbeddedRelays = AppInfo.ProxyEmbeddedRelays,
            ProxyEmbeddedBindIp = AppInfo.ProxyDnsIp,
            GamePlayerName = legacyPlayer ?? "",
        };

        if (!string.IsNullOrWhiteSpace(config.ClientPath))
        {
            LegacyMigrator.MigrateClient(config.ClientPath);
        }

        Directory.CreateDirectory(ConfigDirectory);
        var serializer = new SerializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .Build();
        File.WriteAllText(ConfigFile, serializer.Serialize(config), new UTF8Encoding(false));
        LegacyEnvironment.DeleteAllManagerVariables();
        return config;
    }

    private static void Normalize(AppConfig config)
    {
        config.Repository = AppInfo.NormalizeClientRepository(config.Repository);
        AppInfo.ActiveClientRepository = config.Repository;
        if (string.IsNullOrWhiteSpace(config.Branch)) config.Branch = "main";
        config.PlayerName = config.PlayerName?.Trim() ?? "";
        config.ClientPath = config.ClientPath?.Trim() ?? "";
        config.LaunchVersion = config.LaunchVersion?.Trim() ?? "";
        if (config.MemoryMb < 512) config.MemoryMb = 4096;
        if (string.IsNullOrWhiteSpace(config.ServerAddress)) config.ServerAddress = AppInfo.ServerAddress;
        else config.ServerAddress = config.ServerAddress.Trim();
        if (string.IsNullOrWhiteSpace(config.ServerCertificateSha256))
            config.ServerCertificateSha256 = AppInfo.ServerCertificateSha256;
        if (string.IsNullOrWhiteSpace(config.DeviceId)) config.DeviceId = Guid.NewGuid().ToString("N");
        config.ServerCookie = config.ServerCookie?.Trim() ?? "";
        config.ServerCookieExpiresAt = config.ServerCookieExpiresAt?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(config.ProxyLoginServer)) config.ProxyLoginServer = AppInfo.ProxyLoginServer;
        else config.ProxyLoginServer = config.ProxyLoginServer.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(config.ProxyDnsIp)) config.ProxyDnsIp = AppInfo.ProxyDnsIp;
        if (string.IsNullOrWhiteSpace(config.ProxyEmbeddedRelays))
            config.ProxyEmbeddedRelays = AppInfo.ProxyEmbeddedRelays;
        if (string.IsNullOrWhiteSpace(config.ProxyEmbeddedBindIp)) config.ProxyEmbeddedBindIp = AppInfo.ProxyDnsIp;
        config.GamePlayerName = config.GamePlayerName?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(config.GamePlayerName)) config.GamePlayerName = config.PlayerName;
        config.GameJavaPath = config.GameJavaPath?.Trim() ?? "";
    }
}

public static class LegacyEnvironment
{
    private static readonly string[] Names =
    {
        "SweetPotatoClient_PATH",
        "SweetPotatoClient_Git_PATH",
        "SweetPotatoClient_Java_PATH",
        "SweetPotatoClient_PlayerName",
    };

    public static string Read(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        try
        {
            return (Registry.GetValue(@"HKEY_CURRENT_USER\Environment", name, null) as string)?.Trim() ?? "";
        }
        catch
        {
            return "";
        }
    }

    public static void DeleteAllManagerVariables()
    {
        foreach (var name in Names)
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo
                {
                    FileName = "reg",
                    Arguments = $"delete \"HKCU\\Environment\" /v {name} /f",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                });
                process?.WaitForExit(5000);
            }
            catch
            {
                // 权限不足时忽略
            }
        }
    }
}

public static class LegacyMigrator
{
    /// <summary>
    /// 识别旧 Git 客户端：读取 HEAD 哈希写入 version.txt，删除 .git，清理旧环境变量。
    /// </summary>
    public static string? MigrateClient(string clientPath)
    {
        try
        {
            if (!Directory.Exists(clientPath)) return null;
            if (!AppEnvironment.IsSweetPotatoClient(clientPath)) return null;
            var versionFile = Path.Combine(clientPath, "version.txt");
            var gitDir = Path.Combine(clientPath, ".git");
            if (!Directory.Exists(gitDir))
            {
                return File.Exists(versionFile) ? File.ReadAllText(versionFile).Trim() : null;
            }

            var configText = File.Exists(Path.Combine(gitDir, "config"))
                ? File.ReadAllText(Path.Combine(gitDir, "config"))
                : "";
            if (!configText.Contains("SweetPotatoClient", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var hash = ReadHead(gitDir);
            if (string.IsNullOrWhiteSpace(hash)) return null;

            File.WriteAllText(versionFile, hash.Trim(), new UTF8Encoding(false));
            TryDeleteDirectory(gitDir);
            LegacyEnvironment.DeleteAllManagerVariables();
            AppEnvironment.Log($"旧 Git 客户端已迁移：{clientPath} @ {hash}");
            return hash.Trim();
        }
        catch (Exception e)
        {
            AppEnvironment.Log("旧 Git 客户端迁移失败：" + e.Message);
            return null;
        }
    }

    private static string ReadHead(string gitDir)
    {
        try
        {
            var head = File.ReadAllText(Path.Combine(gitDir, "HEAD")).Trim();
            if (!head.StartsWith("ref:", StringComparison.OrdinalIgnoreCase))
            {
                return head;
            }
            var reference = head[4..].Trim();
            var refFile = Path.Combine(gitDir, reference.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(refFile)) return File.ReadAllText(refFile).Trim();

            var packed = Path.Combine(gitDir, "packed-refs");
            if (File.Exists(packed))
            {
                foreach (var line in File.ReadLines(packed))
                {
                    if (line.StartsWith("#", StringComparison.Ordinal)) continue;
                    var parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 2 && string.Equals(parts[1].Trim(), reference, StringComparison.Ordinal))
                    {
                        return parts[0].Trim();
                    }
                }
            }
        }
        catch
        {
            // 忽略
        }
        return "";
    }

    private static void TryDeleteDirectory(string path)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (!Directory.Exists(path)) return;
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
                }
                Directory.Delete(path, true);
                return;
            }
            catch
            {
                Thread.Sleep(300);
            }
        }
    }
}
