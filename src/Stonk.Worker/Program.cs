using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Stonk.Broker.Kis;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;
using Stonk.Core.Risk;
using Stonk.Worker;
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

var builder = Host.CreateApplicationBuilder(args);

builder.Configuration
    .AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true)
    .AddEnvironmentVariables();

builder.Services.AddSingleton(TimeProvider.System);

builder.Services
    .AddOptions<RiskConfig>()
    .Bind(builder.Configuration.GetSection(RiskConfig.SectionName));

builder.Services
    .AddOptions<WorkerOptions>()
    .Bind(builder.Configuration.GetSection(WorkerOptions.SectionName));

builder.Services.AddKisBroker(builder.Configuration);
builder.Services.AddMalphiteFeed(builder.Configuration);
builder.Services.AddMarketData(builder.Configuration);

builder.Services.AddSingleton<IRiskGuard>(sp =>
{
    var riskConfig = sp.GetRequiredService<IOptions<RiskConfig>>().Value;
    var timeProvider = sp.GetRequiredService<TimeProvider>();
    return new RiskGuard(riskConfig, timeProvider);
});

builder.Services.AddSingleton<ITradeJournal, LoggingTradeJournal>();
builder.Services.AddSingleton<ITradingStrategy, NoOpIntradayStrategy>();
builder.Services.AddHostedService<TradingHostedService>();
builder.Services.AddHostedService<MarketDataHostedService>();

var host = builder.Build();
await host.RunAsync();
return 0;
