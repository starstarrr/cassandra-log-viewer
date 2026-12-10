using System.Net;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using LogShip.Agent;
using LogShip.Ingest;
using LogShip.V1;
using Microsoft.Extensions.Logging.Abstractions;

namespace LogShip.Tests;

public class IngestTests
{
    private static ShipRequest Batch(int count, long firstOffset = 0)
    {
        var request = new ShipRequest { Node = "node1", LogFile = "system.log", FileId = "0123456789abcdef0123456789abcdef" };
        for (var i = 0; i < count; i++)
        {
            request.Events.Add(new LogEvent
            {
                Timestamp = Timestamp.FromDateTimeOffset(new DateTimeOffset(2026, 11, 10, 19, 20, 0, TimeSpan.Zero).AddSeconds(i)),
                Level = Level.Info,
                Thread = "main",
                SourceFile = "A.java",
                SourceLine = 1,
                Message = $"event {i}",
                Offset = firstOffset + (i * 100),
            });
        }

        return request;
    }

    [Fact]
    public async Task ShipStoresEveryEventAndInstallsTheTemplateOnce()
    {
        using var host = new IngestHost();
        var client = host.CreateGrpcClient();

        var reply = await client.ShipAsync(Batch(3));
        await client.ShipAsync(Batch(2, firstOffset: 1000));

        Assert.Equal(3, reply.Indexed);
        Assert.Equal(5, host.OpenSearch.Docs.Count);
        Assert.Equal(1, host.OpenSearch.TemplatePuts);
        var doc = host.OpenSearch.Docs.Values.First(d => (string?)d["message"] == "event 0");
        Assert.Equal("cassandra-logs-2026.11.10", (string?)doc["_index"]);
        Assert.Equal("node1", (string?)doc["node"]);
    }

