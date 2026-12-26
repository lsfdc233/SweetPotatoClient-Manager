namespace SweetPotatoManager.Services;

/// <summary>保留首次编辑的文档及其原始哈希，禁止将旧字段索引套用到外部更新后的文档。</summary>
internal sealed class ConfigDrafts
{
    private sealed record Draft(ConfigDocument Source, Dictionary<int, string> Values);
    private readonly Dictionary<string, Draft> _files = new(StringComparer.OrdinalIgnoreCase);
    public int Count => _files.Values.Sum(d => d.Values.Count);
    public ConfigDocument[] Documents => _files.Values.Select(d => d.Source).ToArray();

    public ConfigDocument? Original(ConfigFileEntry entry) => _files.GetValueOrDefault(entry.FullPath)?.Source;
    public int CountIn(ConfigDocument doc) => _files.GetValueOrDefault(doc.Entry.FullPath)?.Values.Count ?? 0;
    public string Value(ConfigDocument doc, ConfigField field) =>
        _files.GetValueOrDefault(doc.Entry.FullPath)?.Values.GetValueOrDefault(field.Index) ?? field.Value;

    public void Set(ConfigDocument doc, ConfigField field, string value)
    {
        if (!doc.IsEditable || !field.Editable) return;
        var path = doc.Entry.FullPath;
        if (!_files.TryGetValue(path, out var draft))
        {
            if (value == field.Value) return;
            _files.Add(path, draft = new Draft(doc, []));
        }
        if (!ReferenceEquals(draft.Source, doc)) throw new InvalidOperationException("配置文件原件已改变。");
        if (value != field.Value) draft.Values[field.Index] = value;
        else draft.Values.Remove(field.Index);
        if (draft.Values.Count == 0) _files.Remove(path);
    }

    public void Discard(ConfigDocument doc) => _files.Remove(doc.Entry.FullPath);

    public async Task<ConfigSaveResult> SaveAsync(ConfigDocument doc, string backupDirectory)
    {
        if (!_files.TryGetValue(doc.Entry.FullPath, out var draft) || !ReferenceEquals(doc, draft.Source))
            return new ConfigSaveResult { NoChanges = true, Message = "没有待保存的修改。" };
        var inputs = new Dictionary<int, string>(draft.Values);
        if (doc.Format == ConfigFileFormat.Options)
        {
            foreach (var field in doc.Fields)
            {
                if (!inputs.TryGetValue(field.Index, out var value) ||
                    GameContentOptions.Definition(field) is not { } definition) continue;
                if (!GameContentOptions.TryNormalize(definition, field, value, out var normalized, out var error))
                    return new ConfigSaveResult { Message = $"「{definition.Label}」{error}" };
                inputs[field.Index] = normalized;
            }
        }
        var result = await Task.Run(() => ConfigDocumentLoader.Save(doc, inputs, backupDirectory));
        if (result.Success || result.NoChanges) Discard(doc);
        return result;
    }
}
