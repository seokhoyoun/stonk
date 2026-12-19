using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Backtest.Search;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;
using Stonk.Core.Trading;
using Stonk.Tests.Backtest;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.Virtual;

/// <summary>
/// Step 9 of docs/rule-blocks.md: the format 2 recipe the structure search writes, through
/// the live loop's virtual fills (DryRun) and through the backtest, on the same made-up
/// day: the same orders and fills, as in step 4's tests.
/// </summary>
public sealed partial class VirtualFillTests
{
    /// <summary>Tuesday's close from the same made-up day the backtest reads.</summary>
    private sealed class DayBeforeClose(IReadOnlyDictionary<string, List<MinuteBar>> tuesday) : IPreviousCloseProvider
    {
        public decimal? GetPreviousClose(string symbol, DateOnly today) =>
            today == Wednesday && tuesday.TryGetValue(symbol, out var bars) ? bars[^1].Close : null;
    }

    [Fact]
    public async Task ARecipeTheSearchWrote_GivesTheSameOrdersAndFills_InTheBacktestAndInVirtualFills()
    {
        // The search's choice is a gap-down block: a combination only format 2 carries.
        var (data, outcome, _) = await RuleSearchTests.PlantedBlockSearchAsync();
        Assert.Equal(BlockCatalog.GapDown, outcome.Chosen!.Structure);
        var stamp = new RecipeStamp("search-blocks-1", new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.FromHours(9)), Wednesday, Wednesday.AddDays(13));
        var path = Path.Combine(_root, "recipe.json");
        File.WriteAllBytes(path, SearchReportWriter.FormatRecipe(outcome, stamp));
        var recipe = RecipeFile.Read(path).Recipe!;
        Assert.Equal((RecipeFile.BlocksFormatVersion, BlockCatalog.RuleType), (recipe.FormatVersion, recipe.RuleType));

        // A held-back day and the day before it, moved to Tuesday and Wednesday: the first such day the recipe buys on more than once.
        const decimal cash = 10_000_000m;
        var settings = new BacktestSettings { InitialCash = cash, FlattenAt = new TimeOnly(15, 15), From = Wednesday, To = Wednesday };
        var dates = data.ListDates().ToList();
        string[] symbols = [.. data.ListSymbols(outcome.HoldoutFrom)];
        Dictionary<string, List<MinuteBar>> Moved(DateOnly from, DateOnly to) =>
            symbols.ToDictionary(s => s, s => data.TryRead(from, s)!.Bars.Select(b => b with { Date = to }).ToList());

        Dictionary<string, List<MinuteBar>>? today = null;
        Dictionary<string, List<MinuteBar>>? tuesday = null;
        BacktestResult? backtest = null;
        for (var i = dates.IndexOf(outcome.HoldoutFrom); i < dates.Count && backtest is null; i++)
        {
            var (before, moved) = (Moved(dates[i - 1], Tuesday), Moved(dates[i], Wednesday));
            var source = new InMemoryMinuteBarSource();
            foreach (var symbol in symbols)
            {
                source.Add(symbol, Tuesday, before[symbol]).Add(symbol, Wednesday, moved[symbol]);
            }

            var result = await new BacktestEngine(source, new FixedWatchlist(symbols), settings)
                .RunAsync(recipe.CreateRule(RuleSettings.FromRisk(new RiskConfig())), Ct);
            if (result.Fills.Count(f => f.Side == OrderSide.Buy) >= 2)
            {
                (today, tuesday, backtest) = (moved, before, result);
            }
        }

        Assert.NotNull(backtest);

        // The live loop in DryRun, reading the same file.
        var logs = new LogCollector();
        var useLog = new LateUseLog();
        using var loop = LiveLoop.Create(this, RecipeRule(path, OrderSubmissionGate.DryRun, logs, useLog), OrderSubmissionGate.DryRun, symbols,
            start: (9, 0), cash: cash, previousClose: new DayBeforeClose(tuesday!));
        useLog.Target = loop.Orders.Virtual;
        foreach (var symbol in symbols)
        {
            loop.Bars.Today[symbol] = today![symbol];
        }

        await loop.RunUntilAsync(15, 30, 30);
        loop.Time.SetKst(2026, 12, 16, 15, 45);
        var day = loop.Orders.Virtual!.CloseDayIfOver();

        Assert.NotNull(day);
        Assert.Empty(loop.Orders.Broker.Orders); // nothing real
        Assert.Equal(
            backtest.Signals.Select(s => (s.Symbol, s.Side, s.Quantity, s.Date.ToDateTime(s.Time))),
            loop.Orders.Journal.Signals.Select(s => (s.Symbol, s.Side, s.Quantity, s.GeneratedAt.ToOffset(TimeSpan.FromHours(9)).DateTime)));
        Assert.All(loop.Orders.Ledger.Orders.Where(o => o.Purpose == OrderPurpose.Signal),
            o => Assert.StartsWith(o.Side == OrderSide.Buy ? "recipe search-blocks-1 (blocks): gap-down" : "recipe search-blocks-1 (blocks): ", o.Reason, StringComparison.Ordinal));
        Assert.Equal(
            backtest.Fills.Select(f => (f.Symbol, f.Side, f.Time, f.SignalTime, f.Quantity, f.ReferencePrice, f.Price, f.Commission, f.Tax, f.CashAfter)),
            day.Fills.Select(f => (f.Symbol, f.Side, f.Time, f.SignalTime, f.Quantity, f.ReferencePrice, f.Price, f.Commission, f.Tax, f.CashAfter)));
        Assert.Equal(backtest.Trades.Sum(t => t.NetPnL), day.RealizedPnL);
        Assert.Equal(backtest.Days[0].EndCash, day.EndCash);
        Assert.Empty(day.PositionsLeft);

        // The day's virtual result names the file the search wrote, by its hash (what the server check looks for).
        var used = Assert.Single(day.Recipes!);
        Assert.Equal(("search-blocks-1", recipe.Sha256, BlockCatalog.RuleType), (used.Id, used.Sha256, used.RuleType));
        var written = Stonk.Worker.Virtual.VirtualAccount.ReadResult(loop.Orders.Virtual.ResultPath(Wednesday)!);
        Assert.Equal(recipe.Sha256, Assert.Single(written.Recipes!).Sha256);
    }
}
