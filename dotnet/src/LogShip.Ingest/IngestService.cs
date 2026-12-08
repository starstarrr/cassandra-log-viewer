using Grpc.Core;
using LogShip.V1;
using Microsoft.Extensions.Options;

namespace LogShip.Ingest;

internal sealed class IngestService(OpenSearchWriter writer, IOptions<IngestOptions> options, ILogger<IngestService> logger)
    : LogIngest.LogIngestBase
{
    public override async Task<ShipResponse> Ship(ShipRequest request, ServerCallContext context)
    {
        Validate(request, options.Value.MaxEventsPerBatch);
        try
        {
            var indexed = await writer.BulkAsync(request, context.CancellationToken).ConfigureAwait(false);
            return new ShipResponse { Indexed = indexed };
        }
        catch (OpenSearchException e)
        {
            logger.LogWarning("bulk failed for {Node}/{File}: {Message}", request.Node, request.LogFile, e.Message);
            // UNAVAILABLE tells the agent to keep the batch and try again; ABORTED means some
            // documents were rejected (a mapping error, say), which retrying will not fix by itself.
            throw new RpcException(new Status(e.Retriable ? StatusCode.Unavailable : StatusCode.Aborted, e.Message));
        }
        catch (HttpRequestException e)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "OpenSearch is unreachable: " + e.Message));
        }
        catch (TaskCanceledException) when (!context.CancellationToken.IsCancellationRequested)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "OpenSearch timed out"));
        }
    }

    internal static void Validate(ShipRequest request, int maxEvents)
    {
        string? problem =
            string.IsNullOrWhiteSpace(request.Node) ? "node is required"
            : string.IsNullOrWhiteSpace(request.LogFile) ? "log_file is required"
            : string.IsNullOrWhiteSpace(request.FileId) ? "file_id is required"
            : request.Events.Count > maxEvents ? $"at most {maxEvents} events per batch"
            : request.Events.Any(e => e.Timestamp is null) ? "every event needs a timestamp"
            : request.Events.Any(e => e.Level == Level.Unspecified) ? "every event needs a level"
            : null;
        if (problem is not null)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, problem));
        }
    }
}
