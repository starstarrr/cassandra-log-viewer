using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LogShip.V1;
using Microsoft.Extensions.Options;

namespace LogShip.Ingest;

/// <summary>Writes batches to OpenSearch with the _bulk API and installs the index template once.</summary>
internal sealed class OpenSearchWriter(HttpClient http, TemplateGate gate, IOptions<IngestOptions> options, IHostEnvironment env)
{
    public async Task<int> BulkAsync(ShipRequest batch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.Events.Count == 0)
        {
            return 0;
        }

        await gate.EnsureAsync(InstallTemplateAsync, ct).ConfigureAwait(false);

        using var content = new StringContent(BulkBody(batch), Encoding.UTF8);
        content.Headers.ContentType = new("application/x-ndjson");
        using var response = await http.PostAsync(new Uri("_bulk", UriKind.Relative), content, ct).ConfigureAwait(false);
        await ThrowIfFailedAsync(response, ct).ConfigureAwait(false);

        using var result = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
        if (result.RootElement.TryGetProperty("errors", out var errors) && errors.GetBoolean())
        {
            var failed = result.RootElement.GetProperty("items").EnumerateArray()
                .Select(i => i.GetProperty("index"))
                .Where(i => i.TryGetProperty("error", out _))
                .ToList();
            var throttled = failed.All(i => i.TryGetProperty("status", out var s) && s.GetInt32() == 429);
            throw new OpenSearchException(
                throttled,
                $"{failed.Count} of {batch.Events.Count} docs failed, first: {failed[0].GetProperty("error")}");
        }

        return batch.Events.Count;
    }

    /// <summary>NDJSON body: an action line, then the document, for every event.</summary>
    internal static string BulkBody(ShipRequest batch)
    {
        var sb = new StringBuilder();
        foreach (var e in batch.Events)
        {
            var action = new JsonObject
            {
                ["index"] = new JsonObject { ["_index"] = DocBuilder.IndexName(e), ["_id"] = DocBuilder.DocId(batch, e) },
            };
            sb.Append(action.ToJsonString()).Append('\n');
            sb.Append(DocBuilder.ToDoc(batch, e).ToJsonString()).Append('\n');
        }

        return sb.ToString();
    }

    private async Task InstallTemplateAsync(CancellationToken ct)
    {
        var configured = options.Value.IndexTemplatePath;
        if (string.IsNullOrWhiteSpace(configured))
        {
            return;
        }

        var path = Path.GetFullPath(configured, env.ContentRootPath);
        var body = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await http.PutAsync(new Uri("_index_template/cassandra-logs", UriKind.Relative), content, ct)
            .ConfigureAwait(false);
        await ThrowIfFailedAsync(response, ct).ConfigureAwait(false);
    }

    private static async Task ThrowIfFailedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var retriable = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
        throw new OpenSearchException(retriable, $"OpenSearch answered {(int)response.StatusCode}: {Truncate(body, 300)}");
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";
}

/// <summary>Runs the template install once; a failed attempt is retried on the next batch.</summary>
internal sealed class TemplateGate : IDisposable
{
    private readonly SemaphoreSlim mutex = new(1, 1);
    private volatile bool done;

    public async Task EnsureAsync(Func<CancellationToken, Task> install, CancellationToken ct)
    {
        if (done)
        {
            return;
        }

        await mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!done)
            {
                await install(ct).ConfigureAwait(false);
                done = true;
            }
        }
        finally
        {
            mutex.Release();
        }
    }

    public void Dispose() => mutex.Dispose();
}

internal sealed class OpenSearchException(bool retriable, string message) : Exception(message)
{
    /// <summary>True when trying again later can succeed (overload, restart).</summary>
    public bool Retriable { get; } = retriable;
}
