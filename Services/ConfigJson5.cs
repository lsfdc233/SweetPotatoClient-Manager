using System.Globalization;
using System.Text;

namespace SweetPotatoManager.Services;

/// <summary>
/// JSON5 解析器：只读取并记录每个叶子值的精确字符区间，写回时仅替换被修改的字面量，
/// 因此注释、尾随逗号、无引号键、单引号字符串、缩进与未知键都会原样保留。
/// </summary>
public static class ConfigJson5
{
    public static bool Parse(ConfigDocument doc)
    {
        try
        {
            var parser = new Parser(doc);
            parser.Run();
            if (parser.Truncated)
                doc.Warnings.Add($"字段数量超过 {ConfigLimits.MaxFieldsPerFile} 项，仅显示前 {ConfigLimits.MaxFieldsPerFile} 项；其余内容按原样保留。");
            if (parser.DepthTruncated)
                doc.Warnings.Add("部分字段嵌套过深，未显示为控件；原文保持不变。");
            return true;
        }
        catch (ConfigSyntaxException ex)
        {
            doc.Warnings.Clear();
            doc.Warnings.Add(ex.Message);
            doc.ParseFailed = true;
            doc.ReadOnlyReason = "JSON5 解析失败：" + ex.Message;
            doc.Groups.Clear();
            doc.Fields.Clear();
            return false;
        }
    }

