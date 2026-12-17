using Microsoft.Extensions.Options;
using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Broker.Kis;
using Stonk.Core.Feeds;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Risk;
using Stonk.Tests.Backtest;
using Stonk.Tests.TestDoubles;
using Stonk.Worker;
using Stonk.Worker.Services;
using Stonk.Worker.Strategies;

namespace Stonk.Tests;

/// <summary>
/// The live loop after the strategy input was widened: the rule runs once per
/// completed minute bar, the placeholder still never trades, and a signal still
/// goes through RiskGuard and the broker exactly as before.
/// </summary>
public sealed class TradingHostedServiceStrategyTests
{
    private const string Symbol = "005930";

    private static (TradingHostedService Service, FakeBroker Broker, FakeTimeProvider Time, RecordingJournal Journal) Create(
        ITradingStrategy strategy,
        RiskConfig? riskConfig = null,
        IMinuteBarSink? barSink = null,
        params string[] symbols)
    {
        var time = FakeTimeProvider.FromKst(2026, 12, 16, 9, 0, 5);
        var broker = new FakeBroker(time);
        var journal = new RecordingJournal();
        riskConfig ??= new RiskConfig();
        var feedOptions = new MagicFormulaFeedOptions { Enabled = false };
        var service = new TradingHostedService(
            brokerClient: broker,
            strategy: strategy,
            riskGuard: new RiskGuard(riskConfig, time),
            tradeJournal: journal,
            feedProvider: new JsonMagicFormulaFeedProvider(
                Options.Create(feedOptions), new CapturingLogger<JsonMagicFormulaFeedProvider>(), time),
            kisOptions: Options.Create(new KisOptions { AppKey = "test-key", AppSecret = "test-secret", AccountNo = "00000000" }),
            riskConfig: Options.Create(riskConfig),
            workerOptions: Options.Create(new WorkerOptions { WatchSymbols = symbols.Length == 0 ? [Symbol] : [.. symbols] }),
            feedOptions: Options.Create(feedOptions),
            timeProvider: time,
            logger: new CapturingLogger<TradingHostedService>(),
            barSink: barSink);
        return (service, broker, time, journal);
    }

    [Fact]
    public async Task TheRuleIsCalledOncePerCompletedMinuteBar_NotOnEveryPoll()
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new ScriptedStrategy(_ => null);
        var (service, broker, time, _) = Create(strategy);

        // Polls every 5 seconds from 09:00:05 to 09:02:00 (24 polls).
        for (var i = 0; i < 24; i++)
        {
            broker.Price = 70_000m + i * 100m;
            await service.RunMarketCycleAsync(ct);
            time.Advance(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(24, broker.PriceCalls);
        Assert.Equal(2, strategy.Contexts.Count); // bars 09:00 and 09:01

        var first = strategy.Contexts[0];
        Assert.Equal(Symbol, first.Symbol);
        Assert.Equal(new TimeOnly(9, 0), Assert.Single(first.Bars).Time);
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 9, 1, 0, TimeSpan.FromHours(9)), first.AsOf);

        // 09:00 was sampled at :05 ... :55 -> prices 70,000 ... 71,000.
        Assert.Equal(70_000m, first.LastBar.Open);
        Assert.Equal(71_000m, first.LastBar.Close);
        Assert.Equal(71_000m, first.LastPrice);

