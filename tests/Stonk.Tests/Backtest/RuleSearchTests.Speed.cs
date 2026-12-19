using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Backtest.Search;
using Stonk.Core.Interfaces;
using Stonk.Core.Rules;

namespace Stonk.Tests.Backtest;

/// <summary>
/// Step 8 of docs/rule-blocks.md: the search made faster (the engine's screen before the
/// context, bars made once, entry signals counted first and shared) ranks and writes
/// recipes to the byte as before.
/// </summary>
public sealed partial class RuleSearchTests
{
    private static string RankingAndRecipeHash(SearchOutcome outcome)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(SearchReportWriter.FormatRanking(outcome).ReplaceLineEndings("\n"))
            .Concat(System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(SearchReportWriter.FormatRecipe(outcome, Stamp())).ReplaceLineEndings("\n")))
            .ToArray();
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
    }

    /// <summary>
    /// The structure search gives, to the byte, the ranking and the recipe it gave before step 8.
    /// The hashes were taken from the search at the end of step 7 (main at 7d7a902), on these
    /// settings and made-up bars, with line ends made <c>\n</c>. The recipe is kept to format 1,
    /// as the search wrote it then (step 9 made format 2 the structure search's own). Step 9 also
    /// reworded the no-trade reason of a choice format 1 cannot carry, which only "two-folds"
    /// has: its hash was taken again then (with the old sentence it is still aea84e23…).
    /// </summary>
    [Fact]
    public async Task Blocks_GiveTheSameRankingAndRecipe_AsTheSearchBeforeItWasMadeFaster()
    {
        var cases = new (string Name, Func<InMemoryMinuteBarSource> Data, SearchSettings Settings, string Expected)[]
        {
            ("planted", () => Planted(28), SmallBlocks(), "52947bf4d8b9bc82df08fb82a9feab91a412402bf338ab63f61b71bc1836be9f"),
            ("noise", () => Noise(25, seed: 5), SmallBlocks(seed: 4), "548c66475f61e9fe260523cdec7c349255e60fb5ede6d39b0358e755657e3d49"),
            ("two-folds", () => Planted(31), SmallBlocks(folds: 2, checkShare: 0.4m) with { Population = 12, Generations = 3 }, "84f8552cd489bf549511e20afeb3ad1cbf79736af099d474945dca61fb8c77b6"),
            ("three-blocks", () => Noise(28, seed: 9), SmallBlocks(seed: 7) with { MaxEntryBlocks = 3, MinTrades = 2 }, "d5413d535315fb197881cbe1230ffcc100d5229f123be20714682cb318c8cccf"),
            ("traps", () => Planted(30, trapDays: 6), SmallBlocks(seed: 21) with { Population = 20, Generations = 3 }, "c858d47385a9f43df90a722654e4f6eee087908cc422539320c49c81f7efc366")
        };

        var actual = new List<string>();
        foreach (var (name, data, settings, _) in cases)
        {
            actual.Add(name + "=" + RankingAndRecipeHash(await Search(data(), settings with { RecipeFormat = 1 })));
        }

        TestContext.Current.TestOutputHelper?.WriteLine(string.Join(Environment.NewLine, actual));
        Assert.Equal(cases.Select(c => c.Name + "=" + c.Expected), actual);
    }

    [Fact]
    public async Task Blocks_TheScreenAndTheEntryCount_ChangeNoRanking_AndTheCountSkipsBacktests()
    {
        foreach (var (data, settings) in new[] { (Noise(25, seed: 5), SmallBlocks(seed: 4)), (Planted(28), SmallBlocks(seed: 7) with { MaxEntryBlocks = 3 }) })
        {
            var fast = new RuleSearch(data, new AllDataSymbolsWatchlist(), Backtest(), settings with { ScreenEntries = true });
            var on = await fast.RunAsync(null, Ct);
            var off = await Search(data, settings with { ScreenEntries = false });
            Assert.Equal(SearchReportWriter.FormatRanking(off), SearchReportWriter.FormatRanking(on));
            Assert.Equal(SearchReportWriter.FormatRecipe(off, Stamp()), SearchReportWriter.FormatRecipe(on, Stamp()));
            Assert.Equal(off.BacktestsRun, on.BacktestsRun);

            // Some candidates had no bar to buy on, and were not run.
            TestContext.Current.TestOutputHelper?.WriteLine($"{fast.BacktestsWithoutSignal} of {on.BacktestsRun} backtests without a signal");
            Assert.InRange(fast.BacktestsWithoutSignal, 1, on.BacktestsRun - 1);
        }
    }

    [Fact]
    public async Task TheOldRuleTypes_WithTheEntryCount_GiveTheSameRanking()
    {
        // The old types count their entries too (on noise they nearly always have one).
        var data = Noise(25, seed: 3);
        var settings = Small(seed: 5) with { RuleTypes = [RuleCatalog.OversoldRebound, RuleCatalog.OpeningRangeBreakout], Population = 12, MinTrades = 2 };
        var fast = new RuleSearch(data, new AllDataSymbolsWatchlist(), Backtest(), settings);
        var on = await fast.RunAsync(null, Ct);
        var off = await Search(data, settings with { ScreenEntries = false });
        Assert.Equal(SearchReportWriter.FormatRanking(off), SearchReportWriter.FormatRanking(on));
        Assert.Equal(SearchReportWriter.FormatRecipe(off, Stamp()), SearchReportWriter.FormatRecipe(on, Stamp()));
        TestContext.Current.TestOutputHelper?.WriteLine($"{fast.BacktestsWithoutSignal} of {on.BacktestsRun} backtests without an entry");
    }
}
