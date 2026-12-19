using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Backtest.Synthetic;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;
using Stonk.Core.Strategies;
using static Stonk.Tests.Backtest.BacktestTestKit;
using static Stonk.Tests.Rules.RecipeTestKit;

namespace Stonk.Tests.Rules;

/// <summary>
/// Step 2 of docs/rule-blocks.md: the gap and VWAP entry blocks and the two
/// optional exits. Each block is tested on both sides of its boundary on made-up
/// bars, a gap-fill and VWAP-reversion combination is run through the backtest
/// engine, and no block may look ahead. Every price here is made up.
/// </summary>
public sealed class GapVwapBlockTests
{
    private static readonly RuleSettings Settings1M = new(1_000_000m, new TimeOnly(9, 0), "r2");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, decimal> N(string name, decimal value) => new() { [name] = value };

    private static readonly Dictionary<string, decimal> AnyExit = new() { ["takeProfitPercent"] = 20m, ["stopLossPercent"] = 20m, ["exitByMinute"] = 375 };

    /// <summary>The entry block the catalog makes for this name and these numbers.</summary>
    private static EntryBlock Entry(string block, Dictionary<string, decimal> numbers)
    {
        var rule = (BlockRule)BlockCatalog.Create(new BlockRuleSetting([new EntryBlockSetting(block, numbers)], AnyExit, []), Settings1M);
        return Assert.Single(rule.Entries);
    }

    /// <summary>The optional exit block the catalog makes for this name.</summary>
    private static ExitBlock OptionalExit(string name)
    {
        var setting = new BlockRuleSetting([new EntryBlockSetting(BlockCatalog.GapDown, N("gapPercent", 1m))], AnyExit, [name]);
        var exit = ((BlockRule)BlockCatalog.Create(setting, Settings1M)).Exits[^1];
        Assert.Equal(name, exit.Name);
        return exit;
    }

    /// <summary>
    /// A bar whose (high + low + close) / 3 is exactly <paramref name="typical"/>,
    /// closing at <paramref name="close"/>: with it the day's VWAP stays at
    /// <paramref name="typical"/> while the close is anywhere near it.
    /// </summary>
    private static MinuteBar Around(string time, decimal typical, decimal close, long volume = 10_000)
    {
        var (high, low) = close <= typical ? (3m * typical - 2m * close, close) : (close, 3m * typical - 2m * close);
        return Bar(A, Wednesday, time, close, high, low, close, volume);
    }

    // ---- gap-down, gap-up ----

    public static TheoryData<decimal, decimal, decimal?, bool> GapDownCases => new()
    {
        // open, close of the bar being judged, previous close, true?
        { 9_800m, 9_990m, 10_000m, true },     // opened exactly 2% under, not filled
        { 9_810m, 9_990m, 10_000m, false },    // opened 1.9% under: not a 2% gap
        { 9_800m, 9_999m, 10_000m, true },     // one won short of the previous close: not filled
        { 9_800m, 10_000m, 10_000m, false },   // closed on the previous close: filled
        { 9_800m, 10_100m, 10_000m, false },   // closed above it
        { 9_800m, 9_700m, null, false },       // previous close not known
        { 10_300m, 9_700m, 10_000m, false }    // a gap up is not a gap down
    };

    [Theory]
    [MemberData(nameof(GapDownCases))]
    public void GapDown_IsTrue_FromAGapOfGapPercent_UntilTheCloseReachesThePreviousClose(decimal open, decimal close, decimal? previous, bool expected)
    {
        var block = Entry(BlockCatalog.GapDown, N("gapPercent", 2m));
        var bars = new[]
        {
            Bar(A, Wednesday, "09:00", open, open + 50m, open - 50m, open),
            Bar(A, Wednesday, "09:01", open, Math.Max(open, close), Math.Min(open, close), close)
        };

        Assert.Equal(expected, block.Check(new BlockDay(bars, previous)) is not null);
    }

    public static TheoryData<decimal, decimal, decimal?, bool> GapUpCases => new()
    {
        { 10_200m, 10_010m, 10_000m, true },   // opened exactly 2% above, not filled
        { 10_190m, 10_010m, 10_000m, false },  // 1.9%
        { 10_200m, 10_001m, 10_000m, true },
        { 10_200m, 10_000m, 10_000m, false },  // filled
        { 10_200m, 9_950m, 10_000m, false },
        { 10_200m, 10_300m, null, false },
        { 9_700m, 10_300m, 10_000m, false }
    };

