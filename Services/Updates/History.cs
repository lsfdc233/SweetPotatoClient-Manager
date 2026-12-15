namespace SweetPotatoManager.Services.Updates;

public enum HistoryView { All, Combinations, Versions, Configurations }

public sealed record HistoryEntry(string Path, string Title, int Missing, int Remote, string? OnlyPath = null)
{
    public bool Current { get; init; }
    public bool Checked { get; init; }
    public bool CanEnable => Current && OnlyPath != null && Planner.Disabled(OnlyPath);
    public bool Enable { get; init; }
    public bool CanPreview => (!Current || CanEnable) && (OnlyPath == null || Missing == 0);
    internal int AvailabilityRank => Current ? CanEnable ? 3 : 4 : Missing > 0 ? 0 : Remote > 0 ? 1 : 2;
    public DateTimeOffset Time { get; init; }
    public Artifact? File { get; init; }
    public string? ComponentId { get; init; }
    public string? Outcome { get; init; }
    internal string? VerifiedPath { get; init; }
    public bool Complete { get; init; }
    public string Name { get; init; } = "";
    public int Count { get; init; }
    public string? StateKey { get; init; }
    public string Availability => !Checked ? "预览时核对原件" :
        Current ? Complete ? "当前组合" : CanEnable ? "当前已禁用" : "当前版本" : Missing > 0 ? $"缺少 {Missing} 个原件" :
        Remote > 0 ? $"{Remote} 项需下载" : "可离线恢复";
    public override string ToString() => Title + " · " + Availability;
}

internal sealed record StoredPoint(string Path, Snapshot Data)
{
    public string? Key { get; } = Data.IncludesMods ? UpdateStore.StateKey(Data) : null;
    public HistoryEntry Reference => new(Path,
        $"{Data.Time.LocalDateTime:yyyy-MM-dd HH:mm:ss} · {Data.Name} · {Data.Files.Count} 项", 0, 0)
        { Time = Data.Time, StateKey = Key, Complete = Data.IncludesMods, Name = Data.Name, Count = Data.Files.Count };
}

public sealed partial class UpdateEngine
{
    private List<StoredPoint> Points() => _store.Snapshots().Select(path =>
        new StoredPoint(path, UpdateStore.Load<Snapshot>(path))).OrderByDescending(x => x.Data.Time).ToList();

    public IReadOnlyList<HistoryEntry> History(string? onlyPath = null, HistoryView view = HistoryView.All, CancellationToken ct = default)
    {
        using var lease = _store.Lock();
        var context = onlyPath == null && view is HistoryView.All or HistoryView.Combinations
            ? InspectCurrent(ct, record: false) : new HistoryContext();
        return Evaluate(Points(), context, view, ct, onlyPath);
    }

    private sealed class HistoryContext
    {
        public string? Key { get; init; }
        public Dictionary<string, Artifact>? Mods { get; init; }
        public Dictionary<(string, string, string?), bool> Verified { get; } = [];
    }

    private HistoryContext InspectCurrent(CancellationToken ct, bool record)
    {
        if (_store.HasJournal) return new();
        var state = _store.Current();
        var mods = ScanMods(state, _ => { }, ct, record: false);
        var snapshot = ModSnapshot(state, mods);
        var key = record ? _store.Inventory(snapshot) : UpdateStore.StateKey(snapshot);
        return new() { Key = key, Mods = mods };
    }

