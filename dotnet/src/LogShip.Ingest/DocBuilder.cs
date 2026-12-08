using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LogShip.V1;

namespace LogShip.Ingest;

/// <summary>
/// Turns a shipped event into the OpenSearch document. Produces the same fields and values as
/// LogEvent.to_doc() in collector/parser.py, so the API and the filter page work unchanged
/// (opensearch/index-template.json maps these fields with "dynamic": "strict").
/// </summary>
internal static partial class DocBuilder
{
    public const string IndexPrefix = "cassandra-logs-";

    [GeneratedRegex(@"[:\-]\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex WorkerSuffix();

    public static JsonObject ToDoc(ShipRequest batch, LogEvent e)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(e);

        var doc = new JsonObject
        {
            ["@timestamp"] = e.Timestamp.ToDateTimeOffset().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'+00:00'", CultureInfo.InvariantCulture),
            ["level"] = LevelName(e.Level),
            ["node"] = batch.Node,
            ["thread"] = e.Thread,
            // Pool name without the worker number: "CompactionExecutor:3" -> "CompactionExecutor"
            ["thread_pool"] = WorkerSuffix().Replace(e.Thread, "", 1),
            ["logger"] = Logger(e.SourceFile),
            ["source_file"] = e.SourceFile,
            ["source_line"] = e.HasSourceLine ? e.SourceLine : null,
            ["message"] = e.Message,
            ["log_file"] = batch.LogFile,
            ["offset"] = e.Offset,
        };

        if (e.Stack.Count > 0)
        {
            doc["stack_trace"] = string.Join('\n', e.Stack);
            // First exception line, e.g. "java.io.IOException: Broken pipe"
            doc["exception"] = (e.Stack.FirstOrDefault(s => !s.TrimStart().StartsWith("at ", StringComparison.Ordinal)) ?? e.Stack[0]).Trim();
        }

        return doc;
    }

    /// <summary>One index per day, so old days are deleted cheaply by dropping the index.</summary>
    public static string IndexName(LogEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return IndexPrefix + e.Timestamp.ToDateTimeOffset().ToString("yyyy.MM.dd", CultureInfo.InvariantCulture);
    }

    /// <summary>Stable id from the event's position, so a re-sent batch overwrites itself.</summary>
    public static string DocId(ShipRequest batch, LogEvent e)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(e);
        var key = string.Create(CultureInfo.InvariantCulture, $"{batch.Node}|{batch.LogFile}|{batch.FileId}|{e.Offset}");
#pragma warning disable CA5350 // SHA-1 is an id here, not a security control.
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
#pragma warning restore CA5350
    }

    public static string LevelName(Level level) => level switch
    {
        Level.Trace => "TRACE",
        Level.Debug => "DEBUG",
        Level.Info => "INFO",
        Level.Warn => "WARN",
        Level.Error => "ERROR",
        _ => "UNKNOWN",
    };

    // Class name from the source file: "Gossiper.java" -> "Gossiper"
    private static string Logger(string sourceFile)
    {
        var dot = sourceFile.LastIndexOf('.');
        return dot < 0 ? sourceFile : sourceFile[..dot];
    }
}
