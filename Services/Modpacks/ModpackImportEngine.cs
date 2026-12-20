using System.Diagnostics;
using System.Net;
using System.Net.Http;
using SweetPotatoManager.Services.Updates;

namespace SweetPotatoManager.Services.Modpacks;

public sealed class ModpackImportSession
{
    public required string Root { get; init; }
    public required string ArchivePath { get; init; }
    public required ModpackManifest Manifest { get; init; }
    public required ModpackPlan Plan { get; init; }
}

public sealed class ModpackApplyResult
{
    public string Backup { get; init; } = "";
    public int Applied { get; init; }
    public int Added { get; init; }
    public int Replaced { get; init; }
    public int Removed { get; init; }
    public string Summary { get; init; } = "";
    public DateTimeOffset Time { get; init; }
    public string? OwnershipWarning { get; init; }
}

public sealed class ModpackManualResult
{
    public int Accepted { get; init; }
    public List<string> AcceptedPaths { get; init; } = [];
    public List<string> Rejected { get; init; } = [];
    public ModpackImportSession Session { get; init; } = null!;
}

/// <summary>
/// 整合包导入引擎：解析 → 统一清单 → 差异预览 → 缓存校验 → 复用 UpdateStore 事务应用。
/// 所有会写实例的动作都持有 UpdateStore 的实例锁并在开始前 Recover()，与更新中心互斥；
/// 下载/校验在写入前全部完成，失败不会提前禁用旧文件。
/// </summary>
public sealed class ModpackImportEngine
{
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static readonly HttpClient Http = CreateHttp();

    private readonly string _root;
    private readonly UpdateStore _updates;
    private readonly ModpackStore _packs;
    private readonly Func<ICurseForgeResolver>? _resolverFactory;
    private readonly Action<string> _log;

    public ModpackImportEngine(string root, Func<ICurseForgeResolver>? resolverFactory = null, Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("缺少实例目录", nameof(root));
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        _updates = new UpdateStore(_root);
        _packs = new ModpackStore(_updates);
        _resolverFactory = resolverFactory;
        _log = log ?? AppEnvironment.Log;
    }