    private List<HistoryEntry> Evaluate(List<StoredPoint> points, HistoryContext context,
        HistoryView view, CancellationToken ct, string? onlyPath = null)
    {
        var library = view == HistoryView.Versions;
        var single = library || onlyPath != null;
        var verified = context.Verified;
        bool Matches(string full, Artifact file)
        {
            var key = (full, file.Blob, file.Sha256);
            if (!verified.TryGetValue(key, out var ok))
                verified[key] = ok = UpdateStore.Verified(full, file);
            return ok;
        }
        bool MatchesLocal(string path, Artifact file) =>
            context.Mods != null && Planner.Mod(path) && file.Sha256 == null
                ? context.Mods.GetValueOrDefault(path)?.Blob == file.Blob : Matches(_store.Resolve(path), file);
        var present = context.Mods?.ToLookup(x => x.Value.Blob, x => x.Key);
        var first = points.Where(x => x.Key != null).GroupBy(x => x.Key!).ToDictionary(g => g.Key, g => g.Last());
        var versions = new Dictionary<string, HistoryEntry>();
        var list = new List<HistoryEntry>();
        foreach (var point in points)
        {
            var snapshot = point.Data;
            if (view == HistoryView.Configurations && snapshot.Name != "配置备份" ||
                view == HistoryView.Combinations && !snapshot.IncludesMods) continue;
            var unchanged = point.Key != null && context.Key == point.Key;
            if (!single && point.Key != null && first[point.Key] != point) continue;
            int missing = 0, remote = 0;
            foreach (var (path, item) in snapshot.Files)
            {
                ct.ThrowIfCancellationRequested();
                if (onlyPath != null && !Paths.Equals(onlyPath, path) || library && !Planner.Mod(path)) continue;
                if (item == null) continue; // Absence belongs to an undo operation, never a file version.
                var current = MatchesLocal(path, item);
                unchanged &= current;
                string? original = current ? _store.Resolve(path) :
                    Matches(_store.ObjectPath(item.Blob), item) ? _store.ObjectPath(item.Blob) : null;
                if (original == null && Planner.Mod(path))
                {
                    var local = present == null ? (MatchesLocal(Planner.Alternate(path), item) ? Planner.Alternate(path) : null) :
                        present[item.Blob].FirstOrDefault(copy => MatchesLocal(copy, item));
                    if (local != null) original = _store.Resolve(local);
                }
                var offline = original != null;
                var download = !offline && UpdateStore.IsOid(item.Commit);
                if (single)
                {
                    // Prefer an installed copy, then a verified original, then a pinned download.
                    var rank = current ? Planner.Disabled(path) ? 3 : 4 : offline ? 2 : download ? 1 : 0;
                    if (versions.TryGetValue(item.Blob, out var prior) && prior.AvailabilityRank >= rank) continue;
                    var info = ComponentDetails.FromName(path, item);
                    var label = $"{snapshot.Time.LocalDateTime:yyyy-MM-dd HH:mm:ss} · {snapshot.Name} · {info.Version} · {item.Blob[..8]}";
                    versions[item.Blob] = new(point.Path, label, offline || download ? 0 : 1, download ? 1 : 0, path)
                        { Checked = true, Current = current, File = item, VerifiedPath = original, Time = snapshot.Time, Name = snapshot.Name };
                }
                else if (download) remote++;
                else if (!offline) missing++;
            }
            if (onlyPath == null && !library)
                list.Add(point.Reference with { Checked = true, Current = unchanged, Missing = missing, Remote = remote });
        }
        return single ? versions.Values.OrderByDescending(x => x.Time).ToList() : list;
    }

    private IEnumerable<string> ConfigPaths(bool options, bool configs, bool shaders)
    {
        if (options && File.Exists(_store.Resolve("options.txt"))) yield return "options.txt";
        if (configs) foreach (var file in _store.Enumerate("config")) yield return file;
        if (shaders) foreach (var file in _store.Enumerate("shaderpacks"))
            if (file.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) yield return file;
    }

    public (int Count, long Bytes)[] BackupSizes(CancellationToken ct = default)
    {
        using var lease = _store.Lock();
        return Enumerable.Range(0, 3).Select(i =>
        {
            var count = 0;
            long bytes = 0;
            foreach (var path in ConfigPaths(i == 0, i == 1, i == 2))
            {
                ct.ThrowIfCancellationRequested();
                bytes += new FileInfo(_store.Resolve(path)).Length;
                count++;
            }
            return (count, bytes);
        }).ToArray();
    }

    public int Backup(bool options, bool configs, bool shaders, Action<Transfer> report, CancellationToken ct) =>
        CreateBackup(options, configs, shaders, report, ct).Count;

