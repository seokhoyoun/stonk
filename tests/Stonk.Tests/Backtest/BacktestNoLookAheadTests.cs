using Stonk.Backtest;
using Stonk.Backtest.Baselines;
using Stonk.Backtest.Data;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using static Stonk.Tests.Backtest.BacktestTestKit;

namespace Stonk.Tests.Backtest;

/// <summary>The backtest must not let a rule profit from anything it could not have known.</summary>
public sealed class BacktestNoLookAheadTests
{
    private static InMemoryMinuteBarSource RisingDay() => new InMemoryMinuteBarSource().Add(A, Wednesday,
    [
        Bar(A, Wednesday, "09:00", 10_000, 10_000, 10_000, 10_000),
        Bar(A, Wednesday, "09:01", 10_500, 10_600, 10_500, 10_600), // gaps up 5% at the open
        Bar(A, Wednesday, "09:02", 10_600, 10_700, 10_600, 10_700),
        Bar(A, Wednesday, "09:04", 10_700, 10_800, 10_700, 10_800), // 09:03 is missing
        Bar(A, Wednesday, "09:05", 10_800, 10_900, 10_800, 10_900)
    ]);

    [Fact]
    public async Task TheRuleSeesOnlyBarsThatHaveClosed()
    {
        var strategy = new ScriptedStrategy(_ => null);

        await RunAsync(RisingDay(), strategy, Settings());

        Assert.Equal(5, strategy.Snapshots.Count);
        var zone = MarketTimeZone.Seoul;
        for (var i = 0; i < strategy.Snapshots.Count; i++)
        {
            var (asOf, _, bars, session) = strategy.Snapshots[i];

            // One more bar each time, and the newest one closes exactly at AsOf.
            Assert.Equal(i + 1, bars.Length);
            var lastClose = MarketTimeZone.ToInstant(zone, bars[^1].Date, bars[^1].Time).AddMinutes(1);
            Assert.Equal(lastClose, asOf);
            Assert.All(bars, b => Assert.True(MarketTimeZone.ToInstant(zone, b.Date, b.Time).AddMinutes(1) <= asOf));

            // The day's summary covers the same bars and nothing later.
            Assert.Equal(bars.Max(b => b.High), session.High);
            Assert.Equal(bars.Min(b => b.Low), session.Low);
            Assert.Equal(bars.Sum(b => b.Volume), session.Volume);
            Assert.Equal(10_000m, session.Open);
        }

        // After the 09:00 bar the rule knows nothing of the gap to 10,500.
        Assert.Equal(10_000m, strategy.Snapshots[0].Session.High);
    }

    [Fact]
    public async Task AnOrderNeverFillsOnTheBarItWasDecidedOn_ItFillsOnTheNextBarAtAWorsePrice()
    {
        // A rule that "knows" 09:00 closes at 10,000 right before a 5% gap, and buys on that close.
        // Filling at the signal bar's close would book 50 x (10,600 - 10,000) = +30,000 by 09:01.
        var strategy = ScriptedStrategy.At(new()
        {
            ["09:00"] = c => Buy(c, 50),
            ["09:01"] = c => Sell(c, 50)
        });

        var result = await RunAsync(RisingDay(), strategy, Settings());

        // The buy fills on the 09:01 bar at its open plus a tick: the gap is paid, not earned.
        var buy = result.Fills[0];
        Assert.Equal(T("09:01"), buy.SignalTime);
        Assert.Equal(T("09:01"), buy.Time);
        Assert.NotEqual(10_000m, buy.Price);
        Assert.Equal(10_510m, buy.Price);

        // The sell decided on the 09:01 close (10,600) fills on 09:02 at 10,600 - 10 = 10,590.
        var sell = result.Fills[1];
        Assert.Equal(T("09:02"), sell.Time);
        Assert.Equal(10_590m, sell.Price);

        // 50 x (10,590 - 10,510) = 4,000 gross, not 30,000.
        Assert.Equal(4_000m, Assert.Single(result.Trades).GrossPnL);
    }

    [Fact]
    public async Task AnOrderWaitsForTheSymbolsNextBar_WhenAMinuteIsMissing()
    {
        var strategy = ScriptedStrategy.At(new() { ["09:02"] = c => Buy(c, 10) });

        var result = await RunAsync(RisingDay(), strategy, Settings());

        // Decided on the 09:02 close; 09:03 has no bar; filled at the 09:04 open plus a tick.
        var fill = Assert.Single(result.Fills);
        Assert.Equal(T("09:03"), fill.SignalTime);
        Assert.Equal(T("09:04"), fill.Time);
        Assert.Equal(10_710m, fill.Price);
    }

