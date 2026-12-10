using System.Text.Json.Nodes;
using LogShip.Agent;
using LogShip.Ingest;
using Xunit.Abstractions;

namespace LogShip.Tests;

/// <summary>
/// The C# agent and ingest service must produce exactly the documents the Python collector does,
/// so the FastAPI page and the strict index mapping keep working.
/// Fixtures/parity/python-docs.ndjson was written by dotnet/tools/python_docs.py from Fixtures/parity/logs.
/// </summary>
public class ParityTests(ITestOutputHelper output)
{
    [Fact]
    public void FixtureLogsGiveTheSameDocumentsAsPython()
    {
        var (matched, total) = Compare(Fixtures.Path("parity", "logs"), Fixtures.Path("parity", "python-docs.ndjson"));
        Assert.Equal(total, matched);
        Assert.Equal(156, total);
    }

    /// <summary>
    /// Whole-cluster check, run by dotnet/tools/parity.sh against the lab logs on disk
    /// (they are not committed). Does nothing when those environment variables are not set.
    /// </summary>
    [Fact]
    [Trait("Category", "LocalParity")]
    public void LocalLabLogsGiveTheSameDocumentsAsPython()
    {
        var logs = Environment.GetEnvironmentVariable("LOGSHIP_PARITY_LOGS");
        var expected = Environment.GetEnvironmentVariable("LOGSHIP_PARITY_EXPECTED");
        if (string.IsNullOrEmpty(logs) || string.IsNullOrEmpty(expected))
        {
            output.WriteLine("LOGSHIP_PARITY_LOGS / LOGSHIP_PARITY_EXPECTED not set: skipped.");
            return;
        }

        var (matched, total) = Compare(logs, expected);
        output.WriteLine($"parity: {matched} of {total} documents identical");

        // Wire size: the Protobuf batches the agent sends vs the NDJSON bulk body for the same events.
        long protobufBytes = 0, ndjsonBytes = 0;
        foreach (var request in Requests(logs))
        {
            protobufBytes += Google.Protobuf.MessageExtensions.ToByteArray(request).Length;
            ndjsonBytes += System.Text.Encoding.UTF8.GetByteCount(OpenSearchWriter.BulkBody(request));
        }

        output.WriteLine($"wire size: protobuf {protobufBytes:N0} B, NDJSON bulk {ndjsonBytes:N0} B ({100.0 * protobufBytes / ndjsonBytes:F1}%)");
        Assert.Equal(total, matched);
    }

    private static IEnumerable<LogShip.V1.ShipRequest> Requests(string logsDir)
    {
        foreach (var nodeDir in Directory.GetDirectories(logsDir).Order(StringComparer.Ordinal))
        {
            foreach (var (name, keep) in Collector.Files)
            {
                var path = Path.Combine(nodeDir, name);
                if (File.Exists(path))
                {
                    var tailer = new FileTailer(path, Path.GetFileName(nodeDir), new FileState(), keep);
                    var batches = new List<TailBatch>();
                    tailer.Drain(batches);
                    foreach (var batch in batches.Where(b => b.Events.Count > 0))
                    {
                        yield return EventMapper.ToRequest(tailer, batch);
                    }
                }
            }
        }
    }

    private (int Matched, int Total) Compare(string logsDir, string expectedPath)
    {
        var expected = File.ReadLines(expectedPath).Select(l => JsonNode.Parse(l)!.AsObject()).ToList();
        var actual = CSharpDocs(logsDir);
        Assert.Equal(expected.Count, actual.Count);

        var matched = 0;
        for (var i = 0; i < expected.Count; i++)
        {
            if (JsonNode.DeepEquals(expected[i], actual[i]))
            {
                matched++;
            }
            else if (matched + 5 > i)
            {
                output.WriteLine($"differs at {i}:\n  python: {expected[i].ToJsonString()}\n  csharp: {actual[i].ToJsonString()}");
            }
        }

        return (matched, expected.Count);
    }

    private static List<JsonObject> CSharpDocs(string logsDir)
    {
        var docs = new List<JsonObject>();
        foreach (var nodeDir in Directory.GetDirectories(logsDir).Order(StringComparer.Ordinal))
        {
            foreach (var (name, keep) in Collector.Files)
            {
                var path = Path.Combine(nodeDir, name);
                if (!File.Exists(path))
                {
                    continue;
                }

                var tailer = new FileTailer(path, Path.GetFileName(nodeDir), new FileState(), keep);
                var batches = new List<TailBatch>();
                tailer.Drain(batches);
                foreach (var batch in batches.Where(b => b.Events.Count > 0))
                {
                    var request = EventMapper.ToRequest(tailer, batch);
                    docs.AddRange(request.Events.Select(e => DocBuilder.ToDoc(request, e)));
                }
            }
        }

        return docs
            .OrderBy(d => (string?)d["node"], StringComparer.Ordinal)
            .ThenBy(d => (string?)d["log_file"], StringComparer.Ordinal)
            .ThenBy(d => (long)d["offset"]!)
            .ToList();
    }
}
