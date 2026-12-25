using System.Security.Cryptography;
using System.Text;

namespace SweetPotatoManager.Services;

/// <summary>
/// 配置文档的读取、解析、保存。保存采用“区间替换 + 重新解析校验 + 备份 + 原子替换”，
/// 仅修改的字段字面量会变化，其余字节（注释、未知键、换行、缩进）保持不变。
/// </summary>
public static class ConfigDocumentLoader
{
    public static ConfigDocument Load(ConfigFileEntry entry, ConfigOwnerInfo owner, ConfigLanguageCatalog catalog)
    {
        if (string.IsNullOrWhiteSpace(entry.FullPath) || !File.Exists(entry.FullPath))
            return new ConfigDocument { Entry = entry, Format = entry.Format, ReadOnlyReason = "文件不存在。" };

        if (entry.Format != ConfigFileFormat.ReadOnly && entry.Size > ConfigLimits.MaxLoadBytes)
        {
            return new ConfigDocument
            {
                Entry = entry,
                Format = entry.Format,
                ReadOnlyReason = entry.ReadOnlyReason ?? $"文件过大（{ConfigFormatting.FormatSize(entry.Size)}），仅列出，不载入。",
            };
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(entry.FullPath);
        }
        catch (Exception ex)
        {
            return new ConfigDocument { Entry = entry, Format = entry.Format, ReadOnlyReason = "读取失败：" + ex.Message };
        }
        var hash = SHA256.HashData(bytes);
        var decoded = Decode(bytes);
        var doc = new ConfigDocument
        {
            Entry = entry,
            Format = entry.Format,
            Text = decoded.Text,
            Preamble = decoded.Preamble,
            Encoding = decoded.Encoding,
            OriginalHash = hash,
            ReadOnlyReason = decoded.Warning,
        };

        if (doc.ReadOnlyReason == null && entry.Format == ConfigFileFormat.ReadOnly)
            doc.ReadOnlyReason = entry.ReadOnlyReason ?? "该格式仅支持只读预览。";
        if (doc.ReadOnlyReason == null)
        {
            ParseText(doc);
            if (!doc.ParseFailed)
            {
                ConfigLanguageResolver.Apply(doc, owner, catalog);
                GameContentOptions.Describe(doc);
            }
        }
        if (doc.ReadOnlyReason == null && doc.EditableFieldCount == 0)
            doc.ReadOnlyReason = "没有可编辑字段，仅只读预览。";
        return doc;
    }

    private static void ParseText(ConfigDocument doc)
    {
        switch (doc.Format)
        {
            case ConfigFileFormat.Options:
                ConfigOptions.Parse(doc);
                break;
            case ConfigFileFormat.Toml:
                ConfigToml.Parse(doc);
                break;
            case ConfigFileFormat.Json5:
                ConfigJson5.Parse(doc);
                break;
            case ConfigFileFormat.KeyValue:
                ConfigKeyValue.Parse(doc);
                break;
        }
    }

    private static bool TryEncode(ConfigFileFormat format, ConfigField field, string input, out string literal, out string error)
    {
        literal = "";
        error = "";
        return format switch
        {
            ConfigFileFormat.Options => ConfigOptions.TryEncode(field, input, out literal, out error),
            ConfigFileFormat.Toml => ConfigToml.TryEncode(field, input, out literal, out error),
            ConfigFileFormat.Json5 => ConfigJson5.TryEncode(field, input, out literal, out error),
            ConfigFileFormat.KeyValue => ConfigKeyValue.TryEncode(field, input, out literal, out error),
            _ => FailEncode(out literal, out error),
        };
    }

    private static bool FailEncode(out string literal, out string error)
    {
        literal = "";
        error = "当前格式不支持写回";
        return false;
    }

    // ---------- 编码/解码 ----------