    [Theory]
    [MemberData(nameof(GapUpCases))]
    public void GapUp_IsTrue_FromAGapOfGapPercent_UntilTheCloseReachesThePreviousClose(decimal open, decimal close, decimal? previous, bool expected)
    {
        var block = Entry(BlockCatalog.GapUp, N("gapPercent", 2m));
        var bars = new[]
        {
            Bar(A, Wednesday, "09:00", open, open + 50m, open - 50m, open),
            Bar(A, Wednesday, "09:01", open, Math.Max(open, close), Math.Min(open, close), close)
        };

        Assert.Equal(expected, block.Check(new BlockDay(bars, previous)) is not null);
    }

    [Fact]
    public void TheGap_IsMeasuredFromTheDaysFirstBarsOpen_NotFromTheBarBeingJudged()
    {
        // The day opened 3% under; the bar being judged opened at the previous close
        // and closed under it. Still a gap down, not filled.
        var block = Entry(BlockCatalog.GapDown, N("gapPercent", 3m));
        var bars = new[]
        {
            Flat(A, Wednesday, "09:00", 9_700m),
            Bar(A, Wednesday, "09:01", 10_000m, 10_000m, 9_950m, 9_950m)
        };

        Assert.Equal(
            "opened 9700 under the previous close 10000 and closed 9950, not filled",
            block.Check(new BlockDay(bars, 10_000m)));
        Assert.Null(block.Check(new BlockDay([bars[1]], 10_000m))); // without the 09:00 bar the day opened at 10,000
    }

    // ---- vwap-below, vwap-above ----

    public static TheoryData<decimal, bool> VwapBelowCases => new()
    {
        // close of the last bar (VWAP stays 10,000), true for distancePercent 1?
        { 9_900m, true },    // exactly 1% under
        { 9_901m, false },   // 0.99% under
        { 9_500m, true },
        { 10_000m, false },
        { 10_200m, false }
    };

    [Theory]
    [MemberData(nameof(VwapBelowCases))]
    public void VwapBelow_IsTrue_WhenTheCloseIsDistancePercentUnderTheDaysVwap(decimal close, bool expected)
    {
        var block = Entry(BlockCatalog.VwapBelow, N("distancePercent", 1m));
        var bars = new[] { Flat(A, Wednesday, "09:00", 10_000m), Around("09:01", 10_000m, close) };
        Assert.Equal(10_000m, DayVwap.Of(bars).Value);
        Assert.Equal(expected, block.Check(new BlockDay(bars, null)) is not null);
    }

    public static TheoryData<decimal, bool> VwapAboveCases => new()
    {
        { 10_100m, true },   // exactly 1% above
        { 10_099m, false },
        { 10_500m, true },
        { 10_000m, false },
        { 9_800m, false }
    };

    [Theory]
    [MemberData(nameof(VwapAboveCases))]
    public void VwapAbove_IsTrue_WhenTheCloseIsDistancePercentAboveTheDaysVwap(decimal close, bool expected)
    {
        var block = Entry(BlockCatalog.VwapAbove, N("distancePercent", 1m));
        var bars = new[] { Flat(A, Wednesday, "09:00", 10_000m), Around("09:01", 10_000m, close) };
        Assert.Equal(10_000m, DayVwap.Of(bars).Value);
        Assert.Equal(expected, block.Check(new BlockDay(bars, null)) is not null);
    }

    [Fact]
    public void TheVwap_WeighsEachBarsTypicalPriceByItsVolume_AndIsFalseWithoutVolume()
    {
        // (10,000 x 3,000 + 9,000 x 1,000) / 4,000 = 9,750.
        var bars = new[] { Flat(A, Wednesday, "09:00", 10_000m, 3_000), Flat(A, Wednesday, "09:01", 9_000m, 1_000) };
        Assert.Equal(9_750m, DayVwap.Of(bars).Value);

        // The close 9,000 is 7.7% under 9,750: under it by 5%, not above it at all.
        Assert.NotNull(Entry(BlockCatalog.VwapBelow, N("distancePercent", 5m)).Check(new BlockDay(bars, null)));
        Assert.Null(Entry(BlockCatalog.VwapAbove, N("distancePercent", 0.3m)).Check(new BlockDay(bars, null)));

        var silent = new[] { Flat(A, Wednesday, "09:00", 10_000m, 0), Flat(A, Wednesday, "09:01", 9_000m, 0) };
        Assert.False(DayVwap.Of(silent).IsKnown);
        Assert.Null(Entry(BlockCatalog.VwapBelow, N("distancePercent", 0.3m)).Check(new BlockDay(silent, null)));
        Assert.Null(Entry(BlockCatalog.VwapAbove, N("distancePercent", 0.3m)).Check(new BlockDay(silent, null)));
    }

