// Ingest service: receives log batches from the agents over gRPC and stores them in OpenSearch.
//
//   dotnet run --project src/LogShip.Ingest        (gRPC on http://localhost:5100, HTTP/2)

using LogShip.Ingest;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOptions<IngestOptions>()
    .Bind(builder.Configuration.GetSection(IngestOptions.Section))
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services.AddSingleton<TemplateGate>();
builder.Services.AddHttpClient<OpenSearchWriter>((sp, http) =>
{
    var o = sp.GetRequiredService<IOptions<IngestOptions>>().Value;
    http.BaseAddress = new Uri(o.OpenSearchUrl.TrimEnd('/') + "/");
    http.Timeout = TimeSpan.FromSeconds(o.OpenSearchTimeoutSeconds);
});
builder.Services.AddGrpc(o => o.MaxReceiveMessageSize = 16 * 1024 * 1024);

// grpc.health.v1 for Kubernetes readiness probes. Checks run on every probe (no cached result),
// with a short timeout so a hung OpenSearch marks the pod not ready instead of stalling the probe.
builder.Services.AddHttpClient<OpenSearchHealthCheck>((sp, http) =>
{
    var o = sp.GetRequiredService<IOptions<IngestOptions>>().Value;
    http.BaseAddress = new Uri(o.OpenSearchUrl.TrimEnd('/') + "/");
    http.Timeout = TimeSpan.FromSeconds(3);
});
builder.Services.AddGrpcHealthChecks(o => o.UseHealthChecksCache = false)
    .AddCheck<OpenSearchHealthCheck>("opensearch");

var app = builder.Build();
app.MapGrpcService<IngestService>();
app.MapGrpcHealthChecksService();
app.Run();

