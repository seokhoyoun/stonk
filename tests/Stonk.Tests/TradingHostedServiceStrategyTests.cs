using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Core.Feeds;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;
using Stonk.Core.Risk;
using Stonk.Core.Trading;
using Stonk.Tests.Backtest;
using Stonk.Tests.TestDoubles;
using Stonk.Worker.Orders;
using Stonk.Worker;
using Stonk.Worker.Services;
using Stonk.Worker.Strategies;

namespace Stonk.Tests;

/// <summary>
/// The live loop on the broker's finished minute bars: the rule runs once per
/// bar, only on a bar that just finished, the placeholder still never trades,
/// and a signal still goes through RiskGuard and the broker.
/// </summary>
public sealed class TradingHostedServiceStrategyTests
{
    private const string Symbol = "005930";
    private const string Other = "000660";
    private const string Third = "035420";

    private sealed class Loop : IDisposable
    {
        public required TradingHostedService Service { get; init; }
        public required OrderPathKit Orders { get; init; }
        public required FakeBarClient Bars { get; init; }
        public required FakeTimeProvider Time { get; init; }
        public required CapturingLogger<TradingHostedService> Log { get; init; }
        public required FakeCalendar Calendar { get; init; }

        /// <summary>The broker behind the DryRun gate: it only sees an order when orders are on.</summary>
        public FakeBroker Broker => Orders.Broker;

        public RecordingJournal Journal => Orders.Journal;

        public void Dispose() => Orders.Dispose();

        /// <summary>Runs the loop every 5 seconds, as the worker does, until the given market time.</summary>
        public async Task RunUntilAsync(int hour, int minute, int second = 0)
        {
            var until = new DateTimeOffset(2026, 12, 16, hour, minute, second, TimeSpan.FromHours(9));
            while (Time.GetUtcNow() <= until)
            {
                await Service.RunMarketCycleAsync(TestContext.Current.CancellationToken);
                Time.Advance(TimeSpan.FromSeconds(5));
            }
        }
    }

    private static Loop Create(
        ITradingStrategy strategy,
        OrderSubmissionGate? gate = null,
        IMinuteBarSink? barSink = null,
        bool withCredentials = true,
        IPreviousCloseProvider? previousClose = null,
        bool orderRecords = true,
        RiskConfig? riskConfig = null,
        params string[] symbols)
    {
        // 2026-12-16 is a Wednesday. The loop's passes fall on :00, :05, :10 ...
        var time = FakeTimeProvider.FromKst(2026, 12, 16, 9, 0, 0);
        var bars = new FakeBarClient(time) { VisibleAfter = TimeSpan.FromSeconds(1) };
        var log = new CapturingLogger<TradingHostedService>();
        var calendar = new FakeCalendar();
        riskConfig ??= new RiskConfig();
        var orders = new OrderPathKit(time, gate, riskConfig, calendar: calendar, persistent: orderRecords);
        var feedOptions = new MagicFormulaFeedOptions { Enabled = false };
        var service = new TradingHostedService(
            brokerClient: orders.GatedBroker,
            barClient: bars,
            calendar: calendar,
            brokerInfo: new FakeBrokerInfo(withCredentials),
            orderGate: orders.Gate,
            strategy: strategy,
            riskGuard: orders.RiskGuard,
            tradeJournal: orders.Journal,
            executor: orders.Executor,
            orderMonitor: orders.Monitor,
            flattener: orders.Flattener,
            ledger: orders.Ledger,
            feedProvider: new JsonMagicFormulaFeedProvider(
                Options.Create(feedOptions), new CapturingLogger<JsonMagicFormulaFeedProvider>(), time),
            riskConfig: Options.Create(riskConfig),
            workerOptions: Options.Create(new WorkerOptions { WatchSymbols = symbols.Length == 0 ? [Symbol] : [.. symbols] }),
            feedOptions: Options.Create(feedOptions),
            timeProvider: time,
            logger: log,
            barSink: barSink,
            previousClose: previousClose);
        return new Loop { Service = service, Orders = orders, Bars = bars, Time = time, Log = log, Calendar = calendar };
    }

