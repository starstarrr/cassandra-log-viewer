using Grpc.Core;
using LogShip.V1;
using Microsoft.Extensions.Logging;

namespace LogShip.Agent;

/// <summary>
/// The agent's poll loop: find every node's log files, read what is new, ship it, and move the
/// offset only after the ingest service confirmed the batch. A failed batch is simply read again
/// on the next round.
/// </summary>
internal sealed class Collector(
    string logsDir,
    StateStore state,
    LogIngest.LogIngestClient client,
    ILogger logger,
    TimeSpan? rpcTimeout = null)
{
    // system.log has INFO and above; debug.log repeats those and adds DEBUG.
    // Taking only DEBUG and TRACE from debug.log avoids storing every INFO+ line twice.
    internal static readonly IReadOnlyDictionary<string, IReadOnlySet<string>?> Files =
        new Dictionary<string, IReadOnlySet<string>?>
        {
            ["system.log"] = null,
            ["debug.log"] = new HashSet<string> { "DEBUG", "TRACE" },
        };

    private readonly Dictionary<string, FileTailer> tailers = new(StringComparer.Ordinal);
    private readonly TimeSpan timeout = rpcTimeout ?? TimeSpan.FromSeconds(10);

    public IReadOnlyCollection<FileTailer> Tailers => tailers.Values;

    public void Discover()
    {
        if (!Directory.Exists(logsDir))
        {
            return;
        }

        foreach (var nodeDir in Directory.GetDirectories(logsDir).Order(StringComparer.Ordinal))
        {
            foreach (var (name, keep) in Files)
            {
                var path = Path.Combine(nodeDir, name);
                if (File.Exists(path) && !tailers.ContainsKey(path))
                {
                    var tailer = new FileTailer(path, Path.GetFileName(nodeDir), state.Get(path), keep);
                    tailers[path] = tailer;
                    logger.LogInformation("tailing {Path} from offset {Offset}", path, tailer.State.Offset);
                }
            }
        }
    }

    /// <summary>One pass over every file: how many events were stored, and whether any offset moved.</summary>
    public async Task<RoundResult> RunRoundAsync(CancellationToken ct)
    {
        Discover();
        var shipped = 0;
        var progressed = false;
        foreach (var tailer in tailers.Values)
        {
            var batch = tailer.Read();
            if (batch.Events.Count > 0)
            {
                try
                {
                    var reply = await client.ShipAsync(
                        EventMapper.ToRequest(tailer, batch),
                        deadline: DateTime.UtcNow.Add(timeout),
                        cancellationToken: ct).ConfigureAwait(false);
                    shipped += reply.Indexed;
                }
                catch (RpcException e) when (!ct.IsCancellationRequested)
                {
                    // Offset not committed, so this batch is read and sent again next round.
                    logger.LogWarning("ship failed for {Path}: {Status} {Detail}", tailer.Path, e.StatusCode, e.Status.Detail);
                    continue;
                }
            }

            progressed |= batch.NextOffset != tailer.State.Offset || batch.FileId != tailer.State.FileId;
            tailer.Commit(batch);
        }

        state.Save();
        return new RoundResult(shipped, progressed);
    }

    /// <summary>Polls until cancelled; with <paramref name="once"/>, stops after two quiet rounds.</summary>
    public async Task<long> RunAsync(TimeSpan interval, bool once, CancellationToken ct)
    {
        long total = 0;
        var idleRounds = 0;
        while (!ct.IsCancellationRequested)
        {
            var round = await RunRoundAsync(ct).ConfigureAwait(false);
            total += round.Shipped;
            if (round.Shipped > 0)
            {
                logger.LogInformation("shipped {Count} events (total {Total})", round.Shipped, total);
            }

            // A round that only skipped filtered lines (INFO in debug.log) still made progress.
            idleRounds = round.Shipped == 0 && !round.Progressed ? idleRounds + 1 : 0;
            if (once && idleRounds >= 2)
            {
                break; // two quiet rounds: held-back last events have been flushed
            }

            try
            {
                await Task.Delay(interval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        return total;
    }
}

internal readonly record struct RoundResult(int Shipped, bool Progressed);
