namespace SweetPotatoManager.Services.Updates;

// SourcePath stays pinned to the published name even when the player adds .disabled.
public sealed record Artifact(string Blob, string SourcePath, string Commit = "", long? Size = null,
    string? Id = null, string[]? Requires = null, string? Group = null, string? Sha256 = null,
    string? Version = null, string[]? Mirrors = null, string? DisplayName = null);

public sealed class Installation
{
    public List<GitNote> Notes { get; set; } = [];
    public string? ModStateKey { get; set; }
    public string Revision { get; set; } = "";
    public string Applied { get; set; } = "";
    public Dictionary<string, Artifact> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public enum Change { Add, Replace, Disable, Remove, Restore, Unavailable }
public enum PlanMode { Update, Repair, History, Config }

public sealed class UpdateItem : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    private bool _selected;
    private string _status = "";
    public string Status
    {
        get => _status;
        set
        {
            if (_status == value) return;
            _status = value;
            PropertyChanged?.Invoke(this, new(nameof(Status)));
            PropertyChanged?.Invoke(this, new(nameof(VersionText)));
            PropertyChanged?.Invoke(this, new(nameof(CompactVersion)));
            PropertyChanged?.Invoke(this, new(nameof(CanCheck)));
            PropertyChanged?.Invoke(this, new(nameof(StateLabel)));
        }
    }
    public List<GitNote> Notes { get; } = [];
    private ComponentDetails? _info;
    public ComponentDetails Info
    {
        get => _info ??= ComponentDetails.FromName(Name, Desired ?? Local);
        set => _info = value;
    }
    public string Title => Info.Title;
    public UpdateItem? Counterpart { get; internal set; }
    public string Transition => Counterpart == null ? VersionText :
        Kind == Change.Add ? $"{Counterpart.Info.Version} → {Info.Version}" : $"{Info.Version} → {Counterpart.Info.Version}";
    public string CompactVersion => string.Join("  ·  ", new[] { VersionText, NeedsBytes || Cached ? Amount : "" }
        .Where(x => x.Length != 0));
    public string FileAction => $"{Action}  {Name}";
    public string SingleLabel => "仅" + Action + "此项";
    public string SelectionKey => $"{Kind}|{Before}|{Local?.Blob}|{After}|{Desired?.Blob}";
    public bool Cached { get; internal set; }
    public string VersionText => Info.Version + (!Planner.Disabled(Name) ? "" :
        Kind == Change.Add && Status != "已完成" ? "   ·   新增后禁用" : "   ·   已禁用");
    public string Initial => Title.Length == 0 ? "?" : System.Globalization.StringInfo.GetNextTextElement(Title);
    public bool HasNotes => Notes.Count > 0;
    public string NotePreview => string.Join(Environment.NewLine, Notes.Take(2).Select(x => x.Title));
    public string Category => Planner.Mod(Name) ? "Mod" :
        Name.StartsWith("config/", StringComparison.OrdinalIgnoreCase) || Name == "options.txt" ? "配置" :
        Name.StartsWith("kubejs/", StringComparison.OrdinalIgnoreCase) ? "脚本" : "资源";
    public string StateLabel => Status == "下载" && Percent > 0 ? $"下载 {Percent:0}%" :
        Status.Length > 0 ? Status : Ignore != "" ? Ignore == "*" ? "持续忽略" : "本次忽略" :
        !Selectable ? Action : Selected ? "待" + Action : Personal ? "默认保留" : Review ? "待确认" : "未选择";
    private double _percent;
    public double Percent
    {
        get => _percent;
        set
        {
            _percent = value;
            PropertyChanged?.Invoke(this, new(nameof(Percent)));
            PropertyChanged?.Invoke(this, new(nameof(StateLabel)));
            PropertyChanged?.Invoke(this, new(nameof(ProgressHeight)));
        }
    }
    public double ProgressHeight => Percent > 0 && Percent < 100 ? 3 : 0;
    public bool Review { get; init; }
    public bool Personal { get; init; }
    public string PairHint { get; set; } = "";
    public List<UpdateItem> Similar { get; } = [];
    internal List<string> ExistingCopies { get; } = [];
    public string Description => (PairHint.Length == 0 ? "" : PairHint + "  ·  ") +
        (Before != null && After != null && Before != After ? $"{Before} → {After} · " : "") +
        Reason + (Managed?.Group is { } group ? $" · {group}" : "");
    public string Amount => Cached ? (Desired?.Size is long size ? $"{SizeText(size)} · 已缓存" : "已缓存") :
        !NeedsBytes ? "本地" : Desired?.Size is long bytes ? SizeText(bytes) : "大小待定";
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
            PropertyChanged?.Invoke(this, new(nameof(StateLabel)));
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
            PropertyChanged?.Invoke(this, new(nameof(StateLabel)));
        }
    }
    public UpdateItem ConfirmationItem() => new()
    {
        Kind = Kind, Before = Before, After = After, OldKey = OldKey, Info = Info,
        Local = Local, Desired = Desired, Selected = true, Cached = Cached, Status = "将" + Action
    };
    public bool CanCheck => Selectable && Ignore == "" && Status != "已完成";
    public bool Selectable => Kind != Change.Unavailable;
    public bool Default => Selectable && !Review;
    public bool NeedsBytes => !Cached && Selectable && Desired != null && Desired.Blob != Local?.Blob;
    public string Name => Kind == Change.Disable ? Before! : After ?? Before ?? OldKey!;
    public string RuleKey => (Managed?.Id ?? (OldKey ?? Name)) + "|" +
        (Kind is Change.Disable or Change.Remove ? "remove" : "install");
    public string Action => Kind switch
    {
        Change.Add => "新增", Change.Replace => "更新", Change.Disable => "禁用",
        Change.Remove => "移至历史", Change.Restore => "恢复", Change.Unavailable => "缺少原件",
        _ => throw new ArgumentOutOfRangeException()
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
    public Dictionary<string, Artifact> Matched { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<GitNote> Notes { get; } = [];
    public List<GitNote> Overview { get; } = [];
    public string Note { get; set; } = "";
    public bool IsRelease => Mode is PlanMode.Update or PlanMode.Repair;
    internal Dictionary<string, Artifact>? ReleaseFiles { get; set; }
    internal HistoryEntry? SnapshotEntry { get; set; }
    internal Snapshot? RequestedState { get; set; }
    private HashSet<UpdateItem>? _scope;
    public IEnumerable<UpdateItem> Selected => Items.Where(x => x.CanCheck && (_scope?.Contains(x) ?? x.Selected));

    // A confirmation freezes its own membership without toggling the list or losing hidden choices.
    public UpdatePlan ForSelection(IEnumerable<UpdateItem> items)
    {
        var copy = (UpdatePlan)MemberwiseClone();
        copy._scope = items.Where(x => x.CanCheck).ToHashSet();
        return copy;
    }

    public void CarryChoices(UpdatePlan previous)
    {
        var choices = previous.Items.ToDictionary(x => x.SelectionKey);
        foreach (var row in Items)
        {
            if (!choices.TryGetValue(row.SelectionKey, out var old) || old.Ignore != row.Ignore) continue;
            // Removing an obstruction must not re-select a previously declined add.
            // A newly detected risk needs a fresh decision even when the row was checked.
            row.Selected = row.CanCheck && old.Selected && (!row.Review || old.Review) &&
                (!row.Personal || old.Personal);
        }
    }

    public void ResetChoices()
    {
        foreach (var row in Items) row.Selected = row.CanCheck && row.Default;
    }

    public static string Describe(IEnumerable<UpdateItem> rows) => string.Join(" · ",
        rows.GroupBy(x => x.Action).Select(g => $"{g.Key} {g.Count()}"));

    public string Risk()
    {
        var chosen = Selected.ToHashSet();
        var leaving = chosen.Select(x => x.Before).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var warnings = chosen.Where(x => x.Kind == Change.Add && !Planner.Disabled(x.Name))
            .SelectMany(x => x.Similar.Where(y => !chosen.Contains(y)).Select(y => $"{x.Name} 与 {y.Name}"))
            .Concat(chosen.SelectMany(x => x.ExistingCopies.Where(path => !leaving.Contains(path))
                .Select(path => $"{x.Name} 与 {path}"))).ToArray();
        return warnings.Length == 0 ? "" : $"可能重复加载（{warnings.Length} 组） " +
            string.Join("、", warnings.Take(3)) + (Mode == PlanMode.History
                ? "。恢复后这些文件将同时启用，请核对是否需要保留。" : "。请核对是否需要同时禁用旧版。");
    }

    public string Confirmation()
    {
        var chosen = Selected.ToList();
        var lines = new List<string> { Describe(chosen) };
        var risk = Risk();
        if (risk.Length > 0) lines.Add(risk);
        if (chosen.Any(x => x.Kind == Change.Disable))
            lines.Add("禁用会将原件保留在历史中，可单独恢复。");
        lines.Add("请确认游戏已退出。");
        lines.Add("");
        lines.AddRange(chosen.Select(x => $"{x.Action}    {x.Name}"));
        return string.Join(Environment.NewLine, lines);
    }

    public string? ValidateSelection()
    {
        var chosen = Selected.ToArray();
        if (chosen.Length == 0) return "请先选择要应用的项目";
        var leaving = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var arriving = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in chosen)
        {
            if (item.Before != null && !leaving.Add(item.Before)) return "重复操作 " + item.Before;
            if (item.After != null && !arriving.Add(item.After)) return "多个项目写入同一路径 " + item.After;
        }
        foreach (var path in arriving)
        {
            if (!Inventory.ContainsKey(path) || leaving.Contains(path)) continue;
            return Planner.Disabled(path) ? $"路径已被禁用副本占用，请先移走 {path}" :
                $"路径已占用，请同时勾选「禁用 {path}」或取消新增";
        }
        if (!IsRelease) return null;
        var enabled = Matched.Where(x => !Planner.Disabled(x.Key) && (!Planner.Mod(x.Key) || Inventory.ContainsKey(x.Key))).Select(x => x.Value.Id)
            .Concat(chosen.Where(x => x.After != null && !Planner.Disabled(x.After)).Select(x => x.Managed?.Id))
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in chosen)
        {
            if (item.Managed?.Group is { Length: > 0 } group &&
                Items.Any(x => x.Managed?.Group == group && !chosen.Contains(x)))
                return $"请同时选择「{group}」组的全部变更，或取消该组";
            if (item.After == null || Planner.Disabled(item.After)) continue;
            foreach (var id in item.Managed?.Requires ?? [])
                if (!enabled.Contains(id)) return $"{item.Name} 需要 {id}，请同时选择并启用前置，或取消该项";
        }
        return null;
    }
}
