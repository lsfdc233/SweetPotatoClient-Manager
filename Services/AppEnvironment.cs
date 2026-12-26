namespace SweetPotatoManager.Services;

public static class AppEnvironment
{
    public static string LocalAppData =>
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public static string DataRoot { get; } = ResolveDataRoot();
    private static string ResolveDataRoot()
    {
        var locator = Velopack.Locators.VelopackLocator.Current;
        if (locator.CurrentlyInstalledVersion == null) return AppContext.BaseDirectory;
        return locator.IsPortable ? Path.Combine(locator.RootAppDir!, "Data")
            : Path.Combine(LocalAppData, "SweetPotatoClient-Manager", "Data");
    }
    public static string TempRoot => Path.Combine(DataRoot, "temp");
    public static string OptionsBackupDir => Path.Combine(DataRoot, "options-backup");
    public static string LogPath => Path.Combine(DataRoot, "manager.log");

    public static string SelfExe
    {
        get
        {
            var path = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(path)) return path;
            return Path.Combine(AppContext.BaseDirectory, "SweetPotato Manager.exe");
        }
    }

    public static string? ResolveClient(string? explicitPath)
    {
        foreach (var candidate in new[]
                 {
                     explicitPath,
                     ConfigStore.Current.ClientPath,
                     Environment.CurrentDirectory,
                     Path.GetDirectoryName(SelfExe),
                 })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            var full = Path.GetFullPath(candidate);
            if (!Directory.Exists(full)) continue;
            if (IsClientCandidate(full)) return full;
        }
        return null;
    }

    /// <summary>只识别 SweetPotatoClient，不把其他 Minecraft 实例当成客户端。</summary>
    public static bool IsClient(string path)
    {
        if (!Directory.Exists(path)) return false;
        if (!IsSweetPotatoClient(path)) return false;
        return File.Exists(Path.Combine(path, "version.txt")) ||
               Directory.Exists(Path.Combine(path, ".git"));
    }

    public static bool IsSweetPotatoClient(string path)
    {
        if (!Directory.Exists(path)) return false;
        return File.Exists(Path.Combine(path, "SweetPotatoClient.json")) ||
               File.Exists(Path.Combine(path, "SweetPotatoClient.jar"));
    }

    public static bool IsClientCandidate(string path) => IsSweetPotatoClient(path);

    public static string PlayerName()
    {
        return ConfigStore.Current.PlayerName.Trim();
    }

    public static void SavePlayerName(string value)
    {
        ConfigStore.Update(c => c.PlayerName = value.Trim());
    }

    public static void SaveClientPath(string clientPath)
    {
        ConfigStore.Update(c => c.ClientPath = clientPath);
    }

    public static string ReadVersion(string clientPath)
    {
        try
        {
            var file = Path.Combine(clientPath, "version.txt");
            return File.Exists(file) ? File.ReadAllText(file).Trim() : "";
        }
        catch
        {
            return "";
        }
    }

    public static void WriteVersion(string clientPath, string hash)
    {
        File.WriteAllText(Path.Combine(clientPath, "version.txt"), hash.Trim());
    }

    public static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(DataRoot);
            File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
        }
        catch
        {
            // 日志失败不应中断操作
        }
    }
}
