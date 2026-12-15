using System.Text.RegularExpressions;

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
    private static string Family(string path) =>
        Regex.Replace(EnabledPath(path), @"[-_ ]v?\d+\.\d+.*\.jar$", "", RegexOptions.IgnoreCase);

    // The candidate lists are indexed once. Name similarity may suggest a pair but never authorizes it.
    public static UpdatePlan Build(string root, Installation state, string target,
        Dictionary<string, Artifact> remote, Dictionary<string, Artifact> mods,
        Func<string, Artifact?> read, Dictionary<string, string> rules, bool repair)
    {
        var plan = new UpdatePlan(root, state, target, repair ? PlanMode.Repair : PlanMode.Update) { Inventory = mods };
        var old = state.Files;
        var consumed = new HashSet<string>(Paths);
        var usedLocal = new HashSet<string>(Paths);
        var removed = old.Keys.Where(x => Mod(x) && !remote.ContainsKey(x)).ToList();
        var added = remote.Keys.Where(x => Mod(x) && !old.ContainsKey(x)).ToList();
        var families = removed.ToLookup(Family, Paths);
        var additions = added.ToLookup(Family, Paths);
        var localNames = mods.Keys.ToLookup(Family, Paths);
        var uncertain = new HashSet<string>(Paths);

        void Add(UpdateItem row)
        {
            if (row.Selectable && rules.TryGetValue(row.RuleKey, out var value) && (value == "*" || value == target))
                row.Ignore = value;
            row.Selected = row.Selectable && row.Default && row.Ignore == "";
            plan.Items.Add(row);
        }

        foreach (var (key, next) in remote.OrderByDescending(x => old.ContainsKey(x.Key)))
        {
            if (Protected(key)) continue;
            string? previous = old.ContainsKey(key) ? key : null;
            var guess = false;
            if (previous == null && Mod(key))
            {
                var candidates = removed.Where(k => !consumed.Contains(k) &&
                    (Paths.Equals(EnabledPath(k), EnabledPath(key)) ||
                     (next.Id != null && old[k].Id == next.Id) || old[k].Blob == next.Blob)).ToList();
                if (candidates.Count == 1)
                {
                    var match = candidates[0];
                    var unique = added.Count(k => Paths.Equals(EnabledPath(match), EnabledPath(k)) ||
                        (remote[k].Id != null && old[match].Id == remote[k].Id) ||
                        old[match].Blob == remote[k].Blob) == 1;
                    if (unique) previous = match;
                }
                if (previous == null)
                {
                    var family = families[Family(key)].Where(k => !consumed.Contains(k)).ToArray();
                    if (family.Length == 1 && additions[Family(key)].Count() == 1 &&
                        (next.Id == null || old[family[0]].Id == null))
                    {
                        previous = family[0];
                        guess = true;
                    }
                    else if (family.Length > 0 || candidates.Count > 0)
                    {
                        uncertain.UnionWith(family.Concat(candidates));
                        Add(new() { Kind = Change.Ambiguous, After = key, Desired = next,
                            Reason = "候选版本不唯一，请先核对 Mod 身份" });
                        continue;
                    }
                }
            }

            var basis = previous == null ? null : old[previous];
            if (previous != null) consumed.Add(previous);
            if (!repair && !Mod(key) && basis?.Blob == next.Blob)
            {
                if (next.Id != null) plan.Matched[key] = next;
                continue;
            }
            var source = previous ?? key;
            var actual = read(source);
            if (Mod(key))
            {
                var alternate = Alternate(source);
                if (actual == null && mods.ContainsKey(alternate))
                {
                    source = alternate;
                    actual = mods[source];
                }
                if (actual != null) usedLocal.Add(source);
                if ((actual != null && mods.ContainsKey(Alternate(source))) ||
                    (!Paths.Equals(EnabledPath(key), EnabledPath(source)) &&
                        (mods.ContainsKey(key) || mods.ContainsKey(Alternate(key)))) ||
                    (previous == null && actual == null && localNames[Family(key)].Any()))
                {
                    Add(new() { Kind = Change.Ambiguous, After = key, Desired = next,
                        Reason = "本地已有同名或其他版本，请先核对，避免重复加载" });
                    continue;
                }
            }
            var keepDisabled = actual != null && Disabled(source) && (basis == null || !Disabled(previous!));
            var dest = keepDisabled && !Disabled(key) ? Alternate(key) : key;
            if (actual?.Blob == next.Blob && Paths.Equals(source, dest))
            {
                plan.Matched[key] = next;
                if (previous != null && !Paths.Equals(previous, key)) plan.Retired.Add(previous);
                continue;
            }

            var conflict = actual != null && (actual.Blob != basis?.Blob ||
                (Mod(key) && (Disabled(source) != Disabled(dest))));
            var kind = guess || conflict ? Change.Conflict :
                actual == null ? basis == null ? Change.Add : Change.Missing : Change.Replace;
            Add(new()
            {
                OldKey = previous, Before = actual == null ? null : source, After = dest, Local = actual,
                Managed = next, Desired = next, Kind = kind,
                Reason = guess ? "仅按文件名推测版本关系，确认后将替换旧文件" :
                    conflict ? "内容或启用状态不同，需确认替换" :
                    kind == Change.Missing ? "原件可能已手动删除，勾选后补回" :
                    Disabled(dest) ? "更新后保持禁用" : actual == null ? "从上游安装" : "保留旧版，可从历史恢复"
            });
        }
        foreach (var (key, basis) in old)
        {
            if (Protected(key) || consumed.Contains(key)) continue;
            var source = Mod(key) && !mods.ContainsKey(key) ? Alternate(key) : key;
            var actual = read(source);
            if (actual == null) continue;
            usedLocal.Add(source);
            if (Disabled(source)) continue;
            var kind = uncertain.Contains(key) ? Change.Ambiguous : actual.Blob != basis.Blob ? Change.Conflict :
                Mod(key) ? Change.Disable : Change.Remove;
            Add(new() { OldKey = key, Before = source, Local = actual, Kind = kind,
                Reason = kind == Change.Ambiguous ? "存在多个候选版本" :
                    "上游移除，将移出加载目录并保留原件" });
        }
        foreach (var (path, file) in mods)
            if (!usedLocal.Contains(path) && !remote.ContainsKey(path))
                Add(new() { Kind = Change.Local, Before = path, Local = file, Reason = "玩家安装，保持原状" });
        return plan;
    }
}
