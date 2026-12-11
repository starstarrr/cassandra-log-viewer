using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LogShip.Agent;
using LogShip.Ingest;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LogShip.Tests;

internal static class Fixtures
{
    public static string Path(params string[] parts) =>
        System.IO.Path.Combine([AppContext.BaseDirectory, "Fixtures", .. parts]);
}

/// <summary>A temporary directory deleted at the end of the test.</summary>
internal sealed class TempDir : IDisposable
{
    public TempDir() => Directory.CreateDirectory(Root);

    public string Root { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "logship-" + Guid.NewGuid().ToString("N"));

    public string File(string name) => System.IO.Path.Combine(Root, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }
}

internal static class TailerExtensions
{
    /// <summary>Read and commit until the offset stops moving and nothing new comes out (like the agent loop).</summary>
    public static List<ParsedEvent> Drain(this FileTailer tailer, List<TailBatch>? batches = null)
    {
        var events = new List<ParsedEvent>();
        var quiet = 0;
        var last = -1L;
        while (quiet < 2)
        {
            var batch = tailer.Read();
            tailer.Commit(batch);
            batches?.Add(batch);
            events.AddRange(batch.Events);
            quiet = batch.Events.Count == 0 && batch.NextOffset == last ? quiet + 1 : 0;
            last = batch.NextOffset;
        }

        return events;
    }
}

/// <summary>
/// Stands in for OpenSearch: accepts the index template and _bulk requests and keeps documents by id,
/// the way OpenSearch overwrites a document indexed again with the same id.
/// </summary>
internal sealed class FakeOpenSearch : HttpMessageHandler
{
    public ConcurrentDictionary<string, JsonObject> Docs { get; } = new();

    public int TemplatePuts { get; private set; }

    public int BulkCalls { get; private set; }

    /// <summary>Answer the next N bulk calls with this status instead of indexing.</summary>
    public Queue<HttpStatusCode> FailNext { get; } = new();

    /// <summary>Report this many documents of the next bulk call as rejected by a mapping error.</summary>
    public int RejectNextItems { get; set; }

    /// <summary>Value of "status" in GET /_cluster/health; null makes the call fail as if OpenSearch were down.</summary>
    public string? ClusterStatus { get; set; } = "green";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Get && path == "/_cluster/health")
        {
            return ClusterStatus is null
                ? throw new HttpRequestException("connection refused")
                : Json(HttpStatusCode.OK, new JsonObject { ["status"] = ClusterStatus }.ToJsonString());
        }

        if (request.Method == HttpMethod.Put && path == "/_index_template/cassandra-logs")
        {
            TemplatePuts++;
            return Json(HttpStatusCode.OK, """{"acknowledged":true}""");
        }

        if (request.Method != HttpMethod.Post || path != "/_bulk")
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        BulkCalls++;
        if (FailNext.TryDequeue(out var status))
        {
            return Json(status, """{"error":"simulated"}""");
        }

        var lines = (await request.Content!.ReadAsStringAsync(ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var items = new JsonArray();
        var reject = RejectNextItems;
        RejectNextItems = 0;
        for (var i = 0; i + 1 < lines.Length; i += 2)
        {
            var action = JsonNode.Parse(lines[i])!["index"]!;
            var id = action["_id"]!.GetValue<string>();
            if (reject-- > 0)
            {
                items.Add(new JsonObject { ["index"] = new JsonObject { ["_id"] = id, ["status"] = 400, ["error"] = new JsonObject { ["type"] = "strict_dynamic_mapping_exception" } } });
                continue;
            }

            var doc = JsonNode.Parse(lines[i + 1])!.AsObject();
            doc["_index"] = action["_index"]!.GetValue<string>();
            Docs[id] = doc;
            items.Add(new JsonObject { ["index"] = new JsonObject { ["_id"] = id, ["status"] = 201 } });
        }

        var errors = items.Any(i => i!["index"]!["error"] is not null);
        return Json(HttpStatusCode.OK, new JsonObject { ["errors"] = errors, ["items"] = items }.ToJsonString());
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}

/// <summary>The real ingest service in memory, talking to a <see cref="FakeOpenSearch"/>.</summary>
internal sealed class IngestHost : WebApplicationFactory<IngestService>
{
    public FakeOpenSearch OpenSearch { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Ingest:OpenSearchUrl", "http://opensearch.test:9200");
        builder.UseSetting("Ingest:IndexTemplatePath", Fixtures.Path("index-template.json"));
        builder.ConfigureServices(services =>
        {
            services.AddHttpClient<OpenSearchWriter>().ConfigurePrimaryHttpMessageHandler(() => OpenSearch);
            services.AddHttpClient<OpenSearchHealthCheck>().ConfigurePrimaryHttpMessageHandler(() => OpenSearch);
        });
    }

    public Grpc.Health.V1.Health.HealthClient CreateHealthClient() =>
        new(Grpc.Net.Client.GrpcChannel.ForAddress(Server.BaseAddress, new Grpc.Net.Client.GrpcChannelOptions
        {
            HttpHandler = Server.CreateHandler(),
        }));

    public LogShip.V1.LogIngest.LogIngestClient CreateGrpcClient()
    {
        var channel = Grpc.Net.Client.GrpcChannel.ForAddress(Server.BaseAddress, new Grpc.Net.Client.GrpcChannelOptions
        {
            HttpHandler = Server.CreateHandler(),
        });
        return new LogShip.V1.LogIngest.LogIngestClient(channel);
    }
}
