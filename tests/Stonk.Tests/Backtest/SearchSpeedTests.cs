using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Backtest.Search;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Trading.Simulation;
using static Stonk.Tests.Backtest.BacktestTestKit;

namespace Stonk.Tests.Backtest;

/// <summary>
/// Step 8 of docs/rule-blocks.md: what the engine and the search do to be faster
/// (bars and timelines made once, the flat balance, the screen before the context,
/// entry signals counted first) must change no result. The random comparisons of whole
/// backtests and searches are in FastBlockRuleTests and RuleSearchTests; these are the
/// edges. Every price here is made up.
/// </summary>
public sealed class SearchSpeedTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset At = new(2026, 12, 16, 1, 0, 0, TimeSpan.Zero);

    private static void AssertSameBits(decimal expected, decimal actual, string what) =>
        Assert.True(decimal.GetBits(expected).SequenceEqual(decimal.GetBits(actual)), $"{what}: {expected} and {actual}");

    private static void AssertSameBalance(SimulatedAccount account)
    {
        Assert.Empty(account.Positions);
        var expected = account.BuildBalance(At);
        var actual = BacktestEngine.BalanceWithoutHoldings(account, At);
        AssertSameBits(expected.TotalCash, actual.TotalCash, "total cash");
        AssertSameBits(expected.OrderableCash, actual.OrderableCash, "orderable cash");
        AssertSameBits(expected.TotalEvaluationAmount, actual.TotalEvaluationAmount, "evaluation");
        AssertSameBits(expected.RealizedPnL!.Value, actual.RealizedPnL!.Value, "realized");
        AssertSameBits(expected.UnrealizedPnL, actual.UnrealizedPnL, "unrealized");
        Assert.Empty(actual.Positions);
        Assert.Equal(expected.Positions.GetType(), actual.Positions.GetType());
        Assert.Equal(expected.RetrievedAt, actual.RetrievedAt);
    }

    [Fact]
    public void TheBalanceWithoutHoldings_IsBuildBalance_ToTheLastDecimalPlace()
    {
        foreach (var proceeds in new[] { SaleProceedsUse.SameDay, SaleProceedsUse.NextTradingDay })
        {
            var account = new SimulatedAccount(10_000_000.00m, new CostSettings(), new FillSettings(), proceeds);
            AssertSameBalance(account); // new

            // A waiting buy reserves cash.
            account.MarkBar(Bar(A, Wednesday, "09:00", 10_000m, 10_050m, 9_990m, 10_010m));
            Assert.Null(account.Submit(new OrderRequest(A, OrderSide.Buy, OrderType.Market, 37), Wednesday, new TimeOnly(9, 1), out _));
            AssertSameBalance(account);

            // Bought, then sold at a loss and at a profit: realized profit, costs, unsettled proceeds.
            Assert.Single(account.FillOn(Wednesday, new TimeOnly(9, 1), new Dictionary<string, MinuteBar> { [A] = Bar(A, Wednesday, "09:01", 10_010m, 10_100m, 10_000m, 10_050m) }));
            Assert.NotEmpty(account.Positions);
            Assert.Null(account.Submit(new OrderRequest(A, OrderSide.Sell, OrderType.Market, 37), Wednesday, new TimeOnly(9, 2), out _));
            Assert.Single(account.FillOn(Wednesday, new TimeOnly(9, 2), new Dictionary<string, MinuteBar> { [A] = Bar(A, Wednesday, "09:02", 10_330m, 10_400m, 10_300m, 10_350m) }));
            AssertSameBalance(account);

            account.StartDay();
            AssertSameBalance(account);
        }
    }

    /// <summary>A rule that never trades and writes down how many bars it saw on each call.</summary>
    private sealed class Counting : ITradingStrategy
    {
        public List<int> Seen { get; } = [];

        public string Name => "counting";

        public Task<TradeSignal?> EvaluateAsync(StrategyContext context, CancellationToken cancellationToken = default)
        {
            Seen.Add(context.Bars.Count);
            return Task.FromResult<TradeSignal?>(null);
        }
    }

    [Fact]
    public async Task TheRegularSessionBars_MadeOnce_StillFollowTheSessionHours_AndStillWriteTheNote()
    {
        // Two bars before the open and one after the close around a short day.
        var bars = new[] { "08:58", "08:59", "09:00", "09:01", "09:02", "15:30", "15:31" }
            .Select(t => Bar(A, Wednesday, t, 10_000m, 10_010m, 9_990m, 10_000m))
            .ToList();
        var data = new InMemoryMinuteBarSource().Add(A, Wednesday, bars);

        async Task<(List<int> Seen, IReadOnlyList<string> Notes)> Run(TimeOnly open)
        {
            var settings = new BacktestSettings
            {
                InitialCash = 1_000_000m,
                FlattenAt = null,
                Risk = new RiskConfig { MarketSession = new MarketSessionConfig { MarketOpenTime = open } }
            };
            var rule = new Counting();
            var result = await new BacktestEngine(data, new AllDataSymbolsWatchlist(), settings).RunAsync(rule, Ct);
            return (rule.Seen, result.Notes);
        }

        // The same hours twice (the second run takes the bars made by the first), then other hours.
        foreach (var (open, kept, outside) in new[] { (new TimeOnly(9, 0), 4, 3), (new TimeOnly(9, 0), 4, 3), (new TimeOnly(8, 59), 5, 2), (new TimeOnly(9, 0), 4, 3) })
        {
            var (seen, notes) = await Run(open);
            Assert.Equal(Enumerable.Range(1, kept), seen);
            Assert.Contains(notes, n => n.Contains($"정규장 시간 밖의 봉 {outside}개", StringComparison.Ordinal));
        }
    }

    /// <summary>A source that hands out a file whose bars are not in time order (files on disk are checked; this is not).</summary>
    private sealed class UnorderedSource(MinuteBarFileContent content) : IMinuteBarSource
    {
        public IReadOnlyList<DateOnly> ListDates() => [content.Date];

        public IReadOnlyList<string> ListSymbols(DateOnly date) => date == content.Date ? [content.Symbol] : [];

        public MinuteBarFileContent? TryRead(DateOnly date, string symbol) =>
            date == content.Date && symbol == content.Symbol ? content : null;
    }

    /// <summary>A screen that lets every bar through, so the earliest entry is the first bar the engine shows.</summary>
    private sealed class Open(TimeOnly? latest) : IFlatScreen
    {
        public string EntryKey => "open";

        public TimeOnly? LatestEntryClose => latest;

        public bool MayEnter(IReadOnlyList<MinuteBar> bars, decimal? previousClose) => true;
    }

    [Fact]
    public void TheEntryCount_GivesTheFirstBarTheEngineShows_AndDoesNotGuessOnBarsOutOfOrder()
    {
        var settings = new BacktestSettings { InitialCash = 1_000_000m };
        var ordered = new[] { "08:59", "09:00", "09:01" }.Select(t => Bar(A, Wednesday, t, 100m, 101m, 99m, 100m)).ToList();
        var data = new InMemoryMinuteBarSource().Add(A, Wednesday, ordered);
        Assert.Equal(new TimeOnly(9, 1), EntrySignals.EarliestEntryClose(new Open(null), data, new AllDataSymbolsWatchlist(), settings, Ct));

        // Nothing before the flatten time: no entry.
        var late = new InMemoryMinuteBarSource().Add(A, Wednesday, [Bar(A, Wednesday, "15:14", 100m, 101m, 99m, 100m), Bar(A, Wednesday, "15:20", 100m, 101m, 99m, 100m)]);
        Assert.Null(EntrySignals.EarliestEntryClose(new Open(null), late, new AllDataSymbolsWatchlist(), settings, Ct)); // flatten at 15:15
        var overnight = settings with { FlattenAt = null };
        Assert.Equal(new TimeOnly(15, 15), EntrySignals.EarliestEntryClose(new Open(null), late, new AllDataSymbolsWatchlist(), overnight, Ct));

        Assert.True(EntrySignals.MaySignal(new TimeOnly(9, 1), null));
        Assert.True(EntrySignals.MaySignal(new TimeOnly(9, 1), new TimeOnly(9, 2)));
        Assert.False(EntrySignals.MaySignal(new TimeOnly(9, 1), new TimeOnly(9, 1)));
        Assert.False(EntrySignals.MaySignal(null, null));

        var content = new MinuteBarFileContent(A, Wednesday, "test", [ordered[0], ordered[2], ordered[1]], HadIncompleteLastLine: false);
        Assert.Equal(TimeOnly.MinValue, EntrySignals.EarliestEntryClose(new Open(null), new UnorderedSource(content), new AllDataSymbolsWatchlist(), settings, Ct));
        Assert.True(EntrySignals.MaySignal(TimeOnly.MinValue, new TimeOnly(9, 1)));
    }
}
