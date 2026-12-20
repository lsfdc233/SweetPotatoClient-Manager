using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SweetPotatoManager.Services;

/// <summary>
/// 行式键值配置（.properties / .cfg / .conf / .ini）：支持 key=value、[section]、Forge 旧式
/// “general { B:key=value }” 块。逐行记录值区间，写回只替换值字面量，注释、空行与未知行保持原样。
/// 多行列表值（&lt; ... &gt;）仅只读展示。
/// </summary>
public static partial class ConfigKeyValue
{
    public static bool Parse(ConfigDocument doc)
    {
        var ext = Path.GetExtension(doc.Entry.FileName).ToLowerInvariant();
        var isProperties = ext == ".properties";
        var isIni = ext == ".ini";
        var blockFormat = ext is ".cfg" or ".conf" or ".ini";
        var text = doc.Text;
        var lines = new List<(int Start, int End)>();
        for (var pos = 0; pos <= text.Length;)
        {
            var end = pos;
            while (end < text.Length && text[end] != '\r' && text[end] != '\n') end++;
            lines.Add((pos, end));
            if (end >= text.Length) break;
            pos = end + 1;
            if (text[end] == '\r' && pos < text.Length && text[pos] == '\n') pos++;
        }

        var groupStack = new List<string>();
        var pending = new List<(int Line, string Text)>();
        var count = 0;
        var truncated = false;
        var warned = 0;

        for (var i = 0; i < lines.Count; i++)
        {
            var (ls, le) = lines[i];
            var p = ls;
            while (p < le && (text[p] == ' ' || text[p] == '\t')) p++;
            if (p >= le) continue;
            var first = text[p];
            if (first == '#' || first == ';' || (first == '!' && isProperties))
            {
                pending.Add((i, text[(p + 1)..le].Trim()));
                continue;
            }
            var lineText = text[ls..le];
            var trimmed = lineText.Trim();
            if (trimmed.Length == 0) continue;

            if (trimmed == "}")
            {
                if (groupStack.Count > 0) groupStack.RemoveAt(groupStack.Count - 1);
                pending.Clear();
                continue;
            }
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']') && trimmed.Length > 2 && !isProperties)
            {
                var section = trimmed[1..^1].Trim();
                groupStack.Clear();
                if (section.Length > 0) groupStack.Add(section);
                pending.Clear();
                continue;
            }
            if (blockFormat && trimmed.EndsWith('{') && trimmed.Length > 1)
            {
                var brace = trimmed.LastIndexOf('{');
                var name = trimmed[..brace].Trim();
                if (name.Length > 0 && !name.Contains('=') && !name.Contains(':'))
                {
                    groupStack.Add(UnquoteKey(name));
                    pending.Clear();
                    continue;
                }
            }

            var comment = TakeAdjacentComments(pending, i);
            pending.Clear();
            var groupPath = string.Join(".", groupStack);

            if (blockFormat)
            {
                var typed = ForgeTypedPattern().Match(lineText);
                var isListStart = false;
                if (!typed.Success)
                {
                    typed = ForgeListPattern().Match(lineText);
                    isListStart = typed.Success;
                }
                if (typed.Success)
                {
                    var type = typed.Groups["type"].Value[0];
                    var key = UnquoteKey(typed.Groups["key"].Value.Trim());
                    var valueIndex = typed.Groups["value"].Index;
                    var valueRaw = typed.Groups["value"].Value;
                    var vStart = ls + valueIndex;
                    var vEnd = vStart + valueRaw.Length;
                    while (vEnd > vStart && (text[vEnd - 1] == ' ' || text[vEnd - 1] == '\t')) vEnd--;
                    if (key.Length == 0) continue;
                    if (type is 'B' or 'I' or 'L' or 'D')
                    {
                        // 数值/布尔后若带行尾注释，注释不进入值区间，修改时保留。
                        for (var k = vStart + 1; k < vEnd; k++)
                        {
                            if (text[k] == '#' && (text[k - 1] == ' ' || text[k - 1] == '\t'))
                            {
                                vEnd = k;
                                while (vEnd > vStart && (text[vEnd - 1] == ' ' || text[vEnd - 1] == '\t')) vEnd--;
                                break;
                            }
                        }
                    }

                    if (isListStart || vStart < vEnd && text[vStart] == '<')
                    {
                        // Forge 多行列表：寻找结束的 '>' 行，整段作为只读字段预览。
                        var closeLine = -1;
                        if (text[vEnd - 1] == '>')
                        {
                            closeLine = i;
                        }
                        else
                        {
                            var limit = Math.Min(lines.Count, i + 2000);
                            for (var j = i + 1; j < limit; j++)
                            {
                                var candidate = text[lines[j].Start..lines[j].End].TrimEnd();
                                if (candidate.EndsWith('>'))
                                {
                                    closeLine = j;
                                    break;
                                }
                            }
                        }
                        if (closeLine < 0)
                        {
                            if (warned++ < 10) doc.Warnings.Add($"第 {i + 1} 行的列表值未找到结束标记，已原样保留。");
                            continue;
                        }
                        var closeEnd = lines[closeLine].End;
                        while (closeEnd > vStart && (text[closeEnd - 1] == ' ' || text[closeEnd - 1] == '\t')) closeEnd--;
                        if (count < ConfigLimits.MaxFieldsPerFile)
                        {
                            var listPath = groupPath.Length == 0 ? key : groupPath + "." + key;
                            var listGroup = doc.GetOrAddGroup(groupPath, groupPath, groupPath);
                            doc.AddField(listGroup, key, listPath, listPath, ConfigValueKind.Complex,
                                ConfigFormatting.Truncate(text[vStart..closeEnd], 4000), "列表值", vStart, closeEnd,
                                readOnly: true, readOnlyReason: "列表值，仅只读预览", comment: comment);
                            count++;
                        }
                        else truncated = true;
                        i = closeLine;
                        continue;
                    }

                    if (count >= ConfigLimits.MaxFieldsPerFile)
                    {
                        truncated = true;
                        continue;
                    }
                    AddTypedField(doc, groupPath, key, type, text, vStart, vEnd, comment);
                    count++;
                    continue;
                }
            }

