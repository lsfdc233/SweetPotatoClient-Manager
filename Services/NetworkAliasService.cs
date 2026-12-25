using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;

namespace SweetPotatoManager.Services;

public sealed record NetworkAliasResult(bool Applied, string Message, bool Created = false);

/// <summary>
/// 内嵌 tsnet 是用户态网络栈，系统无法直接访问 100.64.0.1。
/// 为了让普通程序/Minecraft 能连接 100.64.0.1:25565，
/// 在 Windows 回环接口上临时添加一个 /32 地址（不修改 hosts/DNS）。
/// </summary>
public static class NetworkAliasService
{
    public static bool IsLoopbackAssigned(string ip)
    {
        if (!IPAddress.TryParse(ip, out var address)) return false;
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Any(a => a.Address.Equals(address));
        }
        catch { return false; }
    }

    public static bool IsAssignedAnywhere(string ip)
    {
        if (!IPAddress.TryParse(ip, out var address)) return false;
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Any(a => a.Address.Equals(address));
        }
        catch { return false; }
    }

    public static async Task<NetworkAliasResult> EnsureAsync(string ip, bool enable)
    {
        if (!IPAddress.TryParse(ip, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return new NetworkAliasResult(false, "回环别名必须是 IPv4 地址。");
        if (enable && IsLoopbackAssigned(ip)) return new NetworkAliasResult(true, "回环地址已存在。");
        if (enable && IsAssignedAnywhere(ip))
            return new NetworkAliasResult(false, $"{ip} 已被其他网卡占用，无法建立本地回环别名。");
        if (!enable && !IsLoopbackAssigned(ip)) return new NetworkAliasResult(true, "没有需要移除的回环地址。");
        try
        {
            var temp = Path.Combine(Path.GetTempPath(), "spcm-alias-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            var ps1 = Path.Combine(temp, "alias.ps1");
            var script = string.Join("\r\n", new[]
            {
                "$ErrorActionPreference = 'Stop'",
                "$ip = '" + ip + "'",
                "$loop = (Get-NetIPAddress -AddressFamily IPv4 -IPAddress '127.0.0.1' -ErrorAction Stop | Select-Object -First 1).InterfaceAlias",
                "$existing = @(Get-NetIPAddress -AddressFamily IPv4 -IPAddress $ip -ErrorAction SilentlyContinue)",
                enable
                    ? "$ours = @($existing | Where-Object { $_.InterfaceAlias -eq $loop })\r\nif ($ours.Count -gt 0) { exit 10 }\r\nif ($ours.Count -eq 0) {\r\n  if ($existing.Count -gt 0) { throw \"$ip is assigned to $($existing[0].InterfaceAlias)\" }\r\n  & netsh interface ipv4 add address name=\"$loop\" address=$ip mask=255.255.255.255 store=active | Out-Null\r\n  if ($LASTEXITCODE -ne 0) { throw \"netsh add failed $LASTEXITCODE\" }\r\n}"
                    : "$ours = @($existing | Where-Object { $_.InterfaceAlias -eq $loop })\r\nif ($ours.Count -gt 0) {\r\n  & netsh interface ipv4 delete address name=\"$loop\" address=$ip store=active | Out-Null\r\n  if ($LASTEXITCODE -ne 0) { throw \"netsh delete failed $LASTEXITCODE\" }\r\n}",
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
                if (enable && process.ExitCode == 10) return new NetworkAliasResult(true, "回环地址已存在。");
                if (process.ExitCode != 0)
                    return new NetworkAliasResult(false, "回环地址助手退出码：" + process.ExitCode);
                if (enable && !IsLoopbackAssigned(ip))
                    return new NetworkAliasResult(false, "回环地址添加尚未生效。");
                if (!enable && IsLoopbackAssigned(ip))
                    return new NetworkAliasResult(false, "回环地址移除尚未生效。");
                return new NetworkAliasResult(true, enable ? $"{ip} 已添加到回环接口。" : $"{ip} 已从回环接口移除。", Created: enable);
            }
            catch (Win32Exception e) when (e.NativeErrorCode == 1223)
            {
                return new NetworkAliasResult(false, "已取消 UAC，未修改回环地址。");
            }
            catch (Exception e)
            {
                return new NetworkAliasResult(false, "回环地址操作失败：" + e.Message);
            }
            finally
            {
                try { Directory.Delete(temp, true); } catch { }
            }
        }
        catch (Exception e)
        {
            return new NetworkAliasResult(false, "回环地址操作失败：" + e.Message);
        }
    }
}
