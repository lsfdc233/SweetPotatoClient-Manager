using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SweetPotatoManager.Services;

/// <summary>
/// 轻量 TOML 解析器：定位每个键/值的精确字符区间，按 section（含数组表序号）分组。
/// 只读展示数组、内联表、日期时间等复杂值；写回时只替换被修改的字面量，保留注释与未知键。
/// </summary>
public static partial class ConfigToml
{
    public static bool Parse(ConfigDocument doc)
    {
        try
        {
            var parser = new Parser(doc);
            parser.Run();
            if (parser.Truncated)
                doc.Warnings.Add($"字段数量超过 {ConfigLimits.MaxFieldsPerFile} 项，仅显示前 {ConfigLimits.MaxFieldsPerFile} 项；其余内容按原样保留。");
            return true;
        }
        catch (ConfigSyntaxException ex)
        {
            doc.Warnings.Clear();
            doc.Warnings.Add(ex.Message);
            doc.ParseFailed = true;
            doc.ReadOnlyReason = "TOML 解析失败：" + ex.Message;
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
                if (field.Quote == '\'' && !field.IsMultiline && !input.Contains('\'') && !HasControlOrLineBreak(input))
                    literal = "'" + input + "'";
                else
                    literal = EncodeBasicString(input);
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

    public static string EncodeBasicString(string value)
    {
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\b': sb.Append("\\b"); break;
                case '\t': sb.Append("\\t"); break;
                case '\n': sb.Append("\\n"); break;
                case '\f': sb.Append("\\f"); break;
                case '\r': sb.Append("\\r"); break;
                default:
                    if (c < 0x20 || c == 0x7f)
                        sb.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
                    else
                        sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    private static bool HasControlOrLineBreak(string text)
    {
        foreach (var c in text)
        {
            if (c < 0x20 || c == 0x7f) return true;
        }
        return false;
    }

    private sealed class ParsedValue
    {
        public int Start;
        public int End;
        public ConfigValueKind Kind;
        public string Raw = "";
        public string ValueText = "";
        public char Quote;
        public bool Multiline;
        public bool Special;
        public bool ReadOnly;
        public string? ReadOnlyReason;
    }

    private sealed partial class Parser
    {
        private readonly ConfigDocument _doc;
        private readonly string _s;
        private readonly int[] _lineStarts;
        private readonly List<(int Line, string Text)> _pendingComments = [];
        private readonly Dictionary<string, int> _aotCounts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _aotLastIndex = new(StringComparer.Ordinal);
        private int _i;
        private int _fieldCount;
        private string _sectionDisplay = "";
        private string _sectionLang = "";

        public Parser(ConfigDocument doc)
        {
            _doc = doc;
            _s = doc.Text;
            var starts = new List<int> { 0 };
            for (var k = 0; k < _s.Length; k++)
                if (_s[k] == '\n') starts.Add(k + 1);
            _lineStarts = starts.ToArray();
        }

        public bool Truncated { get; private set; }

        private int LineOf(int position)
        {
            var index = Array.BinarySearch(_lineStarts, Math.Clamp(position, 0, _s.Length));
            if (index < 0) index = ~index - 1;
            return index + 1;
        }

        private ConfigSyntaxException Error(string message, int? position = null)
        {
            var at = position ?? _i;
            return new ConfigSyntaxException($"{message}（第 {LineOf(at)} 行）");
        }

        private void Warn(string message)
        {
            if (_doc.Warnings.Count < 40) _doc.Warnings.Add(message);
        }

        public void Run()
        {
            while (true)
            {
                while (_i < _s.Length)
                {
                    var c = _s[_i];
                    if (c == ' ' || c == '\t' || c == '\uFEFF')
                    {
                        _i++;
                        continue;
                    }
                    if (c == '\r' || c == '\n')
                    {
                        _i += c == '\r' && _i + 1 < _s.Length && _s[_i + 1] == '\n' ? 2 : 1;
                        continue;
                    }
                    if (c == '#')
                    {
                        var line = LineOf(_i);
                        var text = ReadCommentToEol();
                        _pendingComments.Add((line, text));
                        continue;
                    }
                    break;
                }
                if (_i >= _s.Length) break;

                var statementLine = LineOf(_i);
                var leading = TakeAdjacentComments(statementLine);
                _pendingComments.Clear();
                if (_s[_i] == '[') ParseHeader(statementLine);
                else ParseKeyValue(statementLine, leading);
            }
        }

        private void SkipSpaces()
        {
            while (_i < _s.Length && (_s[_i] == ' ' || _s[_i] == '\t')) _i++;
        }

        private void SkipToEol()
        {
            while (_i < _s.Length && _s[_i] != '\n' && _s[_i] != '\r') _i++;
        }

        private string ReadCommentToEol()
        {
            // 当前位置是 '#'
            _i++;
            var start = _i;
            while (_i < _s.Length && _s[_i] != '\n' && _s[_i] != '\r') _i++;
            return _s[start.._i].Trim();
        }

        private string? TakeAdjacentComments(int statementLine)
        {
            if (_pendingComments.Count == 0) return null;
            var selected = new List<string>();
            var expected = statementLine - 1;
            for (var k = _pendingComments.Count - 1; k >= 0; k--)
            {
                if (_pendingComments[k].Line != expected) break;
                if (_pendingComments[k].Text.Length > 0) selected.Insert(0, _pendingComments[k].Text);
                expected--;
            }
            return selected.Count == 0 ? null : ConfigFormatting.CleanDescription(string.Join(" ", selected));
        }

        // ---------- headers ----------

        private void ParseHeader(int statementLine)
        {
            var isArray = _i + 1 < _s.Length && _s[_i + 1] == '[';
            _i += isArray ? 2 : 1;
            SkipSpaces();
            var parts = new List<string>();
            if (!TryParseKeyPath(parts) || parts.Count == 0)
            {
                throw Error("表头语法无法识别", _lineStarts[Math.Max(0, statementLine - 1)]);
            }
            SkipSpaces();
            var closeOk = _i < _s.Length && _s[_i] == ']';
            if (closeOk && isArray) closeOk = _i + 1 < _s.Length && _s[_i + 1] == ']';
            if (!closeOk)
            {
                throw Error("表头缺少右括号", _lineStarts[Math.Max(0, statementLine - 1)]);
            }
            _i += isArray ? 2 : 1;
            SkipSpaces();
            if (_i < _s.Length && _s[_i] == '#') _ = ReadCommentToEol();
            SkipSpaces();
            if (_i < _s.Length && _s[_i] != '\n' && _s[_i] != '\r')
            {
                throw Error("表头后有多余内容", _lineStarts[Math.Max(0, statementLine - 1)]);
            }

            var plain = string.Join(".", parts);
            string? parentPrefix = null;
            var parentLast = 0;
            string? coveringPrefix = null;
            var coveringLast = 0;
            foreach (var pair in _aotLastIndex)
            {
                if (plain.StartsWith(pair.Key + ".", StringComparison.Ordinal) &&
                    (parentPrefix == null || pair.Key.Length > parentPrefix.Length))
                {
                    parentPrefix = pair.Key;
                    parentLast = pair.Value;
                }
                if ((plain == pair.Key || plain.StartsWith(pair.Key + ".", StringComparison.Ordinal)) &&
                    (coveringPrefix == null || pair.Key.Length > coveringPrefix.Length))
                {
                    coveringPrefix = pair.Key;
                    coveringLast = pair.Value;
                }
            }
            if (isArray)
            {
                if (coveringPrefix != null && plain == coveringPrefix)
                {
                    // 新开上层数组元素时，其下的子数组表计数按 TOML 语义重新开始。
                    foreach (var key in _aotCounts.Keys.Where(k => k.StartsWith(plain + ".", StringComparison.Ordinal)).ToList())
                    {
                        _aotCounts.Remove(key);
                        _aotLastIndex.Remove(key);
                    }
                }
                var baseDisplay = parentPrefix == null
                    ? plain
                    : parentPrefix + "[" + parentLast.ToString(CultureInfo.InvariantCulture) + "]" + plain[parentPrefix.Length..];
                var count = _aotCounts.GetValueOrDefault(plain) + 1;
                _aotCounts[plain] = count;
                _aotLastIndex[plain] = count - 1;
                _sectionDisplay = baseDisplay + "[" + (count - 1).ToString(CultureInfo.InvariantCulture) + "]";
                _sectionLang = plain;
            }
            else
            {
                _sectionDisplay = coveringPrefix == null
                    ? plain
                    : coveringPrefix + "[" + coveringLast.ToString(CultureInfo.InvariantCulture) + "]" + plain[coveringPrefix.Length..];
                _sectionLang = plain;
            }
        }

        // ---------- keys ----------

        private bool IsBareKeyChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '-';

        private bool TryParseKeyPath(List<string> parts)
        {
            while (true)
            {
                SkipSpaces();
                if (_i >= _s.Length)
                {
                    Warn($"第 {LineOf(_i)} 行的键不完整，已原样保留。");
                    return false;
                }
                var c = _s[_i];
                if (c == '"' || c == '\'')
                {
                    if (c == '"' && _i + 2 < _s.Length && _s[_i + 1] == '"' && _s[_i + 2] == '"')
                    {
                        Warn($"第 {LineOf(_i)} 行：键中不能使用多行字符串，已原样保留。");
                        return false;
                    }
                    try
                    {
                        parts.Add(c == '"' ? DecodeBasicStringAt() : DecodeLiteralStringAt());
                    }
                    catch (ConfigSyntaxException)
                    {
                        Warn($"第 {LineOf(_i)} 行的键字符串未闭合，已原样保留。");
                        return false;
                    }
                }
                else
                {
                    var start = _i;
                    while (_i < _s.Length && IsBareKeyChar(_s[_i])) _i++;
                    if (_i == start)
                    {
                        Warn($"第 {LineOf(_i)} 行的键名无效，已原样保留。");
                        return false;
                    }
                    parts.Add(_s[start.._i]);
                }
                SkipSpaces();
                if (_i < _s.Length && _s[_i] == '.')
                {
                    _i++;
                    continue;
                }
                break;
            }
            return true;
        }

        private string DecodeBasicStringAt()
        {
            var end = ScanBasicSingleLine(_i);
            var inner = _s[(_i + 1)..(end - 1)];
            _i = end;
            return DecodeBasic(inner, false);
        }

        private string DecodeLiteralStringAt()
        {
            var end = ScanLiteralSingleLine(_i);
            var inner = _s[(_i + 1)..(end - 1)];
            _i = end;
            return inner;
        }

        // ---------- key = value ----------

        private void ParseKeyValue(int statementLine, string? leadingComment)
        {
            var parts = new List<string>();
            if (!TryParseKeyPath(parts) || parts.Count == 0)
            {
                SkipToEol();
                return;
            }
            SkipSpaces();
            if (_i >= _s.Length || _s[_i] != '=')
            {
                Warn($"第 {statementLine} 行不是可识别的 key = value 语句，已原样保留。");
                SkipToEol();
                return;
            }
            _i++;
            SkipSpaces();
            if (_i >= _s.Length || _s[_i] == '\n' || _s[_i] == '\r' || _s[_i] == '#')
            {
                Warn($"第 {statementLine} 行缺少值，已原样保留。");
                SkipToEol();
                return;
            }

            var value = ParseValue();
            SkipSpaces();
            string? inlineComment = null;
            if (_i < _s.Length && _s[_i] == '#') inlineComment = ReadCommentToEol();
            SkipSpaces();
            if (_i < _s.Length && _s[_i] != '\n' && _s[_i] != '\r')
            {
                Warn($"第 {statementLine} 行的值后有多余内容，已原样保留。");
                SkipToEol();
                return;
            }

            if (_fieldCount >= ConfigLimits.MaxFieldsPerFile)
            {
                Truncated = true;
                return;
            }
            var keyPath = string.Join(".", parts);
            var fullPath = string.IsNullOrEmpty(_sectionDisplay) ? keyPath : _sectionDisplay + "." + keyPath;
            var langPath = string.IsNullOrEmpty(_sectionLang) ? keyPath : _sectionLang + "." + keyPath;
            var group = _doc.GetOrAddGroup(_sectionDisplay, _sectionDisplay, _sectionLang);
            var comment = JoinComments(leadingComment, inlineComment);
            _doc.AddField(group, keyPath, fullPath, langPath, value.Kind, value.Raw, value.ValueText, value.Start, value.End,
                value.Quote, value.Multiline, value.Special, value.ReadOnly, value.ReadOnlyReason, comment);
            _fieldCount++;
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

        // ---------- values ----------

        private ParsedValue ParseValue()
        {
            var start = _i;
            var c = _s[_i];
            if (c == '"' || c == '\'') return ParseStringValue(c);
            if (c == '[')
            {
                var end = ScanArray(start);
                _i = end;
                return ComplexValue(start, end, "数组值，仅只读预览");
            }
            if (c == '{')
            {
                var end = ScanInlineTable(start);
                _i = end;
                return ComplexValue(start, end, "内联表值，仅只读预览");
            }

            var i = _i;
            while (i < _s.Length && _s[i] != '\n' && _s[i] != '\r' && _s[i] != '#') i++;
            var endScalar = i;
            while (endScalar > _i && (_s[endScalar - 1] == ' ' || _s[endScalar - 1] == '\t')) endScalar--;
            var raw = _s[_i..endScalar];
            _i = endScalar;
            var value = new ParsedValue { Start = start, End = endScalar, Raw = raw, ValueText = raw };
            if (raw.Length == 0) throw Error("缺少值", start);

            if (raw is "true" or "false")
            {
                value.Kind = ConfigValueKind.Boolean;
                return value;
            }
            if (LooksLikeDateTime(raw))
            {
                value.Kind = ConfigValueKind.Complex;
                value.ReadOnly = true;
                value.ReadOnlyReason = "日期/时间值，仅只读预览";
                return value;
            }
            if (TryParseInteger(raw, out var integer))
            {
                value.Kind = ConfigValueKind.Integer;
                value.ValueText = integer.ToString(CultureInfo.InvariantCulture);
                return value;
            }
            if (raw is "inf" or "+inf" or "-inf" or "nan" or "+nan" or "-nan")
            {
                value.Kind = ConfigValueKind.Float;
                value.Special = true;
                value.ReadOnly = true;
                value.ReadOnlyReason = "特殊数值，仅只读预览";
                return value;
            }
            if (TryParseFloat(raw, out var number))
            {
                if (double.IsNaN(number) || double.IsInfinity(number))
                {
                    value.Kind = ConfigValueKind.Float;
                    value.Special = true;
                    value.ReadOnly = true;
                    value.ReadOnlyReason = "数值超出范围，仅只读预览";
                    value.ValueText = double.IsNaN(number) ? "NaN" : number < 0 ? "-Infinity" : "Infinity";
                    return value;
                }
                value.Kind = ConfigValueKind.Float;
                value.ValueText = ConfigFormatting.FormatFloat(number);
                return value;
            }
            value.Kind = ConfigValueKind.Complex;
            value.ReadOnly = true;
            value.ReadOnlyReason = "无法识别的标量值，仅只读预览";
            return value;
        }

        private static ParsedValue ComplexValue(int start, int end, string reason) => new()
        {
            Start = start,
            End = end,
            Raw = "",
            Kind = ConfigValueKind.Complex,
            ReadOnly = true,
            ReadOnlyReason = reason,
        };

        private ParsedValue ParseStringValue(char quote)
        {
            var start = _i;
            if (quote == '"')
            {
                if (_i + 2 < _s.Length && _s[_i + 1] == '"' && _s[_i + 2] == '"')
                {
                    var end = ScanMultilineBasic(start);
                    var inner = _s[(start + 3)..(end - 3)];
                    _i = end;
                    return StringValue(start, end, DecodeBasic(inner, true), true);
                }
                var endSingle = ScanBasicSingleLine(start);
                var innerSingle = _s[(start + 1)..(endSingle - 1)];
                _i = endSingle;
                return StringValue(start, endSingle, DecodeBasic(innerSingle, false), false);
            }
            if (_i + 2 < _s.Length && _s[_i + 1] == '\'' && _s[_i + 2] == '\'')
            {
                var end = ScanMultilineLiteral(start);
                var inner = _s[(start + 3)..(end - 3)];
                _i = end;
                return StringValue(start, end, DecodeMultilineLiteral(inner), true);
            }
            var endLit = ScanLiteralSingleLine(start);
            var innerLit = _s[(start + 1)..(endLit - 1)];
            _i = endLit;
            return StringValue(start, endLit, innerLit, false);
        }

        private ParsedValue StringValue(int start, int end, string decoded, bool multiline) => new()
        {
            Start = start,
            End = end,
            Kind = ConfigValueKind.String,
            Raw = _s[start..end],
            ValueText = decoded,
            Quote = _s[start],
            Multiline = multiline,
        };

        private static bool LooksLikeDateTime(string raw)
        {
            if (raw.Length < 8) return false;
            // 1979-05-27、07:32:00、1979-05-27T07:32:00Z、1979-05-27 07:32:00.999999-07:00
            return DateTimePattern().IsMatch(raw) || TimePattern().IsMatch(raw);
        }

        [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}(?:[Tt ]\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:[Zz]|[+-]\d{2}:\d{2})?)?$")]
        private static partial Regex DateTimePattern();

        [GeneratedRegex(@"^\d{2}:\d{2}:\d{2}(?:\.\d+)?$")]
        private static partial Regex TimePattern();

        private static bool TryParseInteger(string raw, out long value)
        {
            value = 0;
            if (raw.Length == 0) return false;
            var text = raw.Replace("_", "");
            try
            {
                if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                {
                    if (text.Length <= 2) return false;
                    var hex = text[2..];
                    if (!ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var u) || u > long.MaxValue) return false;
                    value = (long)u;
                    return true;
                }
                if (text.StartsWith("0o", StringComparison.OrdinalIgnoreCase))
                {
                    if (text.Length <= 2) return false;
                    var digits = text[2..];
                    var result = 0L;
                    foreach (var ch in digits)
                    {
                        if (ch is < '0' or > '7') return false;
                        checked { result = result * 8 + (ch - '0'); }
                    }
                    value = result;
                    return true;
                }
                if (text.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
                {
                    if (text.Length <= 2) return false;
                    var digits = text[2..];
                    var result = 0L;
                    foreach (var ch in digits)
                    {
                        if (ch is not ('0' or '1')) return false;
                        checked { result = result * 2 + (ch - '0'); }
                    }
                    value = result;
                    return true;
                }
                if (text.Length == 0) return false;
                for (var k = 0; k < text.Length; k++)
                {
                    var ch = text[k];
                    if (k == 0 && (ch == '+' || ch == '-')) continue;
                    if (!char.IsAsciiDigit(ch)) return false;
                }
                return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
            }
            catch (OverflowException)
            {
                return false;
            }
        }

        private static bool TryParseFloat(string raw, out double value)
        {
            value = 0;
            if (raw.Length == 0) return false;
            var hasMarker = false;
            foreach (var ch in raw)
            {
                if (ch == '.') { hasMarker = true; continue; }
                if (ch is 'e' or 'E') { hasMarker = true; continue; }
                if (ch is '+' or '-' or '_' || char.IsAsciiDigit(ch)) continue;
                return false;
            }
            if (!hasMarker) return false;
            var text = raw.Replace("_", "");
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        // ---------- raw scanners ----------

        private int ScanBasicSingleLine(int start)
        {
            var i = start + 1;
            while (i < _s.Length)
            {
                var c = _s[i];
                if (c == '\\')
                {
                    i += 2;
                    continue;
                }
                if (c == '"') return i + 1;
                if (c == '\n' || c == '\r') break;
                i++;
            }
            throw Error("基本字符串未闭合", start);
        }

        private int ScanLiteralSingleLine(int start)
        {
            var i = start + 1;
            while (i < _s.Length)
            {
                var c = _s[i];
                if (c == '\'') return i + 1;
                if (c == '\n' || c == '\r') break;
                i++;
            }
            throw Error("字面量字符串未闭合", start);
        }

        private int ScanMultilineBasic(int start)
        {
            var i = start + 3;
            while (i < _s.Length)
            {
                var c = _s[i];
                if (c == '\\')
                {
                    i += 2;
                    continue;
                }
                if (c == '"')
                {
                    var run = 0;
                    while (i + run < _s.Length && _s[i + run] == '"') run++;
                    if (run >= 3) return i + run;
                    i += run;
                    continue;
                }
                i++;
            }
            throw Error("多行基本字符串未闭合", start);
        }

        private int ScanMultilineLiteral(int start)
        {
            var i = start + 3;
            while (i < _s.Length)
            {
                if (_s[i] == '\'')
                {
                    var run = 0;
                    while (i + run < _s.Length && _s[i + run] == '\'') run++;
                    if (run >= 3) return i + run;
                    i += run;
                    continue;
                }
                i++;
            }
            throw Error("多行字面量字符串未闭合", start);
        }

        private int SkipStringAt(int i)
        {
            var c = _s[i];
            if (c == '"')
            {
                if (i + 2 < _s.Length && _s[i + 1] == '"' && _s[i + 2] == '"') return ScanMultilineBasic(i);
                return ScanBasicSingleLine(i);
            }
            if (i + 2 < _s.Length && _s[i + 1] == '\'' && _s[i + 2] == '\'') return ScanMultilineLiteral(i);
            return ScanLiteralSingleLine(i);
        }

        private int ScanArray(int start)
        {
            var i = start;
            var depth = 0;
            while (i < _s.Length)
            {
                var c = _s[i];
                if (c == '"' || c == '\'')
                {
                    i = SkipStringAt(i);
                    continue;
                }
                if (c == '#')
                {
                    while (i < _s.Length && _s[i] != '\n' && _s[i] != '\r') i++;
                    continue;
                }
                if (c == '[')
                {
                    depth++;
                    i++;
                    continue;
                }
                if (c == ']')
                {
                    depth--;
                    i++;
                    if (depth == 0) return i;
                    continue;
                }
                i++;
            }
            throw Error("数组未闭合", start);
        }

        private int ScanInlineTable(int start)
        {
            var i = start;
            var braces = 0;
            while (i < _s.Length)
            {
                var c = _s[i];
                if (c == '"' || c == '\'')
                {
                    i = SkipStringAt(i);
                    continue;
                }
                if (c == '#')
                {
                    while (i < _s.Length && _s[i] != '\n' && _s[i] != '\r') i++;
                    continue;
                }
                if (c == '{') braces++;
                else if (c == '}')
                {
                    braces--;
                    i++;
                    if (braces == 0) return i;
                    continue;
                }
                i++;
            }
            throw Error("内联表未闭合", start);
        }

        private static string DecodeMultilineLiteral(string inner)
        {
            if (inner.StartsWith("\r\n", StringComparison.Ordinal)) inner = inner[2..];
            else if (inner.StartsWith('\n')) inner = inner[1..];
            return inner.Replace("\r\n", "\n").Replace('\r', '\n');
        }

        private static string DecodeBasic(string inner, bool multiline)
        {
            if (multiline)
            {
                if (inner.StartsWith("\r\n", StringComparison.Ordinal)) inner = inner[2..];
                else if (inner.StartsWith('\n')) inner = inner[1..];
            }
            var sb = new StringBuilder(inner.Length);
            for (var i = 0; i < inner.Length; i++)
            {
                var c = inner[i];
                if (c == '\r' && multiline)
                {
                    if (i + 1 < inner.Length && inner[i + 1] == '\n') i++;
                    sb.Append('\n');
                    continue;
                }
                if (c != '\\')
                {
                    sb.Append(c);
                    continue;
                }
                if (++i >= inner.Length) break;
                var e = inner[i];
                switch (e)
                {
                    case 'b': sb.Append('\b'); break;
                    case 't': sb.Append('\t'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'r': sb.Append('\r'); break;
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case 'u':
                        if (TryReadHex(inner, i + 1, 4, out var u4))
                        {
                            sb.Append((char)u4);
                            i += 4;
                        }
                        else
                        {
                            sb.Append('\\').Append(e);
                        }
                        break;
                    case 'U':
                        if (TryReadHex(inner, i + 1, 8, out var u8) && u8 <= 0x10FFFF && u8 >= 0 && (u8 < 0xD800 || u8 > 0xDFFF))
                        {
                            sb.Append(char.ConvertFromUtf32(u8));
                            i += 8;
                        }
                        else
                        {
                            sb.Append('\\').Append(e);
                        }
                        break;
                    case ' ':
                    case '\t':
                        if (multiline && IsLineEndingBackslash(inner, i, out var afterLine))
                        {
                            i = afterLine - 1;
                        }
                        else
                        {
                            sb.Append('\\').Append(e);
                        }
                        break;
                    case '\n':
                    case '\r':
                        if (multiline)
                        {
                            if (e == '\r' && i + 1 < inner.Length && inner[i + 1] == '\n') i++;
                            while (i + 1 < inner.Length && inner[i + 1] is ' ' or '\t' or '\n' or '\r') i++;
                        }
                        else
                        {
                            sb.Append('\\').Append(e);
                        }
                        break;
                    default:
                        sb.Append(e);
                        break;
                }
            }
            return sb.ToString();
        }

        private static bool IsLineEndingBackslash(string text, int position, out int afterTrivia)
        {
            var i = position;
            while (i < text.Length && (text[i] == ' ' || text[i] == '\t')) i++;
            if (i < text.Length && (text[i] == '\n' || text[i] == '\r'))
            {
                if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                i++;
                while (i < text.Length && text[i] is ' ' or '\t' or '\n' or '\r') i++;
                afterTrivia = i;
                return true;
            }
            afterTrivia = position;
            return false;
        }

        private static bool TryReadHex(string text, int start, int count, out int value)
        {
            value = 0;
            if (start < 0 || start + count > text.Length) return false;
            for (var i = 0; i < count; i++)
            {
                var c = text[start + i];
                value <<= 4;
                if (c is >= '0' and <= '9') value |= c - '0';
                else if (c is >= 'a' and <= 'f') value |= c - 'a' + 10;
                else if (c is >= 'A' and <= 'F') value |= c - 'A' + 10;
                else return false;
            }
            return true;
        }
    }
}
