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
        services.AddSingleton<DataOutbox>();
        services.AddSingleton<MinuteBarRecorder>();
        services.AddSingleton<IMinuteBarSink>(sp => sp.GetRequiredService<MinuteBarRecorder>());
        services.AddSingleton<MarketDataWatchlist>();
        services.AddSingleton<IPreviousCloseProvider, RecordedPreviousCloseProvider>();
        services.AddSingleton<ExtraBars>();
        services.AddSingleton<MarketDataService>();
        services.AddSingleton<RecordingOnlyBarPoller>();
        return services;
    }
}
