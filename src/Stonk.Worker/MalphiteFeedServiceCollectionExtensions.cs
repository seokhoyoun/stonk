using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.Feeds;

namespace Stonk.Worker;

public static class MalphiteFeedServiceCollectionExtensions
{
    public static IServiceCollection AddMalphiteFeed(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services
            .AddOptions<MagicFormulaFeedOptions>()
            .Bind(configuration.GetSection(MagicFormulaFeedOptions.SectionName))
            .PostConfigure(options => ApplyEnvironmentOverrides(options, configuration));

        services.AddSingleton<IMagicFormulaFeedProvider>(sp => new JsonMagicFormulaFeedProvider(
            sp.GetRequiredService<IOptions<MagicFormulaFeedOptions>>(),
            sp.GetRequiredService<ILogger<JsonMagicFormulaFeedProvider>>(),
            sp.GetService<TimeProvider>()));

        return services;
    }

    private static void ApplyEnvironmentOverrides(MagicFormulaFeedOptions options, IConfiguration configuration)
    {
        var feedPath = configuration[MagicFormulaFeedOptions.FeedPathEnvironmentVariable];
        if (!string.IsNullOrWhiteSpace(feedPath))
        {
            options.FeedFilePath = feedPath;
        }
    }
}
