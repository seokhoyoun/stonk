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
using Stonk.Worker.Services;
using Stonk.Worker.Strategies;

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

builder.Services.AddSingleton<IRiskGuard>(sp =>
{
    var riskConfig = sp.GetRequiredService<IOptions<RiskConfig>>().Value;
    var timeProvider = sp.GetRequiredService<TimeProvider>();
    return new RiskGuard(riskConfig, timeProvider);
});

builder.Services.AddSingleton<ITradeJournal, LoggingTradeJournal>();
builder.Services.AddSingleton<ITradingStrategy, NoOpIntradayStrategy>();
builder.Services.AddHostedService<TradingHostedService>();

var host = builder.Build();
await host.RunAsync();