    [Fact]
    public async Task AnOrderDecidedOnTheLastBarOfTheDay_DoesNotFillAtAll()
    {
        var strategy = ScriptedStrategy.At(new() { ["09:05"] = c => Buy(c, 10) });

        var result = await RunAsync(RisingDay(), strategy, Settings());

        Assert.Empty(result.Fills);
        var expired = Assert.Single(result.RejectedOrders);
        Assert.Equal(RejectionStage.Expired, expired.Stage);
        Assert.Contains("No later bar", expired.Reason, StringComparison.Ordinal);
        Assert.Equal(1_000_000m, result.Days[0].EndEquity);
    }

    [Fact]
    public async Task ARuleThatReachesPastTheEndOfItsBars_GetsAnErrorNotTheFuture()
    {
        var strategy = new ScriptedStrategy(c =>
        {
            // The bars are a read-only view that ends at the bar that just closed.
            Assert.Throws<ArgumentOutOfRangeException>(() => c.Bars[c.Bars.Count]);
            Assert.Throws<ArgumentOutOfRangeException>(() => c.Bars[-1]);
            Assert.False(c.Bars is MinuteBar[]);
            Assert.False(c.Bars is IList<MinuteBar>);
            return null;
        });

        await RunAsync(RisingDay(), strategy, Settings());

        // A context the rule kept does not grow as the day goes on.
        Assert.Equal(5, strategy.Contexts.Count);
        Assert.Equal([1, 2, 3, 4, 5], strategy.Contexts.Select(c => c.Bars.Count));
        Assert.Equal(T("09:00"), strategy.Contexts[0].LastBar.Time);
        Assert.Equal([T("09:00"), T("09:01")], strategy.Contexts[1].Bars.Select(b => b.Time));
    }

    [Fact]
    public async Task ChangingLaterBars_DoesNotChangeEarlierSignalsOrFills()
    {
        var data = RisingDay();
        var cut = T("09:04");
        var changed = data.Transform(b => b.Time >= cut ? b with { Open = 9_000, High = 9_000, Low = 8_000, Close = 8_000 } : b);
        ScriptedStrategy Rule() => ScriptedStrategy.At(new()
        {
            ["09:00"] = c => Buy(c, 20),
            ["09:01"] = c => Sell(c, 10),
            ["09:04"] = c => c.Position is null ? null : Sell(c, c.Position.Quantity)
        });

        var original = await RunAsync(data, Rule(), Settings());
        var altered = await RunAsync(changed, Rule(), Settings());

        Assert.Equal(
            original.Fills.Where(f => f.Time < cut),
            altered.Fills.Where(f => f.Time < cut));
        Assert.Equal(
            original.Signals.Where(s => s.Time <= cut),
            altered.Signals.Where(s => s.Time <= cut));
        Assert.NotEqual(original.Days[0].EndEquity, altered.Days[0].EndEquity);
    }

    [Fact]
    public async Task LookAheadProbe_PassesARuleThatOnlyUsesWhatItIsGiven()
    {
        var result = await LookAheadProbe.RunAsync(
            RisingDay(),
            Wednesday,
            T("09:02"),
            _ => new FrameworkCheckOpenToCloseStrategy(500_000m, T("09:04")),
            new AllDataSymbolsWatchlist(),
            Settings(),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsConsistent);
        Assert.Empty(result.Differences);
    }

    [Fact]
    public async Task LookAheadProbe_ShowsUpARuleThatReadsTheDataBehindTheEnginesBack()
    {
        var result = await LookAheadProbe.RunAsync(
            RisingDay(),
            Wednesday,
            T("09:02"),
            data => new PeeksAtTheNextBarStrategy(data),
            new AllDataSymbolsWatchlist(),
            Settings(),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsConsistent);
        Assert.NotEmpty(result.Differences);
    }

    /// <summary>
    /// A deliberately dishonest rule: it was handed the whole data set and looks up
    /// the bar after the one that just closed. It buys whenever that bar will close higher.
    /// </summary>
    private sealed class PeeksAtTheNextBarStrategy(IMinuteBarSource everything) : ITradingStrategy
    {
        public string Name => "test-only-cheater";

        public Task<TradeSignal?> EvaluateAsync(StrategyContext context, CancellationToken cancellationToken = default)
        {
            var day = everything.TryRead(context.LastBar.Date, context.Symbol)!.Bars;
            var next = day.FirstOrDefault(b => b.Time > context.LastBar.Time);
            var willRise = next is not null && next.Close > next.Open;
            return Task.FromResult(willRise ? BacktestTestKit.Buy(context, 1) : null);
        }
    }
}
