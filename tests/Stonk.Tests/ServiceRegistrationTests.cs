using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Stonk.Broker.Toss;
using Stonk.Core.Feeds;
using Stonk.Core.Interfaces;
using Stonk.Core.Trading;
using Stonk.Worker;
using Stonk.Worker.Journal;
using Stonk.Worker.MarketData;
using Stonk.Worker.Services;
using Stonk.Worker.Strategies;

namespace Stonk.Tests;

/// <summary>The worker's services as the worker itself wires them, on in-memory settings.</summary>
public sealed class ServiceRegistrationTests
{
    private static ServiceProvider Build(Dictionary<string, string?> settings, bool withAppSettingsFile = false)
    {
        var builder = new ConfigurationBuilder();
        if (withAppSettingsFile)
        {
            // The settings file that ships in the release, copied next to the tests by the Worker reference.
            builder.AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: false);
        }

        var configuration = builder.AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddStonkWorkerCore(configuration);
        services.AddSingleton<ITradeJournal, LoggingTradeJournal>();
        services.AddStonkOrderPath();
        services.AddSingleton<ITradingStrategy, NoOpIntradayStrategy>();
        services.AddSingleton<TradingHostedService>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    [Fact]
    public async Task TheWorkerServices_AllResolve_AndOrdersAreOffByDefault()
    {
        await using var provider = Build(new Dictionary<string, string?>
        {
            ["TOSS_CLIENT_ID"] = "test-client-id",
            ["TOSS_CLIENT_SECRET"] = "test-client-secret",
            ["TOSS_ACCOUNT_SEQ"] = "1"
        });

        var options = provider.GetRequiredService<IOptions<TossOptions>>().Value;
        Assert.Equal("test-client-id", options.ClientId);
        Assert.Equal("test-client-secret", options.ClientSecret);
        Assert.Equal(1, options.AccountSeq);
        Assert.Null(options.AccountSeqProblem);
        Assert.Equal("https://openapi.tossinvest.com", options.BaseUrl);

        var gate = provider.GetRequiredService<OrderSubmissionGate>();
        Assert.True(gate.IsDryRun);
        Assert.Empty(gate.Warnings);

        var info = provider.GetRequiredService<IBrokerInfo>();
        Assert.Equal("Toss", info.Name);
        Assert.Equal("LIVE", info.Mode); // there is no paper-trading server
        Assert.True(info.HasCredentials);

        // What the program sees as the broker is the adapter behind the DryRun gate.
        Assert.IsType<DryRunBrokerClient>(provider.GetRequiredService<IBrokerClient>());
        Assert.IsType<TossMinuteBarClient>(provider.GetRequiredService<IMinuteBarClient>());
        Assert.IsType<TossDailyBarClient>(provider.GetRequiredService<IDailyBarClient>());
        Assert.False(provider.GetRequiredService<Stonk.Worker.MarketData.DailyBars>().Enabled);
        Assert.IsType<TossPriceLimitClient>(provider.GetRequiredService<IPriceLimitClient>());
        Assert.False(provider.GetRequiredService<Stonk.Worker.MarketData.MorningBasePrices>().Enabled);
        Assert.Same(
            provider.GetRequiredService<Stonk.Worker.MarketData.MorningBasePrices>(),
            provider.GetRequiredService<IMorningBasePriceGate>());
        var adjustmentsSource = Assert.IsType<Stonk.Worker.MarketData.FilePriceAdjustmentSource>(
            provider.GetRequiredService<Stonk.Core.MarketData.IPriceAdjustmentSource>());
        Assert.Same(Stonk.Core.MarketData.PriceAdjustments.Empty, adjustmentsSource.Current);
        Assert.IsType<TossMarketCalendar>(provider.GetRequiredService<IMarketCalendar>());
        Assert.Same(provider.GetRequiredService<ITossTokenManager>(), provider.GetRequiredService<ITossTokenManager>());
        Assert.IsType<RecordedPreviousCloseProvider>(provider.GetRequiredService<IPreviousCloseProvider>());
        Assert.NotNull(provider.GetRequiredService<IRiskGuard>());
        Assert.NotNull(provider.GetRequiredService<MarketDataService>());
        Assert.NotNull(provider.GetRequiredService<TradingHostedService>());

        // The recipe a virtual day was traded by goes into that day's virtual result.
        Assert.Same(
            provider.GetRequiredService<Stonk.Worker.Virtual.VirtualAccount>(),
            provider.GetRequiredService<Stonk.Worker.Recipes.IRecipeUseLog>());

        var feedOptions = provider.GetRequiredService<IOptions<MagicFormulaFeedOptions>>().Value;
        Assert.True(feedOptions.Enabled);
        Assert.Equal(MagicFormulaFeedOptions.DefaultFeedFilePath, feedOptions.FeedFilePath);
        Assert.Equal(30, feedOptions.TopN);
        Assert.Equal(5, feedOptions.MaxStaleDays);
        Assert.IsType<JsonMagicFormulaFeedProvider>(provider.GetRequiredService<IMagicFormulaFeedProvider>());
    }

