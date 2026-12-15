using SweetPotatoManager.Services.Git;

namespace SweetPotatoManager.Services;

public sealed class ClientService
{
    private readonly GitStreamingService _git = new();

    public ClientSnapshot Snapshot(string? clientPath)
    {
        if (string.IsNullOrWhiteSpace(clientPath) || !Directory.Exists(clientPath))
        {
            return new ClientSnapshot { Path = clientPath ?? "", Loading = false, Error = "没有客户端" };
        }

        try
        {
            var store = new Updates.UpdateStore(clientPath);
            if (store.HasJournal)
            {
                using var lease = store.Lock();
                store.Recover();
            }
            var version = store.ReadApplied();
            var pcl = new PclService(clientPath);
            return new ClientSnapshot
            {
                Path = clientPath,
                Exists = Directory.Exists(clientPath),
                LocalVersion = version,
                PclExists = pcl.Exists,
                PclReadOnly = pcl.IsReadOnly,
            };
        }
        catch (Exception e)
        {
            return new ClientSnapshot { Path = clientPath, Exists = false, Error = e.Message };
        }
    }

    public async Task<bool> InstallAsync(
        string target,
        Action<string> log,
        Action<int, string> progress,
        CancellationToken ct = default)
    {
        try
        {
            if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
            {
                log("目标目录不是空目录：" + target);
                return false;
            }
            progress(5, "连接 Git 仓库");
            var result = await _git.InstallAsync(
                target,
                log,
                (value, phase) => progress(5 + Math.Min(90, value * 90 / 100), phase),
                ct);
            progress(96, "保存客户端路径");
            AppEnvironment.SaveClientPath(target);
            log($"客户端安装完成：{target} @ {result.Commit}，{result.Files} 个文件");
            return true;
        }
        catch (Exception e)
        {
            log("安装失败：" + e.Message);
            return false;
        }
    }

    public bool Select(string clientPath, Action<string> log)
    {
        if (!AppEnvironment.IsClientCandidate(clientPath))
        {
            log("该目录不是有效的 SweetPotatoClient 客户端。");
            return false;
        }
        AppEnvironment.SaveClientPath(clientPath);
        log("已选择客户端：" + clientPath);
        return true;
    }
}
