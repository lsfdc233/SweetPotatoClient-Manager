namespace SweetPotatoManager.Services.Updates;

// Presentation hints only. Neither selection nor file operations depend on the similarity threshold.
internal static class ModPairing
{
    private sealed record Match(UpdateItem Add, UpdateItem Disable, double Score);

    public static void Arrange(UpdatePlan plan, List<UpdateItem> additions, List<UpdateItem> disables)
    {
        var rows = plan.Items;
        // Only a unique published ID on both sides, backed by the original local blob,
        // is evidence for a version transition. A similar stem is never sufficient.
        var old = plan.Baseline.Files.Where(x => Planner.Mod(x.Key) && !string.IsNullOrWhiteSpace(x.Value.Id))
            .ToLookup(x => x.Value.Id!, StringComparer.OrdinalIgnoreCase);
        var targets = plan.ReleaseFiles!.Where(x => Planner.Mod(x.Key) && !string.IsNullOrWhiteSpace(x.Value.Id))
            .ToLookup(x => x.Value.Id!, StringComparer.OrdinalIgnoreCase);
        var removed = disables.Where(d => !d.Review).ToDictionary(x => x.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var add in additions.Where(a => !a.Review && !Planner.Disabled(a.Name)))
        {
            if (add.Desired?.Id is not { Length: > 0 } id || old[id].Count() != 1 || targets[id].Count() != 1) continue;
            var prior = old[id].Single();
            if (!removed.TryGetValue(prior.Key, out var disable) || disable.Local?.Blob != prior.Value.Blob ||
                plan.Inventory.Values.Count(x => x.Blob == prior.Value.Blob) != 1) continue;
            add.Counterpart = disable;
            disable.Counterpart = add;
        }
        var candidates = new List<Match>();
        foreach (var add in additions)
        foreach (var disable in disables)
        {
            var score = add.Counterpart == disable ? 2 : Similarity(add.Name, disable.Before!);
            if (score >= .60) candidates.Add(new(add, disable, score));
        }
        var pairs = new Dictionary<UpdateItem, Match>();
        var paired = new HashSet<UpdateItem>();
        foreach (var pair in candidates.OrderByDescending(x => x.Score))
        {
            pair.Add.Similar.Add(pair.Disable);
            if (pairs.ContainsKey(pair.Add) || !paired.Add(pair.Disable)) continue;
            pairs.Add(pair.Add, pair);
            if (pair.Score > 1) continue;
            var label = $"可能关联 · 名称相似 {pair.Score:P0} · 可分别勾选";
            pair.Add.PairHint = pair.Disable.PairHint = label;
        }
        foreach (var add in additions)
        {
            rows.Add(add);
            if (pairs.TryGetValue(add, out var match)) rows.Add(match.Disable);
            if (add.Counterpart == null && add.Similar.Count > 0 && add.PairHint == "") add.PairHint = "可能关联 · 可分别勾选";
            if (add.Counterpart == null && add.Similar.Count > 1) add.PairHint += $" · {add.Similar.Count} 个相似文件";
        }
        rows.AddRange(disables.Where(x => !paired.Contains(x)));
    }

    // Normalized Levenshtein distance on file stems, without .jar or .disabled.
    private static double Similarity(string first, string second)
    {
        static string Stem(string path)
        {
            var name = Path.GetFileNameWithoutExtension(Planner.EnabledPath(path)).ToUpperInvariant();
            // Pack authors often prefix display labels such as 【客户端选装】.
            var end = name.StartsWith('【') ? name.IndexOf('】') : name.StartsWith('[') ? name.IndexOf(']') : -1;
            return end >= 0 && end + 1 < name.Length ? name[(end + 1)..].TrimStart() : name;
        }
        var a = Stem(first);
        var b = Stem(second);
        if (a == b) return 1;
        var length = Math.Max(a.Length, b.Length);
        if (Math.Min(a.Length, b.Length) < length * .60) return 0;
        var costs = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var last = costs[0];
            costs[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var above = costs[j];
                costs[j] = Math.Min(Math.Min(above, costs[j - 1]) + 1, last + (a[i - 1] == b[j - 1] ? 0 : 1));
                last = above;
            }
        }
        return 1 - (double)costs[^1] / length;
    }
}
