using System.Globalization;
using System.Text.RegularExpressions;

namespace LogShip.Agent;

/// <summary>One Cassandra log entry: a header line plus any continuation lines (a stack trace).</summary>
internal sealed class ParsedEvent
{
    public required DateTimeOffset Timestamp { get; init; }
    public required string Level { get; init; }
    public required string Thread { get; init; }
    public required string SourceFile { get; init; }
    public int? SourceLine { get; init; }
    public required string Message { get; init; }
    public List<string> Stack { get; } = [];
    public long Offset { get; set; }
}

/// <summary>
/// Parses Cassandra's logback pattern, the same rules as collector/parser.py:
/// <c>%-5level [%thread] %date{"yyyy-MM-dd'T'HH:mm:ss,SSS", UTC} %F:%L - %msg%n</c>.
/// Cassandra 4.x printed a space instead of the T; both are accepted, and both are read as UTC.
/// </summary>
internal static partial class LogParser
{
    // The thread name is matched lazily up to the "] <timestamp>" that follows it,
    // so thread names that contain "]" still parse.
    [GeneratedRegex(
        @"^(?<level>TRACE|DEBUG|INFO|WARN|ERROR)\s+" +
        @"\[(?<thread>.*?)\]\s+" +
        @"(?<ts>\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2},\d{3})\s+" +
        @"(?<source>[^\s:]+):(?<line>\d+|\?)\s+-\s?" +
        @"(?<message>.*)$",
        RegexOptions.CultureInvariant)]
    private static partial Regex HeaderRegex();

    /// <summary>Returns an event if <paramref name="line"/> starts a new log entry, else null.</summary>
    public static ParsedEvent? ParseHeader(string line)
    {
        var m = HeaderRegex().Match(line.TrimEnd('\r', '\n'));
        if (!m.Success)
        {
            return null;
        }

        var ts = m.Groups["ts"].Value.Replace('T', ' ');
        if (!DateTime.TryParseExact(ts, "yyyy-MM-dd HH:mm:ss,fff", CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc))
        {
            return null; // e.g. month 13: not a header line we can trust
        }

        var lineText = m.Groups["line"].Value;
        return new ParsedEvent
        {
            Timestamp = new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)),
            Level = m.Groups["level"].Value,
            Thread = m.Groups["thread"].Value,
            SourceFile = m.Groups["source"].Value,
            SourceLine = int.TryParse(lineText, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null,
            Message = m.Groups["message"].Value,
        };
    }

    /// <summary>Groups whole lines into events; lines before the first header are dropped.</summary>
    public static List<ParsedEvent> ParseLines(IEnumerable<string> lines)
    {
        var events = new List<ParsedEvent>();
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r', '\n');
            var ev = ParseHeader(line);
            if (ev is not null)
            {
                events.Add(ev);
            }
            else if (events.Count > 0 && !string.IsNullOrWhiteSpace(line))
            {
                events[^1].Stack.Add(line);
            }
        }

        return events;
    }
}