    [Fact]
    public async Task TheShippedSettingsFile_HasNoCredentials_AndKeepsOrdersOff()
    {
        await using var provider = Build([], withAppSettingsFile: true);

        var options = provider.GetRequiredService<IOptions<TossOptions>>().Value;
        Assert.Equal(string.Empty, options.ClientId);
        Assert.Equal(string.Empty, options.ClientSecret);
        Assert.Null(options.AccountSeq);
        Assert.False(provider.GetRequiredService<IBrokerInfo>().HasCredentials);

        var gate = provider.GetRequiredService<OrderSubmissionGate>();
        Assert.True(gate.IsDryRun);
        Assert.Equal("Trading:DryRun=true", gate.DecidedBy);
    }

    /// <summary>
    /// A server whose environment file was written for the removed KIS adapter: the
    /// worker must start as usual, without credentials for the new broker, and the
    /// old "send orders" switch must open nothing.
    /// </summary>
    [Fact]
    public async Task LeftoverKisSettings_AreIgnored_TheWorkerStillStarts_AndOrdersStayOff()
    {
        await using var provider = Build(new Dictionary<string, string?>
        {
            ["KIS_APP_KEY"] = "leftover-key",
            ["KIS_APP_SECRET"] = "leftover-secret",
            ["KIS_ACCOUNT_NO"] = "00000000",
            ["KIS_ACCOUNT_PRODUCT_CODE"] = "01",
            ["KIS_IS_PAPER"] = "false",
            ["KIS_DRY_RUN"] = "false",
            ["Kis:DryRun"] = "false",
            ["Kis:IsPaper"] = "false"
        });

        var gate = provider.GetRequiredService<OrderSubmissionGate>();
        Assert.True(gate.IsDryRun);
        Assert.Contains("KIS_DRY_RUN is set but no longer read", Assert.Single(gate.Warnings), StringComparison.Ordinal);

        var options = provider.GetRequiredService<IOptions<TossOptions>>().Value;
        Assert.False(options.HasCredentials); // the KIS key is not taken for a Toss key
        Assert.False(provider.GetRequiredService<IBrokerInfo>().HasCredentials);
        Assert.NotNull(provider.GetRequiredService<TradingHostedService>());
        Assert.NotNull(provider.GetRequiredService<MarketDataService>());
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("False", false)]
    [InlineData("true", true)]
    [InlineData("0", true)]
    [InlineData("no", true)]
    [InlineData("off", true)]
    [InlineData("", true)]
    [InlineData(null, true)]
    public async Task OnlyTheWordFalse_InStonkDryRun_TurnsOrdersOn(string? value, bool expectedDryRun)
    {
        await using var provider = Build(new Dictionary<string, string?> { ["STONK_DRY_RUN"] = value });

        Assert.Equal(expectedDryRun, provider.GetRequiredService<OrderSubmissionGate>().IsDryRun);
    }

    [Fact]
    public async Task AnAccountSettingThatIsNotANumber_IsNotEchoed_AndBlocksAccountCalls()
    {
        await using var provider = Build(new Dictionary<string, string?>
        {
            ["TOSS_CLIENT_ID"] = "test-client-id",
            ["TOSS_CLIENT_SECRET"] = "test-client-secret",
            ["TOSS_ACCOUNT_SEQ"] = "000-00-000000" // an account number typed into the wrong setting
        });

        var options = provider.GetRequiredService<IOptions<TossOptions>>().Value;
        Assert.Null(options.AccountSeq);
        Assert.NotNull(options.AccountSeqProblem);
        Assert.DoesNotContain("000-00-000000", options.AccountSeqProblem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddMalphiteFeed_AppliesEnvironmentPathOverride()
    {
        await using var provider = Build(new Dictionary<string, string?>
        {
            ["MalphiteFeed:Enabled"] = "true",
            ["MalphiteFeed:FeedFilePath"] = "/configured/path.json",
            ["MalphiteFeed:TopN"] = "15",
            ["MalphiteFeed:MaxStaleDays"] = "7",
            ["MALPHITE_FEED_PATH"] = "/override/env/latest.json"
        });

        var options = provider.GetRequiredService<IOptions<MagicFormulaFeedOptions>>().Value;
        Assert.True(options.Enabled);
        Assert.Equal("/override/env/latest.json", options.FeedFilePath);
        Assert.Equal(15, options.TopN);
        Assert.Equal(7, options.MaxStaleDays);
        Assert.NotNull(provider.GetRequiredService<TradingHostedService>());
    }
}
