using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SweetPotatoManager.Services;

public sealed class TailscaleStatus
{
    public bool Installed { get; init; }
    public bool ServiceAvailable { get; init; }
    public string Version { get; init; } = "";
    public string BackendState { get; init; } = "";
    public string AuthUrl { get; init; } = "";
    public string ControlUrl { get; init; } = "";
    public string NodeId { get; init; } = "";
    public string HostName { get; init; } = "";
    public string Error { get; init; } = "";
    public IReadOnlyList<string> Addresses { get; init; } = Array.Empty<string>();

    public bool Connected => ServiceAvailable && BackendState == "Running" && Addresses.Count > 0;
    public string FirstAddress => Addresses.FirstOrDefault() ?? "";
}

/// <summary>
/// 只编排本机官方 Tailscale 客户端，不复制、下载或内置 Tailscale 二进制。
/// Manager 的职责是：发起登录、上报 Headscale auth-id、确认连接、设置本地 DNS 覆盖。
/// </summary>
public sealed class TailscaleService
{
    private static readonly Regex AuthIdPattern =
        new(@"hskey-authreq-[A-Za-z0-9_-]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    public static readonly Uri DownloadUrl = new("https://tailscale.com/download/windows");

    public static string? FindExecutable()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        foreach (var candidate in new[]
                 {
                     Path.Combine(programFiles, "Tailscale", "tailscale.exe"),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                         "Tailscale", "tailscale.exe"),
                 })
        {
            if (File.Exists(candidate)) return candidate;
        }
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var segment in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(segment.Trim().Trim('"'), "tailscale.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    public async Task<TailscaleStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var cli = FindExecutable();
        if (cli == null) return new TailscaleStatus { Installed = false };
        try
        {
            var (exit, stdout, stderr) = await RunAsync(cli, new[] { "status", "--json" }, 15, cancellationToken);
            if (exit != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                return new TailscaleStatus
                {
                    Installed = true,
                    ServiceAvailable = false,
                    Error = string.IsNullOrWhiteSpace(stderr) ? "Tailscale 服务不可用或尚未启动。" : stderr.Trim(),
                };
            }
            using var document = JsonDocument.Parse(stdout);
            var root = document.RootElement;
            string Text(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? "" : "";
            var addresses = new List<string>();
            if (root.TryGetProperty("TailscaleIPs", out var ipNode) && ipNode.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in ipNode.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } ip)
                        addresses.Add(ip);
                }
            }
            string host = "";
            if (root.TryGetProperty("Self", out var self) && self.ValueKind == JsonValueKind.Object &&
                self.TryGetProperty("HostName", out var hostNode) && hostNode.ValueKind == JsonValueKind.String)
                host = hostNode.GetString() ?? "";
            string control = "";
            try
            {
                var prefs = await RunAsync(cli, new[] { "debug", "prefs" }, 10, cancellationToken);
                if (prefs.ExitCode == 0)
                {
                    using var prefDoc = JsonDocument.Parse(prefs.Stdout);
                    if (prefDoc.RootElement.TryGetProperty("ControlURL", out var controlNode) &&
                        controlNode.ValueKind == JsonValueKind.String)
                        control = controlNode.GetString() ?? "";
                }
            }
            catch
            {
                // prefs 只是补充控制服务器信息
            }
            return new TailscaleStatus
            {
                Installed = true,
                ServiceAvailable = true,
                Version = Text("Version"),
                BackendState = Text("BackendState"),
                AuthUrl = Text("AuthURL"),
                ControlUrl = control,
                HostName = host,
                NodeId = self.ValueKind == JsonValueKind.Object && self.TryGetProperty("ID", out var id) ? id.ToString() : "",
                Addresses = addresses,
            };
        }
        catch (Exception e)
        {
            return new TailscaleStatus { Installed = true, ServiceAvailable = false, Error = e.Message };
        }
    }

    public static bool IsSameLoginServer(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        return string.Equals(left.Trim().TrimEnd('/'), right.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
    }

    public TailscaleLoginAttempt StartLogin(string loginServer)
    {
        var cli = FindExecutable() ?? throw new FileNotFoundException("未找到官方 Tailscale 客户端，请先安装 Tailscale。");
        if (!Uri.TryCreate(loginServer, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new ArgumentException("Headscale 登录地址必须是 http(s) URL。");
        return new TailscaleLoginAttempt(cli, loginServer.Trim().TrimEnd('/'));
    }

    // 只停止当前会话连接，不注销设备、删除身份或更改登录服务器。
    internal async Task DisconnectAsync()
    {
        var cli = FindExecutable() ?? throw new FileNotFoundException("找不到 Tailscale 客户端");
        var result = await RunAsync(cli, ["down"], 15, CancellationToken.None);
        if (result.ExitCode != 0) throw new IOException("系统 Tailscale 未能断开，请在工具页检查连接。");
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(
        string executable, IEnumerable<string> arguments, int timeoutSeconds, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = info };
        if (!process.Start()) throw new InvalidOperationException("无法启动 Tailscale 客户端。");
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch { }
            throw new TimeoutException("Tailscale 命令执行超时。");
        }
        return (process.ExitCode, await stdoutTask, await stderrTask);
    }
}

public sealed class TailscaleLoginAttempt : IDisposable
{
    private static readonly Regex AuthIdPattern =
        new(@"hskey-authreq-[A-Za-z0-9_-]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private readonly Process _process;
    private readonly TaskCompletionSource<string?> _authId = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly StringBuilder _output = new();
    private readonly object _sync = new();

    public TailscaleLoginAttempt(string executable, string loginServer)
    {
        var info = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        info.ArgumentList.Add("login");
        info.ArgumentList.Add("--login-server=" + loginServer);
        _process = new Process { StartInfo = info, EnableRaisingEvents = true };
        if (!_process.Start()) throw new InvalidOperationException("无法启动 tailscale login。");
        var stdout = PumpAsync(_process.StandardOutput);
        var stderr = PumpAsync(_process.StandardError);
        _ = Task.WhenAll(stdout, stderr).ContinueWith(_ =>
        {
            if (!_authId.Task.IsCompleted) _authId.TrySetResult(null);
        }, TaskScheduler.Default);
    }

    // Observe the final exit code *after* stopping the login command. A login can
    // complete between cancellation and Kill; a killed command is not proof of ownership.
    internal async Task<bool> StopAndCheckSuccessAsync()
    {
        if (!_process.HasExited)
        {
            try { _process.Kill(true); }
            catch (InvalidOperationException) when (_process.HasExited) { }
        }
        await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        return _process.ExitCode == 0;
    }

    public bool HasExited
    {
        get
        {
            try { return _process.HasExited; } catch { return true; }
        }
    }

    public string Output
    {
        get
        {
            lock (_sync) return _output.ToString();
        }
    }

    public Task<string?> AuthIdTask => _authId.Task;

    public async Task<string?> WaitForAuthIdAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        try
        {
            return await _authId.Task.WaitAsync(timeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    public async Task<bool> WaitForExitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        try
        {
            await _process.WaitForExitAsync(cancellationToken).WaitAsync(timeout, cancellationToken);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private async Task PumpAsync(StreamReader reader)
    {
        try
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                lock (_sync)
                {
                    if (_output.Length < 64000) _output.AppendLine(line);
                }
                if (AuthIdPattern.Match(line) is { Success: true } match)
                    _authId.TrySetResult(match.Value);
            }
        }
        catch
        {
            // 进程关闭时停止读取
        }
    }

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited) _process.Kill(true);
        }
        catch
        {
            // 忽略
        }
        _process.Dispose();
    }
}