            var pattern = isProperties ? PropertiesPattern() : PlainPattern();
            var plain = pattern.Match(lineText);
            if (!plain.Success) continue;
            var plainKey = plain.Groups["key"].Value.TrimEnd();
            if (plainKey.Length == 0) continue;
            plainKey = UnquoteKey(plainKey);
            var pValueIndex = plain.Groups["value"].Index;
            var pRaw = plain.Groups["value"].Value;
            var pStart = ls + pValueIndex;
            var pEnd = pStart + pRaw.Length;
            while (pEnd > pStart && (text[pEnd - 1] == ' ' || text[pEnd - 1] == '\t')) pEnd--;
            string? inlineComment = null;
            if (!isProperties)
            {
                // 行尾注释：空白后的 # 或 ;，且不在引号内。
                var inQuote = '\0';
                for (var k = pStart; k < pEnd; k++)
                {
                    var c = text[k];
                    if (inQuote != '\0')
                    {
                        if (c == '\\') { k++; continue; }
                        if (c == inQuote) inQuote = '\0';
                        continue;
                    }
                    if (c == '"' || c == '\'') { inQuote = c; continue; }
                    if ((c == '#' || c == ';') && k > pStart && (text[k - 1] == ' ' || text[k - 1] == '\t'))
                    {
                        inlineComment = text[(k + 1)..pEnd].Trim();
                        pEnd = k;
                        while (pEnd > pStart && (text[pEnd - 1] == ' ' || text[pEnd - 1] == '\t')) pEnd--;
                        break;
                    }
                }
            }
            var rawValue = text[pStart..pEnd];
            if (isProperties && EndsWithUnescapedContinuation(rawValue))
            {
                if (warned++ < 10) doc.Warnings.Add($"第 {i + 1} 行是 .properties 续行，已原样保留。");
                continue;
            }
            if (count >= ConfigLimits.MaxFieldsPerFile)
            {
                truncated = true;
                continue;
            }
            var fullPath = groupPath.Length == 0 ? plainKey : groupPath + "." + plainKey;
            var group = doc.GetOrAddGroup(groupPath, groupPath, groupPath);
            var mergedComment = JoinComments(comment, inlineComment);
            AddPlainField(doc, group, plainKey, fullPath, text, pStart, pEnd, rawValue, mergedComment);
            count++;
        }

        if (truncated)
            doc.Warnings.Add($"字段数量超过 {ConfigLimits.MaxFieldsPerFile} 项，仅显示前 {ConfigLimits.MaxFieldsPerFile} 项；其余内容按原样保留。");
        return true;
    }

    private static string? TakeAdjacentComments(List<(int Line, string Text)> pending, int lineIndex)
    {
        if (pending.Count == 0) return null;
        var selected = new List<string>();
        var expected = lineIndex - 1;
        for (var k = pending.Count - 1; k >= 0; k--)
        {
            if (pending[k].Line != expected) break;
            if (pending[k].Text.Length > 0) selected.Insert(0, pending[k].Text);
            expected--;
        }
        return selected.Count == 0 ? null : ConfigFormatting.CleanDescription(string.Join(" ", selected));
    }

    private static string? JoinComments(params string?[] parts)
    {
        var cleaned = new List<string>();
        foreach (var part in parts)
        {
            var text = ConfigFormatting.CleanDescription(part);
            if (text.Length > 0) cleaned.Add(text);
        }
        return cleaned.Count == 0 ? null : ConfigFormatting.CleanDescription(string.Join(" ", cleaned));
    }

    private static string UnquoteKey(string raw)
    {
        raw = raw.Trim();
        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"') return DecodeDoubleQuoted(raw[1..^1]);
        if (raw.Length >= 2 && raw[0] == '\'' && raw[^1] == '\'') return raw[1..^1];
        return raw;
    }

    private static string DecodeDoubleQuoted(string inner)
    {
        var sb = new StringBuilder(inner.Length);
        for (var i = 0; i < inner.Length; i++)
        {
            var c = inner[i];
            if (c != '\\' || i + 1 >= inner.Length)
            {
                sb.Append(c);
                continue;
            }
            var e = inner[++i];
            switch (e)
            {
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case '"': sb.Append('"'); break;
                case '\\': sb.Append('\\'); break;
                default: sb.Append(e); break;
            }
        }
        return sb.ToString();
    }

    private static string QuoteDouble(string value)
    {
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    private static bool EndsWithUnescapedContinuation(string raw)
    {
        if (raw.Length == 0 || raw[^1] != '\\') return false;
        var backslashes = 0;
        for (var i = raw.Length - 1; i >= 0 && raw[i] == '\\'; i--) backslashes++;
        return backslashes % 2 == 1;
    }

    private static void AddTypedField(ConfigDocument doc, string groupPath, string key, char type, string text,
        int vStart, int vEnd, string? comment)
    {
        var raw = text[vStart..vEnd];
        var fullPath = groupPath.Length == 0 ? key : groupPath + "." + key;
        var group = doc.GetOrAddGroup(groupPath, groupPath, groupPath);
        switch (type)
        {
            case 'B':
            {
                var inner = UnquoteKey(raw);
                if (bool.TryParse(inner, out var flag))
                    doc.AddField(group, key, fullPath, fullPath, ConfigValueKind.Boolean, raw, flag ? "true" : "false",
                        vStart, vEnd, comment: comment);
                else
                    AddReadOnly(doc, group, key, fullPath, raw, vStart, vEnd, comment, "布尔值无法识别，仅只读预览");
                break;
            }
            case 'I':
            case 'L':
            {
                var inner = UnquoteKey(raw);
                if (long.TryParse(inner, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
                    doc.AddField(group, key, fullPath, fullPath, ConfigValueKind.Integer, raw,
                        integer.ToString(CultureInfo.InvariantCulture), vStart, vEnd, comment: comment);
                else
                    AddReadOnly(doc, group, key, fullPath, raw, vStart, vEnd, comment, "整数值无法识别，仅只读预览");
                break;
            }
            case 'D':
            {
                var inner = UnquoteKey(raw);
                if (double.TryParse(inner, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
                    !double.IsNaN(number) && !double.IsInfinity(number))
                    doc.AddField(group, key, fullPath, fullPath, ConfigValueKind.Float, raw,
                        ConfigFormatting.FormatFloat(number), vStart, vEnd, comment: comment);
                else
                    AddReadOnly(doc, group, key, fullPath, raw, vStart, vEnd, comment, "浮点值无法识别，仅只读预览");
                break;
            }
            case 'S':
            {
                var (decoded, quote) = DecodeStringValue(raw);
                doc.AddField(group, key, fullPath, fullPath, ConfigValueKind.String, raw, decoded, vStart, vEnd,
                    quote: quote == '\0' ? '"' : quote, comment: comment);
                break;
            }
        }
    }

    private static void AddReadOnly(ConfigDocument doc, ConfigGroup group, string key, string fullPath, string raw,
        int vStart, int vEnd, string? comment, string reason)
    {
        doc.AddField(group, key, fullPath, fullPath, ConfigValueKind.Complex, raw, raw, vStart, vEnd,
            readOnly: true, readOnlyReason: reason, comment: comment);
    }

    private static (string Value, char Quote) DecodeStringValue(string raw)
    {
        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"' && !HasUnescapedQuoteInside(raw[1..^1], '"'))
            return (DecodeDoubleQuoted(raw[1..^1]), '"');
        if (raw.Length >= 2 && raw[0] == '\'' && raw[^1] == '\'' && !raw[1..^1].Contains('\''))
            return (raw[1..^1], '\'');
        return (raw, '\0');
    }

    private static bool HasUnescapedQuoteInside(string inner, char quote)
    {
        for (var i = 0; i < inner.Length; i++)
        {
            if (inner[i] == '\\') { i++; continue; }
            if (inner[i] == quote) return true;
        }
        return false;
    }

    private static void AddPlainField(ConfigDocument doc, ConfigGroup group, string key, string fullPath, string text,
        int vStart, int vEnd, string raw, string? comment)
    {
        var (decoded, quote) = DecodeStringValue(raw);
        if (quote != '\0')
        {
            doc.AddField(group, key, fullPath, fullPath, ConfigValueKind.String, raw, decoded, vStart, vEnd,
                quote: quote, comment: comment);
            return;
        }
        if (bool.TryParse(raw, out var flag))
        {
            doc.AddField(group, key, fullPath, fullPath, ConfigValueKind.Boolean, raw, flag ? "true" : "false",
                vStart, vEnd, comment: comment);
            return;
        }
        if (IsInteger(raw, out var integer))
        {
            doc.AddField(group, key, fullPath, fullPath, ConfigValueKind.Integer, raw,
                integer.ToString(CultureInfo.InvariantCulture), vStart, vEnd, comment: comment);
            return;
        }
        if (IsFloat(raw, out var number))
        {
            doc.AddField(group, key, fullPath, fullPath, ConfigValueKind.Float, raw,
                ConfigFormatting.FormatFloat(number), vStart, vEnd, comment: comment);
            return;
        }
        doc.AddField(group, key, fullPath, fullPath, ConfigValueKind.String, raw, raw, vStart, vEnd, comment: comment);
    }

    private static bool IsInteger(string raw, out long value)
    {
        value = 0;
        if (raw.Length == 0) return false;
        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            if (i == 0 && (c == '-' || c == '+')) continue;
            if (!char.IsAsciiDigit(c)) return false;
        }
        return long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    private static bool IsFloat(string raw, out double value)
    {
        value = 0;
        if (raw.Length == 0 || raw.Length > 64) return false;
        var hasDigit = false;
        var hasMarker = false;
        foreach (var c in raw)
        {
            if (char.IsAsciiDigit(c)) { hasDigit = true; continue; }
            if (c is '.' or 'e' or 'E') { hasMarker = true; continue; }
            if (c is '+' or '-') continue;
            return false;
        }
        if (!hasDigit || !hasMarker) return false;
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
               !double.IsNaN(value) && !double.IsInfinity(value);
    }

    public static bool TryEncode(ConfigField field, string input, out string literal, out string error)
    {
        literal = "";
        error = "";
        switch (field.Kind)
        {
            case ConfigValueKind.String:
                if (input.Contains('\n') || input.Contains('\r') || input.Contains('\0'))
                {
                    error = "该格式的字符串值不能包含换行或空字符";
                    return false;
                }
                if (field.Quote == '"') literal = QuoteDouble(input);
                else if (field.Quote == '\'') literal = input.Contains('\'') ? QuoteDouble(input) : "'" + input + "'";
                else literal = input;
                return true;
            case ConfigValueKind.Integer:
                if (!long.TryParse(input.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
                {
                    error = "需要 64 位整数（-9223372036854775808 ~ 9223372036854775807）";
                    return false;
                }
                literal = integer.ToString(CultureInfo.InvariantCulture);
                return true;
            case ConfigValueKind.Float:
                if (!double.TryParse(input.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ||
                    double.IsNaN(number) || double.IsInfinity(number))
                {
                    error = "需要有限的数值";
                    return false;
                }
                literal = ConfigFormatting.FormatFloat(number);
                return true;
            case ConfigValueKind.Boolean:
                var text = input.Trim().ToLowerInvariant();
                if (text is not ("true" or "false"))
                {
                    error = "需要 true 或 false";
                    return false;
                }
                literal = text;
                return true;
            default:
                error = "该字段为只读类型，不能在控件中修改";
                return false;
        }
    }

    [GeneratedRegex(@"^(?<lead>[ \t]*)(?<type>[BIDSL]):(?<key>""(?:[^""\\]|\\.)*""|[^=]+?)[ \t]*=[ \t]*(?<value>.*)$")]
    private static partial Regex ForgeTypedPattern();

    [GeneratedRegex(@"^(?<lead>[ \t]*)(?<type>[BIDSL]):(?<key>""(?:[^""\\]|\\.)*""|[^=<]+?)[ \t]*(?<value><.*)$")]
    private static partial Regex ForgeListPattern();

    [GeneratedRegex(@"^(?<lead>[ \t]*)(?<key>[^=]+?)[ \t]*=[ \t]*(?<value>.*)$")]
    private static partial Regex PlainPattern();

    [GeneratedRegex(@"^(?<lead>[ \t]*)(?<key>[^=:]+?)[ \t]*(?<sep>=|:)[ \t]*(?<value>.*)$")]
    private static partial Regex PropertiesPattern();
}
