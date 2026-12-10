// Log agent: tails every node's Cassandra logs and ships them to the ingest service over gRPC.
//
//   dotnet run --project src/LogShip.Agent -- --logs-dir ../logs --ingest http://localhost:5100
//
// Layout expected under --logs-dir:  <node>/system.log  and  <node>/debug.log

using System.Globalization;
using System.Runtime.InteropServices;
using Grpc.Net.Client;
using LogShip.Agent;
using LogShip.V1;
using Microsoft.Extensions.Logging;

var options = new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["--logs-dir"] = "logs",
    ["--ingest"] = "http://localhost:5100",
    ["--state"] = ".agent-state.json",
    ["--interval"] = "2",
};
var once = false;
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--once")
    {
        once = true;
    }
    else if (options.ContainsKey(args[i]) && i + 1 < args.Length)
    {
        options[args[i]] = args[++i];
    }
    else
    {
        Console.Error.WriteLine("usage: logship-agent [--logs-dir DIR] [--ingest URL] [--state FILE] [--interval SECONDS] [--once]");
        return 2;
    }
}

using var loggerFactory = LoggerFactory.Create(b => b.AddSimpleConsole(o =>
{
    o.SingleLine = true;
    o.TimestampFormat = "HH:mm:ss ";
}));
var logger = loggerFactory.CreateLogger("agent");

// Ctrl+C and `docker stop` (SIGTERM) finish the current round and save offsets before exiting.
// The registrations are disposed before the token source, so a late signal never touches it.
using var cts = new CancellationTokenSource();
using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);

void Stop(PosixSignalContext context)
{
    context.Cancel = true;
    cts.Cancel();
}

using var channel = GrpcChannel.ForAddress(options["--ingest"]);
var collector = new Collector(
    options["--logs-dir"],
    new StateStore(options["--state"]),
    new LogIngest.LogIngestClient(channel),
    logger);

var total = await collector.RunAsync(
    TimeSpan.FromSeconds(double.Parse(options["--interval"], CultureInfo.InvariantCulture)), once, cts.Token);
logger.LogInformation("stopped, {Total} events shipped this run", total);
return 0;
