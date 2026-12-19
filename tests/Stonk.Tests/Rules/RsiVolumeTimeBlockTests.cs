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
/// Step 3 of docs/rule-blocks.md: the RSI, volume surge and time window entry
/// blocks. Each block is tested on both sides of its boundary on made-up bars, no
/// block may look ahead, and every combination of block types either passes the
/// catalog's check (and then runs) or is refused for a stated reason. Every price
/// here is made up.
/// </summary>
public sealed class RsiVolumeTimeBlockTests
{
    private static readonly RuleSettings Settings1M = new(1_000_000m, new TimeOnly(9, 0), "r3");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, decimal> AnyExit = new() { ["takeProfitPercent"] = 20m, ["stopLossPercent"] = 20m, ["exitByMinute"] = 375 };

    private static Dictionary<string, decimal> N(params (string Name, decimal Value)[] numbers) =>
        numbers.ToDictionary(n => n.Name, n => n.Value);

    /// <summary>The entry block the catalog makes for this name and these numbers (a time window with a block that stands alone).</summary>
    private static EntryBlock Entry(string block, Dictionary<string, decimal> numbers)
    {
        var entry = new List<EntryBlockSetting> { new(block, numbers) };
        if (block == BlockCatalog.TimeWindow)
        {
            entry.Add(new EntryBlockSetting(BlockCatalog.GapDown, N(("gapPercent", 1m))));
        }

        var rule = (BlockRule)BlockCatalog.Create(new BlockRuleSetting(entry, AnyExit, []), Settings1M);
        return rule.Entries[0];
    }

    private static string Time(int minute) => Hhmm(new TimeOnly(9, 0).AddMinutes(minute));

    // ---- rsi-rebound ----

    /// <summary>
    /// Seven bars: 10,000, then changes −200, −200, +200, −200, −200 (the RSI(5) of
    /// the sixth bar is 100 × 40 / (40 + 160) = 20 exactly), then <paramref name="lastChange"/>.
    /// </summary>
    private static List<MinuteBar> RsiDay(decimal lastChange)
    {
        var closes = new List<decimal> { 10_000m };
        foreach (var change in new[] { -200m, -200m, 200m, -200m, -200m, lastChange })
        {
            closes.Add(closes[^1] + change);
        }

        return closes.Select((c, i) => Flat(A, Wednesday, Time(i), c)).ToList();
    }

    public static TheoryData<decimal, decimal, bool> RsiCases => new()
    {
        // last change, level, true for period 5?
        // After +200 the averages are gain (40 x 4 + 200) / 5 = 72 and loss 160 x 4 / 5 = 128: RSI 36 exactly.
        { 200m, 36m, true },
        { 190m, 36m, false },   // gain 70: RSI 35.35
        { 200m, 20.1m, true },  // from 20 (under 20.1) to 36
        { 200m, 20m, false },   // the bar before was at 20, not under it: no cross
        { 1_000m, 45m, true },  // gain 232: RSI 64.4
        { -100m, 15m, false },  // the RSI was never under 15
        { -100m, 36m, false }   // under 36 and still under it
    };

    [Theory]
    [MemberData(nameof(RsiCases))]
    public void RsiRebound_IsTrue_OnlyOnTheBarWhereTheRsiRisesFromUnderTheLevelToAtOrAboveIt(decimal lastChange, decimal level, bool expected)
    {
        var block = Entry(BlockCatalog.RsiRebound, N(("period", 5), ("level", level)));
        var bars = RsiDay(lastChange);
        Assert.Equal(20m, DayRsi.Of(bars[..6], 5).Single().Value);
        Assert.Equal(expected, block.Check(new BlockDay(bars, null)) is not null);
    }

    [Fact]
    public void RsiRebound_IsFalse_BeforePeriodPlusTwoBars_AndWithoutAnyMove()
    {
        var bars = RsiDay(200m);
        Assert.Equal(
            "RSI(5) rose from 20 to 36, through 36",
            Entry(BlockCatalog.RsiRebound, N(("period", 5), ("level", 36m))).Check(new BlockDay(bars, null)));

        // With period 6 the seven bars have one RSI only (no bar before to rise from).
        Assert.Single(DayRsi.Of(bars, 6));
        Assert.Null(Entry(BlockCatalog.RsiRebound, N(("period", 6), ("level", 15m))).Check(new BlockDay(bars, null)));
        Assert.Empty(DayRsi.Of(bars[..5], 5));

        // A day that did not move has no RSI; one that moves only afterwards has nothing to rise from.
        var flat = Enumerable.Range(0, 10).Select(i => Flat(A, Wednesday, Time(i), 10_000m)).ToList();
        Assert.All(DayRsi.Of(flat, 5), r => Assert.False(r.IsKnown));
        Assert.Null(Entry(BlockCatalog.RsiRebound, N(("period", 5), ("level", 15m))).Check(new BlockDay(flat, null)));
        var lateRise = flat[..6].Append(Flat(A, Wednesday, Time(6), 10_100m)).ToList();
        Assert.Null(Entry(BlockCatalog.RsiRebound, N(("period", 5), ("level", 15m))).Check(new BlockDay(lateRise, null)));
    }

