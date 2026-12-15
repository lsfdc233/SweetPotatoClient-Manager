namespace SweetPotatoManager.Services.Updates;

public sealed record HistoryEntry(string Path, string Title, int Missing, int Remote, string? OnlyPath = null)
{
    public override string ToString() => Title + (Missing > 0 ? $" · 缺少 {Missing} 个原件" :
        Remote > 0 ? $" · {Remote} 项可能需要下载" : " · 可本地恢复");
}

public sealed partial class UpdateEngine
{
    public IReadOnlyList<HistoryEntry> History(string? onlyPath = null)
    {
        using var lease = _store.Lock();
        _store.Recover();
        var list = new List<HistoryEntry>();
        foreach (var file in _store.Snapshots())
        {
            var snapshot = UpdateStore.Load<Snapshot>(file);
            if (onlyPath != null && !snapshot.Files.Keys.Contains(onlyPath, Paths)) continue;
            int missing = 0, remote = 0;
            foreach (var (path, item) in snapshot.Files)
            {
                if (onlyPath != null && !Paths.Equals(onlyPath, path)) continue;
                if (item == null || File.Exists(_store.ObjectPath(item.Blob)) || File.Exists(_store.Resolve(path))) continue;
                if (UpdateStore.IsOid(item.Commit)) remote++;
                else missing++;
            }
            var label = onlyPath == null ? $"{snapshot.Files.Count} 项" :
                snapshot.Files.First(x => Paths.Equals(x.Key, onlyPath)).Value is { } saved
                    ? $"{ComponentDetails.FromName(onlyPath, saved).Version} · {saved.Blob[..8]}" : "未安装";
            list.Add(new(file, $"{snapshot.Time.LocalDateTime:yyyy-MM-dd HH:mm:ss} · {snapshot.Name} · {label}",
                missing, remote, onlyPath));
        }
        return list;
    }

    private IEnumerable<string> ConfigPaths(bool options, bool configs, bool shaders)
    {
        if (options && File.Exists(_store.Resolve("options.txt"))) yield return "options.txt";
        if (configs) foreach (var file in _store.Enumerate("config")) yield return file;
        if (shaders) foreach (var file in _store.Enumerate("shaderpacks"))
            if (file.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) yield return file;
    }

    public (int Count, long Bytes)[] BackupSizes()
    {
        using var lease = _store.Lock();
        return Enumerable.Range(0, 3).Select(i =>
        {
            var files = ConfigPaths(i == 0, i == 1, i == 2).ToArray();
            return (files.Length, files.Sum(path => new FileInfo(_store.Resolve(path)).Length));
        }).ToArray();
    }

    public int Backup(bool options, bool configs, bool shaders, Action<Transfer> report, CancellationToken ct)
    {
        using var lease = _store.Lock();
        _store.Recover();
        var state = _store.Current();
        var paths = ConfigPaths(options, configs, shaders).ToHashSet(Paths);
        var files = new Dictionary<string, Artifact?>(Paths);
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            if (_store.Read(path) is not { } file) continue;
            _store.Preserve(path, file);
            files.Add(path, file);
            if (files.Count % 20 == 0) report(new("备份配置", files.Count, paths.Count, path));
        }
        if (files.Count == 0) throw new IOException("选定范围内没有可备份的配置文件");
        _store.Record(new("配置备份", DateTimeOffset.Now, false, state.Applied, files,
            state.Files.Where(x => files.ContainsKey(x.Key)).ToDictionary(Paths)));
        return files.Count;
    }

    public UpdatePlan PreviewHistory(HistoryEntry entry, Action<Transfer> report, CancellationToken ct)
    {
        using var lease = _store.Lock();
        _store.Recover();
        var snapshot = UpdateStore.Load<Snapshot>(entry.Path);
        var state = _store.Current();
        var files = snapshot.Files.Where(x => entry.OnlyPath == null || Paths.Equals(entry.OnlyPath, x.Key)).ToDictionary(Paths);
        if (entry.OnlyPath != null && files.Count == 0) throw new InvalidDataException("备份中没有此文件");
        var plan = new UpdatePlan(_store.Root, state, entry.OnlyPath == null ? snapshot.Applied : state.Applied,
            snapshot.IncludesMods || files.Keys.Any(Planner.Mod) ? PlanMode.History : PlanMode.Config) { SnapshotEntry = entry };
        var inventory = plan.Mode == PlanMode.History ? ScanMods(state, report, ct) : new(Paths);
        if (snapshot.IncludesMods && entry.OnlyPath == null)
            foreach (var path in inventory.Keys) files.TryAdd(path, null);

        plan.Inventory = inventory;
        var available = inventory.ToLookup(x => x.Value.Blob, x => x.Key);
        var paired = new HashSet<string>(Paths);
        foreach (var (path, desired) in files.OrderByDescending(x => x.Value != null))
        {
            ct.ThrowIfCancellationRequested();
            if (paired.Contains(path)) continue;
            var sourcePath = path;
            var actual = _store.Read(path);
            if (desired != null && actual == null && Planner.Mod(path) &&
                inventory.TryGetValue(Planner.Alternate(path), out var alt) &&
                (entry.OnlyPath == null || alt.Blob == desired.Blob) &&
                files.GetValueOrDefault(Planner.Alternate(path)) == null)
            {
                sourcePath = Planner.Alternate(path);
                paired.Add(sourcePath);
                actual = alt;
            }
            if (actual?.Blob == desired?.Blob && Paths.Equals(sourcePath, path)) continue;
            var unavailable = false;
            if (desired != null && !UpdateStore.Verified(_store.ObjectPath(desired.Blob), desired))
            {
                if (available[desired.Blob].FirstOrDefault() is { } existing)
                    _store.Preserve(existing, desired);
                else unavailable = !UpdateStore.IsOid(desired.Commit);
            }
            var managed = snapshot.Managed.GetValueOrDefault(path);
            if (managed == null && Planner.Mod(path) && desired != null)
                managed = snapshot.Managed.GetValueOrDefault(Planner.Alternate(path));
            var oldKey = state.Files.ContainsKey(sourcePath) ? sourcePath :
                Planner.Mod(path) && !inventory.ContainsKey(Planner.Alternate(sourcePath)) &&
                state.Files.ContainsKey(Planner.Alternate(sourcePath)) ? Planner.Alternate(sourcePath) : null;
            var extra = snapshot.IncludesMods && desired == null;
            plan.Items.Add(new()
            {
                Kind = unavailable ? Change.Unavailable : desired == null ?
                    Planner.Mod(path) ? Change.Disable : Change.Remove : Change.Restore,
                Before = actual == null ? null : sourcePath, OldKey = oldKey,
                After = desired == null ? null : path, Desired = desired, Managed = managed, Local = actual,
                Review = extra, Selected = !unavailable && !extra,
                Reason = unavailable ? "原文件已删除，且没有缓存或远程来源" : extra ? "快照以外的 Mod，勾选后禁用" :
                    desired == null ? "移入历史以恢复原状" : "将先备份当前版本"
            });
        }
        plan.Note = entry.Title + (entry.OnlyPath == null ? "" : " · 仅此文件 " + entry.OnlyPath);
        ComponentDetails.Load(plan, _store, ct);
        return plan;
    }
}