    public (string Path, int Count) CreateBackup(bool options, bool configs, bool shaders, Action<Transfer> report, CancellationToken ct)
    {
        using var lease = _store.Lock();
        _store.Recover();
        var state = _store.Current();
        var paths = ConfigPaths(options, configs, shaders).ToHashSet(Paths);
        var files = new Dictionary<string, Artifact?>(Paths);
        report(new("备份配置", 0, paths.Count));
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            if (_store.Read(path) is not { } file) continue;
            _store.Preserve(path, file);
            files.Add(path, file);
            if (files.Count == 1 || files.Count % 10 == 0 || files.Count == paths.Count)
                report(new("备份配置", files.Count, paths.Count, path));
        }
        if (files.Count == 0) throw new IOException("选定范围内没有可备份的配置文件");
        ct.ThrowIfCancellationRequested();
        report(new("保存备份", files.Count, files.Count));
        var saved = _store.Record(new("配置备份", DateTimeOffset.Now, false, state.Applied, files,
            state.Files.Where(x => files.ContainsKey(x.Key)).ToDictionary(Paths)));
        return (saved, files.Count);
    }

    public UpdatePlan PreviewHistory(HistoryEntry entry, Action<Transfer> report, CancellationToken ct)
    {
        using var lease = _store.Lock();
        _store.Recover();
        if (!Paths.Equals(Path.GetFullPath(entry.Path), _store.Resolve(
                ".sweetpotato/updates/history/" + Path.GetFileName(entry.Path), true)))
            throw new InvalidOperationException("恢复点不属于当前实例，请重新选择");
        var snapshot = UpdateStore.Load<Snapshot>(entry.Path);
        if (entry.StateKey != null && (!snapshot.IncludesMods || UpdateStore.StateKey(snapshot) != entry.StateKey))
            throw new InvalidDataException("恢复点已变更，请刷新历史记录");
        var state = _store.Current();
        var files = snapshot.Files.Where(x => entry.OnlyPath == null || Paths.Equals(entry.OnlyPath, x.Key)).ToDictionary(Paths);
        if (entry.OnlyPath != null && (files.Count == 0 || entry.File != null && files.Values.Single()?.Blob != entry.File.Blob))
            throw new InvalidDataException("备份中没有此版本，请刷新历史记录");
        var plan = new UpdatePlan(_store.Root, state, entry.OnlyPath == null ? snapshot.Applied : state.Applied,
            snapshot.IncludesMods || files.Keys.Any(Planner.Mod) ? PlanMode.History : PlanMode.Config) { SnapshotEntry = entry };
        if (plan.Mode == PlanMode.History && entry.OnlyPath == null)
            plan.RequestedState = snapshot.IncludesMods ? snapshot : snapshot.Origin == null ? null :
                Points().FirstOrDefault(x => x.Key == snapshot.Origin)?.Data;
        var inventory = plan.Mode == PlanMode.History ? ScanMods(state, report, ct) : new(Paths);
        if (snapshot.IncludesMods && entry.OnlyPath == null)
            foreach (var path in inventory.Keys) files.TryAdd(path, null);

        if (entry.Enable)
        {
            if (!entry.CanEnable || entry.OnlyPath is not { } disabled ||
                (inventory.GetValueOrDefault(disabled)?.Blob != entry.File?.Blob &&
                 inventory.GetValueOrDefault(Planner.EnabledPath(disabled))?.Blob != entry.File?.Blob) ||
                (inventory.ContainsKey(disabled) && inventory.ContainsKey(Planner.EnabledPath(disabled))))
                throw new IOException("文件已变更或启用位置已被占用，请重新检查");
            files = new(Paths) { [Planner.EnabledPath(disabled)] = files[disabled] };
        }
        plan.Inventory = inventory;
        var available = inventory.ToLookup(x => x.Value.Blob, x => x.Key);
        var paired = new HashSet<string>(Paths);
        foreach (var (path, desired) in files.OrderByDescending(x => x.Value != null))
        {
            ct.ThrowIfCancellationRequested();
            if (paired.Contains(path)) continue;
            var sourcePath = path;
            // Reuse the verified inventory for this preview. ApplyAsync rechecks all selected paths.
            var actual = Planner.Mod(path) ? inventory.GetValueOrDefault(path) : _store.Read(path);
            if (desired != null && actual == null && Planner.Mod(path) &&
                inventory.TryGetValue(Planner.Alternate(path), out var alt) &&
                alt.Blob == desired.Blob &&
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
                if (available[desired.Blob].FirstOrDefault(p => UpdateStore.Verified(_store.Resolve(p), desired)) is { } existing)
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
                    Planner.Mod(path) && !Planner.Disabled(path) ? Change.Disable : Change.Remove : Change.Restore,
                Before = actual == null ? null : sourcePath, OldKey = oldKey,
                After = desired == null ? null : path, Desired = desired, Managed = managed, Local = actual,
                Review = extra, Selected = !unavailable && !extra,
                Reason = unavailable ? "原文件已删除，且没有缓存或远程来源" :
                    extra && Planner.Disabled(path) ? "组合之外的已禁用 Mod，勾选后移入历史" :
                    extra ? "组合之外的 Mod，勾选后禁用" :
                    desired == null ? "移入历史以恢复原状" : "将先备份当前版本"
            });
        }
        plan.Note = (entry.Enable ? "重新启用 · " : "") + entry.Title + (entry.OnlyPath == null ? "" : " · 仅此文件 " + entry.OnlyPath);
        ComponentDetails.Load(plan, _store, ct);
        if (plan.Mode == PlanMode.History) FindRestoreOverlaps(plan, entry.ComponentId, ct);
        if (snapshot.IncludesMods && entry.OnlyPath == null)
            plan.Note += " · 仅在文件组合完全一致时切换至目标。保留额外 Mod 或部分恢复将按实际结果记录。";
        return plan;
    }

    // Match verified content or an explicit Mod ID. Keep all files independently selectable.
    private void FindRestoreOverlaps(UpdatePlan plan, string? componentId, CancellationToken ct)
    {
        var targets = plan.Items.Where(x => x.Kind == Change.Restore && Planner.Mod(x.Name) &&
            !Planner.Disabled(x.Name)).ToList();
        if (targets.Count == 0) return;
        var byBlob = targets.ToLookup(x => x.Desired!.Blob);
        var byId = targets.ToLookup(x => x.Desired!.Id ?? componentId ?? x.Info.Id ?? "", Paths);
        var needIds = byId.Any(x => !string.IsNullOrWhiteSpace(x.Key));
        foreach (var (path, local) in plan.Inventory)
        {
            ct.ThrowIfCancellationRequested();
            if (Planner.Disabled(path)) continue;
            var id = needIds ? local.Id ?? ComponentDetails.ReadJar(_store.Resolve(path), new("", ""), readIcon: false).Id : null;
            var matches = byBlob[local.Blob];
            if (!string.IsNullOrWhiteSpace(id)) matches = matches.Union(byId[id]);
            foreach (var target in matches)
                if (!Paths.Equals(path, target.Before)) target.ExistingCopies.Add(path);
        }
    }
}
