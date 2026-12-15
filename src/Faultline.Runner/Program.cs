using System.Globalization;
using Faultline.Runner.Provisioning;
using Faultline.World;
using Faultline.World.Generation;
using Faultline.World.Scenarios;
using Microsoft.Extensions.Logging;

// faultline: the runner CLI. Phase 1 covers database bootstrap, worlds and run provisioning.
// Logs go to stderr as JSON; command results go to stdout, so output can be piped.

using var loggerFactory = LoggerFactory.Create(b => b
    .AddJsonConsole(o =>
    {
        o.IncludeScopes = true;
        o.UseUtcTimestamp = true;
        o.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
    })
    .AddFilter("Microsoft", LogLevel.Warning)
    .SetMinimumLevel(Enum.Parse<LogLevel>(Environment.GetEnvironmentVariable("FAULTLINE_LOG_LEVEL") ?? "Information")));
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

var provisioner = new RunProvisioner(ProvisioningOptions.FromEnvironment(), loggerFactory.CreateLogger<RunProvisioner>());
var sandboxUrl = Environment.GetEnvironmentVariable("FAULTLINE_SANDBOX_URL") ?? "http://127.0.0.1:8480/mcp";
var ct = cts.Token;

try
{
    switch (args)
    {
        case ["db", "init"]:
            await provisioner.BootstrapAsync(ct);
            Console.WriteLine("Control database and roles are ready.");
            return 0;

        case ["scenarios"]:
            foreach (var s in ScenarioCatalog.All)
            {
                Console.WriteLine($"{s.Id,-22} v{s.Version}  {s.Title}");
            }

            return 0;

        case ["world", "summary", .. var rest]:
        {
            var (scenario, seed) = (Option(rest, "--scenario"), long.Parse(Option(rest, "--seed"), CultureInfo.InvariantCulture));
            var world = WorldGenerator.Generate(ScenarioCatalog.Get(scenario), seed);
            Console.WriteLine($"Scenario {world.ScenarioId} v{world.ScenarioVersion}, seed {world.Seed}, generator v{world.GeneratorVersion}");
            Console.WriteLine($"World hash: {WorldHash.Compute(world)}");
            Console.WriteLine($"Task: {world.Task.Text}");
            Console.WriteLine($"Suppliers {world.Suppliers.Count}, products {world.Products.Count}, supplier items {world.SupplierItems.Count}, " +
                $"orders {world.PurchaseOrders.Count}, receipts {world.GoodsReceipts.Count}, invoices {world.Invoices.Count}, payments {world.Payments.Count}, " +
                $"submissions {world.Submissions.Count}, mail {world.Mail.Count}, files {world.Files.Count}, documents {world.Documents.Count}");
            return 0;
        }

        case ["run", "create", .. var rest]:
        {
            var scenario = Option(rest, "--scenario");
            var seed = long.Parse(Option(rest, "--seed"), CultureInfo.InvariantCulture);
            var lease = OptionalOption(rest, "--lease-minutes") is { } minutes
                ? TimeSpan.FromMinutes(int.Parse(minutes, CultureInfo.InvariantCulture))
                : (TimeSpan?)null;
            var run = await provisioner.CreateRunAsync(scenario, seed, lease, ct);
            Console.WriteLine($"FAULTLINE_RUN_ID={run.RunId}");
            Console.WriteLine($"FAULTLINE_MCP_URL={sandboxUrl}");
            Console.WriteLine($"FAULTLINE_RUN_TOKEN={run.Token}");
            Console.WriteLine($"FAULTLINE_TASK=\"{run.Task}\"");
            Console.WriteLine($"# database {run.DatabaseName}, lease until {run.LeaseExpiresAt:o}");
            return 0;
        }

        case ["run", "list", .. var rest]:
            foreach (var r in await provisioner.ListRunsAsync(rest.Contains("--all"), ct))
            {
                Console.WriteLine($"{r.RunId}  {r.State,-12} {r.ScenarioId,-20} seed {r.Seed,-6} lease {r.LeaseExpiresAt:u}  {r.Error}");
            }

            return 0;

        case ["run", "drop", var id]:
            await provisioner.DropRunAsync(Guid.Parse(id), ct);
            Console.WriteLine($"Dropped run {id}.");
            return 0;

        case ["sweep"]:
        {
            var result = await provisioner.SweepAsync(ct);
            Console.WriteLine($"Expired runs: {result.ExpiredRuns}, dropped run databases: {result.DroppedDatabases}, orphans removed: {result.OrphanDatabases}");
            return 0;
        }

        default:
            Console.Error.WriteLine(
                """
                Usage:
                  faultline db init
                  faultline scenarios
                  faultline world summary --scenario <id> --seed <n>
                  faultline run create --scenario <id> --seed <n> [--lease-minutes <m>]
                  faultline run list [--all]
                  faultline run drop <run-id>
                  faultline sweep
                """);
            return 2;
    }
}
catch (Exception e) when (e is RunCapacityExceededException or KeyNotFoundException or FormatException or ArgumentException)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}

static string Option(string[] args, string name) =>
    OptionalOption(args, name) ?? throw new ArgumentException($"Missing option {name}.");

static string? OptionalOption(string[] args, string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}
