using System.Text.RegularExpressions;

namespace SweetPotatoManager.Services.Diagnostics;

/// <summary>游戏输出和历史证据在被截断、缓存或写入日志前共用此过滤器。</summary>
internal static class SessionLogFilter
{
    private static readonly Regex PrivateLine = new(
        @"(?i)\[chat\]|command line:|hskey-[a-z]+-|(?:authorization|api[_-]?key|--secret|--auth|(?:set-)?cookie|passwd|password|(?:access|refresh|client|id)?[_-]?token|auth[_-]?(?:key|id)|--session|--userProperties)[""']?(?:\s|[=:,])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // 输出可能是 HTTP 头、JSON、逗号分隔的启动参数或含空格的值。整行丢弃，避免保留后半段。
    public static string Clean(string? line) =>
        string.IsNullOrWhiteSpace(line) || PrivateLine.IsMatch(line) ? "" : line;
}
