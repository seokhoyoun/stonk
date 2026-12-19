using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Backtest.Synthetic;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;
using static Stonk.Tests.Backtest.BacktestTestKit;
using static Stonk.Tests.Rules.RecipeTestKit;

namespace Stonk.Tests.Rules;

/// <summary>
/// Step 1 of docs/rule-blocks.md: the block frame and its reference interpreter.
/// The two old rule types, written as block combinations, must trade exactly as
/// the old rule classes do, and no block may look ahead. Every price here is made up.
/// </summary>
public sealed class BlockRuleTests
{
    private static readonly string[] Symbols = [A, B, C];
    private static readonly RuleSettings Settings1M = new(1_000_000m, new TimeOnly(9, 0), "r1");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static BacktestSettings Backtest(bool flatten) => new()
    {
        InitialCash = 2_500_000m, // less than three buys at the cap: the cash, not only the cap, sizes some buys
        Risk = new RiskConfig { MaxSingleOrderAmount = 1_000_000m },
        FlattenAt = flatten ? new TimeOnly(15, 15) : null
    };

    private static InMemoryMinuteBarSource Noise(int seed, int days)
    {
        var source = new InMemoryMinuteBarSource();
        var settings = new SyntheticDataSettings { Seed = seed, Symbols = Symbols, From = new DateOnly(2026, 1, 5), Days = days };
        foreach (var (date, symbol, bars) in SyntheticBarGenerator.Generate(settings))
        {
            source.Add(symbol, date, bars, MinuteBarFile.SourceSynthetic);
        }

        return source;
    }

    private static InMemoryMinuteBarSource Waves()
    {
        var source = new InMemoryMinuteBarSource();
        foreach (var (date, d) in new[] { (Wednesday, 0), (Thursday, 1), (new DateOnly(2026, 12, 18), 2) })
        {
            source.Add(A, date, WaveDay(A, date, 10_000m, 10m, phase: 0.3 * d));
            source.Add(B, date, WaveDay(B, date, 60_000m, 100m, phase: 0.7 + d));
            source.Add(C, date, WaveDay(C, date, 3_000m, 5m, phase: 2.1 - d));
        }

        return source;
    }

    /// <summary>The made-up price sets every comparison runs on.</summary>
    private static readonly Lazy<IReadOnlyList<(string Name, InMemoryMinuteBarSource Data, BacktestSettings Settings)>> DataSets = new(() =>
    [
        ("noise seed 7", Noise(7, 6), Backtest(flatten: true)),
        ("noise seed 31", Noise(31, 6), Backtest(flatten: false)),
        ("waves", Waves(), Backtest(flatten: true))
    ]);

    /// <summary>Random settings of the old rule types, inside the catalog's ranges, from a fixed seed.</summary>
    private static List<(string Type, Dictionary<string, decimal> Numbers)> Candidates(int count, int seed)
    {
        var random = new Random(seed);
        decimal Tenth(decimal min, decimal max) => Math.Round(min + (decimal)random.NextDouble() * (max - min), 1);
        var list = new List<(string, Dictionary<string, decimal>)>();
        while (list.Count < count)
        {
            var type = list.Count % 2 == 0 ? RuleCatalog.OpeningRangeBreakout : RuleCatalog.OversoldRebound;
            var numbers = new Dictionary<string, decimal>
            {
                ["takeProfitPercent"] = Tenth(0.2m, 4m),
                ["stopLossPercent"] = Tenth(0.2m, 4m),
                ["exitByMinute"] = random.Next(10, 376)
            };
            if (type == RuleCatalog.OpeningRangeBreakout)
            {
                numbers["rangeMinutes"] = random.Next(5, 121);
            }
            else
            {
                numbers["dropPercent"] = Tenth(0.5m, 5m);
                numbers["reboundPercent"] = Tenth(0.1m, 2m);
            }

            RuleCatalog.TryGet(type, out var ruleType);
            if (ruleType.Check(numbers) is null)
            {
                list.Add((type, numbers));
            }
        }

        return list;
    }

    private static ITradingStrategy Old(string type, Dictionary<string, decimal> numbers, RuleSettings settings)
    {
        Assert.True(RuleCatalog.TryGet(type, out var ruleType));
        return ruleType.Create(numbers, settings);
    }

