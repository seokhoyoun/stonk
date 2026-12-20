using System.Diagnostics;
using System.Globalization;
using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Backtest.Search;
using Stonk.Backtest.Synthetic;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;
using static Stonk.Tests.Backtest.BacktestTestKit;
using static Stonk.Tests.Rules.RecipeTestKit;

namespace Stonk.Tests.Backtest;

/// <summary>
/// Step 5 of docs/rule-blocks.md: the search's fast block interpreter
/// (<see cref="FastBlockRule"/>) must make the reference interpreter's
/// (<see cref="BlockRule"/>) signals to the byte, on random combinations of every
/// block, must not look ahead, and must be faster. Every price here is made up.
/// </summary>
public sealed class FastBlockRuleTests
{
    private static readonly string[] Symbols = [A, B, C];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static BacktestSettings Backtest(bool flatten) => new()
    {
        InitialCash = 2_500_000m, // less than three buys at the cap: the cash, not only the cap, sizes some buys
        Risk = new RiskConfig { MaxSingleOrderAmount = 1_000_000m },
        FlattenAt = flatten ? new TimeOnly(15, 15) : null
    };

    // ---- made-up prices ----

    /// <summary>
    /// Random-walk days, each (symbol, day) moved up or down by up to 60 ticks so the
    /// days open away from the previous close: the gap blocks and the previous-close
    /// exit have something to answer to.
    /// </summary>
    private static InMemoryMinuteBarSource GappingNoise(int seed, int days, IReadOnlyList<string>? symbols = null)
    {
        var source = new InMemoryMinuteBarSource();
        var settings = new SyntheticDataSettings { Seed = seed, Symbols = symbols ?? Symbols, From = new DateOnly(2026, 1, 5), Days = days };
        foreach (var (date, symbol, bars) in SyntheticBarGenerator.Generate(settings))
        {
            var ticks = new Random(unchecked((seed * 7919) + (date.DayNumber * 31) + int.Parse(symbol, CultureInfo.InvariantCulture))).Next(-60, 61);
            source.Add(symbol, date, bars.Select(b => Shift(b, ticks)), MinuteBarFile.SourceSynthetic);
        }

        return source;
    }

    private static decimal Step(decimal price, int ticks) =>
        ticks >= 0 ? KrxTickSize.StepUp(price, ticks) : KrxTickSize.StepDown(price, -ticks);

    private static MinuteBar Shift(MinuteBar bar, int ticks) => bar with
    {
        Open = Step(bar.Open, ticks),
        High = Step(bar.High, ticks),
        Low = Step(bar.Low, ticks),
        Close = Step(bar.Close, ticks)
    };

    /// <summary>Wave days that open a few percent away from the day before, with a volume jump every 17th minute.</summary>
    private static InMemoryMinuteBarSource GappingWaves()
    {
        var source = new InMemoryMinuteBarSource();
        var dates = new[] { new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 15), Wednesday, Thursday };
        var bases = new[] { 1.00m, 0.96m, 1.03m, 0.99m };
        for (var d = 0; d < dates.Length; d++)
        {
            foreach (var (symbol, price, tick, phase) in new[] { (A, 10_000m, 10m, 0.3 * d), (B, 60_000m, 100m, 0.7 + d), (C, 3_000m, 5m, 2.1 - d) })
            {
                var basePrice = Math.Round(price * bases[d] / tick) * tick;
                var day = WaveDay(symbol, dates[d], basePrice, tick, phase)
                    .Select((b, i) => i % 17 == 16 ? b with { Volume = b.Volume * 8 } : b)
                    .ToList();
                source.Add(symbol, dates[d], day);
            }
        }

