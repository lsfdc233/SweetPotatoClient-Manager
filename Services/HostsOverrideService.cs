using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Security.Principal;
using System.Text;

namespace SweetPotatoManager.Services;

public sealed record HostsApplyResult(bool Applied, string Message);

/// <summary>
/// 以标记块管理本机 hosts 中的 ce.lsfstudio.top -> 100.64.0.1 覆盖。
/// 非管理员时通过 UAC 运行一次临时 PowerShell 助手，绝不静默修改其他 hosts 内容。
/// </summary>
public static class HostsOverrideService
{
    public const string BeginMarker = "# SPCM-PROXY-BEGIN";
    public const string EndMarker = "# SPCM-PROXY-END";
    public static string HostsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts");

    public static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static bool HasOverride(string? host = null)
    {
        try
        {
            var text = File.ReadAllText(HostsPath);
            var lines = text.Replace("\r\n", "\n").Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (!lines[i].Trim().Equals(BeginMarker, StringComparison.Ordinal)) continue;
                for (var j = i + 1; j < lines.Length && j < i + 4; j++)
                {
                    if (lines[j].Trim().Equals(EndMarker, StringComparison.Ordinal)) break;
                    if (lines[j].Contains("ce.lsfstudio.top", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }
        catch
        {
            // 读不到按未覆盖处理
        }
        return false;
    }

    public static string Render(string existing, string host, string ip, bool enable)
    {
        var lines = existing.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();
        for (var i = 0; i < lines.Count; i++)
        {
            if (!lines[i].Trim().Equals(BeginMarker, StringComparison.Ordinal)) continue;
            var end = -1;
            for (var j = i + 1; j < lines.Count; j++)
            {
                if (lines[j].Trim().Equals(EndMarker, StringComparison.Ordinal)) { end = j; break; }
            }
            if (end >= 0)
            {
                lines.RemoveRange(i, end - i + 1);
                i--;
            }
        }
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        if (enable)
        {
            lines.Add(BeginMarker);
            lines.Add($"{ip} {host}");
            lines.Add(EndMarker);
        }
        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }

    public static async Task<HostsApplyResult> SetAsync(string host, string ip, bool enable)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Contains(' ') || host.Contains('\n') || host.Contains('\r'))
            return new HostsApplyResult(false, "hosts 主机名无效。");
        if (!IPAddress.TryParse(ip, out _))
            return new HostsApplyResult(false, "hosts IP 地址无效。");
        try
        {
            var path = HostsPath;
            if (enable && !HostsOverrideService.IsAdministrator() && HasOverride(host))
                return new HostsApplyResult(true, "hosts 覆盖已存在。");
            if (!enable && !HasOverride(host))
                return new HostsApplyResult(true, "hosts 中没有 Manager 的覆盖块。");
            var original = File.ReadAllText(path);
            var rendered = Render(original, host, ip, enable);
            if (rendered == original) return new HostsApplyResult(true, "hosts 无变化。");
            if (IsAdministrator())
            {
                await WriteHostsAsync(path, rendered, original);
                return new HostsApplyResult(true, enable ? $"{host} → {ip} 已写入 hosts。" : "hosts 覆盖已移除。");
            }
            return await RunElevatedAsync(path, rendered, enable);
        }
        catch (Exception e)
        {
            return new HostsApplyResult(false, "修改 hosts 失败：" + e.Message);
        }
    }

    private static async Task WriteHostsAsync(string path, string content, string original)
    {
        var backup = path + ".spcm.bak";
        if (!File.Exists(backup)) File.WriteAllText(backup, original, new UTF8Encoding(false));
        await File.WriteAllTextAsync(path, content, new UTF8Encoding(false));
        FlushDns();
    }

    private static async Task<HostsApplyResult> RunElevatedAsync(string path, string content, bool enable)
    {
        var temp = Path.Combine(Path.GetTempPath(), "spcm-hosts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var ps1 = Path.Combine(temp, "apply.ps1");
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(content));
        var script = string.Join("\r\n", new[]
        {
            "$ErrorActionPreference = 'Stop'",
            "$path = '" + path.Replace("'", "''") + "'",
            "$backup = $path + '.spcm.bak'",
            "if (-not (Test-Path -LiteralPath $backup)) { Copy-Item -LiteralPath $path -Destination $backup -Force }",
            "[IO.File]::WriteAllBytes($path, [Convert]::FromBase64String('" + encoded + "'))",
            "ipconfig /flushdns | Out-Null",
        });
        await File.WriteAllTextAsync(ps1, script, new UTF8Encoding(false));
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{ps1}\"",
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden,
                },
            };
            process.Start();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
                return new HostsApplyResult(false, "UAC 助手退出码：" + process.ExitCode);
            return new HostsApplyResult(true, enable ? "hosts 覆盖已通过 UAC 助手写入。" : "hosts 覆盖已通过 UAC 助手移除。");
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            return new HostsApplyResult(false, "已取消 UAC，hosts 未修改。");
        }
        catch (Exception e)
        {
            return new HostsApplyResult(false, "无法提升权限修改 hosts：" + e.Message);
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    private static void FlushDns()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "ipconfig.exe",
                Arguments = "/flushdns",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            process?.WaitForExit(5000);
        }
        catch
        {
            // 刷新失败不影响 hosts 写入
        }
    }
}