    private static ITradingStrategy Blocks(string type, Dictionary<string, decimal> numbers, RuleSettings settings)
    {
        var setting = BlockCatalog.FromRuleType(type, numbers);
        Assert.NotNull(setting);
        Assert.Null(BlockCatalog.Check(setting));
        return BlockCatalog.Create(setting, settings);
    }

    /// <summary>
    /// The one way the two reasons may differ: the rule's name in front, and on a buy
    /// the entry block's label before the old rule's own words. Everything after that
    /// is the old reason, byte for byte.
    /// </summary>
    private static string Expected(string oldReason, OrderSide side, string type, ITradingStrategy oldRule, ITradingStrategy blockRule)
    {
        var oldPrefix = oldRule.Name + ": ";
        if (!oldReason.StartsWith(oldPrefix, StringComparison.Ordinal))
        {
            return oldReason; // the engine's own words (the end-of-day flatten)
        }

        var why = oldReason[oldPrefix.Length..];
        var label = ((BlockRule)blockRule).Entries.Single().Label;
        Assert.StartsWith(type + "(", label, StringComparison.Ordinal);
        return side == OrderSide.Buy ? $"{blockRule.Name}: {label}: {why}" : $"{blockRule.Name}: {why}";
    }

    [Fact]
    public async Task TheOldTwoTypes_AsBlocks_GiveTheSameSignalsFillsTradesAndDays_ToTheByte()
    {
        var candidates = Candidates(40, seed: 62);
        var buys = new Dictionary<string, int> { [RuleCatalog.OpeningRangeBreakout] = 0, [RuleCatalog.OversoldRebound] = 0 };
        var exits = new HashSet<string>(StringComparer.Ordinal);
        var withAnyTrade = 0;

        foreach (var (name, data, backtest) in DataSets.Value)
        {
            var ruleSettings = RuleSettings.FromRisk(backtest.Risk, "equivalence");
            foreach (var (type, numbers) in candidates)
            {
                var oldRule = Old(type, numbers, ruleSettings);
                var blockRule = Blocks(type, numbers, ruleSettings);
                var engine = new BacktestEngine(data, new AllDataSymbolsWatchlist(), backtest);
                var before = await engine.RunAsync(oldRule, Ct);
                var after = await engine.RunAsync(blockRule, Ct);
                var what = $"{name}, {type} {string.Join(" ", numbers.Select(n => $"{n.Key}={n.Value}"))}";

                // Each record's text (decimals keep their scale in it), with the reason rewritten as described above.
                Assert.Equal(
                    before.Signals.Select(s => (s with { Reason = Expected(s.Reason, s.Side, type, oldRule, blockRule) }).ToString()),
                    after.Signals.Select(s => s.ToString()));
                Assert.Equal(
                    before.Fills.Select(f => (f with { Reason = Expected(f.Reason, f.Side, type, oldRule, blockRule) }).ToString()),
                    after.Fills.Select(f => f.ToString()));
                Assert.Equal(before.Trades.Select(t => t.ToString()), after.Trades.Select(t => t.ToString()));
                Assert.Equal(before.RejectedOrders.Select(r => r.ToString()), after.RejectedOrders.Select(r => r.ToString()));
                Assert.Equal(before.Days.Select(d => d.ToString()), after.Days.Select(d => d.ToString()));
                Assert.Equal(before.Notes, after.Notes);
                Assert.Equal(before.MinimumCash, after.MinimumCash);
                Assert.True(before.Signals.Count == after.Signals.Count, what);

                buys[type] += before.Fills.Count(f => f.Side == OrderSide.Buy);
                withAnyTrade += before.Trades.Count > 0 ? 1 : 0;
                foreach (var signal in before.Signals.Where(s => s.Side == OrderSide.Sell))
                {
                    exits.Add(signal.Reason.Split(": ")[1].Split(' ')[0]);
                }
            }
        }

        // The comparison is not empty: both types bought, and every exit was taken.
        Assert.All(buys.Values, count => Assert.True(count >= 20, $"buys per type: {string.Join(", ", buys)}"));
        Assert.True(withAnyTrade >= 60, $"{withAnyTrade} of {3 * candidates.Count} runs traded");
        Assert.Superset(new HashSet<string> { "take", "stop", "latest" }, exits);
    }

