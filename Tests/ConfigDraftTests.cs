using SweetPotatoManager.Services;

internal static class ConfigDraftTests
{
    public static void Run(string root, Action<bool, string> check)
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "options.txt");
        var backup = Path.Combine(root, "backup");
        File.WriteAllText(path, "fullscreen:false\nrenderDistance:12\ncustom:untouched\n");
        var doc = GameContentOptions.Load(path).Document;
        var full = doc.Fields.Single(f => f.Key == "fullscreen");
        var distance = doc.Fields.Single(f => f.Key == "renderDistance");
        var common = GameContentOptions.ForDocument(doc);
        check(full.DisplayName == "全屏模式" && common.Groups.SelectMany(g => g.Entries).Any(x => x.Field == full),
            "Chinese option aliases and the common view use the same original field");
        var drafts = new ConfigDrafts();
        drafts.Set(doc, full, "true");
        var other = new ConfigFileEntry { FullPath = Path.Combine(root, "second.toml"), Format = ConfigFileFormat.Toml };
        File.WriteAllText(other.FullPath, "enabled = true\n");
        var second = ConfigDocumentLoader.Load(other, new ConfigOwnerInfo(), new ConfigLanguageCatalog());
        drafts.Set(second, second.Fields[0], "false");
        check(drafts.Count == 2 && drafts.Original(doc.Entry) == doc && drafts.Value(doc, full) == "true",
            "switching files retains drafts independently even at the same field index");
        drafts.Set(doc, full, "false");
        check(drafts.Count == 1 && drafts.Original(doc.Entry) == null, "reverting the last edit removes just its draft");
        drafts.Set(doc, distance, "999");
        check(!drafts.SaveAsync(doc, backup).GetAwaiter().GetResult().Success && drafts.Count == 2,
            "invalid common option cannot bypass validation or lose its draft");
        drafts.Set(doc, distance, "16");
        // A regular file cannot serve as the backup directory. Retry the same draft after fixing it.
        check(!drafts.SaveAsync(doc, other.FullPath).GetAwaiter().GetResult().Success &&
            drafts.Count == 2 && drafts.Value(doc, distance) == "16" &&
            File.ReadAllText(path).Contains("renderDistance:12"),
            "backup failure preserves both drafts and leaves the target unchanged");
        File.AppendAllText(other.FullPath, "# external change\n");
        check(drafts.SaveAsync(doc, backup).GetAwaiter().GetResult().Success &&
            File.ReadAllText(path).Contains("renderDistance:16") && File.ReadAllText(path).Contains("custom:untouched"),
            "common options save through the backed-up lossless writer");
        check(!drafts.SaveAsync(second, backup).GetAwaiter().GetResult().Success && drafts.Count == 1 &&
            drafts.Value(second, second.Fields[0]) == "false" && File.ReadAllText(other.FullPath).Contains("# external change"),
            "external conflict keeps the failed draft and the externally modified file");
        drafts.Discard(second);
        check(drafts.Count == 0 && drafts.Documents.Length == 0, "explicit discard clears the remaining draft");

        File.WriteAllText(path, "soundCategory_music:1\nsoundCategory_master:0.8\nrenderDistance:12\n");
        var audio = GameContentOptions.Load(path).Document;
        var music = audio.Fields.Single(f => f.Key == "soundCategory_music");
        check(GameContentOptions.Definition(music)?.Editor == GameContentOptionEditor.Volume &&
              audio.Fields.Single(f => f.Key == "renderDistance").Kind == ConfigValueKind.Integer,
            "volume endpoints use fractional values without changing integer settings");
        drafts.Set(audio, music, "1.1");
        check(!drafts.SaveAsync(audio, backup).GetAwaiter().GetResult().Success && drafts.Count == 1,
            "volume beyond 100 percent retains draft and rejects save");
        drafts.Set(audio, music, "0.3");
        check(drafts.SaveAsync(audio, backup).GetAwaiter().GetResult().Success &&
              File.ReadAllText(path) == "soundCategory_music:0.3\nsoundCategory_master:0.8\nrenderDistance:12\n",
            "saving 30 percent music preserves other settings");
    }
}