    [Fact]
    public async Task ResendingABatchOverwritesInsteadOfDuplicating()
    {
        using var host = new IngestHost();
        var client = host.CreateGrpcClient();
        await client.ShipAsync(Batch(4));
        await client.ShipAsync(Batch(4)); // reply was "lost", the agent sends it again
        Assert.Equal(4, host.OpenSearch.Docs.Count);
        Assert.Equal(2, host.OpenSearch.BulkCalls);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, StatusCode.Unavailable)]
    [InlineData(HttpStatusCode.TooManyRequests, StatusCode.Unavailable)]
    [InlineData(HttpStatusCode.BadRequest, StatusCode.Aborted)]
    public async Task OpenSearchFailuresMapToGrpcStatus(HttpStatusCode upstream, StatusCode expected)
    {
        using var host = new IngestHost();
        host.OpenSearch.FailNext.Enqueue(upstream);
        var e = await Assert.ThrowsAsync<RpcException>(() => host.CreateGrpcClient().ShipAsync(Batch(1)).ResponseAsync);
        Assert.Equal(expected, e.StatusCode);
        Assert.Empty(host.OpenSearch.Docs);
    }

    [Fact]
    public async Task RejectedDocumentsAreReported()
    {
        using var host = new IngestHost();
        host.OpenSearch.RejectNextItems = 1;
        var e = await Assert.ThrowsAsync<RpcException>(() => host.CreateGrpcClient().ShipAsync(Batch(3)).ResponseAsync);
        Assert.Equal(StatusCode.Aborted, e.StatusCode);
        Assert.Contains("1 of 3 docs failed", e.Status.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "system.log", "f", "node is required")]
    [InlineData("node1", "", "f", "log_file is required")]
    [InlineData("node1", "system.log", "", "file_id is required")]
    public async Task InvalidBatchesAreRejected(string node, string file, string fileId, string message)
    {
        using var host = new IngestHost();
        var request = Batch(1);
        request.Node = node;
        request.LogFile = file;
        request.FileId = fileId;
        var e = await Assert.ThrowsAsync<RpcException>(() => host.CreateGrpcClient().ShipAsync(request).ResponseAsync);
        Assert.Equal(StatusCode.InvalidArgument, e.StatusCode);
        Assert.Equal(message, e.Status.Detail);
        Assert.Equal(0, host.OpenSearch.BulkCalls);
    }

    [Fact]
    public void BulkBodyIsActionThenDocumentPerEvent()
    {
        var request = Batch(2);
        var lines = OpenSearchWriter.BulkBody(request).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, lines.Length);
        var action = JsonNode.Parse(lines[0])!["index"]!;
        Assert.Equal("cassandra-logs-2026.11.10", (string?)action["_index"]);
        Assert.Equal(DocBuilder.DocId(request, request.Events[0]), (string?)action["_id"]);
        Assert.Equal("event 0", (string?)JsonNode.Parse(lines[1])!["message"]);
    }

    [Fact]
    public void DocIdDependsOnlyOnPosition()
    {
        var a = Batch(1);
        var b = Batch(1);
        b.Events[0].Message = "different text, same position";
        Assert.Equal(DocBuilder.DocId(a, a.Events[0]), DocBuilder.DocId(b, b.Events[0]));
        b.FileId = "ffffffffffffffffffffffffffffffff"; // rotated file
        Assert.NotEqual(DocBuilder.DocId(a, a.Events[0]), DocBuilder.DocId(b, b.Events[0]));
    }

    [Fact]
    public void ProtobufFieldNumbersAreFrozen()
    {
        // Renumbering a field silently breaks agents that are already deployed.
        var fields = LogEvent.Descriptor.Fields.InFieldNumberOrder().ToDictionary(f => f.Name, f => f.FieldNumber);
        Assert.Equal(
            new Dictionary<string, int>
            {
                ["timestamp"] = 1, ["level"] = 2, ["thread"] = 3, ["source_file"] = 4,
                ["source_line"] = 5, ["message"] = 6, ["stack"] = 7, ["offset"] = 8,
            },
            fields);
        Assert.Equal(
            new[] { ("node", 1), ("log_file", 2), ("file_id", 3), ("events", 4) },
            ShipRequest.Descriptor.Fields.InFieldNumberOrder().Select(f => (f.Name, f.FieldNumber)));
    }

    [Fact]
    public void ProtobufBatchIsSmallerThanTheJsonBulkBody()
    {
        var request = Batch(200);
        var protobufBytes = request.CalculateSize();
        var jsonBytes = System.Text.Encoding.UTF8.GetByteCount(OpenSearchWriter.BulkBody(request));
        Assert.True(protobufBytes < jsonBytes / 2, $"protobuf {protobufBytes} B vs JSON {jsonBytes} B");
    }

    [Fact]
    public async Task AgentShipsALogDirectoryEndToEndAndRetriesAfterAnOutage()
    {
        using var host = new IngestHost();
        using var dir = new TempDir();
        Directory.CreateDirectory(Path.Combine(dir.Root, "node1"));
        File.Copy(Fixtures.Path("parity", "logs", "node2", "system.log"), Path.Combine(dir.Root, "node1", "system.log"));
        var statePath = dir.File("state.json");
        var client = host.CreateGrpcClient();

        // OpenSearch is down for the first round: nothing is committed.
        host.OpenSearch.FailNext.Enqueue(HttpStatusCode.ServiceUnavailable);
        var collector = new Collector(dir.Root, new StateStore(statePath), client, NullLogger.Instance);
        var first = await collector.RunRoundAsync(CancellationToken.None);
        Assert.Equal(0, first.Shipped);
        Assert.Equal(0, collector.Tailers.Single().State.Offset);

        // It comes back: the agent catches up.
        var total = await collector.RunAsync(TimeSpan.Zero, once: true, CancellationToken.None);
        Assert.Equal(23, total); // node2 fixture: 23 events, as the Python collector counts them
        Assert.Equal(23, host.OpenSearch.Docs.Count);

        // A new agent with no saved state re-reads everything: same ids, no duplicates.
        File.Delete(statePath);
        var fresh = new Collector(dir.Root, new StateStore(statePath), client, NullLogger.Instance);
        await fresh.RunAsync(TimeSpan.Zero, once: true, CancellationToken.None);
        Assert.Equal(23, host.OpenSearch.Docs.Count);
    }
}
