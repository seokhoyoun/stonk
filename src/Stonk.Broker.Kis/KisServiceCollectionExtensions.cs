using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.Interfaces;

namespace Stonk.Broker.Kis;

public static class KisServiceCollectionExtensions
{
    public static IServiceCollection AddKisBroker(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services
            .AddOptions<KisOptions>()
            .Bind(configuration.GetSection(KisOptions.SectionName))
            .PostConfigure(options => ApplyEnvironmentOverrides(options, configuration));

        services.AddHttpClient(KisTokenManager.HttpClientName);
        services.AddSingleton<IKisTokenManager>(sp => new KisTokenManager(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<IOptions<KisOptions>>(),
            sp.GetRequiredService<ILogger<KisTokenManager>>(),
            sp.GetService<TimeProvider>()));

        services.AddHttpClient<IBrokerClient, KisBrokerClient>();
        services.AddHttpClient<IMarketDataStream, KisWebSocketClient>();
        services.AddHttpClient<IMinuteBarHistoryClient, KisMinuteBarClient>();

        return services;
    }

    private static void ApplyEnvironmentOverrides(KisOptions options, IConfiguration configuration)
    {
        if (TryGetBool(configuration, "KIS_IS_PAPER", out var isPaper))
        {
            options.IsPaper = isPaper;
        }

        if (TryGetBool(configuration, "KIS_DRY_RUN", out var dryRun))
        {
            options.DryRun = dryRun;
        }

        var appKey = configuration["KIS_APP_KEY"];
        if (!string.IsNullOrWhiteSpace(appKey))
        {
            options.AppKey = appKey;
        }

        var appSecret = configuration["KIS_APP_SECRET"];
        if (!string.IsNullOrWhiteSpace(appSecret))
        {
            options.AppSecret = appSecret;
        }

        var accountNo = configuration["KIS_ACCOUNT_NO"];
        if (!string.IsNullOrWhiteSpace(accountNo))
        {
            options.AccountNo = accountNo;
        }

        var productCode = configuration["KIS_ACCOUNT_PRODUCT_CODE"];
        if (!string.IsNullOrWhiteSpace(productCode))
        {
            options.AccountProductCode = productCode;
        }
    }

    private static bool TryGetBool(IConfiguration configuration, string key, out bool value)
    {
        var raw = configuration[key];
        return bool.TryParse(raw, out value);
    }
}