    // ---- previous-close-target, vwap-target ----

    private static ExitInput Holding(IReadOnlyList<MinuteBar> bars, decimal? previousClose, decimal average)
    {
        var position = Held(A, 10, average);
        var balance = new AccountBalance(1_000_000m, 1_000_000m, 1_000_000m, 0m, 0m, [position], DateTimeOffset.UnixEpoch);
        var context = StrategyContextFactory.Create(
            bars.ToList(), StrategyContextFactory.SummarizeBars(bars, previousClose), balance, MarketTimeZone.Resolve("Asia/Seoul"));
        return new ExitInput(context, bars, average);
    }

    public static TheoryData<decimal, decimal, decimal?, bool> PreviousCloseTargetCases => new()
    {
        // average purchase price, last close, previous close, sell?
        { 9_700m, 9_990m, 10_000m, false },   // bought under it: not yet
        { 9_700m, 10_000m, 10_000m, true },   // reached
        { 9_700m, 10_050m, 10_000m, true },   // passed
        { 10_000m, 10_000m, 10_000m, true },  // bought on it: reached at once
        { 10_300m, 10_010m, 10_000m, false }, // bought above it: not yet down to it
        { 10_300m, 10_000m, 10_000m, true },
        { 10_300m, 9_950m, 10_000m, true },
        { 9_700m, 10_500m, null, false }      // previous close not known: never
    };

    [Theory]
    [MemberData(nameof(PreviousCloseTargetCases))]
    public void PreviousCloseTarget_Sells_WhenTheCloseReachesThePreviousClose_FromTheSideItWasBoughtOn(
        decimal average, decimal close, decimal? previous, bool expected)
    {
        var exit = OptionalExit(BlockCatalog.PreviousCloseTarget);
        var bars = new[] { Flat(A, Wednesday, "09:00", 9_700m), Flat(A, Wednesday, "09:01", close) };
        Assert.Equal(expected, exit.Check(Holding(bars, previous, average)) is not null);
    }

    public static TheoryData<decimal, decimal, bool> VwapTargetCases => new()
    {
        // average purchase price, last close (VWAP stays 10,000), sell?
        { 9_800m, 9_999m, false },
        { 9_800m, 10_000m, true },
        { 9_800m, 10_100m, true },
        { 10_200m, 10_001m, false },
        { 10_200m, 10_000m, true },
        { 10_200m, 9_900m, true }
    };

    [Theory]
    [MemberData(nameof(VwapTargetCases))]
    public void VwapTarget_Sells_WhenTheCloseReachesTheDaysVwap_FromTheSideTheHoldingIsOn(decimal average, decimal close, bool expected)
    {
        var exit = OptionalExit(BlockCatalog.VwapTarget);
        var bars = new[] { Flat(A, Wednesday, "09:00", 10_000m), Around("09:01", 10_000m, close) };
        Assert.Equal(expected, exit.Check(Holding(bars, null, average)) is not null);
    }

    [Fact]
    public void VwapTarget_NeverSells_WithoutVolume()
    {
        var bars = new[] { Flat(A, Wednesday, "09:00", 10_000m, 0), Flat(A, Wednesday, "09:01", 10_500m, 0) };
        Assert.Null(OptionalExit(BlockCatalog.VwapTarget).Check(Holding(bars, null, 9_800m)));
    }

    // ---- the catalog ----