    private static DateTimeOffset Kst(int hour, int minute, int second = 0) =>
        new(2026, 12, 16, hour, minute, second, TimeSpan.FromHours(9));

    [Fact]
    public async Task TheRuleIsCalledOncePerFinishedMinuteBar_NotOnEveryPass()
    {
        var strategy = new ScriptedStrategy(_ => null);
        using var loop = Create(strategy);

        await loop.RunUntilAsync(9, 2, 55); // 36 passes

        Assert.Equal(2, strategy.Contexts.Count); // the bars of 09:00 and 09:01

        var first = strategy.Contexts[0];
        Assert.Equal(Symbol, first.Symbol);
        Assert.Equal(new TimeOnly(9, 0), Assert.Single(first.Bars).Time);
        Assert.Equal(Kst(9, 1), first.AsOf);
        Assert.Equal(FakeBarClient.Generated(Symbol, new DateOnly(2026, 12, 16), new TimeOnly(9, 0)), first.LastBar);

        var second = strategy.Contexts[1];
        Assert.Equal(2, second.Bars.Count);
        Assert.Equal(Kst(9, 2), second.AsOf);

        // The broker is asked for bars once per minute, a few seconds after the minute
        // ends, and never in the first minute of the session (there is no bar yet).
        Assert.Equal([Kst(9, 1, 5), Kst(9, 2, 5)], loop.Bars.RecentRequests.Select(r => r.At));
        Assert.Equal(2, loop.Broker.BalanceCalls);
        Assert.Equal(0, loop.Broker.PriceCalls);
    }

    [Fact]
    public async Task ABarThatIsNotVisibleYet_IsAskedForAgain_AndDecidedOnceItShows()
    {
        var strategy = new ScriptedStrategy(_ => null);
        using var loop = Create(strategy);
        loop.Bars.VisibleAfter = TimeSpan.FromSeconds(12); // the broker shows a finished bar 12 seconds late

        await loop.RunUntilAsync(9, 1, 55);

        // Asked at :05 and :10 (nothing yet), then at :15 the 09:00 bar is there. Not asked again after that.
        Assert.Equal([Kst(9, 1, 5), Kst(9, 1, 10), Kst(9, 1, 15)], loop.Bars.RecentRequests.Select(r => r.At));
        Assert.Single(strategy.Contexts);
        Assert.Equal(1, loop.Broker.BalanceCalls); // one balance for the minute, not one per pass
    }

    [Fact]
    public async Task ABarThatComesTooLate_IsRecordedButTheRuleIsNotAskedAboutIt()
    {
        var sink = new ListSink();
        var strategy = new ScriptedStrategy(_ => null);
        using var loop = Create(strategy, barSink: sink);
        loop.Bars.VisibleAfter = TimeSpan.FromSeconds(41); // later than Worker:MaxBarEvaluationDelaySeconds (30)

        await loop.RunUntilAsync(9, 3, 55);

        // 09:00 shows at 09:01:45, 09:01 at 09:02:45, 09:02 at 09:03:45: each more than 30 seconds old.
        Assert.Empty(strategy.Contexts);
        Assert.Equal([new TimeOnly(9, 0), new TimeOnly(9, 1), new TimeOnly(9, 2)], sink.Bars.Select(b => b.Time));
        Assert.Empty(loop.Broker.Orders);
    }

    [Fact]
    public async Task AfterAGap_OnlyTheBarThatJustFinishedGoesToTheRule_AndTheMissedOnesAreRecorded()
    {
        var sink = new ListSink();
        var strategy = new ScriptedStrategy(_ => null);
        using var loop = Create(strategy, barSink: sink);

        await loop.RunUntilAsync(9, 1, 55);           // decides the 09:00 bar
        loop.Bars.FailRecentFor.Add(Symbol);          // the broker stops answering for three minutes
        await loop.RunUntilAsync(9, 4, 55);
        loop.Bars.FailRecentFor.Clear();
        await loop.RunUntilAsync(9, 5, 55);

        // The rule saw 09:00, then 09:04 with the whole day behind it. It was never asked about 09:01-09:03.
        Assert.Equal([new TimeOnly(9, 0), new TimeOnly(9, 4)], strategy.Contexts.Select(c => c.LastBar.Time));
        Assert.Equal(5, strategy.Contexts[1].Bars.Count);
        Assert.Equal(
            [new TimeOnly(9, 0), new TimeOnly(9, 1), new TimeOnly(9, 2), new TimeOnly(9, 3), new TimeOnly(9, 4)],
            sink.Bars.Select(b => b.Time));
    }

