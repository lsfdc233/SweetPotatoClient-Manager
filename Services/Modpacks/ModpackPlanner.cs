using SweetPotatoManager.Services.Updates;

namespace SweetPotatoManager.Services.Modpacks;

/// <summary>
/// 把统一清单与本地文件比较，生成复用 UpdatePlan / UpdateItem 的差异预览。
/// 新增、更新、覆盖、禁用、移至历史都各自成行，互不强制联动；
/// 玩家自装或修改过的 Mod 默认不勾选，受管且未修改的旧文件默认勾选退出。
/// </summary>
public static class ModpackPlanner
{
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

    public static ModpackPlan Build(ModpackStore packs, UpdateStore updates, ModpackManifest manifest, ModpackState owned,
        Action<Transfer> report, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var baseline = updates.Current();
        var plan = new UpdatePlan(updates.Root, baseline, "modpack:" + manifest.Id, PlanMode.Update)
        {
            Note = $"整合包清单：{manifest.Name} {manifest.Version}".Trim()
        };
        var result = new ModpackPlan { Manifest = manifest, Plan = plan, BaselineRevision = baseline.Revision };
        var mods = ScanMods(updates, baseline, ct);
        plan.Inventory = mods;
        var targets = new Dictionary<string, ModpackFile>(Paths);
        foreach (var entry in manifest.Files) targets[entry.Path] = entry;

        bool GitMatch(string path, Artifact local) =>
            baseline.Files.TryGetValue(path, out var artifact) && artifact.Blob == local.Blob;
        bool OwnedMatch(string path, Artifact local) =>
            owned.Files.TryGetValue(path, out var artifact) && artifact.Blob == local.Blob;
        bool ManagedMatch(string path, Artifact local) =>
            GitMatch(path, local) || OwnedMatch(path, local) ||
            GitMatch(Planner.Alternate(path), local) || OwnedMatch(Planner.Alternate(path), local);
        bool Recorded(string path) =>
            baseline.Files.ContainsKey(path) || owned.Files.ContainsKey(path) ||
            baseline.Files.ContainsKey(Planner.Alternate(path)) || owned.Files.ContainsKey(Planner.Alternate(path));

        report(new("比对本地文件", 0, 0));

        // 1. 目标清单：与本地内容一致 → 复用；缺失 → 新增；内容不同 → 更新或覆盖。
        var ordered = manifest.Files.OrderBy(x => x.Path, Paths).ToArray();
        for (var index = 0; index < ordered.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            var entry = ordered[index];
            report(new("比对本地文件", index + 1, ordered.Length, entry.Path));
            string fullPath;
            Artifact? local;
            try
            {
                fullPath = updates.Resolve(entry.Path);
                if (Directory.Exists(fullPath))
                {
                    result.Issues.Add($"{entry.Path}：目标路径是一个目录，已跳过");
                    continue;
                }
                local = updates.Read(entry.Path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.Issues.Add($"{entry.Path}：{ex.Message}");
                continue;
            }

            var cacheWasPresent = packs.TryVerifiedCache(entry, out _);
            var cached = cacheWasPresent;
            if (!cached) cached = TryReuseLocal(packs, updates, entry, mods, ct);
            var desired = VirtualArtifact(entry, manifest);

            var identical = false;
            if (local != null && (entry.Size == null || entry.Size == local.Size))
            {
                var digest = ModpackHashes.Read(fullPath, ct);
                identical = ModpackHashes.Check(entry, digest) == null;
            }
            if (identical)
            {
                if (!cached)
                {
                    try { packs.Admit(entry, fullPath, ct); cached = true; }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        AppEnvironment.Log($"复用本地一致文件到缓存失败（{entry.Path}）：{ex.Message}");
                    }
                }
                plan.Matched[entry.Path] = desired;
                result.Matched.Add(new(entry.Path, entry, !cacheWasPresent && cached));
                continue;
            }

            if (local == null)
            {
                // 新增：必选默认导入；env.client=optional / CurseForge required=false 默认不导入。
                var optional = entry.Optional;
                var item = new UpdateItem
                {
                    Kind = Change.Add, After = entry.Path, Desired = desired, Cached = cached,
                    Selected = !optional, Review = optional,
                    Reason = optional ? "可选文件，默认不导入；勾选后导入" :
                        entry.FromArchive ? "覆盖层新增文件，本地没有" : "清单新增文件，本地没有"
                };
                AddRow(result, item, entry, "新增", optional, false, cached);
                continue;
            }

            var managed = ManagedMatch(entry.Path, local);
            var options = Paths.Equals(entry.Path, "options.txt");
            var conflict = !managed || options;
            var reason = conflict
                ? options ? "本地已有 options.txt（玩家选项），默认保留；勾选后备份并覆盖" :
                    managed ? "本地文件与清单不同，默认保留；勾选后备份并覆盖" :
                    Recorded(entry.Path) ? "本地内容已修改，默认保留；勾选后备份并覆盖" :
                    entry.FromArchive ? "导入覆盖文件与本地配置冲突，默认保留；勾选后备份并覆盖" :
                    "本地已有内容不同的玩家文件，默认保留；勾选后备份并覆盖"
                : "受管文件内容有更新，勾选后备份并替换";
            var replace = new UpdateItem
            {
                Kind = Change.Replace, Before = entry.Path, After = entry.Path, Local = local, Desired = desired,
                Cached = cached, Selected = !conflict, Review = conflict, Personal = conflict, Reason = reason
            };
            AddRow(result, replace, entry, conflict ? "覆盖" : "更新", entry.Optional, conflict, cached);
        }

        // 2. 本地启用的旧 Mod：清单里没有。受管且未改 → 默认禁用；个人/修改过 → 默认保留。
        foreach (var (path, local) in mods.Where(x => !Planner.Disabled(x.Key) && !targets.ContainsKey(x.Key))
                     .OrderBy(x => x.Key, Paths))
        {
            ct.ThrowIfCancellationRequested();
            if (ModpackPaths.IsProtected(path)) continue;
            var managed = ManagedMatch(path, local);
            var recorded = Recorded(path);
            var item = new UpdateItem
            {
                Kind = Change.Disable, Before = path, OldKey = path, Local = local, Selected = managed,
                Review = !managed, Personal = !recorded,
                Reason = managed ? "旧受管 Mod 已不在新清单，禁用后原件保留在历史" :
                    recorded ? "本地内容已修改，默认保留；勾选后禁用" : "玩家自装 Mod，默认保留；勾选后禁用"
            };
            AddRow(result, item, null, "禁用", false, !managed, false);
        }

        // 3. 其他受管文件：清单里没有。未修改 → 默认移至历史；修改过 → 默认保留。个人文件不列出。
        var oldPaths = new HashSet<string>(baseline.Files.Keys, Paths);
        oldPaths.UnionWith(owned.Files.Keys);
        foreach (var path in oldPaths.OrderBy(x => x, Paths))
        {
            ct.ThrowIfCancellationRequested();
            if (targets.ContainsKey(path) || Planner.Mod(path) || ModpackPaths.IsProtected(path)) continue;
            if (Paths.Equals(path, "options.txt") || Planner.Disabled(path)) continue;
            Artifact? local;
            try { local = updates.Read(path); }
            catch (Exception ex) when (ex is not OperationCanceledException) { continue; }
            if (local == null) continue;
            var managed = ManagedMatch(path, local);
            var item = new UpdateItem
            {
                Kind = Change.Remove, Before = path, OldKey = baseline.Files.ContainsKey(path) ? path : null,
                Local = local, Selected = managed, Review = !managed, Personal = !managed,
                Reason = managed ? "旧受管文件已不在新清单，移至历史" : "本地内容已修改，默认保留；勾选后移至历史"
            };
            AddRow(result, item, null, "移至历史", false, !managed, false);
        }

        plan.Note = $"整合包 {manifest.Name} {manifest.Version}".Trim() +
            $" · 一致 {result.Matched.Count} 项，待处理 {plan.Items.Count} 项；新增、禁用均可分别选择，未勾选的玩家文件保持不变。";
        return result;
    }

