using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Broker.Kis;
using Stonk.Core.Feeds;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;
using Stonk.Core.Risk;
using Stonk.Worker;
using Stonk.Worker.Journal;
using Stonk.Worker.Services;
using Stonk.Worker.Strategies;

namespace Stonk.Tests;

public sealed class ServiceRegistrationTests
{
    [Fact]
    public async Task AddKisBroker_ResolvesAllServicesAndAppliesSafeDefaults()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["KIS_APP_KEY"] = "env-key",
                ["KIS_APP_SECRET"] = "env-secret",
                ["KIS_ACCOUNT_NO"] = "12345678"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddOptions<RiskConfig>().Bind(configuration.GetSection(RiskConfig.SectionName));
        services.AddOptions<WorkerOptions>().Bind(configuration.GetSection(WorkerOptions.SectionName));
        services.AddKisBroker(configuration);
        services.AddMalphiteFeed(configuration);
        services.AddSingleton<IRiskGuard>(sp =>
            new RiskGuard(sp.GetRequiredService<IOptions<RiskConfig>>().Value, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ITradeJournal, LoggingTradeJournal>();
        services.AddSingleton<ITradingStrategy, NoOpIntradayStrategy>();

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });

        var options = provider.GetRequiredService<IOptions<KisOptions>>().Value;
        Assert.True(options.IsPaper);
        Assert.True(options.DryRun);
        Assert.Equal("env-key", options.AppKey);
        Assert.Equal("env-secret", options.AppSecret);
        Assert.Equal("12345678", options.AccountNo);

        var feedOptions = provider.GetRequiredService<IOptions<MagicFormulaFeedOptions>>().Value;
        Assert.True(feedOptions.Enabled);
        Assert.Equal(MagicFormulaFeedOptions.DefaultFeedFilePath, feedOptions.FeedFilePath);
        Assert.Equal(30, feedOptions.TopN);
        Assert.Equal(5, feedOptions.MaxStaleDays);

        var tokenManager1 = provider.GetRequiredService<IKisTokenManager>();
        var tokenManager2 = provider.GetRequiredService<IKisTokenManager>();
        Assert.Same(tokenManager1, tokenManager2);

        var feedProvider = provider.GetRequiredService<IMagicFormulaFeedProvider>();
        Assert.IsType<JsonMagicFormulaFeedProvider>(feedProvider);

        Assert.NotNull(provider.GetRequiredService<IBrokerClient>());
        Assert.NotNull(provider.GetRequiredService<IMarketDataStream>());
        Assert.NotNull(provider.GetRequiredService<IRiskGuard>());
        Assert.NotNull(provider.GetRequiredService<ITradingStrategy>());
        Assert.NotNull(provider.GetRequiredService<ITradeJournal>());
    }

    [Fact]
    public async Task AddMalphiteFeed_ResolvesProviderAndAppliesEnvironmentPathOverride()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MalphiteFeed:Enabled"] = "true",
                ["MalphiteFeed:FeedFilePath"] = "/configured/path.json",
                ["MalphiteFeed:TopN"] = "15",
                ["MalphiteFeed:MaxStaleDays"] = "7",
                ["MALPHITE_FEED_PATH"] = "/override/env/latest.json"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddOptions<RiskConfig>().Bind(configuration.GetSection(RiskConfig.SectionName));
        services.AddOptions<WorkerOptions>().Bind(configuration.GetSection(WorkerOptions.SectionName));
        services.AddKisBroker(configuration);
        services.AddMalphiteFeed(configuration);
        services.AddSingleton<IRiskGuard>(sp =>
            new RiskGuard(sp.GetRequiredService<IOptions<RiskConfig>>().Value, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ITradeJournal, LoggingTradeJournal>();
        services.AddSingleton<ITradingStrategy, NoOpIntradayStrategy>();
        services.AddSingleton<TradingHostedService>();

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });

        var options = provider.GetRequiredService<IOptions<MagicFormulaFeedOptions>>().Value;
        Assert.True(options.Enabled);
        Assert.Equal("/override/env/latest.json", options.FeedFilePath);
        Assert.Equal(15, options.TopN);
        Assert.Equal(7, options.MaxStaleDays);

        var feedProvider = provider.GetRequiredService<IMagicFormulaFeedProvider>();
        Assert.IsType<JsonMagicFormulaFeedProvider>(feedProvider);
        Assert.NotNull(provider.GetRequiredService<TradingHostedService>());
    }
}