    [Fact]
    public async Task ASymbolWhoseQueryFails_DoesNotHoldUpTheOthers()
    {
        var strategy = new ScriptedStrategy(c => c.Symbol == Third
            ? new TradeSignal(c.Symbol, OrderSide.Buy, OrderType.Limit, 1, 70_000m, "test", c.AsOf)
            : null);
        using var loop = Create(strategy, symbols: [Symbol, Other, Third]);
        loop.Bars.FailRecentFor.Add(Other);

        await loop.RunUntilAsync(9, 1, 55);

        Assert.Equal([Symbol, Third], strategy.Contexts.Select(c => c.Symbol));
        Assert.Single(loop.Journal.Orders); // the order of the symbol after the failing one went out
        Assert.Contains(loop.Log.Entries, e =>
            e.Level == LogLevel.Warning
            && e.Message.StartsWith("Minute-bar query failed for 1 of", StringComparison.Ordinal)
            && e.Message.Contains(Other, StringComparison.Ordinal));

        // Only the failing symbol is asked for again in the same minute.
        Assert.Equal(1, loop.Bars.RecentRequests.Count(r => r.Symbol == Symbol));
        Assert.Equal(1, loop.Bars.RecentRequests.Count(r => r.Symbol == Third));
        Assert.True(loop.Bars.RecentRequests.Count(r => r.Symbol == Other) > 1);
    }

