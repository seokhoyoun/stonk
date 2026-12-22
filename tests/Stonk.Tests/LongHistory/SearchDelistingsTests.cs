using System.Text;
using System.Text.Json;
using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Backtest.LongHistory;
using Stonk.Backtest.Search;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;
using Stonk.Core.Strategies;

namespace Stonk.Tests.LongHistory;

/// <summary>
/// The search's delisting rule (docs/daily-base-search.md D4): a holding of a symbol whose bars ended before the end of
/// the daily folder and that is not listed today is worth 0 from the trading day after its last bar, in both engines,
/// with or without a KIND record; a halted one stays at the last close; no trade changes. Every price and code is made up.
/// </summary>
public sealed class SearchDelistingsTests : IDisposable
{
    private const string WithRecord = "900010"; // bars end, KIND has the delisting
    private const string NoRecord = "900020"; // bars end, no KIND record, not listed today
    private const string Halted = "900030"; // bars end, listed today
    private const string Resumed = "900040"; // no bar for a while, then trades to the end; not in today's list
    private static readonly string[] Trading = ["100010", "100020", "100030", "100040"];
    private static readonly string[] All = [WithRecord, NoRecord, Halted, Resumed, .. Trading];
    private static readonly HashSet<string> Listed = [Halted, .. Trading];

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-search-delistings-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Market(List<DateOnly> Days, InMemoryMinuteBarSource Minutes, DailyBarHistory Daily, IReadOnlyDictionary<DateOnly, IReadOnlyDictionary<string, int>> Ranks)
    {
        public RankedWatchlist Watch => new(Ranks, All.Length);
    }

    /// <summary>Weekdays; every symbol rises a little a night. <paramref name="trades"/> says whether a symbol has a bar on day i.</summary>
    private static Market Build(int count, Func<string, int, bool> trades, params string[] symbols)
    {
        var days = new List<DateOnly>();
        for (var d = new DateOnly(2024, 1, 1); days.Count < count; d = d.AddDays(1))
        {
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                days.Add(d);
            }
        }

        var minutes = new InMemoryMinuteBarSource();
        var daily = new Dictionary<DateOnly, IReadOnlyDictionary<string, DailyBar>>();
        var ranks = new Dictionary<DateOnly, IReadOnlyDictionary<string, int>>();
        for (var i = 0; i < count; i++)
        {
            var date = days[i];
            var bars = new Dictionary<string, DailyBar>(StringComparer.Ordinal);
            for (var s = 0; s < symbols.Length; s++)
            {
                if (!trades(symbols[s], i))
                {
                    continue;
                }

                var price = KrxTickSize.AlignDown((10_000m + 500m * s) * (1m + 0.004m * i + 0.002m * ((i * 7 + s * 3) % 5)));
                bars[symbols[s]] = new DailyBar(symbols[s], date, price, price, price, price, 1_000_000);
                minutes.Add(symbols[s], date, Enumerable.Range(0, 45).Append(385).Select(m => // each minute past the decision, and the close
                    new MinuteBar(symbols[s], date, new TimeOnly(9, 0).AddMinutes(m), price, price, price, price, 50_000)), MinuteBarFile.SourceSynthetic);
            }

            daily[date] = bars;
            ranks[date] = symbols.Select((x, s) => (x, s)).ToDictionary(p => p.x, p => p.s + 1, StringComparer.Ordinal);
        }

