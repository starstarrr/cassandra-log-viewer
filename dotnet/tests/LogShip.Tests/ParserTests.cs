using LogShip.Agent;
using LogShip.Ingest;
using LogShip.V1;

namespace LogShip.Tests;

// Same cases as tests/test_parser.py, run against the C# parser.
public class ParserTests
{
    [Fact]
    public void ParsesEveryRealLine()
    {
        // Fixtures/real_lines.log is tests/fixtures/real_lines.log, copied from the lab cluster.
        var lines = File.ReadAllLines(Fixtures.Path("real_lines.log"));
        var events = LogParser.ParseLines(lines);
        Assert.Equal(lines.Length, events.Count);
        Assert.Equal(["DEBUG", "INFO", "WARN"], events.Select(e => e.Level).Distinct().Order());
    }

    [Fact]
    public void HeaderFields()
    {
        var ev = LogParser.ParseHeader(
            "WARN  [GossipTasks:1] 2026-11-10T19:21:40,244 FailureDetector.java:347 - " +
            "Not marking nodes down due to local pause of 67206958991ns > 5000000000ns")!;
        Assert.Equal("WARN", ev.Level);
        Assert.Equal("GossipTasks:1", ev.Thread);
        Assert.Equal(new DateTimeOffset(2026, 11, 10, 19, 21, 40, 244, TimeSpan.Zero), ev.Timestamp);
        Assert.Equal("FailureDetector.java", ev.SourceFile);
        Assert.Equal(347, ev.SourceLine);
        Assert.StartsWith("Not marking nodes down", ev.Message);

        var doc = DocBuilder.ToDoc(new ShipRequest { Node = "node1", LogFile = "system.log", FileId = "f" }, EventMapper.ToProto(ev));
        Assert.Equal("2026-11-10T19:21:40.244+00:00", (string?)doc["@timestamp"]);
        Assert.Equal("GossipTasks", (string?)doc["thread_pool"]);
        Assert.Equal("FailureDetector", (string?)doc["logger"]);
    }

    [Fact]
    public void Cassandra4SpaceTimestampAlsoParses()
    {
        var ev = LogParser.ParseHeader("INFO  [main] 2024-01-02 03:04:05,678 StorageService.java:123 - Starting")!;
        Assert.Equal(new DateTimeOffset(2024, 1, 2, 3, 4, 5, 678, TimeSpan.Zero), ev.Timestamp);
    }

    [Fact]
    public void ThreadNameWithBracketsAndUnknownLineNumber()
    {
        var ev = LogParser.ParseHeader("ERROR [Pool [x]-2] 2026-11-10T19:00:00,000 Foo.java:? - boom")!;
        Assert.Equal("Pool [x]-2", ev.Thread);
        Assert.Null(ev.SourceLine);
        Assert.Equal("boom", ev.Message);
    }

    [Theory]
    [InlineData("java.lang.RuntimeException: x")]
    [InlineData("\tat org.apache.cassandra.Foo.bar(Foo.java:1)")]
    [InlineData("")]
    [InlineData("INFO  [main] 2026-13-40T19:00:00,000 Foo.java:1 - impossible date")]
    public void NonHeaderLinesAreNotEvents(string line) => Assert.Null(LogParser.ParseHeader(line));

    [Fact]
    public void StackTraceLinesAttachToPreviousEvent()
    {
        string[] lines =
        [
            "ERROR [Native-Transport-Requests-1] 2026-11-10T19:30:00,001 ErrorMessage.java:457 - Unexpected exception during request",
            "java.lang.IllegalStateException: example",
            "\tat org.apache.cassandra.transport.Message$Dispatcher.run(Message.java:1)",
            "\tat java.base/java.lang.Thread.run(Thread.java:840)",
            "INFO  [main] 2026-11-10T19:30:01,000 Foo.java:1 - next",
        ];
        var events = LogParser.ParseLines(lines);
        Assert.Equal(2, events.Count);
        Assert.Equal(3, events[0].Stack.Count);

        var doc = DocBuilder.ToDoc(new ShipRequest { Node = "n", LogFile = "system.log", FileId = "f" }, EventMapper.ToProto(events[0]));
        Assert.Equal("java.lang.IllegalStateException: example", (string?)doc["exception"]);
        Assert.Equal("Native-Transport-Requests", (string?)doc["thread_pool"]);
        Assert.Null(events[1].Stack.FirstOrDefault());
    }
}