    [Fact]
    public async Task OnEveryBarOfADay_HoldingOrNot_TheBlockRuleDecidesAsTheOldRule()
    {
        // Every prefix of a day, with a couple of bars before the open, with nothing held
        // and with holdings bought above, at and below the bar, and with too little cash.
        var day = WaveDay(A, Wednesday, 10_000m, 10m, phase: 0.4);
        var noise = Noise(5, 1).TryRead(new DateOnly(2026, 1, 5), B)!.Bars.ToList();
        var preOpen = new[] { Flat(A, Wednesday, "08:58", 10_000m), Flat(A, Wednesday, "08:59", 10_020m) };
        var days = new[] { day, [.. preOpen, .. day], noise };
        var candidates = Candidates(16, seed: 19);

        var compared = 0;
        foreach (var (type, numbers) in candidates)
        {
            var oldRule = Old(type, numbers, Settings1M);
            var blockRule = Blocks(type, numbers, Settings1M);
            foreach (var bars in days)
            {
                for (var n = 1; n <= bars.Count; n++)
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
                        var a = await oldRule.EvaluateAsync(context, Ct);
                        var b = await blockRule.EvaluateAsync(context, Ct);
                        var expected = a is null ? null : a with { Reason = Expected(a.Reason, a.Side, type, oldRule, blockRule) };
                        Assert.Equal(expected?.ToString(), b?.ToString());
                        compared += a is null ? 0 : 1;
                    }
                }
            }
        }

        Assert.True(compared > 1000, $"only {compared} signals compared");
    }

    public static TheoryData<string, string> Probes => new()
    {
        { "orb", "09:10" }, { "orb", "09:16" }, { "orb", "10:30" },
        { "rebound", "09:30" }, { "rebound", "11:00" }, { "rebound", "12:40" },
        { "both", "09:40" }, { "both", "11:20" }, { "both", "13:05" }
    };

    private static BlockRuleSetting Setting(string which) => new(
        which switch
        {
            "orb" => [new EntryBlockSetting(BlockCatalog.OpeningRangeBreakout, new Dictionary<string, decimal> { ["rangeMinutes"] = 15 })],
            "rebound" => [new EntryBlockSetting(BlockCatalog.OversoldRebound, new Dictionary<string, decimal> { ["dropPercent"] = 1.0m, ["reboundPercent"] = 0.3m })],
            _ =>
            [
                new EntryBlockSetting(BlockCatalog.OversoldRebound, new Dictionary<string, decimal> { ["dropPercent"] = 0.5m, ["reboundPercent"] = 0.1m }),
                new EntryBlockSetting(BlockCatalog.OpeningRangeBreakout, new Dictionary<string, decimal> { ["rangeMinutes"] = 30 })
            ]
        },
        new Dictionary<string, decimal> { ["takeProfitPercent"] = 0.8m, ["stopLossPercent"] = 0.6m, ["exitByMinute"] = 330 },
        []);

    [Theory]
    [MemberData(nameof(Probes))]
    public async Task NoBlock_AndNoCombination_LooksAhead(string which, string cut)
    {
        var setting = Setting(which);
        Assert.Null(BlockCatalog.Check(setting));
        var settings = RuleSettings.FromRisk(new RiskConfig());

        // On the wave days the cut is on the middle day; on noise, on the second of three.
        foreach (var (data, cutDate) in new[] { (Waves(), Thursday), (Noise(11, 3), new DateOnly(2026, 1, 6)) })
        {
            var probe = await LookAheadProbe.RunAsync(
                data, cutDate, T(cut),
                _ => BlockCatalog.Create(setting, settings),
                new AllDataSymbolsWatchlist(), Settings(cash: 3_000_000m, flatten: true), Ct);

            Assert.True(probe.IsConsistent, string.Join("; ", probe.Differences));
        }
    }

    [Fact]
    public async Task TheBlockRule_TradesOnTheProbeData_SoTheProbesAreNotEmpty()
    {
        // Each setting the probes use buys on their data (the two blocks together only on the noise:
        // on the wave days the opening high is broken before the first fall).
        foreach (var which in new[] { "orb", "rebound", "both" })
        {
            var buys = 0;
            foreach (var data in new[] { Waves(), Noise(11, 3) })
            {
                var result = await RunAsync(data, BlockCatalog.Create(Setting(which), RuleSettings.FromRisk(new RiskConfig())),
                    Settings(cash: 3_000_000m, flatten: true));
                buys += result.Signals.Count(s => s.Side == OrderSide.Buy);
            }

            Assert.True(buys > 0, $"{which}: no buy");
        }
    }

    [Fact]
    public async Task TwoBlocks_BuyOnlyOnTheBarWhereBothAreTrue_AndNotAgainWhileTheyStayTrue()
    {
        // The rebound is true from 09:02 to 09:04 and again from 09:06; the 5-minute
        // opening range (high 10,200) is first broken by a close at 09:07, under the
        // 09:05 wick to 10,300. Together they turn true at 09:07 alone.
        var bars = new List<MinuteBar>
        {
            Bar(A, Wednesday, "09:00", 10_000m, 10_200m, 10_000m, 10_150m),
            Bar(A, Wednesday, "09:01", 10_150m, 10_150m, 10_000m, 10_000m),
            Bar(A, Wednesday, "09:02", 10_000m, 10_000m, 9_950m, 9_960m),
            Bar(A, Wednesday, "09:03", 9_960m, 9_990m, 9_960m, 9_990m),
            Bar(A, Wednesday, "09:04", 9_990m, 10_010m, 9_990m, 10_000m),
            Bar(A, Wednesday, "09:05", 10_000m, 10_300m, 10_000m, 10_100m),
            Bar(A, Wednesday, "09:06", 10_100m, 10_150m, 10_050m, 10_150m),
            Bar(A, Wednesday, "09:07", 10_150m, 10_250m, 10_150m, 10_250m),
            Bar(A, Wednesday, "09:08", 10_250m, 10_280m, 10_250m, 10_280m)
        };
        var setting = new BlockRuleSetting(
            [
                new EntryBlockSetting(BlockCatalog.OversoldRebound, new Dictionary<string, decimal> { ["dropPercent"] = 0.5m, ["reboundPercent"] = 0.1m }),
                new EntryBlockSetting(BlockCatalog.OpeningRangeBreakout, new Dictionary<string, decimal> { ["rangeMinutes"] = 5 })
            ],
            new Dictionary<string, decimal> { ["takeProfitPercent"] = 5m, ["stopLossPercent"] = 5m, ["exitByMinute"] = 300 },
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

        var buy = Assert.Single(buys);
        Assert.Equal(
            "09:07 recipe r1 (blocks): oversold-rebound(dropPercent=0.5, reboundPercent=0.1): fell from 10300 to 10050 and closed 10250 & " +
            "opening-range-breakout(rangeMinutes=5): close 10250 broke the 5-minute opening high 10200",
            buy);
    }

    [Fact]
    public void TheCatalog_RefusesWhatARecipeMayNotSay()
    {
        var exit = new Dictionary<string, decimal> { ["takeProfitPercent"] = 1m, ["stopLossPercent"] = 1m, ["exitByMinute"] = 60 };
        EntryBlockSetting Orb(decimal range) => new(BlockCatalog.OpeningRangeBreakout, new Dictionary<string, decimal> { ["rangeMinutes"] = range });
        EntryBlockSetting Rebound(decimal drop = 2m) => new(BlockCatalog.OversoldRebound, new Dictionary<string, decimal> { ["dropPercent"] = drop, ["reboundPercent"] = 0.5m });
        string? Check(IReadOnlyList<EntryBlockSetting> entry, IReadOnlyDictionary<string, decimal>? exitNumbers = null, IReadOnlyList<string>? optional = null) =>
            BlockCatalog.Check(new BlockRuleSetting(entry, exitNumbers ?? exit, optional ?? []));

        Assert.Null(Check([Orb(15)]));
        Assert.Null(Check([Rebound(), Orb(15)]));
        Assert.Contains("1 to 3 entry blocks (got 0)", Check([]));
        Assert.Contains("1 to 3 entry blocks (got 4)", Check([Orb(15), Rebound(), Orb(20), Rebound(3m)]));
        Assert.Contains("unknown entry block gap-sideways", Check([new EntryBlockSetting("gap-sideways", new Dictionary<string, decimal>())]));
        Assert.Contains("of one family", Check([Orb(15), Orb(20)]));
        Assert.Contains("of one family", Check([Rebound(), Rebound(3m)]));
        Assert.Contains("rangeMinutes must be a whole number", Check([Orb(15.5m)]));
        Assert.Contains("rangeMinutes must be between 5 and 120", Check([Orb(121)]));
        Assert.Contains("dropPercent must be between 0.5 and 15", Check([Rebound(0.4m)]));
        Assert.Contains("needs the number(s) reboundPercent", Check([new EntryBlockSetting(BlockCatalog.OversoldRebound, new Dictionary<string, decimal> { ["dropPercent"] = 2m })]));
        Assert.Contains("has no number(s) budget", Check([new EntryBlockSetting(BlockCatalog.OpeningRangeBreakout, new Dictionary<string, decimal> { ["rangeMinutes"] = 15, ["budget"] = 1 })]));
        Assert.Contains("the exit needs the number(s) stopLossPercent", Check([Orb(15)], new Dictionary<string, decimal> { ["takeProfitPercent"] = 1m, ["exitByMinute"] = 60 }));
        Assert.Contains("the exit has no number(s) quantity", Check([Orb(15)], new Dictionary<string, decimal>(exit) { ["quantity"] = 10 }));
        Assert.Contains("exitByMinute must be between 10 and 375", Check([Rebound()], new Dictionary<string, decimal>(exit) { ["exitByMinute"] = 376 }));
        Assert.Contains("exitByMinute must be later than rangeMinutes", Check([Rebound(), Orb(60)]));
        Assert.Contains("unknown exit block vwap-target", Check([Orb(15)], optional: ["vwap-target"])); // comes with step 2

        Assert.Throws<ArgumentException>(() => BlockCatalog.Create(new BlockRuleSetting([], exit, []), Settings1M));
    }

    [Fact]
    public void TheBlocksNumbers_HaveTheOldTypesRanges_AndTheOldTypesMapToOneBlockEach()
    {
        foreach (var type in new[] { RuleCatalog.OpeningRangeBreakout, RuleCatalog.OversoldRebound })
        {
            Assert.True(RuleCatalog.TryGet(type, out var old));
            Assert.True(BlockCatalog.TryGetEntry(type, out var block));
            Assert.Equal(old.Numbers.OrderBy(n => n.Name, StringComparer.Ordinal),
                block.Numbers.Concat(BlockCatalog.ExitNumbers).OrderBy(n => n.Name, StringComparer.Ordinal));
        }

        Assert.Null(BlockCatalog.FromRuleType(RuleCatalog.NoTrade, new Dictionary<string, decimal>()));
        var orb = BlockCatalog.FromRuleType(RuleCatalog.OpeningRangeBreakout, new Dictionary<string, decimal>
        {
            ["rangeMinutes"] = 15, ["takeProfitPercent"] = 1m, ["stopLossPercent"] = 0.8m, ["exitByMinute"] = 300
        })!;
        Assert.Equal(BlockCatalog.OpeningRangeBreakout, Assert.Single(orb.Entry).Block);
        Assert.Equal(15m, orb.Entry[0].Numbers["rangeMinutes"]);
        Assert.Equal(3, orb.ExitNumbers.Count);
        Assert.Empty(orb.OptionalExits);
    }

    [Fact]
    public void NothingReadsACombinationYet_TheRecipeCatalogIsAsItWas()
    {
        // Step 4 connects the blocks to the recipe reader; until then a recipe cannot name them.
        Assert.False(RuleCatalog.TryGet(BlockCatalog.RuleType, out _));
        Assert.Equal(["opening-range-breakout", "oversold-rebound", "no-trade"], RuleCatalog.All.Select(t => t.Name));
        Assert.Null(RecipeFile.Parse(Json(BlockCatalog.RuleType, new Dictionary<string, object>())).Recipe);
    }
}