        var second = strategy.Contexts[1];
        Assert.Equal(2, second.Bars.Count);
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 9, 2, 0, TimeSpan.FromHours(9)), second.AsOf);
    }

    [Fact]
    public async Task ThePlaceholderStrategy_StillNeverSignals_SoNoOrderIsPlaced()
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new NoOpIntradayStrategy(new CapturingLogger<NoOpIntradayStrategy>());
        var (service, broker, time, journal) = Create(strategy);

        // A whole hour of polls with a moving price.
        for (var i = 0; i < 720; i++)
        {
            broker.Price = 70_000m + (i % 37) * 100m;
            await service.RunMarketCycleAsync(ct);
            time.Advance(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(720, broker.PriceCalls);
        Assert.Empty(broker.Orders);
        Assert.Empty(journal.Signals);
        Assert.Empty(journal.Orders);
    }

    [Fact]
    public async Task ASignal_GoesThroughRiskGuardAndTheBroker_OnceForTheBarItWasDecidedOn()
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new ScriptedStrategy(c => c.Bars.Count == 1
            ? new TradeSignal(c.Symbol, OrderSide.Buy, OrderType.Limit, 3, 70_500m, "test", c.AsOf)
            : null);
        var (service, broker, time, journal) = Create(strategy);

        for (var i = 0; i < 30; i++)
        {
            await service.RunMarketCycleAsync(ct);
            time.Advance(TimeSpan.FromSeconds(5));
        }

        var order = Assert.Single(broker.Orders);
        Assert.Equal(new OrderRequest(Symbol, OrderSide.Buy, OrderType.Limit, 3, 70_500m, null, "test"), order);
        Assert.Single(journal.Signals);
        var journaled = Assert.Single(journal.Orders);
        Assert.True(journaled.Result.Success);
        Assert.True(journaled.RiskCheck!.IsAllowed);
    }

    [Fact]
    public async Task ASignalRiskGuardRefuses_IsJournaledAndNotSentToTheBroker()
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new ScriptedStrategy(c => c.Bars.Count == 1
            ? new TradeSignal(c.Symbol, OrderSide.Buy, OrderType.Market, 100, null, "too large", c.AsOf)
            : null);
        var (service, broker, time, journal) = Create(strategy);

        for (var i = 0; i < 13; i++)
        {
            await service.RunMarketCycleAsync(ct);
            time.Advance(TimeSpan.FromSeconds(5));
        }

        // 100 x 70,000 = 7,000,000 is over the 1,000,000 cap.
        Assert.Empty(broker.Orders);
        var journaled = Assert.Single(journal.Orders);
        Assert.False(journaled.Result.Success);
        Assert.False(journaled.RiskCheck!.IsAllowed);
        Assert.Contains("exceeds cap", journaled.RiskCheck.RejectionReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutCredentials_TheLoopStillMakesNoBrokerCalls()
    {
        var time = FakeTimeProvider.FromKst(2026, 12, 16, 9, 0, 5);
        var broker = new FakeBroker(time);
        var riskConfig = new RiskConfig();
        var feedOptions = new MagicFormulaFeedOptions { Enabled = false };
        var strategy = new ScriptedStrategy(_ => null);
        var service = new TradingHostedService(
            broker, strategy, new RiskGuard(riskConfig, time), new RecordingJournal(),
            new JsonMagicFormulaFeedProvider(Options.Create(feedOptions), new CapturingLogger<JsonMagicFormulaFeedProvider>(), time),
            Options.Create(new KisOptions()), Options.Create(riskConfig),
            Options.Create(new WorkerOptions { WatchSymbols = [Symbol] }), Options.Create(feedOptions),
            time, new CapturingLogger<TradingHostedService>());

        await service.RunMarketCycleAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, broker.PriceCalls);
        Assert.Equal(0, broker.BalanceCalls);
        Assert.Empty(strategy.Contexts);
    }

    [Fact]
    public async Task EveryCompletedBar_IsOfferedToTheRecorder_AndTheStrategyStillRuns()
    {
        var ct = TestContext.Current.CancellationToken;
        var sink = new ListSink();
        var strategy = new ScriptedStrategy(_ => null);
        var (service, broker, time, _) = Create(strategy, barSink: sink);

        // Polls from 09:00:05 to 09:03:00: the last one shows the 09:02 bar to be complete.
        for (var i = 0; i < 36; i++)
        {
            broker.AccumulatedVolume += 10;
            await service.RunMarketCycleAsync(ct);
            time.Advance(TimeSpan.FromSeconds(5));
        }

        Assert.Equal([new TimeOnly(9, 0), new TimeOnly(9, 1), new TimeOnly(9, 2)], sink.Bars.Select(b => b.Time));
        Assert.All(sink.Bars, b => Assert.True(b.Volume > 0));
        Assert.All(sink.Bars, b => Assert.Equal(Symbol, b.Symbol));
        Assert.Equal(sink.Bars, strategy.Contexts.Select(c => c.LastBar));
        Assert.Empty(broker.Orders);
    }

    [Fact]
    public async Task WithNoRecorder_TheLoopRunsAsBefore()
    {
        var ct = TestContext.Current.CancellationToken;
        var strategy = new ScriptedStrategy(_ => null);
        var (service, _, time, _) = Create(strategy); // barSink: null, as in older tests

        for (var i = 0; i < 13; i++)
        {
            await service.RunMarketCycleAsync(ct);
            time.Advance(TimeSpan.FromSeconds(5));
        }

        Assert.Single(strategy.Contexts);
    }

    private sealed class ListSink : IMinuteBarSink
    {
        public List<MinuteBar> Bars { get; } = [];

        public void Offer(MinuteBar bar) => Bars.Add(bar);
    }

    /// <summary>
    /// The point of sharing the rule code: fed the same bars, the live loop and the
    /// backtest hand a rule the same symbol, time, bars and day summary.
    /// </summary>
    [Fact]
    public async Task TheLiveLoopAndTheBacktest_GiveARuleTheSameInput_ForTheSameBars()
    {
        var ct = TestContext.Current.CancellationToken;
        var date = new DateOnly(2026, 12, 16);
        MinuteBar[] bars =
        [
            new(Symbol, date, new TimeOnly(9, 0), 70_000m, 70_300m, 69_900m, 70_100m, 1_500),
            new(Symbol, date, new TimeOnly(9, 1), 70_100m, 70_500m, 70_100m, 70_400m, 800),
            new(Symbol, date, new TimeOnly(9, 2), 70_400m, 70_400m, 69_800m, 69_900m, 2_200),
            // 09:03 has no bar
            new(Symbol, date, new TimeOnly(9, 4), 69_900m, 70_000m, 69_700m, 70_000m, 400)
        ];
        const decimal previousClose = 69_500m;

        // Backtest: the bars as data, with the day before to supply the previous close.
        var backtestRule = new ScriptedStrategy(_ => null);
        var data = new InMemoryMinuteBarSource()
            .Add(Symbol, date.AddDays(-1), [new MinuteBar(Symbol, date.AddDays(-1), new TimeOnly(15, 30), previousClose, previousClose, previousClose, previousClose, 1)])
            .Add(Symbol, date, bars);
        await new BacktestEngine(data, new FixedWatchlist([Symbol]), new BacktestSettings { InitialCash = 5_000_000m, From = date })
            .RunAsync(backtestRule, ct);

        // Live: the same bars as polled quotes. Each bar is sampled at its open, high, low and close.
        var liveRule = new ScriptedStrategy(_ => null);
        var (service, broker, time, _) = Create(liveRule);
        broker.OpenPrice = bars[0].Open;
        broker.PreviousClose = previousClose;
        var dayHigh = bars[0].Open;
        var dayLow = bars[0].Open;
        long runningVolume = 0;
        foreach (var bar in bars)
        {
            var samples = new[] { bar.Open, bar.High, bar.Low, bar.Close };
            for (var i = 0; i < samples.Length; i++)
            {
                dayHigh = Math.Max(dayHigh, samples[i]);
                dayLow = Math.Min(dayLow, samples[i]);
                if (i == samples.Length - 1)
                {
                    runningVolume += bar.Volume; // the minute's trades are all in by its last sample
                }

                time.SetKst(2026, 12, 16, bar.Time.Hour, bar.Time.Minute, 5 + i * 15);
                broker.Price = samples[i];
                broker.DayHigh = dayHigh;
                broker.DayLow = dayLow;
                broker.AccumulatedVolume = runningVolume;
                await service.RunMarketCycleAsync(ct);
            }
        }

        // One more poll in the next minute completes the last bar.
        time.SetKst(2026, 12, 16, 9, 5, 5);
        await service.RunMarketCycleAsync(ct);

        Assert.Equal(4, backtestRule.Snapshots.Count);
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

        Assert.Equal(new SessionSummary(70_000m, 70_500m, 69_700m, 4_900, previousClose), liveRule.Snapshots[^1].Session);
    }

    private sealed class FakeBroker(FakeTimeProvider time) : IBrokerClient
    {
        public decimal Price { get; set; } = 70_000m;

        public decimal OpenPrice { get; set; } = 70_000m;

        public decimal DayHigh { get; set; }

        public decimal DayLow { get; set; }

        public decimal PreviousClose { get; set; } = 69_500m;

        public long AccumulatedVolume { get; set; }

        public int PriceCalls { get; private set; }

        public int BalanceCalls { get; private set; }

        public List<OrderRequest> Orders { get; } = [];

        public Task<StockQuote> GetCurrentPriceAsync(string symbol, CancellationToken cancellationToken = default)
        {
            PriceCalls++;
            return Task.FromResult(new StockQuote(
                symbol, Price, OpenPrice, DayHigh, DayLow, PreviousClose, 0m, AccumulatedVolume, time.GetUtcNow()));
        }

        public Task<AccountBalance> GetAccountBalanceAsync(CancellationToken cancellationToken = default)
        {
            BalanceCalls++;
            return Task.FromResult(new AccountBalance(5_000_000m, 5_000_000m, 5_000_000m, 0m, 0m, [], time.GetUtcNow()));
        }

        public Task<OrderResult> PlaceOrderAsync(OrderRequest request, CancellationToken cancellationToken = default)
        {
            Orders.Add(request);
            return Task.FromResult(new OrderResult(
                true, "TEST-1", request.Symbol, request.Side, request.Type, request.Quantity, request.Price,
                IsDryRun: true, time.GetUtcNow()));
        }
    }

    private sealed class RecordingJournal : ITradeJournal
    {
        public List<TradeSignal> Signals { get; } = [];

        public List<(OrderRequest Request, OrderResult Result, RiskCheckResult? RiskCheck)> Orders { get; } = [];

        public Task RecordSignalAsync(TradeSignal signal, CancellationToken cancellationToken = default)
        {
            Signals.Add(signal);
            return Task.CompletedTask;
        }

        public Task RecordOrderAsync(
            OrderRequest request,
            OrderResult result,
            RiskCheckResult? riskCheck = null,
            CancellationToken cancellationToken = default)
        {
            Orders.Add((request, result, riskCheck));
            return Task.CompletedTask;
        }
    }
}
