using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Tests.TestDoubles;
using Stonk.Worker;
using Stonk.Worker.MarketData;

namespace Stonk.Tests.MarketData;

/// <summary><c>Stonk.Worker market-data daily-history fetch|pack</c> with the worker's own services (docs/long-history.md L3).</summary>
public sealed class DailyHistoryCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-daily-history-command-{Guid.NewGuid():N}");
    private readonly StubHistory _client = new();

    public DailyHistoryCommandTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "stonk-worker"));
        File.WriteAllText(SymbolsFile, "# today's listed symbols\n005930\n\n000660\n005930\n");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string SymbolsFile => Path.Combine(_root, "symbols.txt");

    private string Out => Path.Combine(_root, "history");

    private ServiceProvider Services(AutoAdvanceTimeProvider time)
    {
        var settings = new Dictionary<string, string?>
        {
            ["MarketData:DataDirectory"] = Path.Combine(_root, "stonk-worker", "market-data"),
            ["MarketData:MinFreeMegabytes"] = "0",
            ["MarketData:LowDiskFreeMegabytes"] = "0",
            ["Worker:WatchSymbols:0"] = "005930",
            ["MalphiteFeed:Enabled"] = "false",
            ["Toss:TokenFilePath"] = Path.Combine(_root, "stonk-worker", "toss", "token.json"),
            ["TOSS_CLIENT_ID"] = "test-client-id",
            ["TOSS_CLIENT_SECRET"] = "test-client-secret"
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(time);
        services.AddStonkWorkerCore(configuration);
        services.AddSingleton<IDailyHistoryClient>(_client); // no test reaches the network
        services.AddSingleton<IMarketCalendar>(new FakeCalendar());
        return services.BuildServiceProvider();
    }

    private async Task<(int ExitCode, string Output, string Error)> RunAsync(AutoAdvanceTimeProvider time, params string[] args)
    {
        await using var services = Services(time);
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await MarketDataCommand.RunAsync(args, output, error, services, TestContext.Current.CancellationToken);
        return (exit, output.ToString(), error.ToString());
    }

    [Theory]
    [InlineData(10, 0)] // the market is open
    [InlineData(8, 30)] // the hour before the open
    [InlineData(17, 0)] // after the close, but the after-close work and the worker's daily bars come first
    public async Task OnAWeekdayBetweenTheHourBeforeTheOpenAndTheEvening_ItAsksNothing(int hour, int minute)
    {
        var time = AutoAdvanceTimeProvider.FromKst(2026, 12, 16, hour, minute); // a Wednesday

        var (exit, _, error) = await RunAsync(time, "daily-history", "fetch", "--out", Out, "--symbols-file", SymbolsFile);

        Assert.Equal(MarketDataCommand.ExitUnfinished, exit);
        Assert.Contains("지금은 돌지 않습니다", error, StringComparison.Ordinal);
        Assert.Empty(_client.Calls);
    }

    [Fact]
    public async Task APaceAboveTheCap_IsAUsageError()
    {
        var time = AutoAdvanceTimeProvider.FromKst(2026, 12, 16, 22, 0);

        var (exit, _, error) = await RunAsync(time, "daily-history", "fetch", "--out", Out, "--symbols-file", SymbolsFile, "--per-second", "10");

        Assert.Equal(MarketDataCommand.ExitUsage, exit);
        Assert.Contains("--per-second", error, StringComparison.Ordinal);
        Assert.Empty(_client.Calls);
    }

    [Fact]
    public async Task AtNight_ItFetchesTheList_ThenPacksIt_AndThePackRefusesAnUnfinishedFolder()
    {
        var night = AutoAdvanceTimeProvider.FromKst(2026, 12, 16, 22, 0);
        var early = await RunAsync(night, "daily-history", "pack", "--out", Path.Combine(_root, "nothing"));
        Assert.Equal(MarketDataCommand.ExitFailed, early.ExitCode);

        _client.Missing.Add("000660");
        var first = await RunAsync(night, "daily-history", "fetch", "--out", Out, "--symbols-file", SymbolsFile, "--through", "2026-12-15");
        Assert.Equal(MarketDataCommand.ExitOk, first.ExitCode);
        Assert.Contains("종목 2개 (지금 상장 종목만: 생존 편향)", first.Output, StringComparison.Ordinal);
        Assert.Contains("404 1개", first.Output.Replace("증권사가 모르는 종목(404) 1개", "404 1개", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.All(_client.Calls, c => Assert.True(c <= new DateOnly(2026, 12, 15)));

        var bundle = Path.Combine(_root, "bundle.tar.gz");
        var pack = await RunAsync(night, "daily-history", "pack", "--out", Out, "--bundle", bundle);
        Assert.Equal(MarketDataCommand.ExitOk, pack.ExitCode);
        var manifest = DailyHistoryBundle.Extract(bundle, Path.Combine(_root, "unpacked"));
        Assert.Equal(["005930", "000660"], manifest.Symbols);
        Assert.Equal(["000660"], manifest.NotFound);
        Assert.Equal(2, manifest.Files.Count);

        // A folder with a symbol not fetched whole is not packed without --allow-partial.
        File.Delete(Path.Combine(Out, DailyHistoryFile.AdjustedFolder, "005930.csv"));
        var partial = await RunAsync(night, "daily-history", "pack", "--out", Out, "--bundle", bundle);
        Assert.Equal(MarketDataCommand.ExitUnfinished, partial.ExitCode);
    }

    private sealed class StubHistory : IDailyHistoryClient
    {
        public List<DateOnly> Calls { get; } = [];

        public HashSet<string> Missing { get; } = new(StringComparer.Ordinal);

        public Task<DailyHistoryPage> GetDailyHistoryPageAsync(string symbol, DateOnly through, bool adjusted, CancellationToken cancellationToken = default)
        {
            Calls.Add(through);
            if (Missing.Contains(symbol))
            {
                throw new Stonk.Broker.Toss.TossApiException(System.Net.HttpStatusCode.NotFound, "stock-not-found", null, null, "daily candle query");
            }

            var bar = new DailyBar(symbol, through, 100m, 110m, 90m, 100m, 1);
            return Task.FromResult(new DailyHistoryPage([bar], null));
        }
    }
}
