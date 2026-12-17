using System.Diagnostics;

namespace SweetPotatoManager.Services.Updates;

public sealed partial class UpdateEngine(string root, IUpdateSource source)
{
    private readonly UpdateStore _store = new(root);
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

    public async Task<UpdatePlan> CheckAsync(bool repair, Action<Transfer> report, CancellationToken ct)
    {
        using var lease = _store.Lock();
        _store.Recover();
        var state = _store.Current();
        report(new("获取发布清单", 0, 0));
        var target = await source.LatestAsync(ct);
        if (!UpdateStore.IsOid(target)) throw new IOException("上游提交编号无效");
        var remote = await source.TreeAsync(target, ct);
        if (remote.Count == 0 || (!remote.Keys.Any(Planner.Mod) && state.Files.Keys.Any(Planner.Mod)))
            throw new InvalidDataException("上游清单缺少 Mod，已停止检查");
        if (state.Files.Count == 0 && UpdateStore.IsOid(state.Applied))
        {
            // Old installs may have only version.txt. Do not persist a guessed baseline during preview.
            var old = state.Applied == target ? remote : await source.TreeAsync(state.Applied, ct);
            state.Files = new(old, Paths);
        }
        var plan = Compare(state, target, remote, repair, report, ct);
        plan.Note = repair ? "全量校验已完成。仅替换勾选的差异，保留个人文件。" :
            "已扫描 Mod 及上游变更的配套文件。未声明的依赖需自行确认。";
        if (!plan.NewRelease && state.Notes.Count > 0)
            GitNote.Assign(plan, state.Notes);
        else if (source is IReleaseNotes notes)
        {
            report(new("读取 Git 提交说明", 0, 0));
            try { GitNote.Assign(plan, await notes.NotesAsync(state.Applied, target, ct)); }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or
                System.Net.Http.HttpRequestException or OperationCanceledException or System.Text.Json.JsonException
                or KeyNotFoundException or InvalidOperationException)
            {
                plan.Note += " 提交说明暂不可用。";
                AppEnvironment.Log("读取 Git 提交说明失败 " + ex.Message);
            }
        }
        ComponentDetails.Load(plan, _store, ct);
        return plan;
    }

    private UpdatePlan Compare(Installation state, string target, Dictionary<string, Artifact> remote, bool repair,
        Action<Transfer> report, CancellationToken ct)
    {
        var mods = ScanMods(state, report, ct);
        Artifact? Read(string path)
        {
            ct.ThrowIfCancellationRequested();
            return Planner.Mod(path) ? mods.GetValueOrDefault(path) : _store.Read(path);
        }
        report(new("比对本地与上游", 0, 0));
        return Planner.Build(_store.Root, state, target, remote, mods, Read,
            repair ? new(Paths) : _store.Preferences(), repair);
    }

    // Continue the same publication offline. Only an explicit check changes the target.
    public UpdatePlan Refresh(UpdatePlan prior, Action<Transfer> report, CancellationToken ct)
    {
        if (!Paths.Equals(prior.Root, _store.Root)) throw new InvalidOperationException("实例已变更，请重新检查");
        UpdatePlan plan;
        if (prior.SnapshotEntry != null) plan = PreviewHistory(prior.SnapshotEntry, report, ct);
        else
        {
            using var lease = _store.Lock();
            _store.Recover();
            var files = prior.ReleaseFiles ?? throw new InvalidOperationException("缺少发布清单，请重新检查");
            plan = Compare(_store.Current(), prior.Target, files, prior.Mode == PlanMode.Repair, report, ct);
            plan.Note = prior.Note;
            GitNote.Assign(plan, prior.Notes);
            ComponentDetails.Load(plan, _store, ct);
        }
        plan.CarryChoices(prior);
        return plan;
    }

    private Dictionary<string, Artifact> ScanMods(Installation state, Action<Transfer> report, CancellationToken ct, bool record = true)
    {
        var mods = new Dictionary<string, Artifact>(Paths);
        var paths = _store.Enumerate("mods").Where(Planner.Mod).ToArray();
        var i = 0;
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            var file = _store.Read(path) ?? throw new IOException("扫描期间文件消失 " + path);
            var managed = state.Files.GetValueOrDefault(path) ?? state.Files.GetValueOrDefault(Planner.Alternate(path));
            mods.Add(path, managed?.Blob == file.Blob ? managed with { Size = file.Size } : file);
            if (++i % 10 == 0 || i == paths.Length) report(new("扫描 Mod", i, paths.Length, path));
        }
        if (record) _store.Inventory(ModSnapshot(state, mods));
        return mods;
    }

    private static Snapshot ModSnapshot(Installation state, Dictionary<string, Artifact> mods) =>
        new("本地清单", DateTimeOffset.Now, true, state.Applied,
            mods.ToDictionary(x => x.Key, x => (Artifact?)x.Value, Paths),
            state.Files.Where(x => Planner.Mod(x.Key)).ToDictionary(Paths));

    public void SaveRules(UpdatePlan plan)
    {
        using var lease = _store.Lock();
        if (plan.Mode != PlanMode.Update || !Paths.Equals(plan.Root, _store.Root))
            throw new InvalidOperationException("请重新检查更新");
        _store.Remember(plan);
    }

    public Dictionary<string, string> Rules()
    {
        using var lease = _store.Lock();
        return _store.Preferences();
    }

    public void SetRule(string key, string value)
    {
        using var lease = _store.Lock();
        var rules = _store.Preferences();
        if (value == "") rules.Remove(key);
        else rules[key] = value;
        _store.SavePreferences(rules);
    }

    public async Task<HistoryEntry> ApplyAsync(UpdatePlan plan, Action<Transfer> report, CancellationToken ct)
    {
        using var lease = _store.Lock();
        _store.Recover();
        var current = _store.Current();
        if (!Paths.Equals(_store.Root, plan.Root) || current.Revision != plan.Baseline.Revision ||
            current.Applied != plan.Baseline.Applied)
            throw new InvalidOperationException("实例或本地状态已变更，请重新检查。");
        if (plan.ValidateSelection() is { } issue) throw new InvalidOperationException(issue);
        var rows = plan.Selected.ToArray();
        var steps = new List<WriteStep>();
        var next = new Installation
        {
            Applied = plan.IsRelease ? plan.Target : current.Applied,
            ModStateKey = current.ModStateKey,
            Notes = plan.IsRelease ? plan.Notes : current.Notes,
            Files = new(plan.Baseline.Files, Paths)
        };
        foreach (var (key, file) in plan.Matched) next.Files[key] = file;
        var before = new Dictionary<string, Artifact?>(Paths);
        var after = new Dictionary<string, Artifact?>(Paths);
        // Keep the two choices independent. A selected disable + add at the same path
        // becomes one atomic write, with exactly one original for rollback.
        foreach (var row in rows)
        {
            if (row.Before != null)
            {
                before.Add(row.Before, row.Local);
                after.Add(row.Before, null);
            }
            if (row.OldKey != null) next.Files.Remove(row.OldKey);
        }
        foreach (var row in rows)
        {
            if (row.After == null) continue;
            before.TryAdd(row.After, null);
            after[row.After] = row.Desired;
            if (row.Managed != null)
            {
                next.Files[row.After] = row.Managed;
                if (Planner.Mod(row.After) && !plan.Inventory.ContainsKey(Planner.Alternate(row.After)))
                    next.Files.Remove(Planner.Alternate(row.After));
            }
        }
        foreach (var (path, file) in after.OrderBy(x => x.Value != null))
            steps.Add(new(path, before[path]?.Blob, file?.Blob));

        void ValidateLocal()
        {
            foreach (var (path, file) in before)
            {
                ct.ThrowIfCancellationRequested();
                if (_store.Read(path)?.Blob != file?.Blob)
                    throw new IOException("文件状态已变更，请重新检查 " + path);
            }
        }
        ValidateLocal();
        var required = before.Values.Concat(rows.Select(x => x.Desired)).OfType<Artifact>()
            .DistinctBy(x => x.Blob).Where(x => !File.Exists(_store.ObjectPath(x.Blob))).Sum(x => x.Size ?? 0)
            + rows.Sum(x => x.Desired?.Size ?? 0);
        if (new DriveInfo(Path.GetPathRoot(_store.Root)!).AvailableFreeSpace < required)
            throw new IOException("磁盘空间不足，请先清理后重试。");
        report(new("备份原件", 0, before.Count));
        foreach (var (path, file) in before)
        {
            ct.ThrowIfCancellationRequested();
            if (file != null) _store.Preserve(path, file);
        }
        var action = plan.Mode switch
        {
            PlanMode.Update => "更新", PlanMode.Repair => "完整性修复", PlanMode.Config => "配置恢复", _ => "回退"
        };
        try { await StageAsync(rows, report, ct); }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            _store.RecordFailure(action, steps);
            throw;
        }
        ValidateLocal();
        ct.ThrowIfCancellationRequested();

        // Cancellation ends at the commit boundary. A failed write rolls back the entire selection.
        var managed = plan.Baseline.Files.Where(x => before.ContainsKey(x.Key) ||
            (Planner.Mod(x.Key) && before.ContainsKey(Planner.Alternate(x.Key)))).ToDictionary(Paths);
        var trackMods = plan.Mode != PlanMode.Config;
        string? origin = null;
        if (trackMods)
        {
            var original = ScanMods(plan.Baseline, report, ct, record: false);
            origin = _store.Inventory(ModSnapshot(plan.Baseline, original));
        }
        var snapshot = new Snapshot("应用前备份", DateTimeOffset.Now, false, plan.Baseline.Applied, before, managed, origin);
        var requested = plan.RequestedState == null ? null : UpdateStore.StateKey(plan.RequestedState);
        ct.ThrowIfCancellationRequested();
        report(new("应用", 0, steps.Count));
        var backup = _store.Commit(next, steps, (i, path) => report(new("应用", i, steps.Count, path)), snapshot, action,
            requested, trackMods ? () => VerifyResult(next, plan.RequestedState, steps, report) : null);
        report(new("已完成", rows.Length, rows.Length));
        return new(backup, $"{snapshot.Time.LocalDateTime:yyyy-MM-dd HH:mm:ss} · 应用前备份 · {before.Count} 项", 0, 0)
        {
            Outcome = requested == null ? null : next.ModStateKey == requested ? "已切换至历史组合" : "已部分恢复"
        };
    }

    private Snapshot VerifyResult(Installation next, Snapshot? requested, List<WriteStep> steps, Action<Transfer> report)
    {
        report(new("核验实际组合", 0, 0));
        var actual = ScanMods(next, _ => { }, CancellationToken.None, record: false);
        foreach (var step in steps.Where(x => Planner.Mod(x.Path)))
            if (actual.GetValueOrDefault(step.Path)?.Blob != step.Replacement)
                throw new IOException("写入后文件已变化 " + step.Path);

        // A partial restore, extra personal file or change during apply must not adopt the
        // requested release or replace the ownership of unrelated files.
        if (requested != null && actual.Count == requested.Files.Count &&
            requested.Files.All(x => x.Value != null && actual.GetValueOrDefault(x.Key)?.Blob == x.Value.Blob))
        {
            if (next.Applied != requested.Applied) next.Notes = [];
            next.Applied = requested.Applied;
            foreach (var key in next.Files.Keys.Where(Planner.Mod).ToArray()) next.Files.Remove(key);
            foreach (var (path, artifact) in requested.Managed.Where(x => Planner.Mod(x.Key))) next.Files[path] = artifact;
            return requested with { Time = DateTimeOffset.Now };
        }
        return ModSnapshot(next, actual);
    }

    private async Task StageAsync(UpdateItem[] rows, Action<Transfer> report, CancellationToken ct)
    {
        var jobs = rows.Where(x => x.Desired != null).Select(x => x.Desired!).DistinctBy(x => x.Blob)
            .Where(x => !UpdateStore.Verified(_store.ObjectPath(x.Blob), x)).ToArray();
        var total = jobs.All(x => x.Size != null) ? jobs.Sum(x => x.Size) : null;
        long done = 0;
        for (var i = 0; i < jobs.Length; i++)
        {
            var file = jobs[i];
            var output = _store.ObjectPath(file.Blob);
            var temp = output + ".partial";
            for (var attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var clock = Stopwatch.StartNew();
                long last = -200;
                void Tick(long bytes, long? length)
                {
                    if (clock.ElapsedMilliseconds - last < 120 && bytes != length) return;
                    last = clock.ElapsedMilliseconds;
                    report(new("下载", i, jobs.Length, file.SourcePath, bytes, length,
                        bytes / Math.Max(.1, clock.Elapsed.TotalSeconds), done + bytes, total));
                }
                try
                {
                    Tick(0, file.Size);
                    await source.DownloadAsync(file, temp, attempt, Tick, ct);
                    report(new("校验", i, jobs.Length, file.SourcePath));
                    if (!UpdateStore.Verified(temp, file)) throw new InvalidDataException("文件哈希与发布清单不符");
                    File.Move(temp, output, true);
                    done += new FileInfo(output).Length;
                    report(new("已暂存", i + 1, jobs.Length, file.SourcePath));
                    break;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                    ex is IOException or System.Net.Http.HttpRequestException or InvalidDataException or OperationCanceledException)
                {
                    var message = ex is OperationCanceledException ? "下载超时" : ex.Message;
                    if (attempt >= 2) throw new IOException($"{file.SourcePath} 下载失败，可重试。{message}", ex);
                    report(new("正在重试", i, jobs.Length, file.SourcePath));
                    await Task.Delay(400 * (attempt + 1), ct);
                }
                finally { File.Delete(temp); }
            }
        }
    }
}
