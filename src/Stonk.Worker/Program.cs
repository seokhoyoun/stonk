using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Stonk.Core.Interfaces;
using Stonk.Worker;
using Stonk.Worker.Broker;
using Stonk.Worker.Journal;
using Stonk.Worker.MarketData;
using Stonk.Worker.Recipes;
using Stonk.Worker.Services;
using Stonk.Worker.Status;

// "--version" prints the stamped build version and exits without starting the host,
// so deploy scripts can compare the installed build with the latest release.
if (args.Length == 1 && args[0] == "--version")
{
    Console.WriteLine(BuildInfo.Current.InformationalVersion);
    return 0;
}

// "market-data ..." runs one market-data command (status, export, fetch) and exits.
// It never starts the trading loop and has no order code path.
if (args.Length >= 1 && args[0] == MarketDataCommand.Name)
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    return await MarketDataCommand.RunAsync(args[1..], Console.Out, Console.Error);
}

// "broker check" asks the broker a few read-only questions and says what works.
// It never starts the trading loop and never sends an order.
if (args.Length >= 1 && args[0] == BrokerCommand.Name)
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    return await BrokerCommand.RunAsync(args[1..], Console.Out, Console.Error);
}

// "recipe check [<file>]" reads a recipe with the worker's checks and says whether
// the worker would trade by it today. It never starts the trading loop.
if (args.Length >= 1 && args[0] == RecipeCommand.Name)
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    return RecipeCommand.Run(args[1..], Console.Out, Console.Error);
}

// "positions close-all" asks the running worker to sell every holding of the program (docs/holding-period.md 6.2).
// It only writes a request file; the worker sells on its one order road. It never sends an order itself.
if (args.Length >= 1 && args[0] == Stonk.Worker.Orders.PositionsCommand.Name)
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    return Stonk.Worker.Orders.PositionsCommand.Run(args[1..], Console.Out, Console.Error);
}

// "bar-request verify <file>" checks a list of missing minute bars (docs/bar-request-format.md) and
// prints one line. It reads no settings, never starts the trading loop and never calls the broker.
if (args.Length >= 1 && args[0] == BarRequestCommand.Name)
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    return BarRequestCommand.Run(args[1..], Console.Out, Console.Error);
}

// "adjustments verify <file>" checks a price adjustment factor table (docs/price-adjustment-format.md)
// and prints one line. It reads no settings, never starts the trading loop and never calls the broker.
if (args.Length >= 1 && args[0] == AdjustmentsCommand.Name)
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    return AdjustmentsCommand.Run(args[1..], Console.Out, Console.Error);
}

// "magic-formula run" collects, ranks and publishes the magic-formula feed
// (docs/magic-formula.md), run by its own systemd unit on its own account. It reads no
// worker setting, builds none of the worker's services and never calls the broker.
if (args.Length >= 1 && args[0] == Stonk.Screener.MagicFormulaCommand.Name)
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    return await Stonk.Screener.MagicFormulaCommand.RunAsync(args[1..], Console.Out, Console.Error);
}

var builder = Host.CreateApplicationBuilder(args);

builder.Configuration
    .AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true)
    .AddEnvironmentVariables();

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddStonkWorkerCore(builder.Configuration);

builder.Services.AddSingleton<ITradeJournal, LoggingTradeJournal>();
builder.Services.AddStonkOrderPath();
// The rule comes from a recipe file, and only while DryRun is on (docs/recipes.md).
// No usable recipe: it trades nothing.
builder.Services.AddSingleton<ITradingStrategy, RecipeStrategy>();
builder.Services.AddHostedService<TradingHostedService>();
builder.Services.AddHostedService<MarketDataHostedService>();
// The symbols recorded but not traded (MarketData:RecordTopN, docs/market-data.md).
builder.Services.AddHostedService<RecordingOnlyBarHostedService>();
// The encrypted status file for the dashboard (docs/dashboard.md). Off by default;
// disk only. Publishing it is a separate unit with its own account.
builder.Services.AddStatusSnapshot(builder.Configuration);
builder.Services.AddHostedService<StatusSnapshotService>();

var host = builder.Build();
await host.RunAsync();
return 0;
