using System.Text.Json;

namespace SweetPotatoManager.Services.Updates;

public sealed record GitNote(string Sha, string Message, string[] Paths)
{
    public string Title => Message.Split(['\r', '\n'], 2)[0];
    public Uri Link => new($"{AppInfo.ClientRepositoryGit[..^4]}/commit/{Sha}");

    public static GitNote? Read(JsonElement entry)
    {
        var sha = entry.GetProperty("sha").GetString() ?? "";
        var message = entry.GetProperty("commit").GetProperty("message").GetString();
        if (!UpdateStore.IsOid(sha) || string.IsNullOrWhiteSpace(message)) return null;
        var paths = new HashSet<string>(StringComparer.Ordinal);
        if (entry.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
        {
            foreach (var file in files.EnumerateArray())
            {
                if (!file.TryGetProperty("filename", out var name) || string.IsNullOrWhiteSpace(name.GetString()))
                    return new(sha, message, []);
                paths.Add(name.GetString()!);
                if (file.TryGetProperty("previous_filename", out var previous) && previous.GetString() is { Length: > 0 } old)
                    paths.Add(old);
                else if (file.TryGetProperty("status", out var status) && status.GetString() == "renamed")
                    return new(sha, message, []);
            }
        }
        return new(sha, message, paths.ToArray());
    }

    // Never infer attribution from a file stem, a similarity pair, or words in a commit message.
    public static void Assign(UpdatePlan plan, IEnumerable<GitNote> notes)
    {
        var rows = plan.Items.Where(x => !x.Personal)
            .ToLookup(x => x.Desired?.SourcePath ?? x.Before!, StringComparer.Ordinal);
        foreach (var note in notes.DistinctBy(x => x.Sha))
        {
            plan.Notes.Add(note);
            var matches = note.Paths.Length == 1 ? rows[note.Paths[0]].ToArray() : [];
            if (matches.Length == 1) matches[0].Notes.Add(note);
            else plan.Overview.Add(note);
        }
    }
}

public interface IReleaseNotes
{
    Task<IReadOnlyList<GitNote>> NotesAsync(string from, string target, CancellationToken ct);
}