    [Fact]
    public void TheCatalog_KnowsTheNewBlocks_WithTheirRanges_AndRefusesTwoOfOneFamily()
    {
        var exit = new Dictionary<string, decimal> { ["takeProfitPercent"] = 2m, ["stopLossPercent"] = 1m, ["exitByMinute"] = 300 };
        EntryBlockSetting E(string block, string number, decimal value) => new(block, N(number, value));
        string? Check(IReadOnlyList<EntryBlockSetting> entry, IReadOnlyList<string>? optional = null) =>
            BlockCatalog.Check(new BlockRuleSetting(entry, exit, optional ?? []));

        Assert.Null(Check([E(BlockCatalog.GapDown, "gapPercent", 0.5m)]));
        Assert.Null(Check([E(BlockCatalog.GapUp, "gapPercent", 10m)]));
        Assert.Null(Check([E(BlockCatalog.VwapBelow, "distancePercent", 0.3m)]));
        Assert.Null(Check([E(BlockCatalog.VwapAbove, "distancePercent", 5m)]));
        Assert.Null(Check(
            [E(BlockCatalog.GapDown, "gapPercent", 3m), E(BlockCatalog.VwapBelow, "distancePercent", 1m)],
            [BlockCatalog.PreviousCloseTarget, BlockCatalog.VwapTarget]));
        Assert.Null(Check(
            [
                E(BlockCatalog.GapUp, "gapPercent", 1m),
                E(BlockCatalog.VwapAbove, "distancePercent", 1m),
                new EntryBlockSetting(BlockCatalog.OversoldRebound, new Dictionary<string, decimal> { ["dropPercent"] = 1m, ["reboundPercent"] = 0.5m })
            ],
            [BlockCatalog.VwapTarget]));

        Assert.Contains("gapPercent must be between 0.5 and 10", Check([E(BlockCatalog.GapDown, "gapPercent", 0.4m)]));
        Assert.Contains("gapPercent must be between 0.5 and 10", Check([E(BlockCatalog.GapUp, "gapPercent", 10.1m)]));
        Assert.Contains("distancePercent must be between 0.3 and 5", Check([E(BlockCatalog.VwapBelow, "distancePercent", 0.2m)]));
        Assert.Contains("distancePercent must be between 0.3 and 5", Check([E(BlockCatalog.VwapAbove, "distancePercent", 5.1m)]));
        Assert.Contains("has no number(s) distancePercent", Check([E(BlockCatalog.GapDown, "distancePercent", 1m)]));
        Assert.Contains("of one family", Check([E(BlockCatalog.GapDown, "gapPercent", 1m), E(BlockCatalog.GapUp, "gapPercent", 1m)]));
        Assert.Contains("of one family", Check([E(BlockCatalog.VwapBelow, "distancePercent", 1m), E(BlockCatalog.VwapAbove, "distancePercent", 1m)]));
        Assert.Contains("exit block vwap-target is named twice", Check([E(BlockCatalog.GapDown, "gapPercent", 1m)], [BlockCatalog.VwapTarget, BlockCatalog.VwapTarget]));

        // Step 3 added blocks after these (RsiVolumeTimeBlockTests); the step 2 blocks keep their places.
        Assert.Equal(
            ["opening-range-breakout", "oversold-rebound", "gap-down", "gap-up", "vwap-below", "vwap-above"],
            BlockCatalog.Entries.Take(6).Select(e => e.Name));
        Assert.Equal(["previous-close-target", "vwap-target"], BlockCatalog.OptionalExits.Select(e => e.Name));
        Assert.All(BlockCatalog.Entries.Take(6), e => Assert.True(e.StandsAlone));
    }

    // ---- a gap-fill + VWAP-reversion combination through the backtest ----

    private static readonly DateOnly Tuesday = new(2026, 12, 15);

    /// <summary>
    /// Three days of one symbol. Tuesday closes at 10,000. Wednesday opens on that
    /// close (no gap) and dips 1.2% under its VWAP at 09:01. Thursday opens 3% under
    /// Wednesday's 10,000 close, dips 1.2% under its VWAP at 09:01, climbs back to the
    /// VWAP at 09:03 and to the previous close at 09:06, then stays there.
    /// </summary>
    private static InMemoryMinuteBarSource GapFillDays()
    {
        static List<MinuteBar> Day(DateOnly date, params (string Time, decimal Price, long Volume)[] bars)
        {
            var list = bars.Select(b => Flat(A, date, b.Time, b.Price, b.Volume)).ToList();
            for (var t = T(bars[^1].Time).AddMinutes(1); t < new TimeOnly(9, 30); t = t.AddMinutes(1))
            {
                list.Add(Flat(A, date, t.ToString("HH\\:mm", System.Globalization.CultureInfo.InvariantCulture), bars[^1].Price));
            }

            return list;
        }

        var source = new InMemoryMinuteBarSource();
        source.Add(A, Tuesday, Day(Tuesday, ("09:00", 10_000m, 10_000)));
        source.Add(A, Wednesday, Day(Wednesday,
            ("09:00", 10_000m, 10_000), ("09:01", 9_880m, 100), ("09:02", 9_900m, 100), ("09:03", 10_000m, 10_000)));
        source.Add(A, Thursday, Day(Thursday,
            ("09:00", 9_700m, 10_000), ("09:01", 9_580m, 100), ("09:02", 9_600m, 100), ("09:03", 9_700m, 10_000),
            ("09:04", 9_800m, 10_000), ("09:05", 9_900m, 10_000), ("09:06", 10_000m, 10_000)));
        return source;
    }

