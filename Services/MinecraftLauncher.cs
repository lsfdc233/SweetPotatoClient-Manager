using System.Diagnostics;
using System.Text.Json;
using SweetPotatoManager.Services.Diagnostics;

namespace SweetPotatoManager.Services;

public sealed class MinecraftVersion
{
    public string Name { get; init; } = "";
    public string Directory { get; init; } = "";
    public string Root { get; init; } = "";
    public string JsonPath { get; init; } = "";
    public string JsonId { get; init; } = "";
    public string JavaPath { get; init; } = "";
}

/// <summary>
/// 轻量 WinUI 启动器：只读取客户端现有 version JSON / libraries / assets，
/// 由 Diagnostics/LaunchPlanning 完成预检与参数组装，再启动 Java。
/// </summary>
public static class MinecraftLauncher
{
    public static string? ResolveMinecraftRoot(string? clientPath)
    {
        if (string.IsNullOrWhiteSpace(clientPath)) return null;
        var full = Path.GetFullPath(clientPath);
        var directory = new DirectoryInfo(full);
        if (directory.Name.Equals("versions", StringComparison.OrdinalIgnoreCase))
            return directory.Parent?.FullName;
        if (directory.Parent?.Name.Equals("versions", StringComparison.OrdinalIgnoreCase) == true)
            return directory.Parent.Parent?.FullName;
        if (Directory.Exists(Path.Combine(full, "versions")))
            return full;
        return directory.Parent?.FullName;
    }