        return source;
    }

    private static readonly Lazy<IReadOnlyList<(string Name, InMemoryMinuteBarSource Data, BacktestSettings Settings)>> DataSets = new(() =>
    [
        ("gapping noise seed 7", GappingNoise(7, 4), Backtest(flatten: true)),
        ("gapping noise seed 31", GappingNoise(31, 4), Backtest(flatten: false)),
        ("gapping waves", GappingWaves(), Backtest(flatten: true))
    ]);

    // ---- random combinations ----

    /// <summary>
    /// A random combination that passes the catalog's check: one to three entry blocks
    /// (any of the nine), numbers inside their ranges (the low end drawn more often, so
    /// more combinations trade), exit numbers, and any of the optional exits in any order.
    /// </summary>
    private static BlockRuleSetting RandomSetting(Random random)
    {
        decimal Draw(RuleNumber number)
        {
            if (number.IsInteger)
            {
                return random.Next((int)number.Min, (int)number.Max + 1);
            }

            var u = (decimal)random.NextDouble();
            return Math.Max(number.Min, Math.Round(number.Min + (number.Max - number.Min) * u * u * u, 1));
        }

        while (true)
        {
            var count = random.Next(10) switch { < 4 => 1, < 8 => 2, _ => 3 };
            var types = BlockCatalog.Entries.Select(t => (Type: t, Key: random.Next())).OrderBy(t => t.Key).Take(count).Select(t => t.Type);
            var entries = types
                .Select(t => new EntryBlockSetting(t.Name, t.Numbers.ToDictionary(n => n.Name, Draw)))
                .ToList();
            var exitNumbers = new Dictionary<string, decimal>
            {
                [BlockCatalog.ExitBy.Name] = random.Next(10, 376),
                [BlockCatalog.TakeProfit.Name] = Math.Round(0.2m + 4.8m * (decimal)random.NextDouble(), 1),
                [BlockCatalog.StopLoss.Name] = Math.Round(0.2m + 4.8m * (decimal)random.NextDouble(), 1)
            };
            var optional = BlockCatalog.OptionalExits
                .Where(_ => random.Next(2) == 0)
                .Select(e => (e.Name, Key: random.Next()))
                .OrderBy(e => e.Key)
                .Select(e => e.Name)
                .ToList();
            var setting = new BlockRuleSetting(entries, exitNumbers, optional);
            if (BlockCatalog.Check(setting) is null)
            {
                return setting;
            }
        }
    }

    private static string Describe(BlockRuleSetting setting) =>
        string.Join(" & ", setting.Entry.Select(e => $"{e.Block}({string.Join(", ", e.Numbers.Select(n => $"{n.Key}={n.Value.ToString(CultureInfo.InvariantCulture)}"))})"))
        + $" | {string.Join(", ", setting.ExitNumbers.Select(n => $"{n.Key}={n.Value.ToString(CultureInfo.InvariantCulture)}"))}"
        + $" | {string.Join(", ", setting.OptionalExits)}";

    private static BlockRule Reference(BlockRuleSetting setting, RuleSettings settings) =>
        (BlockRule)BlockCatalog.Create(setting, settings);

    private static FastBlockRule Fast(BlockRuleSetting setting, RuleSettings settings)
    {
        var fast = FastBlockRule.TryCreate(Reference(setting, settings));
        Assert.NotNull(fast);
        return fast;
    }

    private static void AssertSameToTheByte(BacktestResult expected, BacktestResult actual, string what)
    {
        Assert.True(expected.Signals.Count == actual.Signals.Count, $"{what}: {expected.Signals.Count} signals, fast {actual.Signals.Count}");
        Assert.Equal(expected.Signals.Select(s => s.ToString()), actual.Signals.Select(s => s.ToString()));
        Assert.Equal(expected.Fills.Select(f => f.ToString()), actual.Fills.Select(f => f.ToString()));
        Assert.Equal(expected.Trades.Select(t => t.ToString()), actual.Trades.Select(t => t.ToString()));
        Assert.Equal(expected.RejectedOrders.Select(r => r.ToString()), actual.RejectedOrders.Select(r => r.ToString()));
        Assert.Equal(expected.Days.Select(d => d.ToString()), actual.Days.Select(d => d.ToString()));
        Assert.Equal(expected.Notes, actual.Notes);
        Assert.Equal(expected.MinimumCash, actual.MinimumCash);
    }

    [Fact]
    public async Task OnHundredsOfRandomCombinations_TheFastInterpreter_GivesTheReferenceBacktest_ToTheByte()
    {
        var random = new Random(62_005);
        var settings = Enumerable.Range(0, 400).Select(_ => RandomSetting(random)).ToList();
        var buysByBlock = BlockCatalog.Entries.ToDictionary(t => t.Name, _ => 0, StringComparer.Ordinal);
        var exits = new HashSet<string>(StringComparer.Ordinal);
        var traded = 0;
        var signals = 0;
        var gate = new object();
        var tradedCombos = new HashSet<int>();

        // Each combination on each price set; the runs are independent.
        var runs = DataSets.Value.Count * settings.Count;
        await Parallel.ForEachAsync(Enumerable.Range(0, runs), Ct, async (run, ct) =>
        {
            var i = run / DataSets.Value.Count;
            var setting = settings[i];
            var (name, data, backtest) = DataSets.Value[run % DataSets.Value.Count];
            var ruleSettings = RuleSettings.FromRisk(backtest.Risk, $"fast-{i}");
            var engine = new BacktestEngine(data, new AllDataSymbolsWatchlist(), backtest);
            var expected = await engine.RunAsync(Reference(setting, ruleSettings), ct);
            var actual = await engine.RunAsync(Fast(setting, ruleSettings), ct);
            AssertSameToTheByte(expected, actual, $"#{i} on {name}: {Describe(setting)}");

            lock (gate)
            {
                signals += expected.Signals.Count;
                traded += expected.Trades.Count > 0 && tradedCombos.Add(i) ? 1 : 0;
                if (expected.Signals.Any(s => s.Side == OrderSide.Buy))
                {
                    foreach (var entry in setting.Entry)
                    {
                        buysByBlock[entry.Block]++;
                    }
                }

                foreach (var signal in expected.Signals.Where(s => s.Side == OrderSide.Sell))
                {
                    exits.Add(signal.Reason.Split(": ")[^1].Split(' ')[0]);
                }
            }
        });

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{settings.Count} combinations x {DataSets.Value.Count} price sets: {traded} traded, {signals} signals; buys by block: {string.Join(", ", buysByBlock)}");

        // The comparison is not empty: most combinations traded, every block bought in some, every exit sold.
        Assert.True(traded >= 150, $"only {traded} of {settings.Count} combinations traded");
        Assert.True(signals >= 3000, $"only {signals} signals compared");
        Assert.All(buysByBlock, b => Assert.True(b.Value >= 30, $"buys by block: {string.Join(", ", buysByBlock)}"));
        Assert.Superset(new HashSet<string> { "take", "stop", "latest", "previous", "VWAP" }, exits);
    }

    [Fact]
    public async Task OnEveryBarOfADay_HoldingOrNot_AndCalledOutOfOrder_TheFastInterpreterDecidesAsTheReference()
    {
        // Every prefix of a day: a wave day, the same with bars before the open, a random-walk
        // day; with and without a previous close; nothing held, held above, at and below the
        // last close, and too little cash to buy.
        var wave = WaveDay(A, Wednesday, 10_000m, 10m, phase: 0.4).Select((b, i) => i % 13 == 12 ? b with { Volume = b.Volume * 9 } : b).ToList();
        var preOpen = new[] { Flat(A, Wednesday, "08:58", 10_000m), Flat(A, Wednesday, "08:59", 10_020m) };
        var noise = GappingNoise(5, 1).TryRead(new DateOnly(2026, 1, 5), B)!.Bars.ToList();
        var days = new (List<MinuteBar> Bars, decimal? PreviousClose)[]
        {
            (wave, 10_300m), ([.. preOpen, .. wave], 9_800m), (wave, null), (noise, noise[0].Open * 1.02m), (noise, noise[0].Open * 0.97m)
        };

        var random = new Random(5_062);
        var compared = 0;
        var buys = 0;
        for (var c = 0; c < 120; c++)
        {
            var setting = RandomSetting(random);
            var ruleSettings = new RuleSettings(1_000_000m, new TimeOnly(9, 0), $"bar-{c}");
            var reference = Reference(setting, ruleSettings);
            var fast = Fast(setting, ruleSettings);

            async Task Compare(List<MinuteBar> bars, decimal? previousClose, int n)
            {
                var prefix = bars[..n];
                var last = prefix[^1].Close;
                foreach (var (cash, held) in new (decimal, Position?)[]
                {
                    (5_000_000m, null), (20_000m, null),
                    (1_000_000m, Held(prefix[^1].Symbol, 30, last * 0.97m)),
                    (1_000_000m, Held(prefix[^1].Symbol, 30, last)),
                    (1_000_000m, Held(prefix[^1].Symbol, 30, last * 1.02m))
                })
                {
                    var context = Context(prefix, cash, held);
                    context = context with { Session = context.Session with { PreviousClose = previousClose } };
                    var a = await reference.EvaluateAsync(context, Ct);
                    var b = await fast.EvaluateAsync(context, Ct);
                    Assert.True(a?.ToString() == b?.ToString(), $"{Describe(setting)} at {prefix[^1].Time} held {held?.AveragePurchasePrice}: [{a}] vs [{b}]");
                    compared++;
                    buys += a is { Side: OrderSide.Buy } ? 1 : 0;
                }
            }

            foreach (var (bars, previousClose) in days)
            {
                // In order, as the engine calls it.
                for (var n = 1; n <= bars.Count; n++)
                {
                    await Compare(bars, previousClose, n);
                }

                // Out of order: shorter, the same again, longer by more than a bar. The fast one starts over when it must.
                foreach (var n in new[] { 40, 41, 41, 200, 120, 121, 300, 1, 2, bars.Count })
                {
                    await Compare(bars, previousClose, Math.Min(n, bars.Count));
                }
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"{compared} decisions compared, {buys} buys");
        Assert.True(compared > 1_000_000 && buys > 150, $"{compared} decisions compared, {buys} buys");
    }

    // ---- no look-ahead ----

    private static BlockRuleSetting ProbeSetting(string which) => new(
        which switch
        {
            "gap" =>
            [
                new EntryBlockSetting(BlockCatalog.GapDown, new Dictionary<string, decimal> { ["gapPercent"] = 0.5m }),
                new EntryBlockSetting(BlockCatalog.VwapBelow, new Dictionary<string, decimal> { ["distancePercent"] = 0.3m })
            ],
            "orb" =>
            [
                new EntryBlockSetting(BlockCatalog.OpeningRangeBreakout, new Dictionary<string, decimal> { ["rangeMinutes"] = 15 }),
                new EntryBlockSetting(BlockCatalog.VwapAbove, new Dictionary<string, decimal> { ["distancePercent"] = 0.3m })
            ],
            _ =>
            [
                new EntryBlockSetting(BlockCatalog.RsiRebound, new Dictionary<string, decimal> { ["period"] = 5, ["level"] = 45m }),
                new EntryBlockSetting(BlockCatalog.VolumeSurge, new Dictionary<string, decimal> { ["surgeMultiple"] = 2m, ["lookbackMinutes"] = 5 }),
                new EntryBlockSetting(BlockCatalog.TimeWindow, new Dictionary<string, decimal> { ["startMinute"] = 0, ["lengthMinutes"] = 240 })
            ]
        },
        new Dictionary<string, decimal> { ["takeProfitPercent"] = 0.8m, ["stopLossPercent"] = 0.6m, ["exitByMinute"] = 330 },
        [BlockCatalog.VwapTarget, BlockCatalog.PreviousCloseTarget]);

    private static IEnumerable<(InMemoryMinuteBarSource Data, DateOnly Cut)> ProbeData() =>
    [
        (GappingWaves(), Wednesday),
        (GappingNoise(11, 3), new DateOnly(2026, 1, 6))
    ];

    public static TheoryData<string, string> Probes => new()
    {
        { "gap", "09:20" }, { "gap", "11:00" },
        { "orb", "09:16" }, { "orb", "10:30" },
        { "rsi", "09:30" }, { "rsi", "12:00" }
    };

    [Theory]
    [MemberData(nameof(Probes))]
    public async Task TheFastInterpreter_DoesNotLookAhead(string which, string cut)
    {
        var setting = ProbeSetting(which);
        Assert.Null(BlockCatalog.Check(setting));
        var settings = RuleSettings.FromRisk(new RiskConfig());

        var buys = 0;
        foreach (var (data, cutDate) in ProbeData())
        {
            var probe = await LookAheadProbe.RunAsync(
                data, cutDate, T(cut),
                _ => Fast(setting, settings),
                new AllDataSymbolsWatchlist(), Settings(cash: 3_000_000m, flatten: true), Ct);
            Assert.True(probe.IsConsistent, string.Join("; ", probe.Differences));

            var result = await RunAsync(data, Fast(setting, settings), Settings(cash: 3_000_000m, flatten: true));
            buys += result.Signals.Count(s => s.Side == OrderSide.Buy);
        }

        Assert.True(buys > 0, $"{which}: the probe data has no buy, so the probe shows nothing");
    }

    // ---- how the search gets it ----

    private sealed class UnknownBlock : EntryBlock
    {
        public override string Name => "unknown";

        public override IReadOnlyDictionary<string, decimal> Numbers { get; } = new Dictionary<string, decimal>();

        public override string? Check(BlockDay day) => "always";
    }

    [Fact]
    public void TheSearchsWrapper_GivesABlockRuleItsFastInterpreter_AndLeavesABlockItDoesNotKnowToTheReference()
    {
        var ruleSettings = RuleSettings.FromRisk(new RiskConfig());
        var reference = Reference(ProbeSetting("rsi"), ruleSettings);
        var wrapped = Assert.IsType<FastBlockRule>(EntryScreen.Wrap(reference));
        Assert.Same(reference, wrapped.Reference);
        Assert.Equal(reference.Name, wrapped.Name);

        var unknown = new BlockRule([new UnknownBlock()], 1m, 1m, 300, [], ruleSettings);
        Assert.Null(FastBlockRule.TryCreate(unknown));
        Assert.Same(unknown, EntryScreen.Wrap(unknown));
    }

    [Fact]
    public void WithAHolding_TheWrapperGivesTheFastInterpreter_WhichSkipsOnlyTheBarsTheReferenceSkips()
    {
        // Issue #129: a format 3 combination gets the fast interpreter too; its daily blocks are left to the reference.
        var ruleSettings = RuleSettings.FromRisk(new RiskConfig());
        var minute = new RsiReboundBlock(5, 45m);
        var daily = new MomentumBlock(20, 1m);
        BlockRule Rule(HoldingStyle kind, params EntryBlock[] entries) => new(
            entries,
            new HoldingSetting(kind, new Dictionary<string, decimal> { ["decisionMinute"] = 10, ["targetPositions"] = 3, ["maxHoldDays"] = 5 }.Where(n => kind != HoldingStyle.SameDay || n.Key != "maxHoldDays").ToDictionary()),
            kind == HoldingStyle.SameDay ? new Dictionary<string, decimal> { ["exitByMinute"] = 300 } : new Dictionary<string, decimal>(),
            [],
            ruleSettings);

        var days = Rule(HoldingStyle.Days, minute, daily);
        var fast = Assert.IsType<FastBlockRule>(EntryScreen.Wrap(days));
        Assert.Same(days, fast.Reference);

        // The entry key reads the minute block only (the daily one is the same on every bar of a day) ...
        Assert.Equal(FastBlockRule.TryCreate(Rule(HoldingStyle.Days, minute))!.EntryKey, fast.EntryKey);

        // ... and a daily-only combination's reads its buy bar (decision minute + 2).
        var dailyOnly = FastBlockRule.TryCreate(Rule(HoldingStyle.Days, daily))!;
        Assert.Contains("buy=", dailyOnly.EntryKey, StringComparison.Ordinal);
        var open = ruleSettings.MarketOpen;
        var bar = (int minutes) => new List<MinuteBar> { new(A, Wednesday, open.AddMinutes(minutes), 100m, 100m, 100m, 100m, 1) };
        Assert.True(dailyOnly.MayEnter(bar(12), 100m));
        Assert.False(dailyOnly.MayEnter(bar(11), 100m));

        // Held over night: only the decision bar can sell. Same-day: every bar may (the exits read the price).
        Assert.False(fast.KeepsWithoutSignal(bar(10)));
        Assert.True(fast.KeepsWithoutSignal(bar(11)));
        Assert.True(fast.KeepsWithoutSignal(bar(200)));
        Assert.False(FastBlockRule.TryCreate(Rule(HoldingStyle.SameDay, minute))!.KeepsWithoutSignal(bar(11)));
    }

    // ---- entry signals counted first (step 8) ----

    /// <summary>The fast interpreter, hidden behind a plain rule: the engine cannot skip a bar with it.</summary>
    private sealed class Unscreened(ITradingStrategy rule) : ITradingStrategy
    {
        public string Name => rule.Name;

        public Task<TradeSignal?> EvaluateAsync(StrategyContext context, CancellationToken cancellationToken = default) =>
            rule.EvaluateAsync(context, cancellationToken);
    }

    /// <summary>A rule that never trades.</summary>
    private sealed class Never : ITradingStrategy
    {
        public string Name => "never";

        public Task<TradeSignal?> EvaluateAsync(StrategyContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult<TradeSignal?>(null);
    }

    [Fact]
    public async Task OnHundredsOfRandomCombinations_TheEntryCount_SaysNoSignal_OnlyWhenTheBacktestHasNone()
    {
        var random = new Random(62_008);
        var settings = Enumerable.Range(0, 300).Select(_ => RandomSetting(random)).ToList();
        var none = 0;
        var some = 0;
        var gate = new object();
        var runs = DataSets.Value.Count * settings.Count;
        await Parallel.ForEachAsync(Enumerable.Range(0, runs), Ct, async (run, ct) =>
        {
            var i = run / DataSets.Value.Count;
            var setting = settings[i];
            var (name, data, backtest) = DataSets.Value[run % DataSets.Value.Count];
            var what = $"#{i} on {name}: {Describe(setting)}";
            var ruleSettings = RuleSettings.FromRisk(backtest.Risk, $"count-{i}");
            var engine = new BacktestEngine(data, new AllDataSymbolsWatchlist(), backtest);

            // The engine's skip of the screened bars changes nothing.
            var screened = await engine.RunAsync(Fast(setting, ruleSettings), ct);
            var unscreened = await engine.RunAsync(new Unscreened(Fast(setting, ruleSettings)), ct);
            AssertSameToTheByte(unscreened, screened, what);

            var fast = Fast(setting, ruleSettings);
            var earliest = EntrySignals.EarliestEntryClose(fast, data, new AllDataSymbolsWatchlist(), backtest, ct);
            var maySignal = EntrySignals.MaySignal(earliest, fast.LatestEntryClose);
            if (screened.Signals.Count > 0)
            {
                // The first signal is a buy on a bar the count saw.
                Assert.True(maySignal, what);
                var first = screened.Signals[0];
                Assert.Equal(OrderSide.Buy, first.Side);
                Assert.True(screened.Signals.Where(s => s.Side == OrderSide.Buy).Min(s => s.Time) >= earliest, what);
            }

            if (!maySignal)
            {
                // No signal: the backtest of a rule that never trades, to the byte.
                Assert.Empty(screened.Signals);
                AssertSameToTheByte(await engine.RunAsync(new Never(), ct), screened, what);
            }

            lock (gate)
            {
                none += maySignal ? 0 : 1;
                some += maySignal ? 1 : 0;
            }
        });

        TestContext.Current.TestOutputHelper?.WriteLine($"{runs} backtests: {none} without a bar to buy on, {some} with one");
        Assert.True(none >= 30, $"only {none} without a bar to buy on");
        Assert.True(some >= 300, $"only {some} with a bar to buy on");
    }

    [Fact]
    public void TheEntryKey_IsTheSame_ForTheSameEntryWithOtherExits_AndDiffers_ForOtherEntryNumbers()
    {
        var ruleSettings = RuleSettings.FromRisk(new RiskConfig());
        var random = new Random(5);
        for (var i = 0; i < 50; i++)
        {
            var setting = RandomSetting(random);
            var other = RandomSetting(random);
            var sameEntry = other with { Entry = setting.Entry };
            if (BlockCatalog.Check(sameEntry) is not null)
            {
                continue;
            }

            Assert.Equal(Fast(setting, ruleSettings).EntryKey, Fast(sameEntry, ruleSettings).EntryKey);
            if (Describe(setting).Split(" | ")[0] != Describe(other).Split(" | ")[0])
            {
                Assert.NotEqual(Fast(setting, ruleSettings).EntryKey, Fast(other, ruleSettings).EntryKey);
            }
        }
    }

    // ---- faster ----

    [Fact]
    public async Task OneBacktest_OnTheSamePrices_IsFasterWithTheFastInterpreter()
    {
        // 6 symbols × 10 days, five combinations; the best of two rounds of each.
        var data = GappingNoise(3, 10, [A, B, C, "000270", "005380", "068270"]);
        var backtest = Backtest(flatten: true);
        var ruleSettings = RuleSettings.FromRisk(backtest.Risk, "timing");
        var random = new Random(8);
        var combos = new List<BlockRuleSetting> { ProbeSetting("gap"), ProbeSetting("orb"), ProbeSetting("rsi") };
        combos.AddRange(Enumerable.Range(0, 2).Select(_ => RandomSetting(random)));
        var engine = new BacktestEngine(data, new AllDataSymbolsWatchlist(), backtest);

        async Task<TimeSpan> Time(Func<BlockRuleSetting, ITradingStrategy> create)
        {
            var best = TimeSpan.MaxValue;
            for (var round = 0; round < 2; round++)
            {
                var watch = Stopwatch.StartNew();
                foreach (var combo in combos)
                {
                    await engine.RunAsync(create(combo), Ct);
                }

                best = watch.Elapsed < best ? watch.Elapsed : best;
            }

            return best;
        }

        await engine.RunAsync(Fast(combos[0], ruleSettings), Ct); // warm up
        var referenceTime = await Time(c => Reference(c, ruleSettings));
        var fastTime = await Time(c => Fast(c, ruleSettings));
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{combos.Count} backtests, 6 symbols x 10 days: reference {referenceTime.TotalMilliseconds:0} ms, fast {fastTime.TotalMilliseconds:0} ms, {referenceTime / fastTime:0.0}x");
        Assert.True(fastTime < referenceTime, $"reference {referenceTime}, fast {fastTime}");
    }
}
