using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Stonk.Core.Interfaces;

namespace Stonk.Worker.MarketData;

public static class MarketDataServiceCollectionExtensions
{
    /// <summary>Registers the minute-bar recorder and everything it needs, without starting it.</summary>
    public static IServiceCollection AddMarketData(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services
            .AddOptions<MarketDataOptions>()
            .Bind(configuration.GetSection(MarketDataOptions.SectionName));

        services
            .AddOptions<DataOutboxOptions>()
            .Bind(configuration.GetSection(DataOutboxOptions.SectionName));

        services.AddSingleton<MarketDataStorage>();
        services.AddSingleton(sp => new MarketDataDiskGuard(
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<MarketDataOptions>>(),
            sp.GetRequiredService<MarketDataStorage>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<MarketDataDiskGuard>>()));
        services.AddSingleton<TradingDayLog>();
        // When each day's regular session ended (issue #85): the calendar's recorded close, else the configured one.
        services.AddSingleton<Stonk.Core.MarketData.IRegularSessionCloses>(sp => new ServerRegularSessionCloses(
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Stonk.Core.Models.RiskConfig>>(),
            sp.GetRequiredService<TradingDayLog>(),
            sp.GetService<IMarketCalendar>()));
        services.AddSingleton<DataOutbox>();
        services.AddSingleton<MinuteBarRecorder>();
        services.AddSingleton<IMinuteBarSink>(sp => sp.GetRequiredService<MinuteBarRecorder>());
        services.AddSingleton<MarketDataWatchlist>();
        // The recorded last close; the day's base price instead only with MarketData:PreviousCloseBasePriceEnabled (H4).
        services.AddSingleton<IPreviousCloseProvider>(sp => new RecordedPreviousCloseProvider(
            sp.GetRequiredService<MarketDataStorage>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<MarketDataOptions>>(),
            sp.GetRequiredService<MorningBasePrices>()));
        services.AddSingleton<ExtraBars>();

        // Off unless MarketData:DailyBarsEnabled. The symbols held are read (never changed) from the
        // order records and the virtual account, when the worker has them.
        services.AddSingleton(sp => new DailyBars(
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<MarketDataOptions>>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Stonk.Core.Models.RiskConfig>>(),
            sp.GetRequiredService<MarketDataStorage>(),
            sp.GetRequiredService<IDailyBarClient>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<DailyBars>>(),
            () => HeldSymbols(sp),
            sp.GetRequiredService<Stonk.Core.MarketData.IRegularSessionCloses>()));

        // Off unless MarketData:BasePriceEstimateEnabled (docs/holding-period.md 5.4, H3).
        services.AddSingleton<Stonk.Core.MarketData.IPriceAdjustmentSource, FilePriceAdjustmentSource>();
        services.AddSingleton(sp => new MorningBasePrices(
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<MarketDataOptions>>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Stonk.Core.Models.RiskConfig>>(),
            sp.GetRequiredService<MarketDataStorage>(),
            sp.GetRequiredService<IPriceLimitClient>(),
            sp.GetRequiredService<IMarketCalendar>(),
            sp.GetRequiredService<IRiskGuard>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<MorningBasePrices>>(),
            () => HeldSymbols(sp),
            sp.GetRequiredService<Stonk.Core.MarketData.IRegularSessionCloses>()));
        services.AddSingleton<IMorningBasePriceGate>(sp => sp.GetRequiredService<MorningBasePrices>());

        services.AddSingleton<MarketDataService>();
        services.AddSingleton<RecordingOnlyBarPoller>();
        return services;
    }

    private static IReadOnlyList<string> HeldSymbols(IServiceProvider services)
    {
        var real = services.GetService<Stonk.Core.Trading.OrderLedger>()?.Positions ?? [];
        var simulated = services.GetService<Stonk.Worker.Virtual.VirtualAccount>()?.Positions ?? [];
        return real.Concat(simulated)
            .Where(p => p.Quantity > 0)
            .Select(p => p.Symbol)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }
}