    // ---- volume-surge ----

    /// <summary>
    /// A 09:00 bar of 1,000,000 shares, five bars of 1,000 shares, then the bar
    /// being judged: open 10,000, the given close and volume.
    /// </summary>
    private static List<MinuteBar> VolumeDay(decimal close, long volume)
    {
        var bars = new List<MinuteBar> { Flat(A, Wednesday, "09:00", 10_000m, 1_000_000) };
        bars.AddRange(Enumerable.Range(1, 5).Select(i => Flat(A, Wednesday, Time(i), 10_000m, 1_000)));
        bars.Add(Bar(A, Wednesday, "09:06", 10_000m, Math.Max(10_000m, close), Math.Min(10_000m, close), close, volume));
        return bars;
    }

    public static TheoryData<decimal, long, bool> VolumeCases => new()
    {
        // close of the bar being judged (open 10,000), its volume, true for 3x the 5-bar average 1,000?
        { 10_010m, 3_000, true },
        { 10_010m, 2_999, false },
        { 10_010m, 60_000, true },
        { 10_000m, 3_000, false },  // did not rise
        { 9_990m, 60_000, false }   // fell
    };

    [Theory]
    [MemberData(nameof(VolumeCases))]
    public void VolumeSurge_IsTrue_WhenARisingBarTradesSurgeMultipleTimesTheLookbackAverage(decimal close, long volume, bool expected)
    {
        var block = Entry(BlockCatalog.VolumeSurge, N(("surgeMultiple", 3m), ("lookbackMinutes", 5)));
        Assert.Equal(expected, block.Check(new BlockDay(VolumeDay(close, volume), null)) is not null);
    }

    [Fact]
    public void VolumeSurge_AveragesOnlyTheLookbackBarsRightBefore_AndIsFalseWithoutThemOrWithoutVolume()
    {
        var bars = VolumeDay(10_010m, 3_000);
        Assert.Equal(
            "volume 3000 is 3x the 5-bar average 1000 on a rising bar",
            Entry(BlockCatalog.VolumeSurge, N(("surgeMultiple", 3m), ("lookbackMinutes", 5))).Check(new BlockDay(bars, null)));

        // Six bars back the 09:00 bar of a million shares is in the average.
        Assert.Null(Entry(BlockCatalog.VolumeSurge, N(("surgeMultiple", 2m), ("lookbackMinutes", 6))).Check(new BlockDay(bars, null)));

        // Only four bars before it: not enough for a 5-bar average.
        Assert.Null(Entry(BlockCatalog.VolumeSurge, N(("surgeMultiple", 2m), ("lookbackMinutes", 5))).Check(new BlockDay(bars[2..], null)));

        // The bars before traded nothing: no average to compare with.
        var silent = bars.Select((b, i) => i is >= 1 and <= 5 ? b with { Volume = 0 } : b).ToList();
        Assert.Null(Entry(BlockCatalog.VolumeSurge, N(("surgeMultiple", 2m), ("lookbackMinutes", 5))).Check(new BlockDay(silent, null)));
    }

    // ---- time-window ----

    public static TheoryData<string, bool> WindowCases => new()
    {
        // start of the bar being judged, true for startMinute 30, lengthMinutes 15?
        { "09:29", false },
        { "09:30", true },
        { "09:44", true },
        { "09:45", false },
        { "14:00", false }
    };

    [Theory]
    [MemberData(nameof(WindowCases))]
    public void TimeWindow_IsTrue_ForBarsThatStartWithinTheWindow(string time, bool expected)
    {
        var block = Entry(BlockCatalog.TimeWindow, N(("startMinute", 30), ("lengthMinutes", 15)));
        var bars = new[] { Flat(A, Wednesday, "09:00", 10_000m), Flat(A, Wednesday, time, 10_000m) };
        Assert.Equal(expected, block.Check(new BlockDay(bars, null)) is not null);
    }

