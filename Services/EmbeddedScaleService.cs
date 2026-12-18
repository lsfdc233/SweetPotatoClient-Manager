using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace SweetPotatoManager.Services;

/// <summary>
/// 管理随 Manager 分发的轻量 tsnet 用户态客户端（Assets/spcm-tsnet.exe）。
/// 它不需要安装 Tailscale、不需要管理员、不创建 TUN；通过本机回环 relay 访问 100.64.0.1。
/// </summary>
public sealed class EmbeddedScaleService
{
    public static string ExecutablePath => Path.Combine(AppContext.BaseDirectory, "Assets", "spcm-tsnet.exe");
    public static bool Available => File.Exists(ExecutablePath);

    public static int ExpectedRelays(string? mapping)
    {
        var count = 0;
        foreach (var item in (mapping ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var text = item.Trim();
            if (text.Length == 0) continue;
            var parts = text.Split('=', 2);
            if (int.TryParse(parts[0].Trim(), out var local) && local is > 0 and <= 65535)
                count++;
        }
        return count;
    }

    public static string SafeHostname(string playerName)
    {
        var safe = Regex.Replace((playerName ?? "").Trim().ToLowerInvariant(), "[^a-z0-9-]", "-").Trim('-');
        if (safe.Length == 0) safe = "player";
        var name = "spcm-" + safe;
        return name.Length <= 63 ? name : name[..63].Trim('-');
    }

    public EmbeddedScaleAttempt Start(string playerName, string controlUrl, string relays, string targetIp,
        string bindIp = "127.0.0.1")
    {
        if (!Available) throw new FileNotFoundException("Manager 安装目录缺少内嵌轻量客户端 Assets/spcm-tsnet.exe。");
        var config = ConfigStore.Current;
        var stateKey = string.IsNullOrWhiteSpace(playerName) ? "player" : playerName.Trim().ToLowerInvariant();
        stateKey = Regex.Replace(stateKey, "[^a-z0-9._-]", "_");
        var stateDir = Path.Combine(AppEnvironment.DataRoot, "proxy", "tsnet", stateKey);
        Directory.CreateDirectory(stateDir);
        return new EmbeddedScaleAttempt(ExecutablePath, controlUrl, stateDir, SafeHostname(playerName), targetIp, relays, bindIp);
    }
}

public sealed class EmbeddedScaleAttempt : IDisposable
{
    private static readonly Regex AuthIdPattern =
        new(@"hskey-authreq-[A-Za-z0-9_-]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private readonly Process _process;
    private readonly Task _stdoutPump;
    private readonly Task _stderrPump;
    private readonly TaskCompletionSource<string?> _authId = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<string?> _readyIp = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly StringBuilder _output = new();
    private readonly object _sync = new();
    private readonly HashSet<int> _relayOk = new();
    private readonly List<string> _relayErrors = new();
    private bool _probeOk;
    private string _probeError = "";
    private bool _disposed;

    public EmbeddedScaleAttempt(string executable, string controlUrl, string stateDir, string hostname,
        string targetIp, string relays, string bindIp)
    {
        ExpectedRelays = EmbeddedScaleService.ExpectedRelays(relays);
        var info = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in new[]
                 {
                     "-control-url", controlUrl,
                     "-state-dir", stateDir,
                     "-hostname", hostname,
                     "-target-ip", targetIp,
                     "-bind-ip", bindIp,
                     "-relays", relays,
                     "-probe-target", AppInfo.ProxyCheckTarget,
                     "-parent-stdin",
                 })
            info.ArgumentList.Add(arg);
        _process = new Process { StartInfo = info, EnableRaisingEvents = true };
        if (!_process.Start()) throw new InvalidOperationException("无法启动内嵌轻量 Scale 客户端。");
        _stdoutPump = PumpAsync(_process.StandardOutput);
        _stderrPump = PumpAsync(_process.StandardError);
        _ = Task.Run(async () =>
        {
            try { await _process.WaitForExitAsync(); } catch { }
            try { await Task.WhenAll(_stdoutPump, _stderrPump); } catch { }
            _exited.TrySetResult(true);
            _authId.TrySetResult(null);
            _readyIp.TrySetResult(null);
        });
    }

