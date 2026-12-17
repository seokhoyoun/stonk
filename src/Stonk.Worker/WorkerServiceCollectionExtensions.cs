using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Stonk.Broker.Toss;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;
using Stonk.Core.Risk;
using Stonk.Core.Trading;
using Stonk.Worker.MarketData;

namespace Stonk.Worker;

public static class WorkerServiceCollectionExtensions
{
    /// <summary>
    /// Everything the worker and its one-off commands share: settings, the order
    /// gate, the broker adapter, the feed, market-data recording and RiskGuard.
    /// It starts nothing; the trading loop and the recorder are added by the worker itself.
    /// </summary>
    public static IServiceCollection AddStonkWorkerCore(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<RiskConfig>().Bind(configuration.GetSection(RiskConfig.SectionName));
        services.AddOptions<WorkerOptions>().Bind(configuration.GetSection(WorkerOptions.SectionName));

        services.AddOrderSubmissionGate(configuration);
        services.AddTossBroker(configuration);
        services.AddMalphiteFeed(configuration);
        services.AddMarketData(configuration);

        // RiskGuard with the exchange calendar: a holiday, or a day the calendar could
        // not be read for, is not a trading day.
        services.AddSingleton<IRiskGuard>(sp => new RiskGuard(
            sp.GetRequiredService<IOptions<RiskConfig>>().Value,
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IMarketCalendar>()));

        return services;
    }

    /// <summary>
    /// Registers the gate that decides whether orders may be sent, read from
    /// <c>STONK_DRY_RUN</c> (or <c>Trading:DryRun</c>). Anything but an explicit
    /// <c>false</c> means DryRun. The removed <c>KIS_DRY_RUN</c> is never read as a decision.
    /// </summary>
    public static IServiceCollection AddOrderSubmissionGate(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddSingleton(OrderSubmissionGate.Parse(
            configuration[OrderSubmissionGate.EnvironmentVariable],
            configuration[OrderSubmissionGate.SettingsKey],
            configuration[OrderSubmissionGate.LegacyKisEnvironmentVariable]));
        return services;
    }
}