    private static BlockRuleSetting GapFill(params string[] optionalExits) => new(
        [
            new EntryBlockSetting(BlockCatalog.GapDown, N("gapPercent", 2m)),
            new EntryBlockSetting(BlockCatalog.VwapBelow, N("distancePercent", 1m))
        ],
        new Dictionary<string, decimal> { ["takeProfitPercent"] = 10m, ["stopLossPercent"] = 5m, ["exitByMinute"] = 360 },
        optionalExits);

    public static TheoryData<string, string, string> Targets => new()
    {
        // optional exit, signal bar of the sale, the sale's reason
        { BlockCatalog.PreviousCloseTarget, "09:06", "recipe r2 (blocks): previous close 10000 reached" },
        { BlockCatalog.VwapTarget, "09:03", "recipe r2 (blocks): VWAP 9698.91 reached" }
    };

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task AGapFillAndVwapReversionCombination_BuysOnTheGapDay_AndSellsAtTheTarget(string target, string saleBar, string saleReason)
    {
        var data = GapFillDays();
        var rule = BlockCatalog.Create(GapFill(target), Settings1M);
        var result = await RunAsync(data, rule, Settings(cash: 3_000_000m, flatten: true));

        // One buy, on Thursday's 09:01 bar: the only bar on which the gap is open and the close is 1% under the VWAP.
        // Wednesday's dip is as deep but has no gap; Tuesday has no previous close.
        var buy = Assert.Single(result.Signals, s => s.Side == OrderSide.Buy);
        Assert.Equal((Thursday, A), (buy.Date, buy.Symbol));
        Assert.Equal(
            "recipe r2 (blocks): gap-down(gapPercent=2): opened 9700 under the previous close 10000 and closed 9580, not filled & " +
            "vwap-below(distancePercent=1): closed 9580 under the VWAP 9698.81",
            buy.Reason);
        var bought = Assert.Single(result.Fills, f => f.Side == OrderSide.Buy);
        Assert.Equal((Thursday, T("09:02"), T("09:02")), (bought.Date, bought.SignalTime, bought.Time));
        Assert.Equal(9_610m, bought.Price); // 09:02 open, one tick against

        // One sale, at the target, not at the stop, the take profit or the end of the day.
        var sale = Assert.Single(result.Signals, s => s.Side == OrderSide.Sell);
        Assert.Equal(saleReason, sale.Reason);
        var sold = result.Fills.Where(f => f.Side == OrderSide.Sell).ToList(); // a sale may fill in parts
        Assert.NotEmpty(sold);
        Assert.All(sold, f => Assert.Equal((Thursday, T(saleBar).AddMinutes(1), saleReason), (f.Date, f.SignalTime, f.Reason)));
        Assert.Equal(bought.Quantity, sold.Sum(f => f.Quantity));
        Assert.All(result.Trades, t => Assert.True(t.SellPrice > t.AverageBuyPrice));
        Assert.Empty(result.RejectedOrders);

        // The VWAP block alone would also have bought on Wednesday's dip: the gap is what kept it out.
        var vwapOnly = new BlockRuleSetting([GapFill().Entry[1]], GapFill().ExitNumbers, [target]);
        var alone = await RunAsync(data, BlockCatalog.Create(vwapOnly, Settings1M), Settings(cash: 3_000_000m, flatten: true));
        Assert.Contains(alone.Signals, s => s.Side == OrderSide.Buy && s.Date == Wednesday);
    }

    // ---- no look-ahead ----

    private static InMemoryMinuteBarSource Noise(int seed, int days)
    {
        var source = new InMemoryMinuteBarSource();
        var settings = new SyntheticDataSettings { Seed = seed, Symbols = [A, B, C], From = new DateOnly(2026, 1, 5), Days = days };
        foreach (var (date, symbol, bars) in SyntheticBarGenerator.Generate(settings))
        {
            source.Add(symbol, date, bars, MinuteBarFile.SourceSynthetic);
        }

        return source;
    }