    public static bool TryEncode(ConfigField field, string input, out string literal, out string error)
    {
        literal = "";
        error = "";
        switch (field.Kind)
        {
            case ConfigValueKind.String:
                literal = EncodeString(input, field.Quote == '\'' ? '\'' : '"');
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

    public static string EncodeString(string value, char quote)
    {
        var sb = new StringBuilder(value.Length + 2);
        sb.Append(quote);
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\v': sb.Append("\\v"); break;
                case '\0': sb.Append("\\u0000"); break;
                default:
                    if (c == quote) sb.Append('\\').Append(c);
                    else if (c < 0x20 || c == '\u2028' || c == '\u2029' || c == '\u007f')
                        sb.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append(quote);
        return sb.ToString();
    }

    private readonly record struct CommentToken(int Start, int End, string Text);

    private sealed class Parser
    {
        private readonly ConfigDocument _doc;
        private readonly string _s;
        private readonly List<CommentToken> _pending = [];
        private int _i;
        private int _fieldCount;
        private int _depthTruncated;

        public Parser(ConfigDocument doc)
        {
            _doc = doc;
            _s = doc.Text;
        }

        public bool Truncated { get; private set; }
        public bool DepthTruncated => _depthTruncated > 0;

        public void Run()
        {
            SkipTrivia();
            if (_i >= _s.Length) throw Error("配置文件为空");
            var first = _s[_i];
            if (first == '{') ParseObject("", "", 0);
            else if (first == '[') ParseArray("", "", 0);
            else
            {
                // 根值是标量时没有可命名的字段，仅做语法检查，让页面显示原文预览。
                _pending.Clear();
                ParseScalarField("", "", "", "", "", 1);
                _doc.Warnings.Add("JSON 根值不是对象或数组，没有可编辑字段。");
                if (_doc.Fields.Count > 0)
                {
                    // 根标量不应当作为字段出现。
                    _doc.Fields.Clear();
                    foreach (var group in _doc.Groups) group.Fields.Clear();
                    _doc.Groups.Clear();
                }
            }
            SkipTrivia();
            if (_i < _s.Length) throw Error("根值之后存在多余内容");
        }

        private ConfigSyntaxException Error(string message)
        {
            var line = 1;
            for (var i = 0; i < Math.Min(_i, _s.Length); i++) if (_s[i] == '\n') line++;
            return new ConfigSyntaxException($"{message}（第 {line} 行）");
        }

        private static string JoinPath(string parent, string key) => parent.Length == 0 ? key : parent + "." + key;

        // ---------- trivia / comments ----------

        private void SkipTrivia()
        {
            while (_i < _s.Length)
            {
                var c = _s[_i];
                if (char.IsWhiteSpace(c) || c == '\uFEFF' || c == '\u00A0' || c == '\u2028' || c == '\u2029')
                {
                    _i++;
                    continue;
                }
                if (c == '/' && _i + 1 < _s.Length && _s[_i + 1] == '/')
                {
                    var start = _i;
                    _i += 2;
                    while (_i < _s.Length && _s[_i] != '\n' && _s[_i] != '\r' && _s[_i] != '\u2028' && _s[_i] != '\u2029') _i++;
                    _pending.Add(new CommentToken(start, _i, CleanLineComment(_s[start.._i])));
                    continue;
                }
                if (c == '/' && _i + 1 < _s.Length && _s[_i + 1] == '*')
                {
                    var start = _i;
                    var close = _s.IndexOf("*/", _i + 2, StringComparison.Ordinal);
                    if (close < 0) throw Error("块注释未闭合");
                    _i = close + 2;
                    _pending.Add(new CommentToken(start, _i, CleanBlockComment(_s[(start + 2)..close])));
                    continue;
                }
                break;
            }
        }

        private static string CleanLineComment(string raw)
        {
            var text = raw.StartsWith("//", StringComparison.Ordinal) ? raw[2..] : raw;
            return text.Trim();
        }

        private static string CleanBlockComment(string raw)
        {
            var lines = raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var cleaned = new List<string>();
            foreach (var line in lines)
            {
                var text = line.Trim();
                if (text.StartsWith('*')) text = text[1..].TrimStart();
                text = text.TrimEnd();
                if (text.Length > 0) cleaned.Add(text);
            }
            return string.Join(" ", cleaned);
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

        private bool OnlySingleLineBreakGap(int end, int tokenStart)
        {
            if (end < 0 || tokenStart < end || tokenStart > _s.Length) return false;
            var breaks = 0;
            for (var i = end; i < tokenStart; i++)
            {
                var c = _s[i];
                if (c == '\r')
                {
                    breaks++;
                    if (i + 1 < tokenStart && _s[i + 1] == '\n') i++;
                }
                else if (c == '\n' || c == '\u2028' || c == '\u2029') breaks++;
                else if (!char.IsWhiteSpace(c)) return false;
                if (breaks > 1) return false;
            }
            return true;
        }

        private string? TakeLeadingComments(int tokenStart)
        {
            if (_pending.Count == 0) return null;
            var parts = new List<string>();
            var anchor = tokenStart;
            for (var k = _pending.Count - 1; k >= 0; k--)
            {
                var comment = _pending[k];
                if (!OnlySingleLineBreakGap(comment.End, anchor)) break;
                if (comment.Text.Length > 0) parts.Insert(0, comment.Text);
                anchor = comment.Start;
            }
            _pending.Clear();
            return parts.Count == 0 ? null : string.Join(" ", parts);
        }

        private string? TakeAllPendingComments()
        {
            if (_pending.Count == 0) return null;
            var parts = _pending.Select(c => c.Text).Where(t => t.Length > 0).ToList();
            _pending.Clear();
            return parts.Count == 0 ? null : string.Join(" ", parts);
        }

        private string? TakeInlineComment()
        {
            var save = _i;
            while (_i < _s.Length && (_s[_i] == ' ' || _s[_i] == '\t')) _i++;
            if (_i + 1 < _s.Length && _s[_i] == '/' && _s[_i + 1] == '/')
            {
                var start = _i;
                _i += 2;
                while (_i < _s.Length && _s[_i] != '\n' && _s[_i] != '\r' && _s[_i] != '\u2028' && _s[_i] != '\u2029') _i++;
                return CleanLineComment(_s[start.._i]);
            }
            if (_i + 1 < _s.Length && _s[_i] == '/' && _s[_i + 1] == '*')
            {
                var close = _s.IndexOf("*/", _i + 2, StringComparison.Ordinal);
                if (close < 0) throw Error("块注释未闭合");
                var text = CleanBlockComment(_s[(_i + 2)..close]);
                _i = close + 2;
                return text;
            }
            _i = save;
            return null;
        }

        // ---------- objects / arrays ----------

        private void ParseObject(string displayPath, string langPath, int depth)
        {
            if (depth > 100) throw Error("嵌套层数过深");
            _i++; // {
            while (true)
            {
                SkipTrivia();
                if (_i >= _s.Length) throw Error("对象未闭合：缺少 }");
                if (_s[_i] == '}')
                {
                    _i++;
                    return;
                }
                var keyPos = _i;
                var leading = TakeLeadingComments(keyPos);
                var key = ParseObjectKey();
                SkipTrivia();
                var between = TakeAllPendingComments();
                if (_i >= _s.Length || _s[_i] != ':') throw Error("对象成员缺少冒号");
                _i++;
                SkipTrivia();
                var beforeValue = TakeAllPendingComments();
                var propertyPath = JoinPath(displayPath, key);
                var propertyLangPath = JoinPath(langPath, key);
                ConfigField? field;
                if (_s[_i] == '{')
                {
                    field = null;
                    ParseObject(propertyPath, propertyLangPath, depth + 1);
                }
                else if (_s[_i] == '[')
                {
                    field = null;
                    ParseArray(propertyPath, propertyLangPath, depth + 1);
                }
                else
                {
                    field = ParseScalarField(displayPath, langPath, key, propertyPath, propertyLangPath, depth + 1);
                }
                var inline = TakeInlineComment();
                SkipTrivia();
                if (_i >= _s.Length) throw Error("对象未闭合：缺少 }");
                if (_s[_i] == ',')
                {
                    _i++;
                    var afterComma = TakeInlineComment();
                    if (field != null)
                    {
                        var comment = JoinComments(leading, between, beforeValue, inline, afterComma);
                        if (comment != null) field.Comment = comment;
                    }
                    SkipTrivia();
                    if (_i < _s.Length && _s[_i] == '}')
                    {
                        _i++;
                        return;
                    }
                    continue;
                }
                if (field != null)
                {
                    var comment = JoinComments(leading, between, beforeValue, inline);
                    if (comment != null) field.Comment = comment;
                }
                if (_s[_i] == '}')
                {
                    _i++;
                    return;
                }
                throw Error("对象成员之间缺少逗号");
            }
        }

        private void ParseArray(string displayPath, string langPath, int depth)
        {
            if (depth > 100) throw Error("嵌套层数过深");
            _i++; // [
            var index = 0;
            while (true)
            {
                SkipTrivia();
                if (_i >= _s.Length) throw Error("数组未闭合：缺少 ]");
                if (_s[_i] == ']')
                {
                    _i++;
                    return;
                }
                var tokenPos = _i;
                var leading = TakeLeadingComments(tokenPos);
                var elemDisplay = displayPath + "[" + index.ToString(CultureInfo.InvariantCulture) + "]";
                var key = "[" + index.ToString(CultureInfo.InvariantCulture) + "]";
                ConfigField? field;
                if (_s[_i] == '{')
                {
                    field = null;
                    ParseObject(elemDisplay, langPath, depth + 1);
                }
                else if (_s[_i] == '[')
                {
                    field = null;
                    ParseArray(elemDisplay, langPath, depth + 1);
                }
                else
                {
                    field = ParseScalarField(displayPath, langPath, key, elemDisplay, "", depth + 1);
                }
                var inline = TakeInlineComment();
                SkipTrivia();
                if (_i >= _s.Length) throw Error("数组未闭合：缺少 ]");
                if (_s[_i] == ',')
                {
                    _i++;
                    var afterComma = TakeInlineComment();
                    if (field != null)
                    {
                        var comment = JoinComments(leading, inline, afterComma);
                        if (comment != null) field.Comment = comment;
                    }
                    SkipTrivia();
                    if (_i < _s.Length && _s[_i] == ']')
                    {
                        _i++;
                        return;
                    }
                    index++;
                    continue;
                }
                if (field != null)
                {
                    var comment = JoinComments(leading, inline);
                    if (comment != null) field.Comment = comment;
                }
                if (_s[_i] == ']')
                {
                    _i++;
                    return;
                }
                throw Error("数组元素之间缺少逗号");
            }
        }

        // ---------- keys & values ----------

        private static bool IsIdentifierPart(char c) =>
            char.IsLetterOrDigit(c) || c == '_' || c == '$' || c >= 0x80 && !char.IsWhiteSpace(c) && c != '\uFEFF';

        private string ParseObjectKey()
        {
            if (_i >= _s.Length) throw Error("对象成员的键无效");
            var c = _s[_i];
            if (c == '"' || c == '\'')
            {
                var raw = ParseStringToken(out var decoded);
                _ = raw;
                return decoded;
            }
            var sb = new StringBuilder();
            while (_i < _s.Length)
            {
                c = _s[_i];
                if (c == '\\' && _i + 5 < _s.Length && _s[_i + 1] == 'u' &&
                    TryParseHex(_s.AsSpan(_i + 2, 4), out var code))
                {
                    sb.Append((char)code);
                    _i += 6;
                    continue;
                }
                if (!IsIdentifierPart(c)) break;
                sb.Append(c);
                _i++;
            }
            if (sb.Length == 0) throw Error("对象成员的键无效（可能需要引号）");
            return sb.ToString();
        }

        private static bool TryParseHex(ReadOnlySpan<char> text, out int value)
        {
            value = 0;
            foreach (var c in text)
            {
                value <<= 4;
                if (c is >= '0' and <= '9') value |= c - '0';
                else if (c is >= 'a' and <= 'f') value |= c - 'a' + 10;
                else if (c is >= 'A' and <= 'F') value |= c - 'A' + 10;
                else return false;
            }
            return true;
        }

        private string ParseStringToken(out string decoded)
        {
            var start = _i;
            var quote = _s[_i++];
            var sb = new StringBuilder();
            while (_i < _s.Length)
            {
                var c = _s[_i++];
                if (c == quote)
                {
                    decoded = sb.ToString();
                    return _s[start.._i];
                }
                if (c == '\\')
                {
                    if (_i >= _s.Length) throw Error("字符串转义不完整");
                    var e = _s[_i++];
                    switch (e)
                    {
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'v': sb.Append('\v'); break;
                        case '0': sb.Append('\0'); break;
                        case 'x':
                            if (_i + 2 > _s.Length || !TryParseHex(_s.AsSpan(_i, 2), out var x)) throw Error("\\x 转义无效");
                            sb.Append((char)x);
                            _i += 2;
                            break;
                        case 'u':
                            if (_i + 4 > _s.Length || !TryParseHex(_s.AsSpan(_i, 4), out var u)) throw Error("\\u 转义无效");
                            sb.Append((char)u);
                            _i += 4;
                            break;
                        case '\r':
                            if (_i < _s.Length && _s[_i] == '\n') _i++;
                            break; // 续行
                        case '\n':
                        case '\u2028':
                        case '\u2029':
                            break; // 续行
                        default:
                            // JSON5 允许转义任意字符（例如 \' \" \/ \a），结果就是该字符本身。
                            sb.Append(e);
                            break;
                    }
                    continue;
                }
                if (c == '\n' || c == '\r') throw Error("字符串中出现未转义的换行");
                sb.Append(c);
            }
            throw Error("字符串未闭合");
        }

        private ConfigField? ParseScalarField(string displayGroup, string langGroup, string key, string fullPath, string langPath, int depth)
        {
            var start = _i;
            if (_i >= _s.Length) throw Error("缺少值");
            var c = _s[_i];
            ConfigValueKind kind;
            string value;
            var readOnly = false;
            string? readOnlyReason = null;
            var special = false;
            char quote = '\0';
            var rawHasNewline = false;

            if (c == '"' || c == '\'')
            {
                quote = c;
                var raw = ParseStringToken(out var decoded);
                rawHasNewline = raw.Contains('\n') || raw.Contains('\r');
                kind = ConfigValueKind.String;
                value = decoded;
            }
            else if (c == '{' || c == '[')
            {
                // 正常情况下由调用者处理；这里只是防御。
                throw Error("此处不应出现对象或数组");
            }
            else
            {
                var tokenStart = _i;
                var name = PeekIdentifier();
                if (name is "true" or "false")
                {
                    _i += name.Length;
                    kind = ConfigValueKind.Boolean;
                    value = name;
                }
                else if (name == "null")
                {
                    _i += name.Length;
                    kind = ConfigValueKind.Null;
                    value = "null";
                    readOnly = true;
                    readOnlyReason = "null 值，仅只读预览";
                }
                else if (name is "Infinity" or "NaN" || c is '-' or '+' or '.' || char.IsDigit(c))
                {
                    var (kind2, value2, special2, ro, reason) = ParseNumber();
                    kind = kind2;
                    value = value2;
                    special = special2;
                    readOnly = ro;
                    readOnlyReason = reason;
                }
                else
                {
                    _i = tokenStart;
                    throw Error("无法识别的值");
                }
            }

            var rawLiteral = _s[start.._i];
            if (_fieldCount >= ConfigLimits.MaxFieldsPerFile)
            {
                Truncated = true;
                return null;
            }
            if (depth > ConfigLimits.MaxJsonDepthForFields)
            {
                _depthTruncated++;
                return null;
            }
            var group = _doc.GetOrAddGroup(displayGroup, displayGroup, langGroup);
            var field = _doc.AddField(group, key, fullPath, langPath, kind, rawLiteral, value, start, _i, quote,
                rawHasNewline, special, readOnly, readOnlyReason);
            _fieldCount++;
            return field;
        }

        private string PeekIdentifier()
        {
            var end = _i;
            while (end < _s.Length && (char.IsLetterOrDigit(_s[end]) || _s[end] == '_' || _s[end] == '$')) end++;
            return _s[_i..end];
        }

        private (ConfigValueKind Kind, string Value, bool Special, bool ReadOnly, string? Reason) ParseNumber()
        {
            var start = _i;
            var i = _i;
            if (i < _s.Length && (_s[i] == '+' || _s[i] == '-')) i++;
            if (i < _s.Length && _s[i] == 'I' && string.CompareOrdinal(_s, i, "Infinity", 0, 8) == 0)
            {
                _i = i + 8;
                var negative = _s[start] == '-';
                return (ConfigValueKind.Float, negative ? "-Infinity" : "Infinity", true, true, "特殊数值（Infinity），仅只读预览");
            }
            if (i < _s.Length && _s[i] == 'N' && string.CompareOrdinal(_s, i, "NaN", 0, 3) == 0)
            {
                _i = i + 3;
                return (ConfigValueKind.Float, "NaN", true, true, "特殊数值（NaN），仅只读预览");
            }
            if (i + 1 < _s.Length && _s[i] == '0' && (_s[i + 1] == 'x' || _s[i + 1] == 'X'))
            {
                var hexStart = i + 2;
                i = hexStart;
                while (i < _s.Length && Uri.IsHexDigit(_s[i])) i++;
                if (i == hexStart) throw Error("十六进制数字无效");
                _i = i;
                var negative = _s[start] == '-';
                var hexDigits = _s[hexStart..i];
                if (ulong.TryParse(hexDigits, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex) &&
                    hex <= (ulong)long.MaxValue)
                {
                    var hexInteger = negative ? -(long)hex : (long)hex;
                    return (ConfigValueKind.Integer, hexInteger.ToString(CultureInfo.InvariantCulture), false, false, null);
                }
                var hexValue = (double)hex;
                if (negative) hexValue = -hexValue;
                if (double.IsInfinity(hexValue))
                    return (ConfigValueKind.Float, negative ? "-Infinity" : "Infinity", true, true, "数值超出范围，仅只读预览");
                return (ConfigValueKind.Float, ConfigFormatting.FormatFloat(hexValue), false, false, null);
            }
            var digitsBefore = 0;
            while (i < _s.Length && char.IsAsciiDigit(_s[i])) { i++; digitsBefore++; }
            var isFloat = false;
            var digitsAfter = 0;
            if (i < _s.Length && _s[i] == '.')
            {
                isFloat = true;
                i++;
                while (i < _s.Length && char.IsAsciiDigit(_s[i])) { i++; digitsAfter++; }
            }
            if (digitsBefore == 0 && digitsAfter == 0) throw Error("无效的数字");
            if (i < _s.Length && (_s[i] == 'e' || _s[i] == 'E'))
            {
                isFloat = true;
                i++;
                if (i < _s.Length && (_s[i] == '+' || _s[i] == '-')) i++;
                var expDigits = 0;
                while (i < _s.Length && char.IsAsciiDigit(_s[i])) { i++; expDigits++; }
                if (expDigits == 0) throw Error("指数部分缺少数字");
            }
            _i = i;
            var raw = _s[start.._i];
            if (!isFloat)
            {
                if (long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
                    return (ConfigValueKind.Integer, integer.ToString(CultureInfo.InvariantCulture), false, false, null);
            }
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                throw Error("无效的数字");
            if (double.IsNaN(number) || double.IsInfinity(number))
                return (ConfigValueKind.Float, double.IsNaN(number) ? "NaN" : (number < 0 ? "-Infinity" : "Infinity"), true, true, "数值超出范围，仅只读预览");
            return (ConfigValueKind.Float, ConfigFormatting.FormatFloat(number), false, false, null);
        }
    }
}
