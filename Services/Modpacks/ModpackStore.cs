using System.Security.Cryptography;
using System.Text.Json;
using SweetPotatoManager.Services.Updates;

namespace SweetPotatoManager.Services.Modpacks;

/// <summary>
/// 整合包数据目录（.sweetpotato/modpacks）：统一清单、内容寻址缓存、文件归属记录。
/// 缓存以校验值为键，只有通过大小与全部已知哈希核对的内容才会被放入；
/// 实际安装仍把内容交给 UpdateStore 的对象库与事务，以复用原件备份、历史与恢复。
/// </summary>
public sealed class ModpackStore
{
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private readonly UpdateStore _updates;
    private readonly object _gate = new();
    private readonly Dictionary<string, (long Length, long Ticks, bool Valid)> _verified = new(Paths);

    public string Root { get; }
    public string Data { get; }
    public string ManifestsDir => Path.Combine(Data, "manifests");
    private string StateFile => Path.Combine(Data, "state.json");
    private string PendingStateFile => Path.Combine(Data, "pending-state.json");

    public ModpackStore(UpdateStore updates)
    {
        _updates = updates;
        Root = updates.Root;
        Data = updates.Resolve(".sweetpotato/modpacks", true);
    }

    public string CachePath(string key)
    {
        var parts = key.Split(':', 2);
        if (parts.Length != 2 || parts[1].Length == 0) throw new InvalidDataException("无效的缓存键 " + key);
        var (algo, length) = parts[0] switch
        {
            "sha1" => ("sha1", 40),
            "sha256" => ("sha256", 64),
            "sha512" => ("sha512", 128),
            _ => throw new InvalidDataException("无效的缓存键 " + key)
        };
        if (!ModpackHashes.IsHex(parts[1], length)) throw new InvalidDataException("无效的缓存键 " + key);
        return _updates.Resolve($".sweetpotato/modpacks/cache/{algo}/{parts[1].ToLowerInvariant()}", true);
    }

    /// <summary>返回通过大小与哈希校验的缓存路径；损坏的缓存会被移除并重新获取。</summary>
    public bool TryVerifiedCache(ModpackFile file, out string path)
    {
        path = "";
        var key = ModpackPaths.TryCacheKey(file);
        if (key == null) return false;
        var candidate = CachePath(key);
        if (!File.Exists(candidate)) return false;
        var info = new FileInfo(candidate);
        lock (_gate)
        {
            if (_verified.TryGetValue(candidate, out var prior) &&
                prior.Length == info.Length && prior.Ticks == info.LastWriteTimeUtc.Ticks)
            {
                if (prior.Valid) path = candidate;
                return prior.Valid;
            }
        }
        var valid = false;
        try
        {
            var digest = ModpackHashes.Read(candidate);
            valid = ModpackHashes.Check(file, digest) == null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            AppEnvironment.Log("读取整合包缓存失败 " + ex.Message);
        }
        Remember(candidate, valid);
        if (valid)
        {
            path = candidate;
            return true;
        }
        AppEnvironment.Log("整合包缓存校验失败，将重新获取：" + file.Path);
        try { File.Delete(candidate); } catch { /* 下次写入时覆盖 */ }
        return false;
    }

    /// <summary>把已下载/复用的本地文件按清单哈希校验后放入缓存，并补全 SHA-256。</summary>
    public string Admit(ModpackFile file, string sourcePath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var digest = ModpackHashes.Read(sourcePath, ct);
        var issue = ModpackHashes.Check(file, digest);
        if (issue != null) throw new InvalidDataException($"{file.Path} 校验失败：{issue}");
        file.Sha256 ??= digest.Sha256;
        file.Size ??= digest.Size;
        var key = ModpackPaths.CacheKey(file);
        var destination = CachePath(key);
        if (File.Exists(destination))
        {
            try
            {
                if (ModpackHashes.Check(file, ModpackHashes.Read(destination, ct)) == null)
                {
                    Remember(destination, true);
                    return destination;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                AppEnvironment.Log("现有整合包缓存无法读取：" + ex.Message);
            }
        }
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(sourcePath, temp, true);
            var copied = ModpackHashes.Read(temp, ct);
            if (ModpackHashes.Check(file, copied) != null) throw new IOException("写入缓存后校验失败 " + file.Path);
            File.Move(temp, destination, true);
            Remember(destination, true);
            return destination;
        }
        finally
        {
            try { File.Delete(temp); } catch { /* 已移动或无需清理 */ }
        }
    }