    private static BlockRuleSetting ProbeSetting(string which) => new(
        which switch
        {
            "gap-down" => [new EntryBlockSetting(BlockCatalog.GapDown, N("gapPercent", 0.5m))],
            "gap-up" => [new EntryBlockSetting(BlockCatalog.GapUp, N("gapPercent", 0.5m))],
            "vwap-below" => [new EntryBlockSetting(BlockCatalog.VwapBelow, N("distancePercent", 0.3m))],
            "vwap-above" => [new EntryBlockSetting(BlockCatalog.VwapAbove, N("distancePercent", 0.3m))],
            _ =>
            [
                new EntryBlockSetting(BlockCatalog.GapDown, N("gapPercent", 0.5m)),
                new EntryBlockSetting(BlockCatalog.VwapBelow, N("distancePercent", 0.3m))
            ]
        },
        new Dictionary<string, decimal> { ["takeProfitPercent"] = 5m, ["stopLossPercent"] = 5m, ["exitByMinute"] = 330 },
        which is "gap-down" or "gap-up" or "both" ? [BlockCatalog.PreviousCloseTarget] : [BlockCatalog.VwapTarget]);

    public static TheoryData<string, string> Probes => new()
    {
        { "gap-down", "09:05" }, { "gap-down", "10:30" },
        { "gap-up", "09:05" }, { "gap-up", "10:30" },
        { "vwap-below", "09:20" }, { "vwap-below", "11:40" },
        { "vwap-above", "09:20" }, { "vwap-above", "11:40" },
        { "both", "09:10" }, { "both", "12:00" }
    };

    /// <summary>
    /// Three wave days per symbol whose base price jumps between days, so the days
    /// open with gaps both ways (the synthetic noise has none: each day starts at the
    /// last close).
    /// </summary>
    private static InMemoryMinuteBarSource GappedWaves()
    {
        var source = new InMemoryMinuteBarSource();
        var dates = new[] { Wednesday, Thursday, new DateOnly(2026, 12, 18) };
        for (var d = 0; d < dates.Length; d++)
        {
            source.Add(A, dates[d], WaveDay(A, dates[d], new[] { 10_000m, 9_900m, 10_200m }[d], 10m, phase: 0.3 * d));
            source.Add(B, dates[d], WaveDay(B, dates[d], new[] { 60_000m, 66_000m, 61_000m }[d], 100m, phase: 0.7 + d));
            source.Add(C, dates[d], WaveDay(C, dates[d], new[] { 3_000m, 2_950m, 3_150m }[d], 5m, phase: 2.1 - d));
        }

        return source;
    }

    private static IEnumerable<(InMemoryMinuteBarSource Data, DateOnly Cut)> ProbeData() =>
    [
        (GappedWaves(), Thursday),
        (Noise(11, 3), new DateOnly(2026, 1, 6)),
        (Noise(23, 3), new DateOnly(2026, 1, 6)),
        (GapFillDays(), Thursday)
    ];

    [Theory]
    [MemberData(nameof(Probes))]
    public async Task NoNewBlock_AndNoCombination_LooksAhead(string which, string cut)
    {
        var setting = ProbeSetting(which);
        Assert.Null(BlockCatalog.Check(setting));
        var settings = RuleSettings.FromRisk(new RiskConfig());

        foreach (var (data, cutDate) in ProbeData())
        {
            var probe = await LookAheadProbe.RunAsync(
                data, cutDate, T(cut),
                _ => BlockCatalog.Create(setting, settings),
                new AllDataSymbolsWatchlist(), Settings(cash: 3_000_000m, flatten: true), Ct);

            Assert.True(probe.IsConsistent, string.Join("; ", probe.Differences));
        }
    }

    [Fact]
    public async Task EveryProbeSetting_TradesOnTheProbeData_SoTheProbesAreNotEmpty()
    {
        foreach (var which in new[] { "gap-down", "gap-up", "vwap-below", "vwap-above", "both" })
        {
            var buys = 0;
            var sells = 0;
            foreach (var (data, _) in ProbeData())
            {
                var result = await RunAsync(data, BlockCatalog.Create(ProbeSetting(which), RuleSettings.FromRisk(new RiskConfig())),
                    Settings(cash: 3_000_000m, flatten: true));
                buys += result.Signals.Count(s => s.Side == OrderSide.Buy);
                sells += result.Signals.Count(s => s.Side == OrderSide.Sell && s.Reason.Contains("reached", StringComparison.Ordinal));
            }

            Assert.True(buys > 0 && sells > 0, $"{which}: {buys} buys, {sells} sales at the target ");
        }
    }
}
