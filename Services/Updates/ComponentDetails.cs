using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SweetPotatoManager.Services.Updates;

public sealed record ComponentDetails(string Title, string Version, byte[]? Icon = null)
{
    public static void Load(UpdatePlan plan, UpdateStore store, CancellationToken ct)
    {
        foreach (var item in plan.Items)
        {
            ct.ThrowIfCancellationRequested();
            var artifact = item.Desired ?? item.Local;
            var info = FromName(item.Name, artifact);
            if (item.Desired != null && item.Desired.Blob != item.Local?.Blob)
                item.Cached = UpdateStore.Verified(store.ObjectPath(item.Desired.Blob), item.Desired);
            if (Planner.Mod(item.Name) && artifact != null)
            {
                var path = item.Before != null && item.Local?.Blob == artifact.Blob
                    ? store.Resolve(item.Before) : store.ObjectPath(artifact.Blob);
                if (File.Exists(path))
                {
                    try { info = FromJar(path, info); }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                        JsonException or InvalidOperationException or ArgumentException or RegexMatchTimeoutException)
                    {
                        // Labels and icons are optional. Never make an unreadable descriptor block recovery.
                    }
                }
            }
            item.Info = info;
        }
        foreach (var item in plan.Items.Where(x => x.Kind == Change.Add && x.Counterpart != null))
        {
            var prior = item.Counterpart!.Info;
            item.Info = item.Info with { Icon = item.Info.Icon ?? prior.Icon,
                Title = item.Desired?.DisplayName ?? prior.Title };
        }
    }

    public static ComponentDetails FromName(string path, Artifact? file)
    {
        if (!Planner.Mod(path)) return new(Path.GetFileName(path), Path.GetDirectoryName(path) ?? "");
        var stem = Path.GetFileNameWithoutExtension(Planner.EnabledPath(path));
        var name = Regex.Replace(stem, @"^(?:\[[^\]]+\]|【[^】]+】)\s*", "");
        var versions = Regex.Matches(name, @"(?:^|[-_+ ])v?(\d+(?:\.\d+)+(?:-(?:alpha|beta|rc)(?:\d+)?(?:\.\d+)*)?)",
            RegexOptions.IgnoreCase);
        var version = file?.Version;
        if (versions.Count != 0)
        {
            var candidates = versions.Select(x => x.Groups[1].Value).ToArray();
            version ??= candidates[^1];
            if (versions[0].Index > 0) name = name[..versions[0].Index];
            name = Regex.Replace(name, @"[-_]mc\d+\.\d+(?:\.\d+)?$", "", RegexOptions.IgnoreCase);
        }
        name = Regex.Replace(name, @"[-_](neoforge|forge|fabric|mc)$", "", RegexOptions.IgnoreCase);
        name = Regex.Replace(name, @"[-_]+", " ").Trim();
        if (name.Length == 0) name = stem;
        if (name.Length > 0) name = char.ToUpperInvariant(name[0]) + name[1..];
        return new(string.IsNullOrWhiteSpace(file?.DisplayName) ? name : file.DisplayName,
            string.IsNullOrWhiteSpace(version) ? "版本未知" : version);
    }

    private static ComponentDetails FromJar(string path, ComponentDetails fallback)
    {
        using var zip = ZipFile.OpenRead(path);
        string? Text(string entry)
        {
            if (zip.GetEntry(entry) is not { Length: > 0 and <= 262144 } file) return null;
            using var stream = file.Open();
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        string? title = null, version = null, logo = null;
        if ((Text("META-INF/neoforge.mods.toml") ?? Text("META-INF/mods.toml")) is { } toml)
        {
            var block = toml.Split("[[mods]]", StringSplitOptions.None);
            if (block.Length == 2)
            {
                var section = block[1].Split("[[", 2)[0];
                string? Value(string key)
                {
                    var match = Regex.Match(section, "(?m)^[ \\t]*" + key + "[ \\t]*=[ \\t]*[\"']([^\"'\\r\\n]+)",
                        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
                    return match.Success ? match.Groups[1].Value : null;
                }
                title = Value("displayName");
                version = Value("version");
                logo = Value("logoFile");
            }
        }
        else if (Text("fabric.mod.json") is { } json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("name", out var name)) title = name.GetString();
            if (root.TryGetProperty("version", out var v)) version = v.GetString();
            if (root.TryGetProperty("icon", out var image))
            {
                if (image.ValueKind == JsonValueKind.String) logo = image.GetString();
                else if (image.ValueKind == JsonValueKind.Object)
                    logo = image.EnumerateObject().Select(x => x.Value.GetString()).FirstOrDefault();
            }
        }
        if (version?.Contains("${") == true)
            version = Text("META-INF/MANIFEST.MF")?.Split('\n')
                .FirstOrDefault(x => x.StartsWith("Implementation-Version: "))?[24..].Trim();
        byte[]? icon = null;
        if (logo != null && zip.GetEntry(logo.TrimStart('/')) is { Length: > 0 and <= 524288 } entry)
        {
            using var stream = entry.Open();
            icon = new byte[entry.Length];
            stream.ReadExactly(icon);
        }
        return new(string.IsNullOrWhiteSpace(title) ? fallback.Title : title,
            string.IsNullOrWhiteSpace(version) ? fallback.Version : version, icon);
    }
}