    private static void AddRow(ModpackPlan result, UpdateItem item, ModpackFile? entry, string actionLabel,
        bool optional, bool conflict, bool cached)
    {
        result.Rows.Add(new ModpackRow
        {
            Item = item,
            Entry = entry,
            ActionLabel = actionLabel,
            Optional = optional,
            Conflict = conflict,
            Cached = cached,
            SourceLabel = entry == null ? "本地文件" : SourceLabel(entry),
            VersionLabel = entry == null ? "" : entry.Version ?? (entry.FromArchive ? "包内覆盖文件" : ""),
            HashLabel = entry == null ? "" : ModpackPaths.HashText(entry) +
                (entry.Size is long size ? " · " + ModpackPaths.SizeText(size) : ""),
            OfficialUrl = entry?.SourcePage
        });
        result.Plan.Items.Add(item);
    }

    private static Artifact VirtualArtifact(ModpackFile entry, ModpackManifest manifest) =>
        new(ModpackPaths.CacheKey(entry), entry.Path, manifest.SourceRevision, entry.Size,
            entry.ProjectId ?? entry.VersionId, null, null, entry.Sha256, entry.Version, null, entry.DisplayName);

    private static string SourceLabel(ModpackFile entry)
    {
        if (entry.Platform == "modrinth")
            return "Modrinth" +
                   (string.IsNullOrEmpty(entry.ProjectId) ? "" : " · " + entry.ProjectId) +
                   (string.IsNullOrEmpty(entry.VersionId) ? "" : " · 版本 " + entry.VersionId);
        if (entry.Platform == "curseforge")
            return $"CurseForge · 项目 {entry.ProjectId} · 文件 {entry.FileId}";
        return entry.Origin == "client-overrides" ? "整合包 client-overrides" :
            entry.Origin == "overrides" ? "整合包 overrides" : "整合包覆盖层";
    }

