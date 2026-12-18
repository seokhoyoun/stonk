using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.Feeds;
using Stonk.Core.MarketData;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;
using Stonk.Core.Trading;
using Stonk.Tests.Backtest;
using Stonk.Tests.TestDoubles;
using Stonk.Worker;
using Stonk.Worker.Journal;
using Stonk.Worker.MarketData;
using Stonk.Worker.Services;
using Stonk.Worker.Strategies;

namespace Stonk.Tests.MarketData;

/// <summary>
/// The symbols the worker records (the feed's top <c>MarketData:RecordTopN</c>, 200 by default)
/// apart from the symbols it trades (the feed's top <c>MalphiteFeed:TopN</c>, 30), docs/market-data.md.
/// The trading side must not change at all. Feeds and bars here are made up.
/// </summary>
public sealed class RecordingListTests : IDisposable
{
    private static readonly DateOnly Wednesday = new(2026, 12, 16);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-recording-list-tests-{Guid.NewGuid():N}");

    public RecordingListTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "stonk-worker"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Made-up 6-character codes, ranked as listed.</summary>
    private static string[] FeedSymbols(int count) =>
        Enumerable.Range(0, count).Select(i => (100_000 + i * 7).ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();

    private string WriteFeed(int count)
    {
        var path = Path.Combine(_root, "latest.json");
        File.WriteAllText(path, FeedJson("2026-12-15", FeedSymbols(count)));
        return path;
    }

    [Fact]
    public async Task TheTradingList_IsStillTheTop30_WhenTheTop200AreRecorded_AsTheWorkerWiresIt()
    {
        var feed = WriteFeed(250);

        async Task<(IReadOnlyList<string> Loop, MarketDataWatchlist.Lists Lists)> ResolveAsync(string? recordTopN)
        {
            var settings = new Dictionary<string, string?>
            {
                ["MalphiteFeed:FeedFilePath"] = feed,
                ["MarketData:DataDirectory"] = Path.Combine(_root, "stonk-worker", "market-data")
            };
            if (recordTopN is not null)
            {
                settings["MarketData:RecordTopN"] = recordTopN;
            }

            await using var provider = BuildWorker(settings);
            var loop = await provider.GetRequiredService<TradingHostedService>().ResolveWatchSymbolsAsync(Ct);
            var lists = await provider.GetRequiredService<MarketDataWatchlist>().ResolveListsAsync(Ct);
            return (loop, lists);
        }

        var top30 = FeedSymbols(250).Take(30).ToArray();
        var top200 = FeedSymbols(250).Take(200).ToArray();

        var (byDefault, defaultLists) = await ResolveAsync(null); // RecordTopN's default is 200
        var (recording200, lists200) = await ResolveAsync("200");
        var (recordingNone, listsNone) = await ResolveAsync("0");

        // The trading loop's own choice does not depend on the recording setting at all.
        Assert.Equal(top30, byDefault);
        Assert.Equal(top30, recording200);
        Assert.Equal(top30, recordingNone);

        // The market-data side agrees on the trading list and records the top 200.
        Assert.Equal(top30, lists200.Trading);
        Assert.Equal(top200, lists200.Recording);
        Assert.Equal(top200.Skip(30), lists200.RecordingOnly);
        Assert.Equal(top200, defaultLists.Recording);
        Assert.Equal(top30, listsNone.Recording);
        Assert.Empty(listsNone.RecordingOnly);
    }

    [Fact]
    public void TheRecordingList_AlwaysHoldsTheWholeTradingList_FirstAndOnce()
    {
        string[] trading = ["005930", "000660", "035420"];
        string[] feed = ["005930", "000660", "035420", "051910", "005380"];

        Assert.Equal(trading, MarketDataWatchlist.RecordingList(trading, feed, recordTopN: 1));
        Assert.Equal(trading, MarketDataWatchlist.RecordingList(trading, feed, recordTopN: 0));
        Assert.Equal([.. trading, "051910"], MarketDataWatchlist.RecordingList(trading, feed, recordTopN: 4));
        Assert.Equal([.. trading, "051910", "005380"], MarketDataWatchlist.RecordingList(trading, feed, recordTopN: 500));

        // A trading list that is not the feed's top (Worker:WatchSymbols) is still all there, first.
        Assert.Equal(["069500", "005930", "000660"], MarketDataWatchlist.RecordingList(["069500"], feed, recordTopN: 2));
    }

    [Fact]
    public async Task WithoutAUsableFeed_OnlyTheTradingListIsRecorded()
    {
        var options = new MagicFormulaFeedOptions { Enabled = true, FeedFilePath = Path.Combine(_root, "missing.json") };
        var time = FakeTimeProvider.FromKst(2026, 12, 16, 9, 30);
        var watchlist = new MarketDataWatchlist(
            new JsonMagicFormulaFeedProvider(Options.Create(options), new CapturingLogger<JsonMagicFormulaFeedProvider>(), time),
            Options.Create(options),
            Options.Create(new WorkerOptions { WatchSymbols = ["005930"] }),
            time,
            Options.Create(new MarketDataOptions { RecordTopN = 200 }));

        var lists = await watchlist.ResolveListsAsync(Ct);

        Assert.Equal(["005930"], lists.Trading);
        Assert.Equal(["005930"], lists.Recording);
        Assert.Equal(MarketDataWatchlist.OriginWatchSymbols, lists.Origin);
    }

    /// <summary>
    /// The proof that recording 200 symbols leaves trading as it is: the same trading loop on the
    /// same bars, once alone and once with the recording-only poller running next to it, asks the
    /// rule about exactly the same bars of exactly the same 30 symbols at the same moments, and
    /// sends the broker the same candle queries. The poller only asks about the other 170, only
    /// after the trading loop's 30-second window for that minute, and never after the minute ends.
    /// </summary>
    [Fact]
    public async Task RecordingTheTop200_LeavesTheTradingLoopExactlyAsItWas()
    {
        var feed = WriteFeed(250);
        var alone = await RunSessionAsync(feed, withPoller: false);
        var together = await RunSessionAsync(feed, withPoller: true);

        Assert.NotEmpty(alone.Decisions);
        Assert.Equal(alone.Decisions, together.Decisions);
        Assert.Equal(alone.TradingQueries, together.TradingQueries);
        Assert.Equal(FeedSymbols(250).Take(30).Order(StringComparer.Ordinal), alone.Decisions.Select(d => d.Symbol).Distinct().Order(StringComparer.Ordinal));
        Assert.Equal(alone.Signals, together.Signals);

        var recordingOnly = FeedSymbols(250).Skip(30).Take(170).ToHashSet(StringComparer.Ordinal);
        Assert.Empty(alone.PollerQueries);
        Assert.NotEmpty(together.PollerQueries);
        Assert.All(together.PollerQueries, q =>
        {
            Assert.Contains(q.Symbol, recordingOnly);
            var intoMinute = q.At - MinuteStart(q.At);
            Assert.True(intoMinute >= TimeSpan.FromSeconds(30) && intoMinute < TimeSpan.FromMinutes(1), $"query at {q.At:O}");
        });

        // Every recording-only symbol is asked once a minute, from the 09:00 bar on.
        foreach (var group in together.PollerQueries.GroupBy(q => MinuteStart(q.At)))
        {
            Assert.Equal(170, group.Count());
            Assert.Equal(170, group.Select(q => q.Symbol).Distinct().Count());
        }

        // And their bars reach the recorder like the trading loop's.
        Assert.Contains(together.Recorded, b => recordingOnly.Contains(b.Symbol) && b.Time == new TimeOnly(9, 0));
    }

    [Fact]
    public async Task ARoundThatCannotFinishInTheMinute_Stops_SaysSoOnce_AndTheRestGoFirstNextMinute()
    {
        var feed = WriteFeed(200);
        var time = FakeTimeProvider.FromKst(2026, 12, 16, 9, 1, 30);
        var client = new SlowBarClient(time, TimeSpan.FromMilliseconds(250)); // 170 x 0.25 s = 42.5 s > 30 s
        var (poller, log, sink) = CreatePoller(feed, time, client);

        await poller.StepAsync(Ct);

        Assert.Equal(120, client.Requests.Count); // 30 s of 0.25 s queries, then no new one
        Assert.True(time.GetUtcNow() >= Kst(9, 2));
        Assert.Single(log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("could not query all 170", StringComparison.Ordinal));

        // Next minute: the 50 not reached go first, and the warning is not repeated.
        var notReached = FeedSymbols(200).Skip(30 + 120).ToArray();
        time.SetKst(2026, 12, 16, 9, 2, 30);
        client.Requests.Clear();
        await poller.StepAsync(Ct);

        Assert.Equal(notReached, client.Requests.Take(50).Select(r => r.Symbol));
        Assert.Single(log.Entries, e => e.Level == LogLevel.Warning);
        Assert.NotEmpty(sink.Bars);
    }

    [Fact]
    public async Task BelowTheFreeDiskFloor_TheRecordingOnlySymbolsWait_AndItIsSaidOnce()
    {
        var feed = WriteFeed(200);
        var time = FakeTimeProvider.FromKst(2026, 12, 16, 9, 1, 30);
        var client = new FakeBarClient(time);
        long? free = 100L * 1024 * 1024;
        var guardLog = new CapturingLogger<MarketDataDiskGuard>();
        var (poller, _, _) = CreatePoller(feed, time, client, guardLog, () => free);

        await poller.StepAsync(Ct);
        time.SetKst(2026, 12, 16, 9, 2, 30);
        await poller.StepAsync(Ct);

        Assert.Empty(client.RecentRequests);
        Assert.Single(guardLog.Entries, e => e.Level == LogLevel.Warning);

        free = null; // room again (or unknown)
        time.SetKst(2026, 12, 16, 9, 3, 30);
        await poller.StepAsync(Ct);
        Assert.Equal(170, client.RecentRequests.Count);
    }

    [Fact]
    public async Task ThePoller_DoesNothing_WithoutKeys_OutsideTheSession_OrBeforeTheTradingLoopsWindowIsOver()
    {
        var feed = WriteFeed(200);
        var time = FakeTimeProvider.FromKst(2026, 12, 16, 9, 1, 10);
        var client = new FakeBarClient(time);

        var (withoutKeys, _, _) = CreatePoller(feed, time, client, credentials: false);
        await withoutKeys.StepAsync(Ct);

        var (poller, _, _) = CreatePoller(feed, time, client);
        var wait = await poller.StepAsync(Ct); // 10 s into the minute: the trading loop's time
        Assert.Equal(TimeSpan.FromSeconds(20), wait);

        time.SetKst(2026, 12, 16, 8, 59, 40); // before the open
        await poller.StepAsync(Ct);
        time.SetKst(2026, 12, 16, 9, 0, 40); // the minute before the open has no bar
        await poller.StepAsync(Ct);

        Assert.Empty(client.RecentRequests);
    }

    [Fact]
    public void TheDayRecord_KeepsTheTradingListAsTheWatchlist_AndTheRecordedListApart()
    {
        using var h = new MarketDataHarness();
        Assert.Null(h.Storage.TryPrepare());
        var day = new TradingDay(Wednesday, TradingDayStatus.Open, new TimeOnly(9, 0), new TimeOnly(15, 30));
        string[] trading = ["005930", "000660"];
        string[] recorded = ["005930", "000660", "035420"];

        h.DayLog.Observe(day, trading, "feed 2026-12-15", "Asia/Seoul", DateTimeOffset.UtcNow, recorded);
        h.DayLog.Observe(day, trading, "feed 2026-12-15", "Asia/Seoul", DateTimeOffset.UtcNow, [.. recorded, "051910"]);

        var record = TradingDayRecordFile.TryRead(h.DayLog.GetPath(Wednesday), Wednesday)!;
        Assert.Equal(TradingDayRecord.FormatVersion, record.Version);
        Assert.Equal(trading, record.Watchlist!.Symbols);
        Assert.Empty(record.Watchlist.Changes);
        Assert.Equal(recorded, record.Recorded!.Symbols);
        Assert.Equal(["005930", "000660", "035420", "051910"], Assert.Single(record.Recorded.Changes).Symbols);

        var json = File.ReadAllText(h.DayLog.GetPath(Wednesday));
        Assert.Contains("\"recorded\":", json, StringComparison.Ordinal);
    }

    [Fact]
    public void ADayRecordWithoutTheRecordedList_StillReads_AndOneWithItReadsWhereTheFieldIsUnknown()
    {
        const string old = """
            {
              "format": "stonk-trading-day",
              "version": 1,
              "date": "2026-12-16",
              "session": { "status": "open", "regularOpen": "09:00", "regularClose": "15:30", "previousBusinessDay": "2026-12-15", "timeZone": "Asia/Seoul" },
              "watchlist": { "symbols": ["005930"], "origin": "feed 2026-12-15", "firstSeenAt": "2026-12-16T00:00:04+00:00", "changes": [] }
            }
            """;
        var parsed = TradingDayRecordFile.Parse(System.Text.Encoding.UTF8.GetBytes(old), Wednesday, "old");
        Assert.Null(parsed.Recorded);
        Assert.Equal(["005930"], parsed.Watchlist!.Symbols);

        // A reader that does not know "recorded" (an older research tool) skips it.
        var withRecorded = parsed with { Recorded = new TradingDayWatchlist(["005930", "000660"], "feed 2026-12-15", DateTimeOffset.UnixEpoch, []) };
        var bytes = TradingDayRecordFile.Serialize(withRecorded);
        var asOldReader = System.Text.Json.JsonSerializer.Deserialize<OldTradingDayRecord>(
            bytes, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.Equal(["005930"], asOldReader!.Watchlist!.Symbols);

        // A bad code in the recorded list is refused like one in the watchlist.
        var bad = parsed with { Recorded = new TradingDayWatchlist(["12"], "x", DateTimeOffset.UnixEpoch, []) };
        Assert.Throws<FormatException>(() => TradingDayRecordFile.Serialize(bad));
    }

    private sealed record OldTradingDayRecord(string Format, int Version, DateOnly Date, TradingDaySession Session, TradingDayWatchlist? Watchlist);

    // ---- helpers ----

    private static DateTimeOffset Kst(int hour, int minute, int second = 0) =>
        new(2026, 12, 16, hour, minute, second, TimeSpan.FromHours(9));

    private static DateTimeOffset MinuteStart(DateTimeOffset at) => new(at.Ticks - at.Ticks % TimeSpan.TicksPerMinute, at.Offset);

    private sealed record Session(
        List<(DateTimeOffset AsOf, string Symbol, string Bars)> Decisions,
        List<(string Symbol, int Count, DateTimeOffset At)> TradingQueries,
        List<(string Symbol, int Count, DateTimeOffset At)> PollerQueries,
        List<string> Signals,
        List<MinuteBar> Recorded);

    /// <summary>09:00 to 09:05 of a session, passes every 5 seconds as in the worker.</summary>
    private async Task<Session> RunSessionAsync(string feed, bool withPoller)
    {
        var time = FakeTimeProvider.FromKst(2026, 12, 16, 9, 0, 0);
        var tradingBars = new FakeBarClient(time) { VisibleAfter = TimeSpan.FromSeconds(1) };
        var pollerBars = new FakeBarClient(time) { VisibleAfter = TimeSpan.FromSeconds(1) };
        var riskConfig = new RiskConfig();
        using var orders = new OrderPathKit(time, riskConfig: riskConfig, persistent: false);
        var feedOptions = new MagicFormulaFeedOptions { Enabled = true, FeedFilePath = feed };
        var sink = new ListSink();

        // A rule that would buy every tenth bar, so the order path is exercised too.
        var strategy = new ScriptedStrategy(c => c.LastBar.Time.Minute % 10 == 3 && c.Symbol.EndsWith('7')
            ? new TradeSignal(c.Symbol, OrderSide.Buy, OrderType.Market, 1, null, "test", c.AsOf)
            : null);
        var loop = new TradingHostedService(
            brokerClient: orders.GatedBroker,
            barClient: tradingBars,
            calendar: orders.Calendar,
            brokerInfo: new FakeBrokerInfo(true),
            orderGate: orders.Gate,
            strategy: strategy,
            riskGuard: orders.RiskGuard,
            tradeJournal: orders.Journal,
            executor: orders.Executor,
            orderMonitor: orders.Monitor,
            flattener: orders.Flattener,
            ledger: orders.Ledger,
            feedProvider: new JsonMagicFormulaFeedProvider(Options.Create(feedOptions), new CapturingLogger<JsonMagicFormulaFeedProvider>(), time),
            riskConfig: Options.Create(riskConfig),
            workerOptions: Options.Create(new WorkerOptions { WatchSymbols = ["005930"] }),
            feedOptions: Options.Create(feedOptions),
            timeProvider: time,
            logger: new CapturingLogger<TradingHostedService>(),
            barSink: sink);

        RecordingOnlyBarPoller? poller = null;
        if (withPoller)
        {
            (poller, _, _) = CreatePoller(feed, time, pollerBars, sink: sink, riskGuard: orders.RiskGuard);
        }

        while (time.GetUtcNow() <= Kst(9, 5))
        {
            await loop.RunMarketCycleAsync(Ct);
            if (poller is not null)
            {
                await poller.StepAsync(Ct);
            }

            time.Advance(TimeSpan.FromSeconds(5));
        }

        return new Session(
            strategy.Snapshots.Select(s => (s.AsOf, s.Symbol, string.Join(';', s.Bars.Select(b => $"{b.Time:HHmm}:{b.Close}")))).ToList(),
            tradingBars.RecentRequests.ToList(),
            pollerBars.RecentRequests.ToList(),
            orders.Journal.Signals.Select(s => $"{s.Symbol} {s.Side} {s.Quantity}").ToList(),
            sink.Bars);
    }

    private (RecordingOnlyBarPoller Poller, CapturingLogger<RecordingOnlyBarPoller> Log, ListSink Sink) CreatePoller(
        string feed,
        TimeProvider time,
        Stonk.Core.Interfaces.IMinuteBarClient client,
        CapturingLogger<MarketDataDiskGuard>? guardLog = null,
        Func<long?>? freeBytes = null,
        bool credentials = true,
        ListSink? sink = null,
        Stonk.Core.Interfaces.IRiskGuard? riskGuard = null)
    {
        var marketData = Options.Create(new MarketDataOptions
        {
            DataDirectory = Path.Combine(_root, "stonk-worker", "market-data"),
            RecordTopN = 200,
            RecordParallelQueries = 1
        });
        var feedOptions = Options.Create(new MagicFormulaFeedOptions { Enabled = true, FeedFilePath = feed });
        var storage = new MarketDataStorage(marketData);
        var watchlist = new MarketDataWatchlist(
            new JsonMagicFormulaFeedProvider(feedOptions, new CapturingLogger<JsonMagicFormulaFeedProvider>(), time),
            feedOptions,
            Options.Create(new WorkerOptions { WatchSymbols = ["005930"] }),
            time,
            marketData);
        var risk = new RiskConfig();
        var log = new CapturingLogger<RecordingOnlyBarPoller>();
        sink ??= new ListSink();
        var poller = new RecordingOnlyBarPoller(
            marketData,
            Options.Create(new WorkerOptions()),
            Options.Create(risk),
            new FakeBrokerInfo(credentials),
            storage,
            watchlist,
            client,
            riskGuard ?? new Stonk.Core.Risk.RiskGuard(risk, time, new FakeCalendar()),
            sink,
            time,
            log,
            new MarketDataDiskGuard(marketData, storage, guardLog ?? new CapturingLogger<MarketDataDiskGuard>(), freeBytes ?? (() => null)));
        return (poller, log, sink);
    }

    private static ServiceProvider BuildWorker(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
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

    private sealed class ListSink : Stonk.Core.Interfaces.IMinuteBarSink
    {
        public List<MinuteBar> Bars { get; } = [];

        public void Offer(MinuteBar bar) => Bars.Add(bar);
    }

    /// <summary>A bar client whose every query takes a while (the fake clock moves on).</summary>
    private sealed class SlowBarClient(FakeTimeProvider time, TimeSpan perQuery) : Stonk.Core.Interfaces.IMinuteBarClient
    {
        private readonly FakeBarClient _inner = new(time);

        public List<(string Symbol, int Count)> Requests { get; } = [];

        public DateOnly? EarliestAvailableDate => null;

        public async Task<IReadOnlyList<MinuteBar>> GetRecentMinuteBarsAsync(string symbol, int count, CancellationToken cancellationToken = default)
        {
            Requests.Add((symbol, count));
            time.Advance(perQuery);
            return await _inner.GetRecentMinuteBarsAsync(symbol, count, cancellationToken);
        }

        public Task<IReadOnlyList<MinuteBar>> GetMinuteBarsAsync(string symbol, DateOnly date, CancellationToken cancellationToken = default) =>
            _inner.GetMinuteBarsAsync(symbol, date, cancellationToken);
    }

    internal static string FeedJson(string asOfDate, string[] symbols)
    {
        var items = string.Join(",\n", symbols.Select((symbol, index) => $$"""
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
                {{items}}
              ]
            }
            """;
    }
}
