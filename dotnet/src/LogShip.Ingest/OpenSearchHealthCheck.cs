using System.Text.Json;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace LogShip.Ingest;

/// <summary>
/// Readiness: the ingest service can only store batches while OpenSearch answers and its cluster is
/// not red. Served through the standard gRPC health service, which Kubernetes probes natively.
/// </summary>
internal sealed class OpenSearchHealthCheck(HttpClient http) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await http.GetAsync(new Uri("_cluster/health", UriKind.Relative), cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return HealthCheckResult.Unhealthy($"OpenSearch answered {(int)response.StatusCode}");
            }

            using var body = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var status = body.RootElement.TryGetProperty("status", out var s) ? s.GetString() : null;
            return status is "green" or "yellow"
                ? HealthCheckResult.Healthy($"cluster {status}")
                : HealthCheckResult.Unhealthy($"cluster {status ?? "unknown"}");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            return HealthCheckResult.Unhealthy("OpenSearch unreachable", e);
        }
    }
}
