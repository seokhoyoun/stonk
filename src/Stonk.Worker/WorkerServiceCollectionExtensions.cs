using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Stonk.Broker.Toss;
using Stonk.Core.Feeds;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Risk;
using Stonk.Core.Trading;
using Microsoft.Extensions.Logging;
using Stonk.Worker.MarketData;
using Stonk.Worker.Orders;
using Stonk.Worker.Recipes;
using Stonk.Worker.Services;
using Stonk.Worker.Status;
using Stonk.Worker.Virtual;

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
        services.AddOptions<VirtualTradingOptions>().Bind(configuration.GetSection(VirtualTradingOptions.SectionName));
        services.AddOptions<RecipeOptions>().Bind(configuration.GetSection(RecipeOptions.SectionName));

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
    /// The order path of the trading loop: the order records, the one road every
    /// order takes, the follow-up of orders that have not ended, and the end-of-day
    /// flatten, and the virtual account that fills DryRun's orders (it does nothing
    /// while DryRun is off). Needs an <see cref="ITradeJournal"/> to be registered as well.
    /// </summary>
    public static IServiceCollection AddStonkOrderPath(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton(sp => new OrderLedger(
            sp.GetRequiredService<IOptions<WorkerOptions>>().Value.OrderRecordsDirectory,
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<OrderLedger>>(),
            sp.GetService<IPriceAdjustmentSource>()));
        services.AddSingleton<VirtualAccount>();
        // The day's virtual result names the recipe it was traded by (docs/recipes.md).
        services.AddSingleton<IRecipeUseLog>(sp => sp.GetRequiredService<VirtualAccount>());
        // The server's daily bars as the rule's context shows them (docs/holding-period.md H5). Reads only, and only
        // with MarketData:DailyBarsEnabled; without the market-data services it has nothing to read.
        services.AddSingleton(sp => new LiveDailyBarHistory(
            sp.GetService<IOptions<MarketDataOptions>>(),
            sp.GetService<MarketDataStorage>(),
            sp.GetService<IPriceAdjustmentSource>()));
        services.AddSingleton<OrderExecutor>();
        services.AddSingleton<OrderMonitor>();
        services.AddSingleton<EndOfDayFlattener>();
        // positions close-all (docs/holding-period.md 6.2): a request file the trading loop looks at.
        services.AddSingleton<CloseAllRequest>();
        return services;
    }

    /// <summary>
    /// The encrypted status snapshot for the dashboard (docs/dashboard.md): its settings
    /// and the class that puts it together. It only reads; the writer
    /// (<see cref="StatusSnapshotService"/>) is added by the worker itself. Needs
    /// <see cref="AddStonkWorkerCore"/> and <see cref="AddStonkOrderPath"/>.
    /// </summary>
    public static IServiceCollection AddStatusSnapshot(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<StatusSnapshotOptions>().Bind(configuration.GetSection(StatusSnapshotOptions.SectionName));
        services.AddSingleton(sp => new StatusStockNames(
            sp.GetService<IMagicFormulaFeedProvider>(),
            sp.GetService<IOptions<MagicFormulaFeedOptions>>()));
        services.AddSingleton(sp => new StatusSnapshotBuilder(
            sp.GetRequiredService<IOptions<StatusSnapshotOptions>>(),
            sp.GetRequiredService<OrderSubmissionGate>(),
            sp.GetRequiredService<IOptions<RiskConfig>>(),
            sp.GetRequiredService<IOptions<RecipeOptions>>(),
            sp.GetRequiredService<IOptions<VirtualTradingOptions>>(),
            sp.GetRequiredService<IMarketCalendar>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<OrderLedger>(),
            sp.GetService<ITradingStrategy>(),
            names: sp.GetRequiredService<StatusStockNames>()));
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
