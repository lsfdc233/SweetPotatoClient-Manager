namespace SweetPotatoManager.Services.Updates;

public static class Planner
{
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    public static bool Disabled(string path) => path.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase);
    public static bool Mod(string path) => path.StartsWith("mods/", StringComparison.OrdinalIgnoreCase)
        && (path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) || Disabled(path));
    public static string EnabledPath(string path) => Disabled(path) ? path[..^9] : path;
    public static string Alternate(string path) => Disabled(path) ? EnabledPath(path) : path + ".disabled";
    public static bool Protected(string path) => path.Equals("options.txt", StringComparison.OrdinalIgnoreCase)
        || path.Equals("version.txt", StringComparison.OrdinalIgnoreCase)
        || path.Equals("sweetpotato-release.json", StringComparison.OrdinalIgnoreCase)
        || new[] { "saves", "logs", "screenshots", "backups", ".git", ".sweetpotato", "cache", "PCL" }
            .Contains(path.Split('/')[0], Paths);

    public static UpdatePlan Build(string root, Installation state, string target,
        Dictionary<string, Artifact> remote, Dictionary<string, Artifact> mods,
        Func<string, Artifact?> read, Dictionary<string, string> rules, bool repair)
    {
        var plan = new UpdatePlan(root, state, target, repair ? PlanMode.Repair : PlanMode.Update) { Inventory = mods, ReleaseFiles = remote };
        PlanMods(plan, remote);
        PlanOtherFiles(plan, remote, read, repair);
        foreach (var row in plan.Items)
        {
            if (row.Selectable && rules.TryGetValue(row.RuleKey, out var value) && (value == "*" || value == target))
                row.Ignore = value;
            row.Selected = row.CanCheck && row.Default;
        }
        return plan;
    }

    // Content determines membership. The installed path is deliberately independent of the Git source path.
    private static void PlanMods(UpdatePlan plan, Dictionary<string, Artifact> remote)
    {
        var old = plan.Baseline.Files;
        var mods = plan.Inventory;
        var localByBlob = mods.ToLookup(x => x.Value.Blob, x => x.Key, Paths);
        var targetMods = remote.Where(x => Mod(x.Key)).OrderBy(x => Disabled(x.Key)).ThenBy(x => x.Key, Paths);
        var byId = old.Where(x => Mod(x.Key) && x.Value.Id != null).ToLookup(x => x.Value.Id!, Paths);
        var seen = new HashSet<string>(Paths);
        var bySource = old.Values.Where(x => Mod(x.SourcePath)).ToLookup(x => x.SourcePath, Paths);
        var additions = new List<UpdateItem>();
        var disables = new List<UpdateItem>();

        foreach (var (key, next) in targetMods)
        {
            if (!seen.Add(next.Blob)) continue;
            var copies = localByBlob[next.Blob].ToList();
            if (copies.Count > 0)
            {
                foreach (var path in copies)
                {
                    if (Disabled(key) && !Disabled(path))
                    {
                        var dest = Alternate(path);
                        var alreadyDisabled = mods.TryGetValue(dest, out var other) && other.Blob == next.Blob;
                        disables.Add(new()
                        {
                            Kind = Change.Disable, Before = path, OldKey = path, Local = mods[path],
                            After = alreadyDisabled ? null : dest, Desired = alreadyDisabled ? null : next,
                            Managed = alreadyDisabled ? null : next, Review = true,
                            Reason = "上游标记为禁用，本地仍在启用"
                        });
                    }
                    else
                    {
                        // An identical file with a different name needs no transfer or rename.
                        // A manually disabled file also stays disabled.
                        plan.Matched[path] = next;
                    }
                }
                continue;
            }

            var previous = old.GetValueOrDefault(key) ?? bySource[key].FirstOrDefault();
            if (previous == null && next.Id != null) previous = byId[next.Id].FirstOrDefault().Value;
            var existing = mods.GetValueOrDefault(key);
            var missing = previous != null && !localByBlob.Contains(previous.Blob) && existing == null;
            var changed = existing != null && previous?.Blob != existing.Blob;
            var disabled = !Disabled(key) && (mods.ContainsKey(Alternate(key)) ||
                (previous != null && localByBlob[previous.Blob].Any(Disabled)));
            var reason = disabled ? "本地旧版已禁用，新增会启用此版本" :
                changed ? "同名文件已被玩家修改，需先禁用原件" :
                missing ? "原件可能已手动删除，勾选后补回" :
                existing != null ? "同名内容不同，需同时禁用原件" :
                Disabled(key) ? "新增后保持禁用" : "上游提供，本地没有相同内容";
            additions.Add(new()
            {
                Kind = Change.Add, After = key, Desired = next, Managed = next,
                Review = changed || missing || disabled || (existing != null && Disabled(key)), Reason = reason
            });
        }

        foreach (var (path, file) in mods.OrderBy(x => x.Key, Paths))
        {
            if (seen.Contains(file.Blob) || Disabled(path)) continue;
            var prior = old.GetValueOrDefault(path);
            var managed = prior?.Blob == file.Blob;
            var personal = prior == null;
            disables.Add(new()
            {
                Kind = Change.Disable, Before = path, Local = file, OldKey = path,
                Review = !managed, Personal = personal,
                Reason = personal ? "玩家自装，默认保留" :
                    managed ? "上游不再提供此内容，原件将保留在历史中" : "本地内容已修改，默认保留"
            });
        }

        ModPairing.Arrange(plan, additions, disables);
    }

    private static void PlanOtherFiles(UpdatePlan plan, Dictionary<string, Artifact> remote,
        Func<string, Artifact?> read, bool repair)
    {
        var old = plan.Baseline.Files;
        foreach (var (key, next) in remote)
        {
            if (Mod(key) || Protected(key)) continue;
            var basis = old.GetValueOrDefault(key);
            if (!repair && basis?.Blob == next.Blob)
            {
                if (next.Id != null) plan.Matched[key] = next;
                continue;
            }
            var actual = read(key);
            if (actual?.Blob == next.Blob) { plan.Matched[key] = next; continue; }
            var conflict = actual != null && actual.Blob != basis?.Blob;
            var missing = actual == null && basis != null;
            plan.Items.Add(new()
            {
                OldKey = basis == null ? null : key, Before = actual == null ? null : key,
                After = key, Local = actual, Managed = next, Desired = next,
                Kind = actual == null ? Change.Add : Change.Replace, Review = conflict || missing,
                Reason = conflict ? "本地内容已修改，确认后备份并更新" :
                    missing ? "原件可能已手动删除，勾选后补回" :
                    actual == null ? "从上游安装" : "保留旧版，可从历史恢复"
            });
        }
        foreach (var (key, basis) in old)
        {
            if (Mod(key) || Protected(key) || remote.ContainsKey(key)) continue;
            var actual = read(key);
            if (actual == null) continue;
            plan.Items.Add(new()
            {
                OldKey = key, Before = key, Local = actual, Kind = Change.Remove,
                Review = actual.Blob != basis.Blob, Reason = actual.Blob == basis.Blob
                    ? "上游移除，将移至历史" : "上游移除，本地有修改，默认保留"
            });
        }
    }
}
