using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.Interfaces;
using Stonk.Core.Trading;

namespace Stonk.Broker.Toss;

public static class TossServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Toss Securities adapter behind the Core contracts. The caller
    /// must have registered an <see cref="OrderSubmissionGate"/>: the broker client
    /// handed out as <see cref="IBrokerClient"/> is wrapped in
    /// <see cref="DryRunBrokerClient"/>, so no order reaches the adapter while DryRun is on.
    /// </summary>
    public static IServiceCollection AddTossBroker(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services
            .AddOptions<TossOptions>()
            .Bind(configuration.GetSection(TossOptions.SectionName))
            .PostConfigure(options => ApplyEnvironmentOverrides(options, configuration));

        services.AddHttpClient(TossTokenManager.HttpClientName);
        services.AddSingleton<IBrokerInfo, TossBrokerInfo>();

        services.AddSingleton(sp => new TossRateLimiter(
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            sp.GetRequiredService<IOptions<TossOptions>>().Value.RateLimitShare));

        services.AddSingleton<ITossTokenManager>(sp => new TossTokenManager(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<IOptions<TossOptions>>(),
            sp.GetRequiredService<TossRateLimiter>(),
            sp.GetRequiredService<ILogger<TossTokenManager>>(),
            sp.GetService<TimeProvider>()));

        services.AddSingleton(sp => new TossApiClient(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<ITossTokenManager>(),
            sp.GetRequiredService<TossRateLimiter>(),
            sp.GetRequiredService<IOptions<TossOptions>>(),
            sp.GetRequiredService<ILogger<TossApiClient>>()));

        services.AddSingleton(sp => new TossAccountResolver(
            sp.GetRequiredService<TossApiClient>(),
            sp.GetRequiredService<IOptions<TossOptions>>(),
            sp.GetRequiredService<ILogger<TossAccountResolver>>()));

        services.AddSingleton(sp => new TossBrokerClient(
            sp.GetRequiredService<TossApiClient>(),
            sp.GetRequiredService<TossAccountResolver>(),
            sp.GetRequiredService<OrderSubmissionGate>(),
            sp.GetRequiredService<IOptions<TossOptions>>(),
            sp.GetRequiredService<ILogger<TossBrokerClient>>(),
            sp.GetService<TimeProvider>()));

        // What the rest of the program sees as "the broker": the adapter behind the DryRun gate.
        services.AddSingleton<IBrokerClient>(sp => new DryRunBrokerClient(
            sp.GetRequiredService<TossBrokerClient>(),
            sp.GetRequiredService<OrderSubmissionGate>(),
            sp.GetRequiredService<ILogger<DryRunBrokerClient>>(),
            sp.GetService<TimeProvider>()));

        services.AddSingleton(sp => new TossOrderManagementClient(
            sp.GetRequiredService<TossApiClient>(),
            sp.GetRequiredService<TossAccountResolver>(),
            sp.GetRequiredService<OrderSubmissionGate>(),
            sp.GetRequiredService<ILogger<TossOrderManagementClient>>()));

        // Cancelling is an order request too: it goes through the same DryRun gate.
        services.AddSingleton<IOrderManagementClient>(sp => new DryRunOrderManagementClient(
            sp.GetRequiredService<TossOrderManagementClient>(),
            sp.GetRequiredService<OrderSubmissionGate>(),
            sp.GetRequiredService<ILogger<DryRunOrderManagementClient>>()));

        services.AddSingleton<IMinuteBarClient>(sp => new TossMinuteBarClient(
            sp.GetRequiredService<TossApiClient>(),
            sp.GetRequiredService<IOptions<TossOptions>>(),
            sp.GetRequiredService<ILogger<TossMinuteBarClient>>(),
            sp.GetService<TimeProvider>()));

        // Daily candles (docs/daily-bar-format.md): the same API client, so the same one token and
        // the same candle rate limit group as the minute bars. Only the market-data side uses it,
        // only while the market is closed, and only with MarketData:DailyBarsEnabled.
        services.AddSingleton<IDailyBarClient>(sp => new TossDailyBarClient(
            sp.GetRequiredService<TossApiClient>(),
            sp.GetRequiredService<ILogger<TossDailyBarClient>>()));

        // The long daily history (docs/long-history.md L3): the same client class and the same API client (one token,
        // the same candle rate limit group). Only the one-off command `market-data daily-history` a person runs asks for
        // it; no service of the worker does.
        services.AddSingleton<IDailyHistoryClient>(sp => new TossDailyBarClient(
            sp.GetRequiredService<TossApiClient>(),
            sp.GetRequiredService<ILogger<TossDailyBarClient>>()));

        // Daily price limits (docs/holding-period.md 5.4, H3): the same API client, so the same one token
        // and the MARKET_DATA rate limit group. Only runs before the open when MarketData:BasePriceEstimateEnabled.
        services.AddSingleton<IPriceLimitClient>(sp => new TossPriceLimitClient(
            sp.GetRequiredService<TossApiClient>(),
            sp.GetRequiredService<ILogger<TossPriceLimitClient>>()));

        services.AddSingleton<IMarketCalendar>(sp => new TossMarketCalendar(
            sp.GetRequiredService<TossApiClient>(),
            sp.GetRequiredService<IOptions<TossOptions>>(),
            sp.GetRequiredService<ILogger<TossMarketCalendar>>(),
            sp.GetService<TimeProvider>()));

        return services;
    }

    private static void ApplyEnvironmentOverrides(TossOptions options, IConfiguration configuration)
    {
        var clientId = configuration[TossOptions.ClientIdEnvironmentVariable];
        if (!string.IsNullOrWhiteSpace(clientId))
        {
            options.ClientId = clientId.Trim();
        }

        var clientSecret = configuration[TossOptions.ClientSecretEnvironmentVariable];
        if (!string.IsNullOrWhiteSpace(clientSecret))
        {
            options.ClientSecret = clientSecret.Trim();
        }

        var accountSeq = configuration[TossOptions.AccountSeqEnvironmentVariable];
        if (!string.IsNullOrWhiteSpace(accountSeq))
        {
            if (long.TryParse(accountSeq.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            {
                options.AccountSeq = parsed;
            }
            else
            {
                // Not echoed: it may be an account number typed into the wrong setting.
                options.AccountSeq = null;
                options.AccountSeqProblem =
                    $"{TossOptions.AccountSeqEnvironmentVariable} is set but is not a whole number. Account, balance and order calls are refused until it is corrected or removed.";
            }
        }
    }
}