    /// <summary>
    /// 只返回配置目录中的 SweetPotatoClient；不扫描 versions 下的其他实例。
    /// </summary>
    public static MinecraftVersion? GetClientVersion(string? clientPath)
    {
        if (string.IsNullOrWhiteSpace(clientPath) || !Directory.Exists(clientPath)) return null;
        if (!AppEnvironment.IsSweetPotatoClient(clientPath)) return null;
        var root = ResolveMinecraftRoot(clientPath);
        if (string.IsNullOrWhiteSpace(root)) return null;
        var json = Path.Combine(clientPath, "SweetPotatoClient.json");
        if (!File.Exists(json))
        {
            json = Directory.EnumerateFiles(clientPath, "*.json").FirstOrDefault(path =>
                !Path.GetFileName(path).Equals(HomeServer.ConfigName, StringComparison.OrdinalIgnoreCase)) ?? "";
        }
        if (string.IsNullOrWhiteSpace(json) || !File.Exists(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(json));
            var id = doc.RootElement.TryGetProperty("id", out var idNode)
                ? idNode.GetString() ?? Path.GetFileName(clientPath)
                : Path.GetFileName(clientPath);
            return new MinecraftVersion
            {
                Name = Path.GetFileName(clientPath),
                Directory = Path.GetFullPath(clientPath),
                Root = root,
                JsonPath = json,
                JsonId = id,
                JavaPath = FindJava(clientPath, root) ?? "",
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>仅用于界面预览/可用性判断；实际启动由 Prepare 重新探测并记录来源与理由。</summary>
    public static string? FindJava(string versionDirectory, string root) => JavaDiagnostics.FindJava(versionDirectory, root);

    /// <summary>执行 Java 选择、依赖完整性校验和参数生成；不会创建任何进程（离线兼容入口）。</summary>
    public static LaunchPlan Prepare(MinecraftVersion version, string playerName, int memoryMb, string? configuredJavaPath,
        string? server = null, CancellationToken ct = default) =>
        Prepare(version, LaunchAccount.Offline(playerName), memoryMb, configuredJavaPath, server, ct, null);

    /// <summary>
    /// 使用账号快照生成启动计划：正版/第三方使用真实凭据；第三方还需要已准备好的
    /// authlib-injector 资源（由 <see cref="PrepareAsync"/> 准备）。不会创建任何进程。
    /// </summary>
    public static LaunchPlan Prepare(MinecraftVersion version, LaunchAccount account, int memoryMb,
        string? configuredJavaPath, string? server = null, CancellationToken ct = default,
        LaunchAuthlibAssets? authlib = null, string? world = null, LaunchOptions? options = null)
    {
        if (server != null && !HomeServer.Endpoint(server, out _, out _)) throw new ArgumentException("无效的服务器地址。");
        return LaunchPlanning.Build(
            new LaunchEnvironment(version.Directory, version.Name, version.JsonId, version.Root, version.JsonPath),
            account, memoryMb, configuredJavaPath, server, AppInfo.Version, ct, authlib: authlib, world: world, options: options);
    }

    /// <summary>
    /// 启动前异步准备：第三方账号会加载/下载并校验 authlib-injector JAR，读取验证服务器根元数据
    /// 生成 Yggdrasil 预取参数，再交给纯预检生成计划。准备失败会作为阻断性诊断出现在 LaunchPlan 中，
    /// 不会创建 Java 进程，也不会伪造 javaagent 参数。
    /// </summary>
    public static async Task<LaunchPlan> PrepareAsync(MinecraftVersion version, LaunchAccount account, int memoryMb,
        string? configuredJavaPath, string? server = null, CancellationToken ct = default, string? world = null, LaunchOptions? options = null)
    {
        if (server != null && !HomeServer.Endpoint(server, out _, out _)) throw new ArgumentException("无效的服务器地址。");
        LaunchAuthlibAssets? authlib = null;
        if (account.IsThirdParty) authlib = await PrepareAuthlibAsync(account, ct).ConfigureAwait(false);
        return await Task.Run(() => Prepare(version, account, memoryMb, configuredJavaPath, server, ct, authlib, world, options), ct)
            .ConfigureAwait(false);
    }

    private static async Task<LaunchAuthlibAssets> PrepareAuthlibAsync(LaunchAccount account, CancellationToken ct)
    {
        var server = LaunchAccountRules.NormalizeServer(account.Server);
        var options = AuthlibInjectorSettings.Load(ConfigStore.ConfigDirectory);
        AuthlibInjectorProvision provision;
        try
        {
            provision = await AuthlibInjectorProvisioner.EnsureAsync(options, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            provision = AuthlibInjectorProvision.Fail(LaunchAuthIssueKinds.AuthlibJarDownloadFailed,
                "准备 authlib-injector 失败：" + ex.Message, options.ManagedJarPath);
        }

        var prefetched = "";
        string? metadataErrorKind = null;
        string? metadataError = null;
        if (server.Length > 0)
        {
            try
            {
                var raw = await ThirdPartyAuthService.GetRawServerMetadataAsync(server, ct).ConfigureAwait(false);
                prefetched = YggdrasilPrefetch.Encode(raw);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                metadataErrorKind = LaunchAuthIssueKinds.AuthlibMetadataMissing;
                metadataError = "获取验证服务器元数据失败，无法生成 Yggdrasil 预取参数：" + ex.Message;
            }
        }

        return new LaunchAuthlibAssets
        {
            Server = server,
            JarPath = provision.JarPath,
            ExpectedSha256 = provision.ExpectedSha256,
            ActualSha256 = provision.Sha256,
            Version = provision.Version,
            Downloaded = provision.Downloaded,
            PrefetchedBase64 = prefetched,
            JarErrorKind = provision.ErrorKind,
            JarErrorMessage = provision.ErrorMessage,
            JarErrorPath = provision.ErrorPath,
            MetadataErrorKind = metadataErrorKind,
            MetadataErrorMessage = metadataError,
        };
    }

    /// <summary>只接受预检成功的计划；失败时在调用 Process.Start 之前抛出 LaunchPrecheckException。</summary>
    public static Process Start(LaunchPlan plan, Action<string> log) => LaunchPlanning.Start(plan, log);

    /// <summary>兼容旧调用方：先预检，再启动；预检失败不会创建 Java 进程。</summary>
    public static async Task<Process> LaunchAsync(MinecraftVersion version, string playerName, int memoryMb,
        Action<string> log, CancellationToken ct = default, string? server = null, string? configuredJavaPath = null)
    {
        var plan = await Task.Run(() => Prepare(version, playerName, memoryMb, configuredJavaPath, server, ct), ct);
        foreach (var issue in plan.Diagnostics.Issues)
            log((issue.Blocking ? "预检失败：" : "预检提醒：") + issue.Message);
        if (plan.Diagnostics.Java is { } java) log($"Java：{java.Describe()} · {java.Source} · {java.Reason}");
        return Start(plan, log);
    }
}