    /// <summary>读取 ZIP 覆盖层条目，计算 SHA-256 与大小后写入缓存；用于离线可重放的覆盖文件。</summary>
    public string StoreStream(Stream input, long maxBytes, CancellationToken ct, out long size, out string sha256)
    {
        var tempDir = Path.Combine(Data, "cache", "tmp");
        Directory.CreateDirectory(tempDir);
        var temp = Path.Combine(tempDir, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[1 << 16];
                long total = 0;
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    total += read;
                    if (total > maxBytes) throw new InvalidDataException($"覆盖层文件超过大小上限（{ModpackPaths.SizeText(maxBytes)}）");
                    hash.AppendData(buffer, 0, read);
                    output.Write(buffer, 0, read);
                }
                output.Flush(true);
                size = total;
                sha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
            }
            var destination = CachePath("sha256:" + sha256);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (!File.Exists(destination)) File.Move(temp, destination, true);
            Remember(destination, true);
            return destination;
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* 忽略清理失败 */ }
        }
    }

    private void Remember(string path, bool valid)
    {
        try
        {
            var info = new FileInfo(path);
            lock (_gate) _verified[path] = (info.Length, info.LastWriteTimeUtc.Ticks, valid);
        }
        catch (IOException)
        {
            // 记录失败只影响是否重复校验。
        }
    }

    public void SaveManifest(ModpackManifest manifest)
    {
        if (manifest.Id.Length == 0 || manifest.Id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw new InvalidDataException("整合包标识无效");
        Directory.CreateDirectory(ManifestsDir);
        UpdateStore.Save(Path.Combine(ManifestsDir, manifest.Id + ".json"), manifest);
    }

    public ModpackManifest? LoadManifest(string id)
    {
        if (id.Length == 0 || id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))) return null;
        var path = Path.Combine(ManifestsDir, id + ".json");
        return File.Exists(path) ? UpdateStore.Load<ModpackManifest>(path) : null;
    }

    public ModpackState LoadState()
    {
        PromotePendingState();
        if (!File.Exists(StateFile)) return new();
        try
        {
            var state = UpdateStore.Load<ModpackState>(StateFile);
            state.Files = new(state.Files ?? new(), Paths);
            foreach (var key in state.Files.Where(x => x.Value == null).Select(x => x.Key).ToArray())
                state.Files.Remove(key);
            return state;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException)
        {
            AppEnvironment.Log("无法读取整合包归属记录，将按个人文件处理：" + ex.Message);
            try { File.Copy(StateFile, StateFile + ".corrupt", true); } catch { /* 忽略 */ }
            return new();
        }
    }

    public void SaveState(ModpackState state) => UpdateStore.Save(StateFile, state);

    public void PreparePendingState(ModpackState state, string baselineRevision, IReadOnlyDictionary<string, string?> expectedAfter)
    {
        UpdateStore.Save(PendingStateFile, new ModpackPendingState
        {
            BaselineRevision = baselineRevision,
            State = state,
            Expected = expectedAfter.ToDictionary(x => x.Key, x => x.Value, Paths)
        });
    }

    public void CommitPendingState(ModpackState state)
    {
        SaveState(state);
        try { if (File.Exists(PendingStateFile)) File.Delete(PendingStateFile); }
        catch (IOException ex) { AppEnvironment.Log("删除整合包归属预写记录失败：" + ex.Message); }
    }

    public void DiscardPendingState()
    {
        try { if (File.Exists(PendingStateFile)) File.Delete(PendingStateFile); }
        catch (IOException ex) { AppEnvironment.Log("删除整合包归属预写记录失败：" + ex.Message); }
    }

    private void PromotePendingState()
    {
        if (!File.Exists(PendingStateFile)) return;
        try
        {
            var pending = UpdateStore.Load<ModpackPendingState>(PendingStateFile);
            pending.Expected ??= new();
            var current = _updates.Current();
            bool Matches(string path, string? expected)
            {
                try { return string.Equals(_updates.Read(path)?.Blob, expected, StringComparison.OrdinalIgnoreCase); }
                catch (Exception ex) when (ex is not OperationCanceledException) { return false; }
            }
            if (current.Revision != pending.BaselineRevision && pending.Expected.All(x => Matches(x.Key, x.Value)))
            {
                pending.State ??= new();
                pending.State.Files = new(pending.State.Files ?? new(), Paths);
                foreach (var key in pending.State.Files.Where(x => x.Value == null).Select(x => x.Key).ToArray())
                    pending.State.Files.Remove(key);
                SaveState(pending.State);
                AppEnvironment.Log("已补全上次整合包导入的归属记录。");
            }
            File.Delete(PendingStateFile);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            AppEnvironment.Log("处理整合包归属预写记录失败：" + ex.Message);
        }
    }
}