    [Fact]
    public void TimeWindow_FromTheOpen_IncludesTheFirstBar_AndNeverABarBeforeTheOpen()
    {
        var block = Entry(BlockCatalog.TimeWindow, N(("startMinute", 0), ("lengthMinutes", 15)));
        Assert.Equal("bar 09:00 is in the window 09:00-09:15", block.Check(new BlockDay([Flat(A, Wednesday, "09:00", 10_000m)], null)));
        Assert.Null(block.Check(new BlockDay([Flat(A, Wednesday, "08:59", 10_000m)], null)));
    }

    [Fact]
    public async Task ACombinationWithATimeWindow_BuysOnTheWindowsFirstBar_WhenTheOtherBlockWasAlreadyTrue()
    {
        // From 09:01 every close is 2% under the day's VWAP (about 10,000, the 09:00 bar carries the volume).
        var bars = new List<MinuteBar> { Flat(A, Wednesday, "09:00", 10_000m, 1_000_000) };
        bars.AddRange(Enumerable.Range(1, 20).Select(i => Flat(A, Wednesday, Time(i), 9_800m, 10)));
        var setting = new BlockRuleSetting(
            [
                new EntryBlockSetting(BlockCatalog.VwapBelow, N(("distancePercent", 1m))),
                new EntryBlockSetting(BlockCatalog.TimeWindow, N(("startMinute", 5), ("lengthMinutes", 15)))
            ],
            AnyExit,
            []);
        var rule = BlockCatalog.Create(setting, Settings1M);

        var buys = new List<string>();
        for (var n = 1; n <= bars.Count; n++)
        {
            if (await rule.EvaluateAsync(Context(bars[..n]), Ct) is { } signal)
            {
                buys.Add($"{Hhmm(bars[n - 1].Time)} {signal.Reason}");
            }
        }

        Assert.Equal(
            "09:05 recipe r3 (blocks): vwap-below(distancePercent=1): closed 9800 under the VWAP 9999.99 & " +
            "time-window(startMinute=5, lengthMinutes=15): bar 09:05 is in the window 09:05-09:20",
            Assert.Single(buys));
    }

    // ---- the catalog and every combination ----

    [Fact]
    public void TheCatalog_KnowsTheNewBlocks_WithTheirRanges_AndATimeWindowNeverStandsAlone()
    {
        var exit = new Dictionary<string, decimal> { ["takeProfitPercent"] = 2m, ["stopLossPercent"] = 1m, ["exitByMinute"] = 300 };
        string? Check(IReadOnlyList<EntryBlockSetting> entry, IReadOnlyDictionary<string, decimal>? exitNumbers = null) =>
            BlockCatalog.Check(new BlockRuleSetting(entry, exitNumbers ?? exit, []));
        EntryBlockSetting Rsi(decimal period, decimal level) => new(BlockCatalog.RsiRebound, N(("period", period), ("level", level)));
        EntryBlockSetting Surge(decimal multiple, decimal lookback) => new(BlockCatalog.VolumeSurge, N(("surgeMultiple", multiple), ("lookbackMinutes", lookback)));
        EntryBlockSetting Window(decimal start, decimal length) => new(BlockCatalog.TimeWindow, N(("startMinute", start), ("lengthMinutes", length)));

        Assert.Null(Check([Rsi(5, 15m)]));
        Assert.Null(Check([Rsi(30, 45m)]));
        Assert.Null(Check([Surge(2m, 5)]));
        Assert.Null(Check([Surge(20m, 60)]));
        Assert.Null(Check([Rsi(14, 30m), Window(0, 15)]));
        Assert.Null(Check([Surge(3m, 10), Window(360, 240)], new Dictionary<string, decimal>(exit) { ["exitByMinute"] = 362 }));
        Assert.Null(Check([Rsi(14, 30m), Surge(3m, 10), Window(30, 60)]));

        Assert.Contains("period must be between 5 and 30", Check([Rsi(4, 30m)]));
        Assert.Contains("period must be a whole number", Check([Rsi(14.5m, 30m)]));
        Assert.Contains("level must be between 15 and 45", Check([Rsi(14, 45.1m)]));
        Assert.Contains("surgeMultiple must be between 2 and 20", Check([Surge(1.9m, 10)]));
        Assert.Contains("lookbackMinutes must be between 5 and 60", Check([Surge(3m, 61)]));
        Assert.Contains("lookbackMinutes must be a whole number", Check([Surge(3m, 10.5m)]));
        Assert.Contains("startMinute must be between 0 and 360", Check([Rsi(14, 30m), Window(361, 15)]));
        Assert.Contains("lengthMinutes must be between 15 and 240", Check([Rsi(14, 30m), Window(0, 14)]));
        Assert.Contains("needs the number(s) level", Check([new EntryBlockSetting(BlockCatalog.RsiRebound, N(("period", 14)))]));
        Assert.Contains("entry block(s) time-window cannot be used alone", Check([Window(0, 60)]));
        Assert.Contains("of one family", Check([Rsi(14, 30m), Rsi(5, 20m)]));
        Assert.Contains("of one family", Check([Surge(3m, 10), Surge(5m, 20)]));
        Assert.Contains("of one family", Check([Rsi(14, 30m), Window(0, 60), Window(120, 60)]));
        Assert.Contains("exitByMinute must be later than startMinute + 1", Check([Surge(3m, 10), Window(299, 60)]));
        Assert.Null(Check([Surge(3m, 10), Window(298, 60)]));

        Assert.Equal(
            ["opening-range-breakout", "oversold-rebound", "gap-down", "gap-up", "vwap-below", "vwap-above", "rsi-rebound", "volume-surge", "time-window"],
            BlockCatalog.Entries.Select(e => e.Name));
        Assert.Equal([BlockCatalog.TimeWindow], BlockCatalog.Entries.Where(e => !e.StandsAlone).Select(e => e.Name));
    }