    public string Root => _root;
    public string DataDirectory => _packs.Data;

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(30)
        })
        {
            Timeout = TimeSpan.FromMinutes(20)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SweetPotatoClient-Manager/" + AppInfo.Version);
        return client;
    }

    /// <summary>解析整合包并生成差异预览；不会写入实例文件，只写缓存、清单与（必要时）本地状态恢复。</summary>
    public async Task<ModpackImportSession> PrepareAsync(string archivePath, Action<Transfer> report, CancellationToken ct)
    {
        report(new("读取整合包", 0, 0));
        var full = Path.GetFullPath(archivePath);
        if (!File.Exists(full)) throw new FileNotFoundException("找不到整合包文件", full);
        using var lease = _updates.Lock();
        _updates.Recover();
        var reader = new ModpackReader(_packs, _resolverFactory);
        var manifest = await reader.ReadAsync(full, report, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        _updates.Recover();
        var owned = _packs.LoadState();
        var plan = await Task.Run(() => ModpackPlanner.Build(_packs, _updates, manifest, owned, report, ct), ct)
            .ConfigureAwait(false);
        return new ModpackImportSession { Root = _root, ArchivePath = full, Manifest = manifest, Plan = plan };
    }

    /// <summary>不重新解析压缩包，只按当前本地状态重算差异；相同选择的项目继承勾选。</summary>
    public Task<ModpackImportSession> RefreshAsync(ModpackImportSession session, Action<Transfer> report, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            using var lease = _updates.Lock();
            _updates.Recover();
            if (!Paths.Equals(_root, session.Root)) throw new InvalidOperationException("实例已变更，请重新解析整合包");
            var owned = _packs.LoadState();
            var plan = ModpackPlanner.Build(_packs, _updates, session.Manifest, owned, report, ct);
            plan.Plan.CarryChoices(session.Plan.Plan);
            return new ModpackImportSession
            {
                Root = _root, ArchivePath = session.ArchivePath, Manifest = session.Manifest, Plan = plan
            };
        }, ct);
    }

    /// <summary>手动导入的文件先按清单大小与哈希校验再进入缓存，随后刷新差异预览。只写缓存，不改实例文件。</summary>
    public Task<ModpackManualResult> ImportManualAsync(ModpackImportSession session, IReadOnlyList<string> files,
        Action<Transfer> report, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            using var lease = _updates.Lock();
            _updates.Recover();
            if (!Paths.Equals(_root, session.Root)) throw new InvalidOperationException("实例已变更，请重新解析整合包");
            var manifest = session.Manifest;
            var accepted = new List<string>();
            var acceptedPaths = new List<string>();
            var rejected = new List<string>();
            var position = 0;
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                position++;
                var name = Path.GetFileName(file);
                if (!File.Exists(file)) { rejected.Add($"{name}：文件不存在"); continue; }
                ModpackDigests digest;
                try { digest = ModpackHashes.Read(file, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { rejected.Add($"{name}：{ex.Message}"); continue; }
                var matches = manifest.Files.Where(entry => ModpackHashes.Check(entry, digest) == null).ToList();
                if (matches.Count == 0)
                {
                    var named = manifest.Files.FirstOrDefault(entry =>
                        entry.FileNameOrPath.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                        entry.Path.Equals(name, StringComparison.OrdinalIgnoreCase));
                    rejected.Add(named != null
                        ? $"{name}：大小或哈希与清单中的 {named.Path} 不一致，未导入"
                        : $"{name}：清单中没有匹配该大小与哈希的文件");
                    continue;
                }
                var chosen = matches.FirstOrDefault(entry =>
                    entry.FileNameOrPath.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? matches[0];
                try
                {
                    foreach (var entry in matches) _packs.Admit(entry, file, ct);
                    accepted.Add(name);
                    acceptedPaths.Add(chosen.Path);
                    report(new("手动导入校验", position, files.Count, chosen.Path));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    rejected.Add($"{name}：{ex.Message}");
                }
            }
            var owned = _packs.LoadState();
            var plan = ModpackPlanner.Build(_packs, _updates, manifest, owned, report, ct);
            plan.Plan.CarryChoices(session.Plan.Plan);
            var refreshed = new ModpackImportSession
            {
                Root = _root, ArchivePath = session.ArchivePath, Manifest = manifest, Plan = plan
            };
            return new ModpackManualResult
            {
                Accepted = accepted.Count, AcceptedPaths = acceptedPaths, Rejected = rejected, Session = refreshed
            };
        }, ct);
    }

    /// <summary>
    /// 应用已选项：先核对本地状态并保存原件，再下载/校验/暂存；全部通过后才走 UpdateStore.Commit 事务。
    /// 任何下载或校验失败都会在写入前停止，旧文件保持原样。
    /// </summary>
    public Task<ModpackApplyResult> ApplyAsync(ModpackImportSession session, Action<Transfer> report, CancellationToken ct)
        => Task.Run(() => ApplyCoreAsync(session, report, ct), ct);

    private async Task<ModpackApplyResult> ApplyCoreAsync(ModpackImportSession session, Action<Transfer> report, CancellationToken ct)
    {
        using var lease = _updates.Lock();
        _updates.Recover();
        if (!Paths.Equals(_root, session.Root)) throw new InvalidOperationException("实例已变更，请重新解析整合包");
        var manifest = session.Manifest;
        var preview = session.Plan;
        var plan = preview.Plan;
        var baseline = _updates.Current();
        if (baseline.Revision != preview.BaselineRevision)
            throw new InvalidOperationException("本地状态已变更，请重新解析整合包后再应用。");
        var owned = _packs.LoadState();
        if (plan.ValidateSelection() is { } selectionIssue) throw new InvalidOperationException(selectionIssue);
        var selected = plan.Selected.ToArray();
        if (selected.Length == 0) throw new InvalidOperationException("请先选择要应用的项目");
        var rowByItem = preview.Rows.ToDictionary(x => x.Item);
        var rows = selected.Select(item => rowByItem.TryGetValue(item, out var row)
            ? row : throw new InvalidOperationException("勾选状态与预览不一致，请重新解析")).ToArray();
        foreach (var row in rows)
            if (row.Entry != null && row.Item.After != null && !_packs.TryVerifiedCache(row.Entry, out _) &&
                row.Entry.Downloads.Count == 0)
                throw new IOException($"“{row.Entry.Path}” 还没有通过校验的本地文件，请先从官方页面手动导入后再应用。");

        var before = new Dictionary<string, Artifact>(Paths);
        var additions = new List<ModpackRow>();
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            var item = row.Item;
            if (item.Before != null)
            {
                var actual = _updates.Read(item.Before);
                if (actual == null || actual.Blob != item.Local?.Blob)
                    throw new IOException("文件状态已变更，请重新解析：" + item.Before);
                before[item.Before] = actual;
            }
            if (item.After != null && item.Before == null)
            {
                var full = _updates.Resolve(item.After);
                if (File.Exists(full) || Directory.Exists(full)) throw new IOException("目标路径已被占用，请重新解析：" + item.After);
                additions.Add(row);
            }
        }

        var wanted = rows.Where(r => r.Entry != null).Select(r => r.Entry!)
            .GroupBy(x => ModpackPaths.CacheKey(x), StringComparer.Ordinal).Select(g => g.First()).ToList();
        long required = 0;
        foreach (var entry in wanted)
        {
            var size = entry.Size ?? 0;
            required += size;
            if (!_packs.TryVerifiedCache(entry, out _)) required += size;
        }
        long available = -1;
        try
        {
            var rootPath = Path.GetPathRoot(_root);
            if (!string.IsNullOrEmpty(rootPath)) available = new DriveInfo(rootPath).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // 无法读取磁盘空间时不做预检，由写入本身报错。
        }
        if (available >= 0 && required > 0 && available < required + 8L * 1024 * 1024)
            throw new IOException("磁盘空间不足，请清理后重试。");

        report(new("备份原件", 0, before.Count));
        foreach (var (path, file) in before)
        {
            ct.ThrowIfCancellationRequested();
            _updates.Preserve(path, file);
        }

        var tentative = rows.Select(row => new WriteStep(
            row.Item.After ?? row.Item.Before!,
            row.Item.Before != null ? before[row.Item.Before].Blob : null,
            row.Entry != null ? ModpackPaths.CacheKey(row.Entry) : null)).ToList();
        var staged = new Dictionary<string, Artifact>(Paths);
        try
        {
            await StageAsync(rows, wanted, staged, report, ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            try { _updates.RecordFailure("整合包导入", tentative); }
            catch (Exception recordError) when (recordError is IOException or UnauthorizedAccessException)
            {
                _log("记录整合包导入失败失败：" + recordError.Message);
            }
            throw;
        }

        // 暂存可能耗时较长：提交前再次核对所有受影响路径，防止期间被外部修改。
        ct.ThrowIfCancellationRequested();
        foreach (var (path, file) in before)
            if (_updates.Read(path)?.Blob != file.Blob) throw new IOException("文件状态已变更，请重新解析：" + path);
        foreach (var row in additions)
        {
            var full = _updates.Resolve(row.Item.After!);
            if (File.Exists(full) || Directory.Exists(full)) throw new IOException("目标路径已被占用，请重新解析：" + row.Item.After);
        }

        var steps = new List<WriteStep>();
        foreach (var row in rows)
        {
            if (row.Item.Before != null)
            {
                var replacement = row.Item.After != null ? staged[row.Item.After].Blob : null;
                steps.Add(new WriteStep(row.Item.Before, before[row.Item.Before].Blob, replacement));
            }
            else if (row.Item.After != null)
            {
                steps.Add(new WriteStep(row.Item.After, null, staged[row.Item.After].Blob));
            }
        }
        steps = steps.OrderBy(x => x.Replacement != null).ThenBy(x => x.Path, Paths).ToList();

        var now = DateTimeOffset.Now;
        var managed = new Dictionary<string, Artifact>(Paths);
        foreach (var path in before.Keys)
        {
            foreach (var key in new[] { path, Planner.Alternate(path) })
            {
                if (baseline.Files.TryGetValue(key, out var git)) managed[key] = git;
                if (owned.Files.TryGetValue(key, out var pack)) managed[key] = pack.ToArtifact();
            }
        }
        var originMods = ModpackPlanner.ScanMods(_updates, baseline, ct);
        var origin = _updates.Inventory(ModSnapshot(baseline, originMods, now));
        var beforeSnapshot = before.ToDictionary(x => x.Key, x => (Artifact?)x.Value, Paths);
        var snapshot = new Snapshot("整合包导入前备份", now, false, baseline.Applied, beforeSnapshot, managed, origin);

        var next = new Installation
        {
            Applied = baseline.Applied, ModStateKey = baseline.ModStateKey, Notes = [.. baseline.Notes],
            Files = new(baseline.Files, Paths), Revision = baseline.Revision
        };
        var nextOwned = new ModpackState
        {
            Version = owned.Version, Files = new(owned.Files, Paths), LastManifestId = manifest.Id,
            LastName = manifest.Name, LastApplied = now
        };
        foreach (var row in rows)
        {
            if (row.Item.After != null && row.Entry != null)
            {
                var entry = row.Entry;
                var artifact = staged[row.Item.After];
                nextOwned.Files[row.Item.After] = new ModpackOwnedFile
                {
                    Path = row.Item.After, Blob = artifact.Blob, Size = artifact.Size ?? 0, Sha256 = artifact.Sha256,
                    ManifestId = manifest.Id, Platform = entry.Platform, ProjectId = entry.ProjectId,
                    FileId = entry.FileId ?? entry.VersionId, Version = entry.Version, Time = now
                };
            }
            else if (row.Item.Before != null)
            {
                nextOwned.Files.Remove(row.Item.Before);
            }
        }

        Snapshot VerifyAfter()
        {
            report(new("核验实际组合", 0, 0));
            var actual = ModpackPlanner.ScanMods(_updates, next, CancellationToken.None);
            foreach (var step in steps.Where(x => Planner.Mod(x.Path)))
                if (actual.GetValueOrDefault(step.Path)?.Blob != step.Replacement)
                    throw new IOException("写入后文件已变化 " + step.Path);
            return ModSnapshot(next, actual, DateTimeOffset.Now);
        }

        // 归属记录预写：UpdateStore 提交成功后提升；若进程在中间退出，下次读取按事务修订与文件内容核对后补全。
        _packs.PreparePendingState(nextOwned, baseline.Revision, steps.ToDictionary(x => x.Path, x => x.Replacement, Paths));
        string backup;
        try
        {
            report(new("应用", 0, steps.Count));
            backup = _updates.Commit(next, steps, (i, path) => report(new("应用", i, steps.Count, path)),
                snapshot, "整合包导入", null, VerifyAfter);
        }
        catch
        {
            _packs.DiscardPendingState();
            throw;
        }
        string? ownershipWarning = null;
        try { _packs.CommitPendingState(nextOwned); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ownershipWarning = "文件已应用，但整合包归属记录保存失败：" + ex.Message;
            _log(ownershipWarning);
        }

        var added = rows.Count(r => r.Item.Kind == Change.Add);
        var replaced = rows.Count(r => r.Item.Kind == Change.Replace);
        var removed = rows.Count(r => r.Item.Kind is Change.Disable or Change.Remove);
        report(new("已完成", rows.Length, rows.Length));
        return new ModpackApplyResult
        {
            Backup = backup, Applied = rows.Length, Added = added, Replaced = replaced, Removed = removed,
            Time = now, OwnershipWarning = ownershipWarning,
            Summary = $"已应用 {rows.Length} 项（新增 {added} · 更新/覆盖 {replaced} · 禁用/移至历史 {removed}）。"
        };
    }

    private async Task StageAsync(ModpackRow[] rows, List<ModpackFile> wanted, Dictionary<string, Artifact> staged,
        Action<Transfer> report, CancellationToken ct)
    {
        var jobs = wanted.Where(entry => !_packs.TryVerifiedCache(entry, out _)).ToList();
        long? total = jobs.All(x => x.Size != null) ? jobs.Sum(x => x.Size ?? 0) : null;
        long done = 0;
        for (var i = 0; i < jobs.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            await DownloadAsync(jobs[i], i, jobs.Count, done, total, report, ct).ConfigureAwait(false);
            done += jobs[i].Size ?? 0;
        }
        var byKey = new Dictionary<string, Artifact>(StringComparer.Ordinal);
        for (var i = 0; i < wanted.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var entry = wanted[i];
            if (!_packs.TryVerifiedCache(entry, out var cachePath))
                throw new IOException($"“{entry.Path}” 缺少通过校验的本地文件，请重新解析后再试。");
            report(new("暂存到对象库", i, wanted.Count, entry.Path));
            var sha256 = ModpackHashes.Read(cachePath, ct).Sha256;
            var oid = UpdateStore.Hash(cachePath);
            var size = new FileInfo(cachePath).Length;
            var artifact = new Artifact(oid, entry.Path, "", size, entry.ProjectId ?? entry.VersionId,
                null, null, sha256, entry.Version, null, entry.DisplayName);
            var destination = _updates.ObjectPath(oid);
            if (!UpdateStore.Verified(destination, artifact))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                var temp = destination + ".modpack";
                try
                {
                    File.Copy(cachePath, temp, true);
                    if (!UpdateStore.Verified(temp, artifact)) throw new IOException("暂存文件校验失败 " + entry.Path);
                    File.Move(temp, destination, true);
                }
                finally
                {
                    try { File.Delete(temp); } catch { /* 已移动或无需清理 */ }
                }
            }
            byKey[ModpackPaths.CacheKey(entry)] = artifact;
        }
        foreach (var row in rows)
        {
            if (row.Entry == null || row.Item.After == null) continue;
            var artifact = byKey[ModpackPaths.CacheKey(row.Entry)];
            staged[row.Item.After] = artifact with { SourcePath = row.Entry.Path };
        }
    }

    private async Task DownloadAsync(ModpackFile entry, int index, int count, long done, long? total,
        Action<Transfer> report, CancellationToken ct)
    {
        var urls = entry.Downloads.Where(x => ModpackPaths.IsAllowedDownload(x, out _)).Distinct().ToArray();
        if (urls.Length == 0) throw new IOException($"“{entry.Path}” 没有可用的下载地址，请从官方页面手动导入。");
        var tempDir = Path.Combine(_packs.Data, "cache", "tmp");
        Directory.CreateDirectory(tempDir);
        Exception? last = null;
        foreach (var url in urls)
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var temp = Path.Combine(tempDir, Guid.NewGuid().ToString("N") + ".part");
                try
                {
                    using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
                        .ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode) throw new IOException($"HTTP {(int)response.StatusCode}");
                    var length = response.Content.Headers.ContentLength;
                    if (entry.Size is long expected && length is long known && known != expected)
                        throw new IOException($"响应大小 {known} 与清单声明 {expected} 不符");
                    var limit = entry.Size ?? 4L * 1024 * 1024 * 1024;
                    var clock = Stopwatch.StartNew();
                    long lastTick = -200;
                    long bytes = 0;
                    await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                    await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                     1 << 16, useAsync: true))
                    {
                        var buffer = new byte[1 << 16];
                        int read;
                        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                        {
                            bytes += read;
                            if (bytes > limit) throw new IOException("下载内容超过清单声明的大小");
                            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                            var ms = clock.ElapsedMilliseconds;
                            if (ms - lastTick >= 150)
                            {
                                lastTick = ms;
                                report(new("下载", index, count, entry.Path, bytes, entry.Size ?? length,
                                    bytes / Math.Max(0.1, clock.Elapsed.TotalSeconds), done + bytes, total));
                            }
                        }
                        await output.FlushAsync(ct).ConfigureAwait(false);
                    }
                    report(new("校验", index, count, entry.Path, bytes, entry.Size ?? length, 0, done + bytes, total));
                    var issue = ModpackHashes.Check(entry, ModpackHashes.Read(temp, ct));
                    if (issue != null) throw new InvalidDataException(issue);
                    _packs.Admit(entry, temp, ct);
                    return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidDataException
                                               or TaskCanceledException or UnauthorizedAccessException)
                {
                    last = ex;
                    if (attempt == 0)
                    {
                        try { await Task.Delay(400, ct).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    }
                }
                finally
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { /* 忽略清理失败 */ }
                }
            }
        }
        throw new IOException($"“{entry.Path}” 下载或校验失败：{last?.Message ?? "所有来源均不可用"}。未应用任何变更，可重试或手动导入。", last);
    }

    private Snapshot ModSnapshot(Installation state, Dictionary<string, Artifact> mods, DateTimeOffset time) =>
        new("本地清单", time, true, state.Applied,
            mods.ToDictionary(x => x.Key, x => (Artifact?)x.Value, Paths),
            state.Files.Where(x => Planner.Mod(x.Key)).ToDictionary(Paths));
}
