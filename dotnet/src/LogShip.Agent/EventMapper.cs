using Google.Protobuf.WellKnownTypes;
using LogShip.V1;

namespace LogShip.Agent;

internal static class EventMapper
{
    public static ShipRequest ToRequest(FileTailer tailer, TailBatch batch)
    {
        ArgumentNullException.ThrowIfNull(tailer);
        ArgumentNullException.ThrowIfNull(batch);
        var request = new ShipRequest { Node = tailer.Node, LogFile = tailer.LogFile, FileId = batch.FileId };
        request.Events.AddRange(batch.Events.Select(ToProto));
        return request;
    }

    public static LogEvent ToProto(ParsedEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var proto = new LogEvent
        {
            Timestamp = Timestamp.FromDateTimeOffset(e.Timestamp),
            Level = ToLevel(e.Level),
            Thread = e.Thread,
            SourceFile = e.SourceFile,
            Message = e.Message,
            Offset = e.Offset,
        };
        if (e.SourceLine is { } line)
        {
            proto.SourceLine = line;
        }

        proto.Stack.AddRange(e.Stack);
        return proto;
    }

    public static Level ToLevel(string level) => level switch
    {
        "TRACE" => Level.Trace,
        "DEBUG" => Level.Debug,
        "INFO" => Level.Info,
        "WARN" => Level.Warn,
        "ERROR" => Level.Error,
        _ => Level.Unspecified,
    };
}
