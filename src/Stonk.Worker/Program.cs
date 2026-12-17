using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Stonk.Core.Interfaces;
using Stonk.Worker;
using Stonk.Worker.Broker;
using Stonk.Worker.Journal;
using Stonk.Worker.MarketData;
using Stonk.Worker.Services;
using Stonk.Worker.Strategies;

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

var builder = Host.CreateApplicationBuilder(args);

builder.Configuration
    .AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true)
    .AddEnvironmentVariables();

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddStonkWorkerCore(builder.Configuration);

builder.Services.AddSingleton<ITradeJournal, LoggingTradeJournal>();
builder.Services.AddStonkOrderPath();
builder.Services.AddSingleton<ITradingStrategy, NoOpIntradayStrategy>();
builder.Services.AddHostedService<TradingHostedService>();
builder.Services.AddHostedService<MarketDataHostedService>();

var host = builder.Build();
await host.RunAsync();
return 0;
