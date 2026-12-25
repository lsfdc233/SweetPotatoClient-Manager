using System.Globalization;

namespace SweetPotatoManager.Services;

/// <summary>
/// options.txt 等 Minecraft 冒号分隔选项：逐行定位 key:value，只改值区间，未知行与顺序保持原样。
/// </summary>
public static class ConfigOptions
{
    public static bool Parse(ConfigDocument doc)
    {
        var text = doc.Text;
        var group = doc.GetOrAddGroup("", "", "");
        var count = 0;
        var truncated = false;
        var position = 0;
        while (position <= text.Length)
        {
            var lineEnd = position;
            while (lineEnd < text.Length && text[lineEnd] != '\r' && text[lineEnd] != '\n') lineEnd++;
            ProcessLine(doc, group, text, position, lineEnd, ref count, ref truncated);
            if (lineEnd >= text.Length) break;
            position = lineEnd + 1;
            if (text[lineEnd] == '\r' && position < text.Length && text[position] == '\n') position++;
        }
        if (truncated)
            doc.Warnings.Add($"字段数量超过 {ConfigLimits.MaxFieldsPerFile} 项，仅显示前 {ConfigLimits.MaxFieldsPerFile} 项；其余内容按原样保留。");
        return true;
    }

    private static void ProcessLine(ConfigDocument doc, ConfigGroup group, string text, int lineStart, int lineEnd,
        ref int count, ref bool truncated)
    {
        var p = lineStart;
        while (p < lineEnd && (text[p] == ' ' || text[p] == '\t')) p++;
        if (p >= lineEnd || text[p] == '#') return;
        var colon = -1;
        for (var i = p; i < lineEnd; i++)
        {
            if (text[i] == ':')
            {
                colon = i;
                break;
            }
        }
        if (colon <= p) return;
        var key = text[p..colon].Trim();
        if (key.Length == 0 || key.Any(char.IsWhiteSpace)) return;
        var vStart = colon + 1;
        while (vStart < lineEnd && (text[vStart] == ' ' || text[vStart] == '\t')) vStart++;
        var vEnd = lineEnd;
        while (vEnd > vStart && (text[vEnd - 1] == ' ' || text[vEnd - 1] == '\t')) vEnd--;
        var raw = text[vStart..vEnd];

        if (count >= ConfigLimits.MaxFieldsPerFile)
        {
            truncated = true;
            return;
        }

        ConfigValueKind kind;
        string value;
        if (raw is "true" or "false")
        {
            kind = ConfigValueKind.Boolean;
            value = raw;
        }
        else if (IsInteger(raw, out var integer))
        {
            // 端点常写成 0 或 1，仍应允许下次保存小数音量。
            var volume = GameContentOptions.IsVolume(key);
            kind = volume ? ConfigValueKind.Float : ConfigValueKind.Integer;
            value = volume ? ConfigFormatting.FormatFloat(integer) : integer.ToString(CultureInfo.InvariantCulture);
        }
        else if (IsFloat(raw, out var number))
        {
            kind = ConfigValueKind.Float;
            value = ConfigFormatting.FormatFloat(number);
        }
        else
        {
            kind = ConfigValueKind.String;
            value = raw;
        }
        doc.AddField(group, key, key, key, kind, raw, value, vStart, vEnd);
        count++;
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
                    error = "options.txt 的值不能包含换行或空字符";
                    return false;
                }
                literal = input;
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
}
