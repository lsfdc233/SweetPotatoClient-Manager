using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SweetPotatoManager.Services.Git;

namespace SweetPotatoManager.Services.Updates;

public sealed record Snapshot(string Name, DateTimeOffset Time, bool IncludesMods, string Applied,
    Dictionary<string, Artifact?> Files, Dictionary<string, Artifact> Managed);
public sealed record WriteStep(string Path, string? Original, string? Replacement);
public sealed record Journal(string Revision, List<WriteStep> Steps);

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

    private static void Save<T>(string file, T value)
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
    public string Record(Snapshot entry)
    {
        var path = Path.Combine(History, $"{entry.Time.UtcTicks}-{Guid.NewGuid():N}.json");
        Save(path, entry);
        return path;
    }

    public void Inventory(Snapshot snapshot)
    {
        var file = Path.Combine(_data, "inventory.json");
        if (File.Exists(file))
        {
            var before = Load<Snapshot>(file);
            if (snapshot.Files.Count == before.Files.Count &&
                snapshot.Files.All(x => before.Files.GetValueOrDefault(x.Key)?.Blob == x.Value?.Blob)) return;
        }
        Record(snapshot);
        Save(file, snapshot);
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
        if (Current().Revision != journal.Revision)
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
        File.Delete(Pending);
    }

    public void Commit(Installation next, List<WriteStep> steps, Action<int, string> report)
    {
        next.Revision = Guid.NewGuid().ToString("N");
        Save(Pending, new Journal(next.Revision, steps));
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
            Save(State, next);
        }
        catch (Exception ex)
        {
            Recover();
            throw new IOException("写入失败，本次变更已撤回。 " + ex.Message, ex);
        }
        try { File.Delete(Pending); }
        catch (IOException) { /* The revision marker makes cleanup safe on the next check. */ }
    }
}
