using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SweetPotatoManager.Services.Git;

namespace SweetPotatoManager.Services.Updates;

public sealed record Snapshot(string Name, DateTimeOffset Time, bool IncludesMods, string Applied,
    Dictionary<string, Artifact?> Files, Dictionary<string, Artifact> Managed, string? Origin = null);
public sealed record WriteStep(string Path, string? Original, string? Replacement);
public sealed record Journal(string Revision, List<WriteStep> Steps, Snapshot? Before = null, string Action = "",
    string? RequestedState = null, Snapshot? After = null);
public enum OperationResult { Committed, RolledBack, Pending, Failed }
public sealed record Operation(DateTimeOffset Time, string Action, OperationResult Result, List<WriteStep> Steps,
    string? Backup = null, string? FromState = null, string? ToState = null, string? RequestedState = null);

public sealed class UpdateStore
{
    public string Root { get; }
    private readonly string _data;
    private string State => Path.Combine(_data, "installed.json");
    private string Pending => Path.Combine(_data, "pending.json");
    public bool HasJournal => File.Exists(Pending);
    private string Rules => Path.Combine(_data, "ignore.json");
    public string History => Path.Combine(_data, "history");
    public string Objects => Path.Combine(_data, "objects");

    public UpdateStore(string root)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        _data = Resolve(".sweetpotato/updates", metadata: true);
    }

    public string Resolve(string path, bool metadata = false)
    {
        if (Path.IsPathRooted(path) || path.Contains('\\') ||
            (!metadata && path.Split('/')[0].Equals(".sweetpotato", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("无效的相对路径 " + path);
        var full = Root;
        foreach (var part in path.Split('/'))
        {
            if (string.IsNullOrWhiteSpace(part) || part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new IOException("不支持的文件名 " + path);
            full = Path.Combine(full, part);
            if ((File.Exists(full) || Directory.Exists(full)) &&
                File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("跳过链接路径，请检查 " + path);
        }
        return full;
    }

    public static bool IsOid(string value) => value is { Length: 40 } && value.All(Uri.IsHexDigit);
    public string ObjectPath(string oid) => IsOid(oid) ? Path.Combine(Objects, oid) :
        throw new InvalidDataException("无效的 Git 对象编号");

    public static string Hash(string path)
    {
        using var input = File.OpenRead(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        hash.AppendData(Encoding.ASCII.GetBytes(FormattableString.Invariant($"blob {input.Length}\0")));
        var buffer = new byte[65536];
        int length;
        while ((length = input.Read(buffer)) != 0) hash.AppendData(buffer.AsSpan(0, length));
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    public static bool Verified(string path, Artifact file)
    {
        if (!File.Exists(path) || Hash(path) != file.Blob) return false;
        if (file.Sha256 == null) return true;
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    public Artifact? Read(string path)
    {
        var full = Resolve(path);
        if (!File.Exists(full)) return null;
        return new Artifact(Hash(full), path, Size: new FileInfo(full).Length);
    }

    public IEnumerable<string> Enumerate(string directory, bool recursive = true)
    {
        var full = Resolve(directory);
        if (!Directory.Exists(full)) yield break;
        foreach (var file in Directory.EnumerateFiles(full, "*", new EnumerationOptions
        {
            RecurseSubdirectories = recursive, AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        })) yield return Path.GetRelativePath(Root, file).Replace('\\', '/');
    }

    public static T Load<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllBytes(path))
        ?? throw new InvalidDataException("无法读取 " + Path.GetFileName(path));

    internal static void Save<T>(string file, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value);
                stream.Flush(true);
            }
            File.Move(temp, file, true);
        }
        finally { File.Delete(temp); }
    }

    public string ReadApplied() => File.Exists(State) ? Load<Installation>(State).Applied :
        AppEnvironment.ReadVersion(Root);

    public Installation Current()
    {
        if (File.Exists(State))
        {
            var state = Load<Installation>(State);
            state.Files = new(state.Files, StringComparer.OrdinalIgnoreCase);
            return state;
        }
        var legacy = new ManifestStore(Root);
        var previous = legacy.Load();
        if (previous == null && File.Exists(legacy.ManifestPath))
            throw new InvalidDataException("旧版清单无法读取，请先检查 manifest.json");
        var initial = new Installation { Applied = ReadApplied() };
        if (previous != null)
            foreach (var (path, entry) in previous.Files)
                if (entry.Mode is "100644" or "100755")
                    initial.Files.Add(path, new Artifact(entry.Blob, path, previous.Commit));
        return initial;
    }

    public FileStream Lock()
    {
        Directory.CreateDirectory(Objects);
        Directory.CreateDirectory(History);
        return File.Open(Path.Combine(_data, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public Dictionary<string, string> Preferences() => File.Exists(Rules)
        ? new(Load<Dictionary<string, string>>(Rules), StringComparer.OrdinalIgnoreCase)
        : new(StringComparer.OrdinalIgnoreCase);

    public void Remember(UpdatePlan plan)
    {
        var rules = Preferences();
        foreach (var row in plan.Items.Where(x => x.Selectable))
        {
            if (row.Ignore == "") rules.Remove(row.RuleKey);
            else rules[row.RuleKey] = row.Ignore;
        }
        SavePreferences(rules);
    }

    internal void SavePreferences(Dictionary<string, string> rules) => Save(Rules, rules);

    public IEnumerable<string> Snapshots() => Directory.Exists(History)
        ? Directory.EnumerateFiles(History, "*.json").OrderDescending() : [];

    /// <summary>按组合标识找回带 Mod 的启动前快照；用于失败运行与上次成功运行的差异分析。</summary>
    public Snapshot? SnapshotForState(string key)
    {
        if (key is not { Length: 64 } || !key.All(Uri.IsHexDigit)) return null;
        bool Match(string path, out Snapshot? snapshot)
        {
            snapshot = null;
            try
            {
                var candidate = Load<Snapshot>(path);
                if (!candidate.IncludesMods || StateKey(candidate) != key) return false;
                snapshot = candidate;
                return true;
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
            {
                return false;
            }
        }
        var direct = Path.Combine(History, key.ToLowerInvariant() + ".json");
        if (File.Exists(direct) && Match(direct, out var known)) return known;
        foreach (var path in Snapshots())
        {
            if (Match(path, out var snapshot)) return snapshot;
        }
        return null;
    }

    public string Record(Snapshot entry)
    {
        var path = Path.Combine(History, $"{entry.Time.UtcTicks}-{Guid.NewGuid():N}.json");
        Save(path, entry);
        return path;
    }

    // Unchanged blobs may acquire another download commit after a partial update. Retain the
    // applied release, managed baseline, source eligibility and activation paths in the identity.
    // Each stored snapshot still provides its exact pinned URLs for restoring those bytes.
    internal static string StateKey(Snapshot state)
    {
        static object? Identity(string path, Artifact? file) =>
            new { Path = path.ToUpperInvariant(), file?.Blob, file?.SourcePath, Pinned = IsOid(file?.Commit ?? ""),
                file?.Sha256, file?.Id };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            state.Applied,
            Files = state.Files.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase).Select(x => Identity(x.Key, x.Value)),
            Managed = state.Managed.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase).Select(x => Identity(x.Key, x.Value))
        });
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    public string Inventory(Snapshot snapshot)
    {
        var key = StateKey(snapshot);
        var path = Path.Combine(History, key + ".json");
        if (!File.Exists(path))
        {
            // Reuse an existing legacy inventory without rewriting its history or undo files.
            foreach (var old in Snapshots().Where(f => Path.GetFileName(f).Contains('-')))
            {
                try
                {
                    var prior = Load<Snapshot>(old);
                    if (prior.IncludesMods && StateKey(prior) == key) return key;
                }
                catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException)
                {
                    // A broken old backup must not prevent creation of a fresh recovery point.
                    AppEnvironment.Log($"无法核对旧清单 {Path.GetFileName(old)} · {ex.Message}");
                }
            }
            Save(path, snapshot);
        }
        return key;
    }

    public IEnumerable<Operation> Operations()
    {
        var folder = Resolve(".sweetpotato/updates/operations", true);
        if (Directory.Exists(folder))
            foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
                yield return Load<Operation>(file);
        if (HasJournal && Load<Journal>(Pending) is { Before: { } before } journal)
            yield return new(before.Time, journal.Action, OperationResult.Pending, journal.Steps);
    }

    internal void RecordFailure(string action, List<WriteStep> steps)
    {
        var file = Resolve($".sweetpotato/updates/operations/{Guid.NewGuid():N}.json", true);
        Save(file, new Operation(DateTimeOffset.Now, action, OperationResult.Failed, steps));
    }

    public void Preserve(string path, Artifact file)
    {
        var source = Resolve(path);
        var destination = ObjectPath(file.Blob);
        if (Verified(destination, file)) return;
        var temp = destination + ".backup";
        try
        {
            File.Copy(source, temp, true);
            if (!Verified(temp, file)) throw new IOException("备份时文件发生变化 " + path);
            File.Move(temp, destination, true);
        }
        finally { File.Delete(temp); }
    }

    private void Write(string path, string? oid)
    {
        var full = Resolve(path);
        if (oid == null) { File.Delete(full); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var temp = Path.Combine(_data, "apply-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.Copy(ObjectPath(oid), temp);
            if (Hash(temp) != oid) throw new IOException("暂存文件校验失败 " + path);
            File.Move(temp, full, true);
        }
        finally { File.Delete(temp); }
    }

    // installed.json is the commit marker. A crash after the marker needs cleanup only.
    public void Recover()
    {
        if (!File.Exists(Pending)) return;
        var journal = Load<Journal>(Pending);
        var committed = Current().Revision == journal.Revision;
        if (!committed)
        {
            var unresolved = new List<string>();
            foreach (var step in journal.Steps.AsEnumerable().Reverse())
            {
                try
                {
                    var actual = Read(step.Path)?.Blob;
                    if (actual == step.Original) continue;
                    if (actual != step.Replacement) unresolved.Add(step.Path + " 已被外部修改");
                    else Write(step.Path, step.Original);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    unresolved.Add(step.Path + " " + ex.Message);
                }
            }
            if (unresolved.Count > 0)
                throw new IOException("以下文件未能撤回，已保留原件和事务记录。 " + string.Join("、", unresolved));
        }
        Finish(journal, committed);
    }

    // Replay publication idempotently after a crash. The pre-image lives in pending.json
    // until installed.json confirms that the writes were committed.
    private string Finish(Journal journal, bool committed)
    {
        var backup = "";
        if (journal.Before is { } snapshot)
        {
            var id = Guid.ParseExact(journal.Revision, "N");
            var name = $"{snapshot.Time.UtcTicks}-{id:N}.json";
            backup = Resolve(".sweetpotato/updates/history/" + name, true);
            if (committed) Save(backup, snapshot);
            var path = Resolve($".sweetpotato/updates/operations/{id:N}.json", true);
            var result = committed && journal.After != null ? Inventory(journal.After) : null;
            Save(path, new Operation(journal.After?.Time ?? DateTimeOffset.Now, journal.Action,
                committed ? OperationResult.Committed : OperationResult.RolledBack, journal.Steps, committed ? name : null,
                snapshot.Origin, result, journal.RequestedState));
        }
        File.Delete(Pending);
        return backup;
    }

    public string Commit(Installation next, List<WriteStep> steps, Action<int, string> report,
        Snapshot? before = null, string action = "", string? requestedState = null, Func<Snapshot>? verifyMods = null)
    {
        next.Revision = Guid.NewGuid().ToString("N");
        var journal = new Journal(next.Revision, steps, before, action, requestedState);
        Save(Pending, journal);
        try
        {
            var index = 0;
            foreach (var step in steps)
            {
                if (Read(step.Path)?.Blob != step.Original)
                    throw new IOException("应用前检测到外部修改 " + step.Path);
                Write(step.Path, step.Replacement);
                report(++index, step.Path);
            }
            if (verifyMods != null)
            {
                // Persist the verified result before the commit marker. Recovery can publish the
                // same transition even if the process dies before Finish writes the audit event.
                var result = verifyMods();
                next.ModStateKey = StateKey(result);
                journal = journal with { After = result };
                Save(Pending, journal);
            }
            Save(State, next);
        }
        catch (Exception ex)
        {
            Recover();
            throw new IOException("写入失败，本次变更已撤回。 " + ex.Message, ex);
        }
        try { return Finish(journal, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Files are already committed. Never tell the player to execute the plan again.
            AppEnvironment.Log("变更已应用，下一次检查时将补全历史记录 " + ex.Message);
            return before == null ? "" : Path.Combine(History, $"{before.Time.UtcTicks}-{next.Revision}.json");
        }
    }
}