    private static bool TryReuseLocal(ModpackStore packs, UpdateStore updates, ModpackFile entry,
        Dictionary<string, Artifact> mods, CancellationToken ct)
    {
        if (entry.Size is not long size) return false;
        try
        {
            foreach (var (path, artifact) in mods)
            {
                if (artifact.Size != size) continue;
                string full;
                try { full = updates.Resolve(path); } catch (IOException) { continue; }
                if (!File.Exists(full)) continue;
                var digest = ModpackHashes.Read(full, ct);
                if (ModpackHashes.Check(entry, digest) != null) continue;
                packs.Admit(entry, full, ct);
                AppEnvironment.Log($"整合包导入：从本地 {path} 复用已校验内容到 {entry.Path}");
                return true;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppEnvironment.Log($"复用本地文件失败（{entry.Path}）：{ex.Message}");
        }
        return false;
    }

    /// <summary>与 UpdateEngine.ScanMods 相同的 Mod 扫描口径（含 .disabled 副本），并保留受管元数据。</summary>
    public static Dictionary<string, Artifact> ScanMods(UpdateStore updates, Installation state, CancellationToken ct)
    {
        var mods = new Dictionary<string, Artifact>(Paths);
        var paths = updates.Enumerate("mods").Where(Planner.Mod).OrderBy(x => x, Paths).ToArray();
        var position = 0;
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            var file = updates.Read(path) ?? throw new IOException("扫描期间文件消失 " + path);
            var managed = state.Files.GetValueOrDefault(path) ?? state.Files.GetValueOrDefault(Planner.Alternate(path));
            mods.Add(path, managed?.Blob == file.Blob ? managed with { Size = file.Size } : file);
            position++;
        }
        return mods;
    }
}
