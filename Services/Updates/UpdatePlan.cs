namespace SweetPotatoManager.Services.Updates;

// SourcePath stays pinned to the published name even when the player adds .disabled.
public sealed record Artifact(string Blob, string SourcePath, string Commit = "", long? Size = null,
    string? Id = null, string[]? Requires = null, string? Group = null, string? Sha256 = null,
    string? Version = null, string[]? Mirrors = null);

public sealed class Installation
{
    public string Revision { get; set; } = "";
    public string Applied { get; set; } = "";
    public Dictionary<string, Artifact> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public enum Change { Add, Replace, Disable, Remove, Conflict, Missing, Local, Restore, Unavailable, Ambiguous }
public enum PlanMode { Update, Repair, History, Config }

public sealed class UpdateItem : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    private bool _selected;
    private string _status = "";
    public string Status
    {
        get => _status;
        set { _status = value; PropertyChanged?.Invoke(this, new(nameof(Status))); }
    }
    public string Description => (Before != null && After != null && Before != After
        ? Before + " → " : "") + Reason + (Managed?.Group is { } group ? $" · {group}" : "");
    public string Amount => !NeedsBytes ? "本地" : Desired?.Size is long bytes ? SizeText(bytes) : "大小待定";
    public static string SizeText(long bytes) => bytes >= 1048576 ? $"{bytes / 1048576d:0.##} MB" :
        bytes >= 1024 ? $"{bytes / 1024d:0.#} KB" : $"{bytes} B";

    public required Change Kind { get; init; }
    public string? OldKey { get; init; }
    public string? Before { get; init; }
    public Artifact? Local { get; init; }
    public string? After { get; init; }
    public Artifact? Desired { get; init; }
    public Artifact? Managed { get; init; }
    public string Reason { get; init; } = "";
    public bool Selected
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            PropertyChanged?.Invoke(this, new(nameof(Selected)));
        }
    }
    private string _ignore = "";
    public string Ignore
    {
        get => _ignore;
        set
        {
            _ignore = value;
            PropertyChanged?.Invoke(this, new(nameof(CanCheck)));
        }
    }
    public bool CanCheck => Selectable && Ignore == "";
    public bool Selectable => Kind is not (Change.Local or Change.Unavailable or Change.Ambiguous);
    public bool Default => Kind is Change.Add or Change.Replace or Change.Disable or Change.Remove or Change.Restore;
    public bool NeedsBytes => Desired != null && Desired.Blob != Local?.Blob;
    public string Name => After ?? Before ?? OldKey!;
    public string RuleKey => (Managed?.Id ?? (OldKey ?? Name)) + "|" +
        (Desired == null ? "remove" : "install");
    public string Action => Kind switch
    {
        Change.Add => "新增", Change.Replace => "更新", Change.Disable => "禁用",
        Change.Remove => "移至历史", Change.Conflict => "本地修改", Change.Missing => "本地缺失",
        Change.Local => "仅本地", Change.Restore => "恢复", Change.Unavailable => "缺少原件",
        _ => "需要确认"
    };
}

public sealed record Transfer(string Phase, int Index, int Count, string File = "",
    long Bytes = 0, long? Size = null, double Speed = 0, long TotalBytes = 0, long? TotalSize = null)
{
    public int Percent => TotalSize is > 0 && Phase == "下载"
        ? (int)Math.Min(100, TotalBytes * 100 / TotalSize.Value)
        : Count > 0 ? Index * 100 / Count : 0;
}

public sealed class UpdatePlan(string root, Installation baseline, string target, PlanMode mode)
{
    public string Root { get; } = root;
    public Installation Baseline { get; } = baseline;
    public string Target { get; } = target;
    public PlanMode Mode { get; } = mode;
    public bool NewRelease => Mode is PlanMode.Update or PlanMode.Repair &&
        !string.Equals(Baseline.Applied, Target, StringComparison.OrdinalIgnoreCase);
    public List<UpdateItem> Items { get; } = [];
    public Dictionary<string, Artifact> Inventory { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Retired { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, Artifact> Matched { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string Note { get; set; } = "";
    public bool IsRelease => Mode is PlanMode.Update or PlanMode.Repair;
    public IEnumerable<UpdateItem> Selected => Items.Where(x => x.Selected && x.CanCheck);

    public string? ValidateSelection()
    {
        var chosen = Selected.ToArray();
        if (chosen.Length == 0) return "请先选择要应用的项目";
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in chosen)
        {
            foreach (var path in new[] { item.Before, item.After }.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
                if (!paths.Add(path)) return "多个操作涉及同一文件，请重新检查 " + path;
        }
        if (!IsRelease) return null;
        var enabled = Matched.Where(x => !Planner.Disabled(x.Key) && (!Planner.Mod(x.Key) || Inventory.ContainsKey(x.Key))).Select(x => x.Value.Id)
            .Concat(chosen.Where(x => x.After != null && !Planner.Disabled(x.After)).Select(x => x.Managed?.Id))
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in chosen)
        {
            if (item.Managed?.Group is { Length: > 0 } group &&
                Items.Any(x => x.Managed?.Group == group && !x.Selected))
                return $"请同时选择「{group}」组的全部变更，或取消该组";
            if (item.After == null || Planner.Disabled(item.After)) continue;
            foreach (var id in item.Managed?.Requires ?? [])
                if (!enabled.Contains(id)) return $"{item.Name} 需要 {id}，请同时选择并启用前置，或取消该项";
        }
        return null;
    }
}