    [Fact]
    public async Task WhenTheBalanceQueryFails_TheMinuteIsTriedAgain_AndItIsSaidOnce()
    {
        var strategy = new ScriptedStrategy(_ => null);
        using var loop = Create(strategy);
        loop.Broker.BalanceFailuresToThrow = 2;

        await loop.RunUntilAsync(9, 1, 55);

        Assert.Single(strategy.Contexts); // decided on the third pass, still fresh
        Assert.Single(loop.Log.Entries, e => e.Message.StartsWith("Balance query failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ThePlaceholderStrategy_StillNeverSignals_SoNoOrderIsPlaced()
    {
        var strategy = new NoOpIntradayStrategy(new CapturingLogger<NoOpIntradayStrategy>());
        using var loop = Create(strategy);

        await loop.RunUntilAsync(10, 0); // a whole hour

        Assert.Equal(59, loop.Bars.RecentRequests.Count);
        Assert.Empty(loop.Broker.Orders);
        Assert.Empty(loop.Journal.Signals);
        Assert.Empty(loop.Journal.Orders);
    }

    [Fact]
    public async Task ASignal_GoesThroughRiskGuardAndTheBroker_OnceForTheBarItWasDecidedOn()
    {
        var strategy = new ScriptedStrategy(c => c.Bars.Count == 1
            ? new TradeSignal(c.Symbol, OrderSide.Buy, OrderType.Limit, 3, 70_500m, "test", c.AsOf)
            : null);
        using var loop = Create(strategy, gate: OrderSubmissionGate.LiveForTests());

        await loop.RunUntilAsync(9, 3, 0);

        var order = Assert.Single(loop.Broker.Orders);

        // 09:01 KST is 00:01 UTC: the identifier names the minute, the symbol and the side.
        Assert.Equal(
            new OrderRequest(Symbol, OrderSide.Buy, OrderType.Limit, 3, 70_500m, "stonk-202612160001-005930-B", "test"),
            order);
        Assert.Single(loop.Journal.Signals);
        var journaled = Assert.Single(loop.Journal.Orders);
        Assert.True(journaled.Result.Success);
        Assert.True(journaled.RiskCheck!.IsAllowed);
    }

    [Fact]
    public async Task ASignalRiskGuardRefuses_IsJournaledAndNotSentToTheBroker()
    {
        var strategy = new ScriptedStrategy(c => c.Bars.Count == 1
            ? new TradeSignal(c.Symbol, OrderSide.Buy, OrderType.Market, 100, null, "too large", c.AsOf)
            : null);
        using var loop = Create(strategy);

        await loop.RunUntilAsync(9, 1, 55);

        // 100 x 70,000 = 7,000,000 is over the 1,000,000 cap.
        Assert.Empty(loop.Broker.Orders);
        var journaled = Assert.Single(loop.Journal.Orders);
        Assert.False(journaled.Result.Success);
        Assert.False(journaled.RiskCheck!.IsAllowed);
        Assert.Contains("exceeds cap", journaled.RiskCheck.RejectionReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithDryRunOn_ASignalIsWrittenDownAndJournaled_ButNeverReachesTheBroker()
    {
        var strategy = new ScriptedStrategy(c => c.Bars.Count == 1
            ? new TradeSignal(c.Symbol, OrderSide.Buy, OrderType.Limit, 3, 70_500m, "test", c.AsOf)
            : null);
        using var loop = Create(strategy); // the default: DryRun

        await loop.RunUntilAsync(9, 3, 0);

        Assert.Empty(loop.Broker.Orders);
        var journaled = Assert.Single(loop.Journal.Orders);
        Assert.True(journaled.Result.IsDryRun);
        var record = Assert.Single(loop.Orders.Ledger.Orders);
        Assert.Equal((LedgerOrderState.NotSent, true, "stonk-202612160001-005930-B"), (record.State, record.IsDryRun, record.ClientOrderId));
    }

    [Fact]
    public async Task WithOrdersOn_ButNoPlaceToKeepOrderRecords_NothingIsSent()
    {
        // A server without the state folder: an order that cannot be written down is not sent.
        var strategy = new ScriptedStrategy(c => new TradeSignal(c.Symbol, OrderSide.Sell, OrderType.Market, 1, null, "test", c.AsOf));
        using var loop = Create(strategy, gate: OrderSubmissionGate.LiveForTests(), orderRecords: false);

        await loop.RunUntilAsync(9, 3, 55);

        Assert.Empty(loop.Broker.Orders);
        Assert.Equal(3, loop.Journal.Orders.Count);
        Assert.All(loop.Journal.Orders, o =>
        {
            Assert.False(o.Result.Success);
            Assert.Contains("Order records cannot be kept", o.RiskCheck!.RejectionReason, StringComparison.Ordinal);
        });
        Assert.Single(loop.Orders.Logs.Entries, e => e.Level == LogLevel.Error && e.Message.StartsWith("ORDERS ARE REFUSED", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WithOrdersOn_TheOrderGoesOut_IsOnRecord_AndItsFillIsFollowedUp()
    {
        var strategy = new ScriptedStrategy(c => c.Bars.Count == 1
            ? new TradeSignal(c.Symbol, OrderSide.Buy, OrderType.Limit, 1, 70_000m, "test", c.AsOf)
            : null);
        using var loop = Create(strategy, gate: OrderSubmissionGate.LiveForTests());
        loop.Broker.Answer = request =>
        {
            loop.Orders.Management.Accept("BROKER-1", request);
            return loop.Broker.Result(request, true, "BROKER-1", "accepted");
        };

        await loop.RunUntilAsync(9, 1, 5);
        Assert.Single(loop.Broker.Orders);
        Assert.Equal(LedgerOrderState.Open, Assert.Single(loop.Orders.Ledger.Orders).State);

        // The broker fills it; the loop's own follow-up (ExecuteAsync does this on every pass) records it.
        loop.Orders.Management.Fill("BROKER-1", 1, 70_000m, commission: 11m);
        await loop.Orders.Monitor.PollAsync(new DateOnly(2026, 12, 16), TestContext.Current.CancellationToken);

        Assert.Equal(LedgerOrderState.Filled, Assert.Single(loop.Orders.Ledger.Orders).State);
        Assert.Equal(new BookPosition(Symbol, 1, 70_000m, 11m), Assert.Single(loop.Orders.Ledger.Positions));
    }

    [Fact]
    public async Task WithoutCredentials_TheLoopMakesNoBrokerCalls()
    {
        var strategy = new ScriptedStrategy(_ => null);
        using var loop = Create(strategy, withCredentials: false);

        await loop.RunUntilAsync(9, 5, 0);
        await loop.Service.RefreshCalendarAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, loop.Broker.PriceCalls);
        Assert.Equal(0, loop.Broker.BalanceCalls);
        Assert.Empty(loop.Bars.RecentRequests);
        Assert.Empty(loop.Calendar.Refreshes);
        Assert.Empty(strategy.Contexts);
        Assert.Single(loop.Log.Entries, e => e.Message.Contains("credentials are not configured", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EveryFinishedBar_IsOfferedToTheRecorder_AndIsTheBarTheRuleSaw()
    {
        var sink = new ListSink();
        var strategy = new ScriptedStrategy(_ => null);
        using var loop = Create(strategy, barSink: sink);

        await loop.RunUntilAsync(9, 3, 55);

        Assert.Equal([new TimeOnly(9, 0), new TimeOnly(9, 1), new TimeOnly(9, 2)], sink.Bars.Select(b => b.Time));
        Assert.All(sink.Bars, b => Assert.Equal(Symbol, b.Symbol));
        Assert.Equal(sink.Bars, strategy.Contexts.Select(c => c.LastBar));
        Assert.Empty(loop.Broker.Orders);
    }

    [Fact]
    public async Task AfterARestartInTheMiddleOfTheDay_TheRuleGetsTheWholeDaySoFar()
    {
        var sink = new ListSink();
        var strategy = new ScriptedStrategy(_ => null);
        using var loop = Create(strategy, barSink: sink);
        loop.Time.SetKst(2026, 12, 16, 10, 30, 0); // the worker starts at 10:30

        await loop.RunUntilAsync(10, 30, 55);

        // The bar that finished at 10:30 is five seconds old: the rule is asked about it, with the day behind it.
        var context = Assert.Single(strategy.Contexts);
        Assert.Equal(new TimeOnly(10, 29), context.LastBar.Time);
        Assert.Equal(90, context.Bars.Count);     // 09:00 to 10:29
        Assert.Equal(90, sink.Bars.Count);        // offered to the recorder, which keeps what is new
        Assert.Equal(93, Assert.Single(loop.Bars.RecentRequests).Count); // the minutes since the open, plus a little
    }

    /// <summary>
    /// The point of sharing the rule code: for the same bars, the live loop and the
    /// backtest hand a rule the same symbol, time, bars and day summary. The day is a made-up
    /// 2:1 split day, so the previous close both give is the day's base price (docs/holding-period.md
    /// 5.5, H4): the backtest from the factor table, the live loop from the recorded files through
    /// <see cref="Stonk.Worker.MarketData.RecordedPreviousCloseProvider"/> with the same table.
    /// </summary>
    [Fact]
    public async Task TheLiveLoopAndTheBacktest_GiveARuleTheSameInput_ForTheSameBars()
    {
        var ct = TestContext.Current.CancellationToken;
        var date = new DateOnly(2026, 12, 16);
        var dayBefore = date.AddDays(-1);
        MinuteBar[] bars =
        [
            new(Symbol, date, new TimeOnly(9, 0), 70_000m, 70_300m, 69_900m, 70_100m, 1_500),
            new(Symbol, date, new TimeOnly(9, 1), 70_100m, 70_500m, 70_100m, 70_400m, 800),
            new(Symbol, date, new TimeOnly(9, 2), 70_400m, 70_400m, 69_800m, 69_900m, 2_200),
            new(Symbol, date, new TimeOnly(9, 3), 69_900m, 69_900m, 69_900m, 69_900m, 0), // a minute without a trade
            new(Symbol, date, new TimeOnly(9, 4), 69_900m, 70_000m, 69_700m, 70_000m, 400)
        ];
        const decimal lastClose = 139_000m;
        const decimal basePrice = 69_500m;
        var table = new Stonk.Core.MarketData.PriceAdjustments(
        [
            new Stonk.Core.MarketData.PriceAdjustment(
                Symbol, date, dayBefore, lastClose, basePrice, 0.5m, 2m, null, Stonk.Core.MarketData.PriceAdjustmentKind.SplitMerge, [])
        ]);
        var dayBeforeBar = new MinuteBar(Symbol, dayBefore, new TimeOnly(15, 30), lastClose, lastClose, lastClose, lastClose, 1);

        // Backtest: the bars as data, with the day before to supply the last close, and the factor table.
        var backtestRule = new ScriptedStrategy(_ => null);
        var data = new InMemoryMinuteBarSource()
            .Add(Symbol, dayBefore, [dayBeforeBar])
            .Add(Symbol, date, bars);
        var backtest = await new BacktestEngine(data, new FixedWatchlist([Symbol]), new BacktestSettings { InitialCash = 5_000_000m, From = date }, adjustments: table)
            .RunAsync(backtestRule, ct);

        // Live: the same bars, as the broker shows them minute by minute; the day before as the recorder wrote it.
        var root = Path.Combine(Path.GetTempPath(), $"stonk-live-backtest-previous-close-{Guid.NewGuid():N}");
        try
        {
            var storage = new Stonk.Worker.MarketData.MarketDataStorage(
                Options.Create(new Stonk.Worker.MarketData.MarketDataOptions { DataDirectory = root }));
            Assert.Null(storage.TryPrepare());
            storage.Store.Write(dayBefore, Symbol, Stonk.Core.MarketData.MinuteBarFile.SourceTossCandles, [dayBeforeBar]);
            var provider = new Stonk.Worker.MarketData.RecordedPreviousCloseProvider(
                storage, basePrices: true, _ => Stonk.Core.MarketData.BasePriceBook.FromTable(table));

            var liveRule = new ScriptedStrategy(_ => null);
            using var loop = Create(liveRule, previousClose: provider);
            loop.Bars.Today[Symbol] = [.. bars];
            await loop.RunUntilAsync(9, 5, 55);

            Assert.Equal(5, backtestRule.Snapshots.Count);
            Assert.Equal(backtestRule.Snapshots.Count, liveRule.Snapshots.Count);
            for (var i = 0; i < backtestRule.Snapshots.Count; i++)
            {
                var expected = backtestRule.Snapshots[i];
                var actual = liveRule.Snapshots[i];
                Assert.Equal(expected.AsOf, actual.AsOf);
                Assert.Equal(expected.Symbol, actual.Symbol);
                Assert.Equal(expected.Bars, actual.Bars);
                Assert.Equal(expected.Session, actual.Session);
            }

            Assert.Equal(
                new SessionSummary(70_000m, 70_500m, 69_700m, 4_900, basePrice) { PreviousCloseBasis = PreviousCloseBasis.BasePrice },
                liveRule.Snapshots[^1].Session);
            Assert.Equal(new Stonk.Backtest.PreviousCloseCounts(BasePrice: 1, LastClose: 0, Withheld: 0, None: 0), backtest.PreviousCloses);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// Without the H4 switch (a provider that does not look at base prices) the live loop hands
    /// the rule the recorded last close as before, unchecked; the backtest without a table gives
    /// the same value, marked as a last close.
    /// </summary>
    [Fact]
    public async Task TheLiveLoopAndTheBacktest_WithoutBasePrices_GiveTheSameLastClose()
    {
        var ct = TestContext.Current.CancellationToken;
        var date = new DateOnly(2026, 12, 16);
        MinuteBar[] bars =
        [
            new(Symbol, date, new TimeOnly(9, 0), 70_000m, 70_300m, 69_900m, 70_100m, 1_500),
            new(Symbol, date, new TimeOnly(9, 1), 70_100m, 70_500m, 70_100m, 70_400m, 800)
        ];
        const decimal previousClose = 69_500m;

        var backtestRule = new ScriptedStrategy(_ => null);
        var data = new InMemoryMinuteBarSource()
            .Add(Symbol, date.AddDays(-1), [new MinuteBar(Symbol, date.AddDays(-1), new TimeOnly(15, 30), previousClose, previousClose, previousClose, previousClose, 1)])
            .Add(Symbol, date, bars);
        await new BacktestEngine(data, new FixedWatchlist([Symbol]), new BacktestSettings { InitialCash = 5_000_000m, From = date })
            .RunAsync(backtestRule, ct);

        var liveRule = new ScriptedStrategy(_ => null);
        using var loop = Create(liveRule, previousClose: new FixedPreviousClose(previousClose));
        loop.Bars.Today[Symbol] = [.. bars];
        await loop.RunUntilAsync(9, 2, 55);

        Assert.Equal(2, liveRule.Snapshots.Count);
        Assert.All(backtestRule.Snapshots, c => Assert.Equal((previousClose, PreviousCloseBasis.LastClose), (c.Session.PreviousClose, c.Session.PreviousCloseBasis)));
        Assert.All(liveRule.Snapshots, c => Assert.Equal((previousClose, PreviousCloseBasis.Unchecked), (c.Session.PreviousClose, c.Session.PreviousCloseBasis)));
    }

    [Fact]
    public async Task OnceTheDayIsOver_OneLineSaysHowLateTheBarsWere()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = AutoAdvanceTimeProvider.FromKst(2026, 12, 16, 15, 12, 0);
        var bars = new FakeBarClient(time) { VisibleAfter = TimeSpan.FromSeconds(1) };
        var log = new CapturingLogger<TradingHostedService>();
        var calendar = new FakeCalendar();
        var riskConfig = new RiskConfig();
        using var orders = new OrderPathKit(time, riskConfig: riskConfig, calendar: calendar);
        var feedOptions = new MagicFormulaFeedOptions { Enabled = false };
        var rule = new ScriptedStrategy(_ => null);
        var service = new TradingHostedService(
            orders.GatedBroker, bars, calendar, new FakeBrokerInfo(), orders.Gate,
            rule, orders.RiskGuard, orders.Journal, orders.Executor, orders.Monitor, orders.Flattener, orders.Ledger,
            new JsonMagicFormulaFeedProvider(Options.Create(feedOptions), new CapturingLogger<JsonMagicFormulaFeedProvider>(), time),
            Options.Create(riskConfig), Options.Create(new WorkerOptions { WatchSymbols = [Symbol] }), Options.Create(feedOptions),
            time, log);

        // The clock moves by itself with every wait of the loop: 15:12 to past the close.
        await service.StartAsync(ct);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (!log.Entries.ToArray().Any(e => e.Message.StartsWith("Bar timing", StringComparison.Ordinal)) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10, ct);
            }
        }
        finally
        {
            await service.StopAsync(ct);
        }

        // The test clock runs on into the next days until the service stops; the first line is this day's.
        var line = log.Entries.First(e => e.Message.StartsWith("Bar timing", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Matches(
            @"^Bar timing 2026-12-16: bars decided=3, typical delay=5\.0s, slowest=5\.0s, bars too late to decide on=0, failed queries=0\.",
            line.Message);

        // From the flatten time (15:15) on the rule is not asked: the bars of 15:11, 15:12 and 15:13 were the last.
        Assert.Equal(new TimeOnly(15, 13), rule.Contexts.Where(c => c.LastBar.Date == new DateOnly(2026, 12, 16)).Max(c => c.LastBar.Time));
        Assert.Contains(calendar.Refreshes, d => d == new DateOnly(2026, 12, 16));
    }

    private sealed class FixedPreviousClose(decimal close) : IPreviousCloseProvider
    {
        public decimal? GetPreviousClose(string symbol, DateOnly marketDate) => close;
    }
}