    public int ExpectedRelays { get; }
    public Task<string?> AuthIdTask => _authId.Task;
    public Task<string?> ReadyIpTask => _readyIp.Task;
    public bool HasExited { get { try { return _process.HasExited; } catch { return true; } } }

    public string Output
    {
        get { lock (_sync) return _output.ToString(); }
    }

    public string RelaySnapshot
    {
        get
        {
            lock (_sync)
            {
                return string.Join(",", _relayOk.OrderBy(x => x)) +
                       (_relayErrors.Count > 0 ? " errors=" + string.Join("; ", _relayErrors.TakeLast(3)) : "");
            }
        }
    }

    public async Task<bool> WaitForProbeAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until && !cancellationToken.IsCancellationRequested)
        {
            lock (_sync)
            {
                if (_probeOk) return true;
                if (!string.IsNullOrEmpty(_probeError)) return false;
            }
            if (HasExited) return false;
            await Task.Delay(200, cancellationToken);
        }
        return false;
    }

    public string ProbeError
    {
        get { lock (_sync) return _probeError; }
    }

    public async Task<(string? AuthId, string? ReadyIp)> WaitForStartAsync(TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var wait = Task.WhenAny(_authId.Task, _readyIp.Task, Task.Delay(timeout, cancellationToken));
        try { await wait; } catch (OperationCanceledException) { return (null, null); }
        if (_readyIp.Task.IsCompletedSuccessfully && !string.IsNullOrWhiteSpace(_readyIp.Task.Result))
            return (null, _readyIp.Task.Result);
        if (_authId.Task.IsCompletedSuccessfully && !string.IsNullOrWhiteSpace(_authId.Task.Result))
            return (_authId.Task.Result, null);
        return (null, null);
    }

    public async Task<string?> WaitForReadyAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        try { return await _readyIp.Task.WaitAsync(timeout, cancellationToken); }
        catch (TimeoutException) { return null; }
        catch (OperationCanceledException) { return null; }
    }

    public async Task<bool> WaitForRelaysAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until && !cancellationToken.IsCancellationRequested)
        {
            lock (_sync)
            {
                if (_relayOk.Count >= ExpectedRelays) return true;
                if (_relayErrors.Count > 0 && HasExited) return false;
            }
            if (HasExited) return false;
            await Task.Delay(200, cancellationToken);
        }
        lock (_sync) return _relayOk.Count >= ExpectedRelays;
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
                    foreach (Match match in Regex.Matches(line, @"RELAY_OK local=(\d+)"))
                    {
                        if (int.TryParse(match.Groups[1].Value, out var port)) _relayOk.Add(port);
                    }
                    foreach (Match match in Regex.Matches(line, @"RELAY_(?:ERROR|CONFIG_ERROR|DIAL_ERROR)[^\r\n]*"))
                    {
                        if (_relayErrors.Count < 8) _relayErrors.Add(match.Value);
                    }
                    foreach (Match match in Regex.Matches(line, @"READY ip=([^\s]+)"))
                        _readyIp.TrySetResult(match.Groups[1].Value);
                    if (line.StartsWith("PROBE_OK ", StringComparison.Ordinal)) _probeOk = true;
                    if (line.StartsWith("PROBE_ERROR ", StringComparison.Ordinal) && _probeError.Length == 0)
                        _probeError = line.Trim();
                }
                if (AuthIdPattern.Match(line) is { Success: true } auth)
                    _authId.TrySetResult(auth.Value);
            }
        }
        catch
        {
            // 进程退出时停止读取
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _process.StandardInput.Close(); } catch { }
        try
        {
            if (!_process.HasExited && !_process.WaitForExit(2500)) _process.Kill(true);
        }
        catch { }
        _process.Dispose();
    }
}

public static class ProxyConnectivity
{
    public static async Task<bool> WaitTcpAsync(string target, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var split = target.LastIndexOf(':');
        if (split <= 0 || !int.TryParse(target[(split + 1)..], out var port)) return false;
        var host = target[..split].Trim('[', ']');
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var client = new TcpClient();
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                connectCts.CancelAfter(TimeSpan.FromSeconds(3));
                await client.ConnectAsync(host, port, connectCts.Token);
                if (client.Connected) return true;
            }
            catch
            {
                // 重试直到超时；Tailscale 连接建立后的路由收敛可能稍慢
            }
            try { await Task.Delay(500, cancellationToken); } catch { return false; }
        }
        return false;
    }
}