    private readonly record struct DecodeResult(string Text, byte[] Preamble, Encoding Encoding, string? Warning);

    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];
    private static readonly byte[] Utf16LeBom = [0xFF, 0xFE];
    private static readonly byte[] Utf16BeBom = [0xFE, 0xFF];

    private static DecodeResult Decode(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            var strict = new UTF8Encoding(false, true);
            try
            {
                return new DecodeResult(strict.GetString(bytes, 3, bytes.Length - 3), [.. Utf8Bom], new UTF8Encoding(false), null);
            }
            catch (DecoderFallbackException)
            {
                return new DecodeResult(Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3), [], new UTF8Encoding(false),
                    "文件不是有效的 UTF-8 编码，仅只读预览。");
            }
        }
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
        {
            var utf32 = new UTF32Encoding(false, false, true);
            try
            {
                return new DecodeResult(utf32.GetString(bytes, 4, bytes.Length - 4), [0xFF, 0xFE, 0x00, 0x00], new UTF32Encoding(false, false),
                    "UTF-32 编码暂不支持写回，仅只读预览。");
            }
            catch (DecoderFallbackException)
            {
                return new DecodeResult(Encoding.UTF32.GetString(bytes, 4, bytes.Length - 4), [], new UTF32Encoding(false, false),
                    "文件编码无法识别，仅只读预览。");
            }
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            var strict = new UnicodeEncoding(true, false, true);
            try
            {
                return new DecodeResult(strict.GetString(bytes, 2, bytes.Length - 2), [.. Utf16BeBom], new UnicodeEncoding(true, false), null);
            }
            catch (DecoderFallbackException)
            {
                return new DecodeResult(Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2), [], new UnicodeEncoding(true, false),
                    "文件不是有效的 UTF-16 编码，仅只读预览。");
            }
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            var strict = new UnicodeEncoding(false, false, true);
            try
            {
                return new DecodeResult(strict.GetString(bytes, 2, bytes.Length - 2), [.. Utf16LeBom], new UnicodeEncoding(false, false), null);
            }
            catch (DecoderFallbackException)
            {
                return new DecodeResult(Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2), [], new UnicodeEncoding(false, false),
                    "文件不是有效的 UTF-16 编码，仅只读预览。");
            }
        }

        var utf8Strict = new UTF8Encoding(false, true);
        try
        {
            var text = utf8Strict.GetString(bytes);
            if (text.Contains('\0'))
                return new DecodeResult(text.Replace("\0", ""), [], new UTF8Encoding(false), "文件包含空字符（疑似二进制），仅只读预览。");
            return new DecodeResult(text, [], new UTF8Encoding(false), null);
        }
        catch (DecoderFallbackException)
        {
            return new DecodeResult(Encoding.UTF8.GetString(bytes), [], new UTF8Encoding(false),
                "文件不是有效的 UTF-8 编码，仅只读预览。");
        }
    }

    private static byte[] EncodeBytes(ConfigDocument doc, string text)
    {
        var body = doc.Encoding.GetBytes(text);
        if (doc.Preamble.Length == 0) return body;
        var result = new byte[doc.Preamble.Length + body.Length];
        Buffer.BlockCopy(doc.Preamble, 0, result, 0, doc.Preamble.Length);
        Buffer.BlockCopy(body, 0, result, doc.Preamble.Length, body.Length);
        return result;
    }

    // ---------- 保存 ----------

    /// <summary>
    /// inputs：字段序号 → 控件当前输入文本（所有可编辑字段都可传入，未变化的自动忽略）。
    /// 调用方需在游戏运行/启动时自行禁止调用。
    /// </summary>
    public static ConfigSaveResult Save(ConfigDocument doc, IReadOnlyDictionary<int, string> inputs, string backupDirectory)
    {
        try
        {
            if (doc.ReadOnlyReason != null)
                return Failure("当前配置为只读，不能保存：" + doc.ReadOnlyReason);
            if (doc.ParseFailed)
                return Failure("当前配置解析失败，仅只读预览。");
            if (string.IsNullOrWhiteSpace(doc.Entry.FullPath) || !File.Exists(doc.Entry.FullPath))
                return Failure("配置文件已不存在，请重新读取。");

            var edits = new List<ConfigEdit>();
            foreach (var field in doc.Fields)
            {
                if (!field.Editable) continue;
                if (!inputs.TryGetValue(field.Index, out var rawInput) || rawInput == null) continue;
                var input = field.Kind is ConfigValueKind.Integer or ConfigValueKind.Float ? rawInput.Trim() : rawInput;
                if (string.Equals(input, field.Value, StringComparison.Ordinal)) continue;
                if (!TryEncode(doc.Format, field, input, out var literal, out var error))
                    return Failure($"字段「{field.FullPath}」无法保存：{error}");
                if (string.Equals(literal, field.RawLiteral, StringComparison.Ordinal)) continue;
                if (field.ValueStart < 0 || field.ValueEnd > doc.Text.Length || field.ValueEnd < field.ValueStart ||
                    !doc.Text.AsSpan(field.ValueStart, field.ValueEnd - field.ValueStart).SequenceEqual(field.RawLiteral.AsSpan()))
                    return Failure($"字段「{field.FullPath}」的原始位置校验失败，已停止写入。请重新读取。");
                edits.Add(new ConfigEdit { Field = field, NewLiteral = literal, Input = input });
            }
            if (edits.Count == 0)
                return new ConfigSaveResult { Success = false, NoChanges = true, Message = "没有检测到修改。" };

            var builder = new StringBuilder(doc.Text);
            foreach (var edit in edits.OrderByDescending(e => e.Field.ValueStart))
                builder.Remove(edit.Field.ValueStart, edit.Field.ValueEnd - edit.Field.ValueStart).Insert(edit.Field.ValueStart, edit.NewLiteral);
            var newText = builder.ToString();

            // 重新解析：结构、字段顺序、未修改字段字面量必须与保存前完全一致。
            var check = new ConfigDocument
            {
                Entry = doc.Entry,
                Format = doc.Format,
                Text = newText,
                Preamble = doc.Preamble,
                Encoding = doc.Encoding,
                OriginalHash = doc.OriginalHash,
            };
            ParseText(check);
            if (check.ParseFailed)
                return Failure("写入前校验失败：修改后的内容无法重新解析，原文件未改动。" + (check.ReadOnlyReason ?? ""));
            if (check.Fields.Count != doc.Fields.Count || check.Groups.Count != doc.Groups.Count)
                return Failure("写入前校验失败：字段或分组数量发生变化，原文件未改动。");
            for (var i = 0; i < doc.Groups.Count; i++)
            {
                if (!string.Equals(doc.Groups[i].Key, check.Groups[i].Key, StringComparison.Ordinal) || doc.Groups[i].Fields.Count != check.Groups[i].Fields.Count)
                    return Failure("写入前校验失败：分组结构发生变化，原文件未改动。");
            }
            var edited = edits.ToDictionary(e => e.Field.Index);
            for (var i = 0; i < doc.Fields.Count; i++)
            {
                var before = doc.Fields[i];
                var after = check.Fields[i];
                var expectedLiteral = edited.TryGetValue(i, out var edit) ? edit.NewLiteral : before.RawLiteral;
                if (!string.Equals(before.FullPath, after.FullPath, StringComparison.Ordinal) ||
                    !string.Equals(before.GroupKey, after.GroupKey, StringComparison.Ordinal) ||
                    !string.Equals(after.RawLiteral, expectedLiteral, StringComparison.Ordinal))
                {
                    var mismatch = FirstDifference(after.RawLiteral, expectedLiteral);
                    return Failure($"写入前校验失败：字段「{before.FullPath}」的写回结果不符合预期（组 {before.GroupKey}->{after.GroupKey}，路径 {before.FullPath}->{after.FullPath}，期望长 {expectedLiteral.Length} / 实际长 {after.RawLiteral.Length}，差异位置 {mismatch}），原文件未改动。");
                }
            }
            check.Warnings.Clear();
            if (check.ReadOnlyReason != null)
                return Failure("写入前校验失败：修改后的内容失去可编辑性，原文件未改动。");

            // 写盘前检查外部修改。
            var path = doc.Entry.FullPath;
            var current = File.ReadAllBytes(path);
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(current), doc.OriginalHash))
                return Failure("文件已被外部修改，已停止覆盖。请点击「重新读取」后再编辑。");

            var newBytes = EncodeBytes(doc, newText);
            var roundTrip = doc.Encoding.GetString(newBytes, doc.Preamble.Length, newBytes.Length - doc.Preamble.Length);
            if (!string.Equals(roundTrip, newText, StringComparison.Ordinal))
                return Failure("写入前校验失败：内容包含无法用原编码表示的字符，原文件未改动。");

            string? backup = null;
            var temp = path + ".spcm.tmp";
            try
            {
                if (!string.IsNullOrWhiteSpace(backupDirectory))
                {
                    Directory.CreateDirectory(backupDirectory);
                    var baseName = Path.GetFileName(path);
                    for (var attempt = 0; attempt < 5 && backup == null; attempt++)
                    {
                        var candidate = Path.Combine(backupDirectory,
                            baseName + "." + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + (attempt == 0 ? "" : "-" + attempt) + ".bak");
                        if (File.Exists(candidate)) continue;
                        File.Copy(path, candidate, false);
                        backup = candidate;
                    }
                    if (backup == null) return Failure("无法创建备份文件，已取消保存。");
                }

                File.WriteAllBytes(temp, newBytes);
                var written = File.ReadAllBytes(temp);
                if (!written.AsSpan().SequenceEqual(newBytes))
                    return Failure("临时文件写入校验失败，原文件未改动。");

                var finalBytes = File.ReadAllBytes(path);
                if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(finalBytes), doc.OriginalHash))
                    return Failure("文件在保存期间被外部修改，已停止覆盖。请重新读取后再编辑。");

                File.Move(temp, path, true);
                return new ConfigSaveResult
                {
                    Success = true,
                    Message = "已保存并通过解析与写回校验；将在下次启动游戏时生效。",
                    BackupPath = backup,
                };
            }
            catch (Exception ex)
            {
                return Failure("保存失败，原文件保持不变：" + ex.Message);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }
        catch (Exception ex)
        {
            return Failure("保存失败，原文件保持不变：" + ex.Message);
        }
    }

    private static ConfigSaveResult Failure(string message) => new() { Success = false, Message = message };

    private static int FirstDifference(string a, string b)
    {
        var count = Math.Min(a.Length, b.Length);
        for (var i = 0; i < count; i++) if (a[i] != b[i]) return i;
        return a.Length == b.Length ? -1 : count;
    }
}
