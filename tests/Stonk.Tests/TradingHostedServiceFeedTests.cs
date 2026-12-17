using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.Feeds;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;
using Stonk.Core.Risk;
using Stonk.Core.Trading;
using Stonk.Tests.TestDoubles;
using Stonk.Worker;
using Stonk.Worker.Journal;
using Stonk.Worker.Services;
using Stonk.Worker.Strategies;

namespace Stonk.Tests;

public sealed class TradingHostedServiceFeedTests : IDisposable
{
    private readonly string _tempDirectory;

    public TradingHostedServiceFeedTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), $"stonk-worker-feed-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDirectory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task ResolveWatchSymbolsAsync_MissingFeedFile_FallsBackToWorkerWatchSymbols()
    {
        var ct = TestContext.Current.CancellationToken;
        var missingPath = Path.Combine(_tempDirectory, "missing-latest.json");
        var time = FakeTimeProvider.FromKst(2026, 12, 16, 9, 30);
        var feedOptions = new MagicFormulaFeedOptions
        {
            Enabled = true,
            FeedFilePath = missingPath,
            TopN = 5
        };

        var feedProvider = new JsonMagicFormulaFeedProvider(
            Options.Create(feedOptions),
            new CapturingLogger<JsonMagicFormulaFeedProvider>(),
            time);
        var logger = new CapturingLogger<TradingHostedService>();
        var service = CreateService(feedProvider, feedOptions, ["005930", "000660"], time, logger);

        var symbols = await service.ResolveWatchSymbolsAsync(ct);

        Assert.Equal(["005930", "000660"], symbols);
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning
            && e.Message.Contains("Falling back", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ResolveWatchSymbolsAsync_ValidationFailure_FallsBackCleanlyWithoutThrowing()
    {
        var ct = TestContext.Current.CancellationToken;
        var invalidPath = Path.Combine(_tempDirectory, "invalid-v2.json");
        await File.WriteAllTextAsync(invalidPath, """
            {
              "schemaVersion": "2.0",
              "producer": "malphite",
              "methodology": "selffund-4196-classic-magic-formula",
              "asOfDate": "2026-12-16",
              "generatedAt": "2026-12-16T08:15:00+09:00",
              "items": []
            }
            """, ct);

        var time = FakeTimeProvider.FromKst(2026, 12, 16, 9, 30);
        var feedOptions = new MagicFormulaFeedOptions
        {
            Enabled = true,
            FeedFilePath = invalidPath,
            TopN = 5
        };

        var feedProvider = new JsonMagicFormulaFeedProvider(
            Options.Create(feedOptions),
            new CapturingLogger<JsonMagicFormulaFeedProvider>(),
            time);
        var logger = new CapturingLogger<TradingHostedService>();
        var service = CreateService(feedProvider, feedOptions, ["005930"], time, logger);

        var symbols = await service.ResolveWatchSymbolsAsync(ct);

        Assert.Equal(["005930"], symbols);
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Error
            && e.Exception is MagicFormulaFeedValidationException);
    }

    [Fact]
    public async Task ResolveWatchSymbolsAsync_ValidFeedAndUpdatedFile_LoadsTopNAndReloadsWhenModified()
    {
        var ct = TestContext.Current.CancellationToken;
        var feedPath = Path.Combine(_tempDirectory, "latest.json");
        await File.WriteAllTextAsync(feedPath, CreateFeedJson("2026-12-16", ["000660", "035720", "005930"]), ct);

        var time = FakeTimeProvider.FromKst(2026, 12, 16, 9, 30);
        var feedOptions = new MagicFormulaFeedOptions
        {
            Enabled = true,
            FeedFilePath = feedPath,
            TopN = 2
        };

        var feedProvider = new JsonMagicFormulaFeedProvider(
            Options.Create(feedOptions),
            new CapturingLogger<JsonMagicFormulaFeedProvider>(),
            time);
        var logger = new CapturingLogger<TradingHostedService>();
        var service = CreateService(feedProvider, feedOptions, ["999999"], time, logger);

        var firstLoad = await service.ResolveWatchSymbolsAsync(ct);
        Assert.Equal(["000660", "035720"], firstLoad);

        // Update file contents and advance mtime to simulate atomic daily replacement.
        await File.WriteAllTextAsync(feedPath, CreateFeedJson("2026-12-17", ["051910", "005380", "005930"]), ct);
        File.SetLastWriteTimeUtc(feedPath, DateTime.UtcNow.AddSeconds(5));

        var secondLoad = await service.ResolveWatchSymbolsAsync(ct);
        Assert.Equal(["051910", "005380"], secondLoad);
    }

    [Fact]
    public async Task ResolveWatchSymbolsAsync_FeedDisabled_UsesWorkerWatchSymbolsDirectly()
    {
        var ct = TestContext.Current.CancellationToken;
        var feedPath = Path.Combine(_tempDirectory, "latest.json");
        await File.WriteAllTextAsync(feedPath, CreateFeedJson("2026-12-16", ["000660", "035720"]), ct);

        var time = FakeTimeProvider.FromKst(2026, 12, 16, 9, 30);
        var feedOptions = new MagicFormulaFeedOptions
        {
            Enabled = false,
            FeedFilePath = feedPath,
            TopN = 2
        };

        var feedProvider = new JsonMagicFormulaFeedProvider(
            Options.Create(feedOptions),
            new CapturingLogger<JsonMagicFormulaFeedProvider>(),
            time);
        var logger = new CapturingLogger<TradingHostedService>();
        var service = CreateService(feedProvider, feedOptions, ["005930"], time, logger);

        var symbols = await service.ResolveWatchSymbolsAsync(ct);

        Assert.Equal(["005930"], symbols);
    }

    [Fact]
    public async Task StartupLog_HasTheFieldsTheUpdateScriptReads_AndSaysLiveModeWithDryRunOn()
    {
        var ct = TestContext.Current.CancellationToken;
        // Saturday evening KST: the market is closed, so the loop only waits.
        var time = FakeTimeProvider.FromKst(2026, 12, 19, 20, 0);
        var feedOptions = new MagicFormulaFeedOptions { Enabled = false };
        var feedProvider = new JsonMagicFormulaFeedProvider(
            Options.Create(feedOptions),
            new CapturingLogger<JsonMagicFormulaFeedProvider>(),
            time);
        var logger = new CapturingLogger<TradingHostedService>();
        var service = CreateService(feedProvider, feedOptions, ["005930"], time, logger);

        await service.StartAsync(ct);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!logger.Entries.ToArray().Any(IsStartedEntry) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20, ct);
            }
        }
        finally
        {
            await service.StopAsync(ct);
        }

        var started = Assert.Single(logger.Entries, IsStartedEntry);
        Assert.Equal(LogLevel.Information, started.Level);

        // The server's update script reads exactly this much of the line (deploy/linux/stonk-update, start_line).
        Assert.Matches(
            @"Version=([^,\s]+), Commit=([^,\s]+), Mode=([^,]+), DryRun=([^,\s]+),",
            started.Message);
        Assert.Contains($"Version={BuildInfo.Current.Version}, Commit={BuildInfo.Current.Commit}, Mode=LIVE, DryRun=True,", started.Message);
        Assert.Contains("Broker=Toss", started.Message);
        Assert.Contains(logger.Entries, e => e.Message.StartsWith("DryRun is ON", StringComparison.Ordinal));
    }

    private static bool IsStartedEntry(CapturedLogEntry entry) =>
        entry.Message.StartsWith("Stonk TradingHostedService started.", StringComparison.Ordinal);

    private static TradingHostedService CreateService(
        IMagicFormulaFeedProvider feedProvider,
        MagicFormulaFeedOptions feedOptions,
        List<string> fallbackSymbols,
        TimeProvider timeProvider,
        ILogger<TradingHostedService> logger)
    {
        var riskConfig = new RiskConfig();
        var orders = new OrderPathKit(timeProvider, riskConfig: riskConfig, persistent: false);
        return new TradingHostedService(
            brokerClient: orders.GatedBroker,
            barClient: new FakeBarClient(timeProvider),
            calendar: orders.Calendar,
            brokerInfo: new FakeBrokerInfo(hasCredentials: false),
            orderGate: orders.Gate,
            strategy: new NoOpIntradayStrategy(new CapturingLogger<NoOpIntradayStrategy>()),
            riskGuard: orders.RiskGuard,
            tradeJournal: new LoggingTradeJournal(new CapturingLogger<LoggingTradeJournal>()),
            executor: orders.Executor,
            orderMonitor: orders.Monitor,
            flattener: orders.Flattener,
            ledger: orders.Ledger,
            feedProvider: feedProvider,
            riskConfig: Options.Create(riskConfig),
            workerOptions: Options.Create(new WorkerOptions { WatchSymbols = fallbackSymbols }),
            feedOptions: Options.Create(feedOptions),
            timeProvider: timeProvider,
            logger: logger);
    }

    private static string CreateFeedJson(string asOfDate, string[] symbols)
    {
        var itemJson = string.Join(",\n", symbols.Select((symbol, index) => $$"""
            {
              "rank": {{index + 1}},
              "symbol": "{{symbol}}",
              "name": "종목{{index + 1}}",
              "market": "KOSPI",
              "combinedScore": {{(index + 1) * 10}},
              "rocRank": {{index + 1}},
              "eyRank": {{index + 1}},
              "rocPercent": 25.0,
              "eyPercent": 12.5,
              "adjustedEbitKrw": 1000000000000,
              "investedTangibleCapitalKrw": 4000000000000,
              "enterpriseValueKrw": 8000000000000,
              "marketCapKrw": 9000000000000
            }
            """));

        return $$"""
            {
              "schemaVersion": "1.0",
              "producer": "malphite",
              "methodology": "selffund-4196-classic-magic-formula",
              "asOfDate": "{{asOfDate}}",
              "generatedAt": "{{asOfDate}}T08:15:00+09:00",
              "items": [
                {{itemJson}}
              ]
            }
            """;
    }
}
