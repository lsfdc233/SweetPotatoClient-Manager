using System.Diagnostics;
using SweetPotatoManager.Services.Updates;

namespace SweetPotatoManager.Services;

public sealed partial class ManagerContext
{
    internal event Action? GameChanged;
    internal string? ActiveServer { get; private set; }

    internal async Task StartAsync(MinecraftVersion version, string player, int memory, Action<string> log, HomeServer? server = null)
    {
        if (StartingGame || Game is { HasExited: false }) throw new InvalidOperationException("游戏已在运行。");
        if (State.Busy) throw new InvalidOperationException("请等待当前任务结束。");
        if (string.IsNullOrWhiteSpace(player)) throw new InvalidOperationException("请先填写玩家名。");
        if (server?.Maintenance == true) throw new InvalidOperationException("服务器维护中。");
        string root = version.Directory;
        bool SameClient() => !string.IsNullOrWhiteSpace(State.ClientPath) &&
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(State.ClientPath)).Equals(
                Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase);
        if (!SameClient()) throw new InvalidOperationException("实例已切换，请重新选择。");

        StartingGame = true;
        ActiveServer = server?.Name;
        GameChanged?.Invoke();
        try
        {
            var store = new UpdateStore(root);
            string? stateKey = null;
            try
            {
                stateKey = await Task.Run(() => new UpdateEngine(root, new RepositoryService()).CaptureLaunchState(default));
            }
            catch (Exception ex) { AddLog("未能记录启动前清单 " + ex.Message); }
            if (store.HasJournal) throw new IOException("上次更新中断，请先打开「更新和下载」恢复。");
            if (!SameClient() || State.Busy) throw new InvalidOperationException("实例已切换或正在处理其他任务，请稍后重试。");

            memory = Math.Clamp(memory, 512, 65536);
            ConfigStore.Update(c => { c.PlayerName = player; c.LaunchVersion = version.Name; c.MemoryMb = memory; });
            State.PlayerName = player;
            NotificationService.Show("开始启动游戏", version.Name);
            var process = await MinecraftLauncher.LaunchAsync(version, player, memory,
                text => _dispatcher.TryEnqueue(() => log(text)), server: server?.Address);
            Game = process;
            log("Java 已启动，PID=" + process.Id);
            var launch = new LaunchRecord(DateTimeOffset.Now, stateKey);
            _ = Task.Run(async () =>
            {
                void Record(LaunchRecord record)
                {
                    try { record.Write(root); }
                    catch (Exception ex) { AddLog("未能保存运行记录 " + ex.Message); }
                }
                try
                {
                    Record(launch);
                    await process.WaitForExitAsync();
                    var end = DateTimeOffset.Now;
                    Record(launch with { End = end, Code = process.ExitCode });
                    _dispatcher.TryEnqueue(() =>
                    {
                        log($"游戏进程退出：code={process.ExitCode}，运行 {(end - launch.Start).TotalSeconds:F1}s");
                        if (Game == process) { ActiveServer = null; GameChanged?.Invoke(); }
                        NotificationService.UpdateCompleted("游戏", $"进程已退出（{process.ExitCode}）");
                    });
                }
                catch (Exception ex) { AddLog("记录退出状态失败 " + ex.Message); }
            });
        }
        catch (Exception ex)
        {
            ActiveServer = null;
            NotificationService.UpdateFailed("游戏", ex.Message);
            throw;
        }
        finally
        {
            StartingGame = false;
            GameChanged?.Invoke();
        }
    }
}