    /// <summary>Each number of a block at its smallest or at its largest.</summary>
    private static Dictionary<string, decimal> Extreme(EntryBlockType type, bool largest) =>
        type.Numbers.ToDictionary(n => n.Name, n => largest ? n.Max : n.Min);

    /// <summary>
    /// A short morning: 30 bars that rise and fall with uneven volume, so most blocks
    /// have something to answer.
    /// </summary>
    private static List<MinuteBar> ShortMorning()
    {
        var bars = new List<MinuteBar>();
        var price = 10_000m;
        for (var i = 0; i < 30; i++)
        {
            var next = price + (i % 7 < 4 ? -60m : 90m);
            bars.Add(Bar(A, Wednesday, Time(i), price, Math.Max(price, next) + 10m, Math.Min(price, next) - 10m, next, i % 5 == 4 ? 50_000 : 1_000 + 100 * i));
            price = next;
        }

        return bars;
    }

    [Fact]
    public async Task EveryCombinationOfBlockTypes_PassesTheCheckAndRuns_OrIsRefusedForTheReasonItBreaks()
    {
        var types = BlockCatalog.Entries;
        var tuples = new List<EntryBlockType[]>();
        foreach (var a in types)
        {
            tuples.Add([a]);
            foreach (var b in types)
            {
                tuples.Add([a, b]);
                tuples.AddRange(types.Select(c => new[] { a, b, c }));
            }
        }

        Assert.Equal(9 + 81 + 729, tuples.Count);
        var bars = ShortMorning();
        var passed = 0;
        var refused = 0;
        foreach (var tuple in tuples)
        {
            foreach (var largest in new[] { false, true })
            {
                foreach (var exitBy in new[] { 10m, 61m, 375m })
                {
                    var entry = tuple.Select(t => new EntryBlockSetting(t.Name, Extreme(t, largest))).ToList();
                    var exit = new Dictionary<string, decimal> { ["takeProfitPercent"] = 1m, ["stopLossPercent"] = 1m, ["exitByMinute"] = exitBy };
                    var setting = new BlockRuleSetting(entry, exit, [BlockCatalog.PreviousCloseTarget, BlockCatalog.VwapTarget]);
                    var problem = BlockCatalog.Check(setting);

                    // What should refuse it, in the order the check looks.
                    var twoOfOneFamily = tuple.GroupBy(t => t.Family).Any(g => g.Count() > 1);
                    var onlyWindows = tuple.All(t => !t.StandsAlone);
                    var tooLate = tuple.Any(t =>
                        (t.Name == BlockCatalog.OpeningRangeBreakout && exitBy <= Extreme(t, largest)["rangeMinutes"]) ||
                        (t.Name == BlockCatalog.TimeWindow && exitBy <= Extreme(t, largest)["startMinute"] + 1));
                    var expected = twoOfOneFamily ? "of one family" : onlyWindows ? "cannot be used alone" : tooLate ? "exitByMinute must be later than" : null;
                    var what = $"{string.Join(" & ", tuple.Select(t => t.Name))}, {(largest ? "largest" : "smallest")}, exit by {exitBy}";
                    if (expected is null)
                    {
                        Assert.True(problem is null, $"{what}: {problem}");
                        passed++;

                        // It runs on every bar, holding or not, and never throws.
                        var rule = BlockCatalog.Create(setting, Settings1M);
                        for (var n = 1; n <= bars.Count; n++)
                        {
                            var withPrevious = StrategyContextFactory.SummarizeBars(bars[..n], 10_300m);
                            await rule.EvaluateAsync(Context(bars[..n]) with { Session = withPrevious }, Ct);
                            await rule.EvaluateAsync(Context(bars[..n], position: Held(A, 10, 10_000m)) with { Session = withPrevious }, Ct);
                        }
                    }
                    else
                    {
                        Assert.True(problem is not null && problem.Contains(expected, StringComparison.Ordinal), $"{what}: {problem ?? "passed"}");
                        Assert.Throws<ArgumentException>(() => BlockCatalog.Create(setting, Settings1M));
                        refused++;
                    }
                }
            }
        }

        Assert.True(passed > 1000 && refused > 1000, $"{passed} passed, {refused} refused");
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

    /// <summary>Wave days whose volume jumps every 17th minute, so the volume block has surges on smooth prices too.</summary>
    private static InMemoryMinuteBarSource SurgingWaves()
    {
        var source = new InMemoryMinuteBarSource();
        var dates = new[] { Wednesday, Thursday, new DateOnly(2026, 12, 18) };
        for (var d = 0; d < dates.Length; d++)
        {
            foreach (var (symbol, price, tick, phase) in new[] { (A, 10_000m, 10m, 0.3 * d), (B, 60_000m, 100m, 0.7 + d), (C, 3_000m, 5m, 2.1 - d) })
            {
                var day = WaveDay(symbol, dates[d], price, tick, phase)
                    .Select((b, i) => i % 17 == 16 ? b with { Volume = b.Volume * 8 } : b)
                    .ToList();
                source.Add(symbol, dates[d], day);
            }
        }

        return source;
    }

    private static IEnumerable<(InMemoryMinuteBarSource Data, DateOnly Cut)> ProbeData() =>
    [
        (SurgingWaves(), Thursday),
        (Noise(11, 3), new DateOnly(2026, 1, 6)),
        (Noise(23, 3), new DateOnly(2026, 1, 6))
    ];

    private static BlockRuleSetting ProbeSetting(string which) => new(
        which switch
        {
            "rsi" => [new EntryBlockSetting(BlockCatalog.RsiRebound, N(("period", 14), ("level", 30m)))],
            "volume" => [new EntryBlockSetting(BlockCatalog.VolumeSurge, N(("surgeMultiple", 2m), ("lookbackMinutes", 5)))],
            "window" =>
            [
                new EntryBlockSetting(BlockCatalog.VwapBelow, N(("distancePercent", 0.3m))),
                new EntryBlockSetting(BlockCatalog.TimeWindow, N(("startMinute", 60), ("lengthMinutes", 120)))
            ],
            _ =>
            [
                new EntryBlockSetting(BlockCatalog.RsiRebound, N(("period", 5), ("level", 45m))),
                new EntryBlockSetting(BlockCatalog.VolumeSurge, N(("surgeMultiple", 2m), ("lookbackMinutes", 5))),
                new EntryBlockSetting(BlockCatalog.TimeWindow, N(("startMinute", 0), ("lengthMinutes", 240)))
            ]
        },
        new Dictionary<string, decimal> { ["takeProfitPercent"] = 0.8m, ["stopLossPercent"] = 0.6m, ["exitByMinute"] = 330 },
        [BlockCatalog.VwapTarget]);

    public static TheoryData<string, string> Probes => new()
    {
        { "rsi", "09:20" }, { "rsi", "11:40" },
        { "volume", "09:10" }, { "volume", "12:00" },
        { "window", "09:59" }, { "window", "10:30" }, { "window", "12:00" },
        { "all", "09:30" }, { "all", "11:00" }
    };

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
    public async Task EveryProbeSetting_BuysOnTheProbeData_SoTheProbesAreNotEmpty()
    {
        foreach (var which in new[] { "rsi", "volume", "window", "all" })
        {
            var buys = 0;
            foreach (var (data, _) in ProbeData())
            {
                var result = await RunAsync(data, BlockCatalog.Create(ProbeSetting(which), RuleSettings.FromRisk(new RiskConfig())),
                    Settings(cash: 3_000_000m, flatten: true));
                buys += result.Signals.Count(s => s.Side == OrderSide.Buy);
            }

            Assert.True(buys > 0, $"{which}: no buy");
        }
    }
}