        return new Market(days, minutes, new DailyBarHistory(daily.Keys, d => daily.GetValueOrDefault(d)), ranks);
    }

    private static DelistingList Kind(Market market, int day) => new([new DelistingEvent(WithRecord, market.Days[day].AddDays(3))]);

    private static BacktestSettings Settings(Market market, int from, int to) => new()
    {
        InitialCash = 10_000_000m,
        From = market.Days[from],
        To = market.Days[to],
        Risk = new RiskConfig { MaxSingleOrderAmount = 10_000_000m, MaxDailyLoss = 1_000_000_000m, MaxPositionWeightPercent = 100m }
    };

    private static ITradingStrategy BuyAndHold(int positions) => BlockCatalog.Create(
        new BlockRuleSetting([new EntryBlockSetting(BlockCatalog.MfRank, new Dictionary<string, decimal> { ["topN"] = 20m })], new Dictionary<string, decimal>(), [])
        {
            Holding = new HoldingSetting(HoldingStyle.Open, new Dictionary<string, decimal> { ["decisionMinute"] = 30m, ["targetPositions"] = positions })
        },
        new RuleSettings(10_000_000m, new TimeOnly(9, 0), "r-d4"));

    private static Task<BacktestResult> Run(Market market, bool fast, int positions, SearchDelistings? rule, int from, int to) => fast
        ? DailyBacktest.RunAsync(market.Daily, market.Watch, Settings(market, from, to), BuyAndHold(positions), delistings: rule, cancellationToken: Ct)
        : new BacktestEngine(market.Minutes, market.Watch, Settings(market, from, to), market.Daily, delistings: rule).RunAsync(BuyAndHold(positions), Ct);

    /// <summary>Everything the rule could have changed by trading: signals, fills, sales, refusals, cash, equity and slots of every day.</summary>
    private static string Trades(BacktestResult r) => JsonSerializer.Serialize(new
    {
        r.Signals, r.Fills, r.Trades, r.RejectedOrders, r.HoldingIntervals, r.MinimumCash,
        Days = r.Days.Select(d => d with { LiquidationValue = null })
    });

    [Theory]
    [InlineData(WithRecord, false)]
    [InlineData(WithRecord, true)]
    [InlineData(NoRecord, false)]
    [InlineData(NoRecord, true)]
    public async Task ADelistedHolding_IsWorthZero_FromTheTradingDayAfterItsLastBar_InBothEngines(string symbol, bool fast)
    {
        // One symbol and later another, one slot: the delisted holding keeps the slot and the money to the end.
        const int last = 12;
        var market = Build(20, (s, i) => s == symbol ? i <= last : i >= 5, symbol, Trading[0]);
        var rule = SearchDelistings.FromHistory(market.Daily, Kind(market, last), Listed);
        var with = await Run(market, fast, positions: 1, rule, 0, 19);
        var without = await Run(market, fast, positions: 1, null, 0, 19);

        Assert.Equal(fast ? "daily" : "minute", with.Engine);
        Assert.Equal(symbol, Assert.Single(with.Fills).Symbol);
        Assert.Equal(Trades(without), Trades(with));
        for (var i = 0; i < 20; i++)
        {
            var day = with.Days[i];
            Assert.Equal(1, day.OpenPositions);
            if (i <= last)
            {
                Assert.Equal(without.Days[i].LiquidationValue, day.LiquidationValue);
                Assert.True(day.LiquidationValue > day.EndCash + 5_000_000m);
            }
            else
            {
                Assert.Equal(day.EndCash, day.LiquidationValue); // the holding adds exactly 0
                Assert.True(without.Days[i].LiquidationValue > day.EndCash + 5_000_000m);
            }
        }

        var stuck = Assert.Single(with.StuckHoldings!);
        Assert.Equal((symbol, market.Days[0], market.Days[last], true), (stuck.Symbol, stuck.BoughtOn!.Value, stuck.LastBar, stuck.Delisted));
        Assert.Equal(symbol == WithRecord ? market.Days[last].AddDays(3) : null, stuck.DelistedOn);
        Assert.Equal(without.Days[^1].LiquidationValue - with.Days[^1].LiquidationValue, stuck.LiquidationValue);
        Assert.Equal(0m, Assert.Single(with.EndingHoldings).LiquidationValue);
        Assert.Null(without.StuckHoldings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHaltedHolding_StaysAtItsLastClose_AndTheGatesOwnCount_GivesTheSameValues(bool fast)
    {
        var market = Build(20, (s, i) => s switch { WithRecord => i <= 8, NoRecord => i <= 12, Halted => i <= 10, _ => true }, WithRecord, NoRecord, Halted, Trading[0]);
        var list = Kind(market, 8);
        var with = await Run(market, fast, 4, SearchDelistings.FromHistory(market.Daily, list, Listed), 0, 19);
        var without = await Run(market, fast, 4, null, 0, 19);

        Assert.Equal(Trades(without), Trades(with));
        Assert.Equal([(WithRecord, true), (Halted, false), (NoRecord, true)], with.StuckHoldings!.Select(s => (s.Symbol, s.Delisted)));
        var halted = with.EndingHoldings.Single(h => h.Symbol == Halted);
        Assert.True(halted.LiquidationValue > 0m);
        Assert.Equal(without.EndingHoldings.Single(h => h.Symbol == Halted), halted);

        // The gate takes the delisted holdings off after the run (docs/long-history.md 2.5). Here KIND lacks one of them:
        // the gate keeps that one at the last close with a list, and calls it delisted without one.
        IReadOnlyList<StuckHolding> Gate(DelistingList? kind) => DelistedHoldings.Find(
            without,
            symbols => symbols.ToDictionary(s => s, s => market.Days.Last(d => market.Daily.RawDay(d)!.ContainsKey(s))),
            kind,
            Listed);
        Assert.Equal([true, false, false], Gate(list).Select(s => s.Delisted));
        var gate = Gate(null);
        Assert.All(with.Days.Zip(without.Days), d => Assert.Equal(d.Second.LiquidationValue - DelistedHoldings.Deduction(gate, d.Second.Date), d.First.LiquidationValue));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARunCutShort_DoesNotTakeASymbolWithLaterBars_ForDelisted(bool fast)
    {
        // Resumed has no bar on days 6-14 and trades again to the end; WithRecord trades to day 12.
        var market = Build(20, (s, i) => s switch { Resumed => i is < 6 or > 14, WithRecord => i <= 12, _ => true }, Resumed, WithRecord, Trading[0]);
        var rule = SearchDelistings.FromHistory(market.Daily, Kind(market, 12), Listed);
        Assert.Equal(WithRecord, Assert.Single(rule.Delisted).Symbol);

        // The end inside the pause, and on the delisted symbol's very last bar: nothing is worth 0 yet.
        foreach (var to in new[] { 10, 12 })
        {
            var with = await Run(market, fast, 3, rule, 0, to);
            var without = await Run(market, fast, 3, null, 0, to);
            Assert.Equal(without.Days.Select(d => d.LiquidationValue), with.Days.Select(d => d.LiquidationValue));
            Assert.Equal((Resumed, market.Days[5], false), Assert.Single(with.StuckHoldings!.Select(s => (s.Symbol, s.LastBar, s.Delisted))));
        }

        // One day later it is.
        var later = await Run(market, fast, 3, rule, 0, 13);
        Assert.Equal([(Resumed, false), (WithRecord, true)], later.StuckHoldings!.Select(s => (s.Symbol, s.Delisted)));
    }

    [Fact]
    public void WhoIsDelisted()
    {
        var end = new DateOnly(2024, 6, 28);
        var last = new DateOnly(2024, 3, 4);
        var list = new DelistingList([new DelistingEvent(WithRecord, last), new DelistingEvent(Halted, last.AddDays(-1)), new DelistingEvent(Trading[0], end)]);
        bool Delisted(string symbol, DateOnly lastBar, DelistingList? kind) =>
            new SearchDelistings(new Dictionary<string, DateOnly> { [symbol] = lastBar }, end, kind, Listed).Delisted.Count == 1;

        Assert.True(Delisted(WithRecord, last, list));
        Assert.True(Delisted(NoRecord, last, list)); // no record, not listed
        Assert.True(Delisted(NoRecord, last, null));
        Assert.False(Delisted(Halted, last, list)); // listed; its record is from before its last bar
        Assert.False(Delisted(Halted, last, null));
        Assert.True(Delisted(Trading[0], last, list)); // a record after the last bar, as the gate has it, listed or not
        Assert.False(Delisted(NoRecord, end, list)); // bars to the folder's end
    }

    // ---- through the search ----

    private static SearchSettings Search(int threads = 4) => new()
    {
        Seed = 3, Population = 14, Generations = 2, Folds = 1, MinTrades = 3, MinTradedDays = 2, MinTradedSymbols = 2, KeepPerType = 2,
        StallGenerations = 0, TimeLimit = null, Threads = threads, Blocks = true, Holding = true, BaselineTopN = All.Length
    };

    private static RecipeStamp Stamp() => new("d4", new DateTimeOffset(2026, 12, 22, 18, 0, 0, TimeSpan.FromHours(9)), new DateOnly(2026, 12, 23), new DateOnly(2027, 1, 5));

    private static RuleSearch Searcher(Market market, SearchDelistings? rule, SearchCheckpoint? checkpoint = null, int threads = 4) =>
        new(market.Minutes, market.Watch, Settings(market, 0, market.Days.Count - 1) with { From = null, To = null }, Search(threads), checkpoint, dailyBars: market.Daily, delistings: rule);

    private async Task<(SearchOutcome Outcome, string Everything, string Fingerprint)> RunSearch(Market market, SearchDelistings? rule, string name, int threads = 4)
    {
        var fingerprint = Searcher(market, rule).Fingerprint();
        var path = Path.Combine(_root, name, SearchCheckpoint.FileName);
        var checkpoint = SearchCheckpoint.Create(path, fingerprint);
        var outcome = await Searcher(market, rule, checkpoint, threads).RunAsync(null, Ct);
        checkpoint.Save();
        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(path, Ct));
        return (outcome, All3(outcome) + saved.RootElement.GetProperty("Entries").GetRawText(), fingerprint);
    }

    /// <summary>The ranking, the recipe and the report file, without the times.</summary>
    private static string All3(SearchOutcome outcome) =>
        SearchReportWriter.FormatRanking(outcome) + Encoding.UTF8.GetString(SearchReportWriter.FormatRecipe(outcome, Stamp())) +
        SearchReportWriter.FormatReport(outcome with { Elapsed = TimeSpan.Zero, SearchTime = TimeSpan.Zero }, Stamp(), listStuckHoldings: true);

    private const int SearchDays = 280;

    private static Market SearchMarket(bool delistings) => Build(
        SearchDays,
        (s, i) => s switch { WithRecord => !delistings || i <= 120, NoRecord => !delistings || i <= 118, Halted => i <= 116, _ => true },
        All);

    [Fact]
    public async Task WithoutADelistedSymbol_TheSearchIsTheSameToTheByte_WithTheRuleAndWithoutIt()
    {
        var market = SearchMarket(delistings: false); // a halted symbol, no delisted one
        var rule = SearchDelistings.FromHistory(market.Daily, new DelistingList([]), Listed);
        Assert.Empty(rule.Delisted);

        var without = await RunSearch(market, null, "without");
        var with = await RunSearch(market, rule, "with");
        Assert.NotEmpty(without.Outcome.Ranked);
        Assert.Equal(without.Everything, with.Everything);
        Assert.Equal(without.Fingerprint, with.Fingerprint);
    }

    [Fact]
    public async Task TheReportFile_ListsTheTopsStuckHoldings_TheConsoleTheRankingAndTheRecipe_OnlyCount()
    {
        var market = SearchMarket(delistings: true);
        var rule = SearchDelistings.FromHistory(market.Daily, Kind(market, 120), Listed);
        var (outcome, everything, fingerprint) = await RunSearch(market, rule, "rule");
        Assert.NotEqual(Searcher(market, null).Fingerprint(), fingerprint);

        // The planted buy-and-hold has all of them on the check part; put it first, so the table has something to say.
        var held = outcome.Baselines.Single(b => b.Name == SearchBaselines.BuyAndHold);
        Assert.Equal([(Halted, false), (NoRecord, true), (WithRecord, true)], held.Check!.StuckHoldings!.Select(s => (s.Symbol, s.Delisted)));
        var top = outcome.Ranked.Concat(outcome.Excluded).First() with { Check = held.Check };
        outcome = outcome with { Ranked = [top] };

        var directory = Path.Combine(_root, "report");
        var console = SearchReportWriter.WriteAll(directory, outcome, Stamp());
        var file = await File.ReadAllTextAsync(Path.Combine(directory, SearchReportWriter.ReportFile), Ct);
        const string counts = "확인 기간: 3개 = 상장폐지 0원 2개 (KIND 기록 있음 1개, KIND 기록 없음 1개) + 거래 정지 1개";
        Assert.Contains(counts, console, StringComparison.Ordinal);
        Assert.Contains(counts, file, StringComparison.Ordinal);
        Assert.Contains($"{NoRecord} | 상장폐지 0원 (KIND 기록 없음) | ", file, StringComparison.Ordinal);
        Assert.Contains($"{WithRecord} | 상장폐지 0원 | ", file, StringComparison.Ordinal);
        Assert.Contains($"{Halted} | 거래 정지 (마지막 종가) | ", file, StringComparison.Ordinal);

        var ranking = await File.ReadAllTextAsync(Path.Combine(directory, SearchReportWriter.RankingFile), Ct);
        var recipe = await File.ReadAllTextAsync(Path.Combine(directory, SearchReportWriter.RecipeFileName), Ct);
        Assert.Contains("\"delistedWithoutKindRecord\": 1", ranking, StringComparison.Ordinal);
        foreach (var text in new[] { console, ranking, recipe })
        {
            Assert.All(All, s => Assert.DoesNotContain(s, text, StringComparison.Ordinal));
        }

        // Another number of threads, or a resume from the saved state (the table comes from it), gives the same bytes.
        Assert.Equal(everything, (await RunSearch(market, rule, "one-thread", threads: 1)).Everything);
        var resumed = SearchCheckpoint.Open(Path.Combine(_root, "rule", SearchCheckpoint.FileName), fingerprint, out var start);
        Assert.Equal(CheckpointStart.Resumed, start);
        var again = Searcher(market, rule, resumed);
        Assert.StartsWith(All3(await again.RunAsync(null, Ct)), everything, StringComparison.Ordinal);
        Assert.True(again.BacktestsReused > 0);
    }

    [Fact]
    public async Task ARuleFromOtherData_StopsTheSearch()
    {
        var market = SearchMarket(delistings: true);
        var early = new SearchDelistings(new Dictionary<string, DateOnly> { [NoRecord] = market.Days[118] }, market.Days[^2], null, Listed);
        Assert.Contains("이릅니다", (await Assert.ThrowsAsync<InvalidOperationException>(() => Searcher(market, early).RunAsync(null, Ct))).Message, StringComparison.Ordinal);

        var other = new SearchDelistings(new Dictionary<string, DateOnly> { [NoRecord] = market.Days[100] }, market.Days[^1], null, Listed);
        Assert.Contains("서로 다른 자료", (await Assert.ThrowsAsync<InvalidOperationException>(() => Searcher(market, other).RunAsync(null, Ct))).Message, StringComparison.Ordinal);
    }
}
