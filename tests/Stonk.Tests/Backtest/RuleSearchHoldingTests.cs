using System.Text.Json;
using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Backtest.Search;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;
using Stonk.Core.Strategies;

namespace Stonk.Tests.Backtest;

/// <summary>
/// The search with the holding dimension (docs/holding-period.md 8, H10), on made-up prices only: the same seed gives
/// the same ranking, a resumed search the same bytes, noise gives no-trade, and each planted pattern is chosen by the
/// holding style that earns on it: a same-day pattern by same-day, an N-day pattern by days, a "hold only" pattern by a
/// holding that keeps what it bought, and a market that only rises by a planted baseline.
/// </summary>
public sealed partial class RuleSearchHoldingTests : IDisposable
{
    private const int SymbolCount = 10;
    private const int PreDays = 260;
    private const int PeriodDays = 300;
    private static readonly DateOnly FirstDay = new(2024, 1, 1);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-holding-search-{Guid.NewGuid():N}");

    public RuleSearchHoldingTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Symbol(int s) => (100_000 + s * 10).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static SearchSettings Settings(int seed = 3, int threads = 4, IReadOnlyList<string>? types = null, int symbols = SymbolCount) => new()
    {
        Seed = seed,
        Population = 20,
        Generations = 4,
        Folds = 1,
        CheckShare = 0.3m,
        MinTrades = 5,
        MinTradedDays = 3,
        MinTradedSymbols = 3,
        KeepPerType = 2,
        StallGenerations = 0,
        TimeLimit = null,
        Threads = threads,
        Blocks = true,
        Holding = true,
        BaselineTopN = symbols,
        RuleTypes = types
    };

    private static BacktestSettings Backtest(decimal cash = 10_000_000m) => new()
    {
        InitialCash = cash,
        Risk = new RiskConfig { MaxSingleOrderAmount = cash, MaxDailyLoss = 1_000_000_000_000m, MaxPositionWeightPercent = 100m }
    };

    private sealed record Market(InMemoryMinuteBarSource Minutes, DailyBarHistory Daily, RankedWatchlist Watchlist);

    private static List<DateOnly> Weekdays(int count)
    {
        var days = new List<DateOnly>();
        for (var day = FirstDay; days.Count < count; day = day.AddDays(1))
        {
            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                days.Add(day);
            }
        }

        return days;
    }

    private static decimal Tick(decimal price) => KrxTickSize.AlignDown(Math.Max(price, 1_000m));

    /// <summary>
    /// A market of <paramref name="symbols"/> symbols: <see cref="PreDays"/> days of daily bars only (the lookback), then
    /// <see cref="PeriodDays"/> days with minute bars too. <paramref name="day"/> gives each symbol-day's open and close
    /// from the previous close; the minute bars (every 5 minutes) go straight from the open to the close unless
    /// <paramref name="intraday"/> gives them. Feed rank s + 1 for symbol s every day.
    /// </summary>
    private static Market Build(
        Func<int, int, decimal, (decimal Open, decimal Close)> day,
        Func<string, DateOnly, decimal, decimal, int, List<MinuteBar>>? intraday = null,
        int symbols = SymbolCount)
    {
        var dates = Weekdays(PreDays + PeriodDays);
        var minutes = new InMemoryMinuteBarSource();
        var daily = new Dictionary<DateOnly, Dictionary<string, DailyBar>>();
        var ranks = new Dictionary<DateOnly, IReadOnlyDictionary<string, int>>();
        var close = Enumerable.Range(0, symbols).Select(s => 10_000m + 500m * s).ToArray();
        for (var d = 0; d < dates.Count; d++)
        {
            var date = dates[d];
            var bars = new Dictionary<string, DailyBar>(StringComparer.Ordinal);
            for (var s = 0; s < symbols; s++)
            {
                var (open, end) = day(s, d, close[s]);
                open = Tick(open);
                end = Tick(end);
                var path = d < PreDays ? null : intraday?.Invoke(Symbol(s), date, open, end, s) ?? Straight(Symbol(s), date, open, end);
                var high = path?.Max(b => b.High) ?? Math.Max(open, end);
                var low = path?.Min(b => b.Low) ?? Math.Min(open, end);
                bars[Symbol(s)] = new DailyBar(Symbol(s), date, open, high, low, end, 1_000_000);
                if (path is not null)
                {
                    minutes.Add(Symbol(s), date, path, MinuteBarFile.SourceSynthetic);
                }

                close[s] = end;
            }

            daily[date] = bars;
            ranks[date] = Enumerable.Range(0, symbols).ToDictionary(Symbol, s => s + 1, StringComparer.Ordinal);
        }

        var history = new DailyBarHistory(daily.Keys, d => daily.TryGetValue(d, out var b) ? b : null);
        return new Market(minutes, history, new RankedWatchlist(ranks, symbols));
    }

    private static List<MinuteBar> Straight(string symbol, DateOnly date, decimal open, decimal close)
    {
        const int count = 78; // 09:00 to 15:25, every 5 minutes
        var bars = new List<MinuteBar>(count);
        var previous = open;
        for (var i = 0; i < count; i++)
        {
            var next = i == count - 1 ? close : Tick(open + (close - open) * (i + 1) / count);
            bars.Add(new MinuteBar(symbol, date, new TimeOnly(9, 0).AddMinutes(5 * i), previous, Math.Max(previous, next), Math.Min(previous, next), next, 50_000));
            previous = next;
        }

        return bars;
    }

    private static double Noise(int s, int d, int salt)
    {
        // A fixed pseudo-random number in [-1, 1) per symbol, day and salt.
        var x = unchecked((uint)(s * 73_856_093 ^ d * 19_349_663 ^ salt * 83_492_791));
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        return x / (double)uint.MaxValue * 2.0 - 1.0;
    }

    private static async Task<SearchOutcome> Search(Market market, SearchSettings settings, decimal cash = 10_000_000m) =>
        await new RuleSearch(market.Minutes, market.Watchlist, Backtest(cash), settings, dailyBars: market.Daily).RunAsync(null, Ct);

    private static RecipeStamp Stamp() => new("holding-search-test", new DateTimeOffset(2026, 12, 20, 18, 0, 0, TimeSpan.FromHours(9)), new DateOnly(2026, 12, 21), new DateOnly(2027, 1, 3));

    // ---- the markets ----

    /// <summary>A random walk with no drift: nothing in it earns.</summary>
    private static Market Noisy(int salt) => Build((s, d, previous) =>
    {
        var open = previous * (decimal)(1 + 0.006 * Noise(s, d, salt));
        return (open, open * (decimal)(1 + 0.012 * Noise(s, d, salt + 1)));
    });

    /// <summary>Every symbol rises about 0.4% a night, alike, and does not move in the day.</summary>
    private static Market RisingMarket() => Build((_, d, previous) =>
    {
        var open = previous * (decimal)(1.005 + 0.004 * Noise(0, d, 5));
        return (open, open);
    });

    /// <summary>The five best ranked symbols rise 0.4% a night, the other five fall as much: holding the best only earns.</summary>
    private static Market HoldOnly() => Build((s, d, previous) =>
    {
        var drift = s < 5 ? 1.005 : 0.995;
        var open = previous * (decimal)(drift + 0.004 * Noise(d, s < 5 ? 0 : 1, 7));
        return (open, open);
    });

    /// <summary>
    /// Every 60 days per symbol (staggered): a gap up of 8% at the open; then 40 days that each rise during the day, by
    /// a rate that changes a lot from one turn to the next (0.1% to 1.5% a day); then a fall at the open to a little
    /// under where the turn began, and quiet days. Holding on loses; buying the gap and holding a fixed number of days
    /// earns the rises; a take-profit either sells a fast turn early or waits a slow one into the fall.
    /// </summary>
    private static Market NDays() => Build((s, d, previous) =>
    {
        var phase = (d + s * 6) % 60;
        var turn = (d + s * 6) / 60;
        var rise = 0.001 + 0.007 * (Noise(s, turn, 17) + 1.0);
        var grown = 1.0;
        for (var i = 0; i < 40; i++)
        {
            grown *= 1.0 + rise; // not Math.Pow: the same bits on every runtime
        }

        var fall = (decimal)(0.97 / 1.08 / grown);
        var quiet = (decimal)(1.0 + 0.001 * Noise(s, d, 13));
        return phase switch
        {
            0 => (previous * 1.08m, previous * 1.08m),
            <= 40 => (previous, previous * (decimal)(1.0 + rise)),
            41 => (previous * fall, previous * fall),
            _ => (previous * quiet, previous * quiet)
        };
    });

    /// <summary>
    /// Each day the same quiet first five minutes, a 4% climb until minute 240, and back to the same open the next day:
    /// buying the break of the opening range and selling the same day wins; holding over night loses the gap down.
    /// </summary>
    private static Market SameDay() => Build(
        (s, _, _) => (10_000m + 500m * s, (10_000m + 500m * s) * 1.04m),
        (symbol, date, open, close, s) =>
        {
            const decimal tick = 10m;
            decimal Price(int minute) => minute switch
            {
                < 5 => open + tick * ((minute + s) % 3 - 1),
                < 240 => open + tick * 2 + (close - open - tick * 2) * (minute - 5) / 235m,
                _ => close
            };
            var bars = new List<MinuteBar>();
            for (var minute = 0; minute < 245; minute++)
            {
                var o = Tick(Price(minute));
                var c = Tick(Price(minute + 1));
                bars.Add(new MinuteBar(symbol, date, new TimeOnly(9, 0).AddMinutes(minute), o, Math.Max(o, c), Math.Min(o, c), c, 50_000));
            }

            bars.Add(new MinuteBar(symbol, date, new TimeOnly(15, 25), close, close, close, close, 50_000));
            return bars;
        });

    /// <summary>
    /// Noise with days that move inside: every symbol-day wanders from its open to its close in 78 five-minute bars, with
    /// the volume up and down, so the minute blocks (RSI, VWAP, the opening range, a volume surge) answer on some bars.
    /// </summary>
    private static Market Choppy(int salt) => Build(
        (s, d, previous) =>
        {
            var open = previous * (decimal)(1 + 0.01 * Noise(s, d, salt));
            return (open, open * (decimal)(1 + 0.02 * Noise(s, d, salt + 1)));
        },
        (symbol, date, open, close, s) =>
        {
            const int count = 78;
            var bars = new List<MinuteBar>(count);
            var previous = open;
            var day = date.DayNumber;
            for (var i = 0; i < count; i++)
            {
                var drift = open + (close - open) * (i + 1) / count;
                var next = i == count - 1 ? close : Tick(drift * (decimal)(1 + 0.006 * Noise(s, day * 100 + i, salt + 2)));
                var high = Tick(Math.Max(previous, next) * (decimal)(1 + 0.002 * Math.Abs(Noise(s, day * 100 + i, salt + 3))));
                var low = Tick(Math.Min(previous, next) * (decimal)(1 - 0.002 * Math.Abs(Noise(s, day * 100 + i, salt + 4))));
                var volume = 20_000L + (long)(30_000 * (1 + Noise(s, day * 100 + i, salt + 5)));
                bars.Add(new MinuteBar(symbol, date, new TimeOnly(9, 0).AddMinutes(5 * i), previous, Math.Max(high, Math.Max(previous, next)), Math.Min(low, Math.Min(previous, next)), next, volume));
                previous = next;
            }

            return bars;
        });

    // ---- the method ----

    [Fact]
    public async Task TheSameSeed_GivesTheSameRanking_WhateverTheNumberOfThreads()
    {
        var market = NDays();
        var first = await Search(market, Settings(seed: 5, threads: 4));
        var second = await Search(market, Settings(seed: 5, threads: 1));

        Assert.NotEmpty(first.Ranked);
        Assert.Equal(SearchReportWriter.FormatRanking(first), SearchReportWriter.FormatRanking(second));
        Assert.Equal(SearchReportWriter.FormatRecipe(first, Stamp()), SearchReportWriter.FormatRecipe(second, Stamp()));
    }

    [Fact]
    public async Task EveryCandidate_IsAValidCombination_TheStylesAreAllTried_AndTheBaselinesAreThere()
    {
        var outcome = await Search(NDays(), Settings(seed: 5));

        var styles = outcome.FoldStructures.Select(f => f.Structure.Contains('@', StringComparison.Ordinal) ? f.Structure[(f.Structure.IndexOf('@') + 1)..] : "same-day").Distinct().Order().ToList();
        Assert.Equal(["days", "open", "rebalance", "same-day"], styles);
        Assert.All(outcome.Ranked.Concat(outcome.Excluded), c => Assert.Null(BlockCatalog.Check(c.Blocks!)));

        // The planted baselines: tried in the first generation (counted in N) and reported on the check part.
        Assert.Equal([SearchBaselines.BuyAndHold, SearchBaselines.MonthlyRebalance, SearchBaselines.MagicFormula], outcome.Baselines.Select(b => b.Name));
        Assert.All(outcome.Baselines, b => Assert.NotNull(b.Check));
        var report = SearchReportWriter.FormatReport(outcome, Stamp());
        Assert.Contains("기준 후보", report, StringComparison.Ordinal);
        Assert.Contains("현금으로 있기", report, StringComparison.Ordinal);
        Assert.Contains("연 환산", report, StringComparison.Ordinal);
        Assert.Contains("목표 ", report, StringComparison.Ordinal);
        Assert.Contains("긴 과거 관문", report, StringComparison.Ordinal);

        // The months: the held-back stretch is the last 6 calendar months, every window starts on a month's first trading day.
        Assert.True(outcome.HoldoutFrom.Day <= 3 && outcome.HoldoutFrom.Month != outcome.Folds[0].CheckTo.Month, $"{outcome.HoldoutFrom}");
        Assert.NotEqual(outcome.Folds[0].CheckFrom.Month, outcome.Folds[0].SearchTo.Month);

        // Some candidates ran on the fast daily engine, some on the minute engine.
        using var ranking = JsonDocument.Parse(SearchReportWriter.FormatRanking(outcome));
        var engines = ranking.RootElement.GetProperty("ranked").EnumerateArray().Concat(ranking.RootElement.GetProperty("excluded").EnumerateArray())
            .Select(c => c.GetProperty("search").GetProperty("engine").GetString()).Distinct().ToList();
        Assert.Contains("daily", engines);
    }

    [Fact]
    public async Task ASearchCutOff_AndResumed_GivesTheSameRankingToTheByte()
    {
        var market = NDays();
        var settings = Settings(seed: 5);
        var whole = await Search(market, settings);
        var path = Path.Combine(_root, "resume", SearchCheckpoint.FileName);
        var fingerprint = new RuleSearch(market.Minutes, market.Watchlist, Backtest(), settings, dailyBars: market.Daily).Fingerprint();

        using (var cut = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            var generations = 0;
            var search = new RuleSearch(market.Minutes, market.Watchlist, Backtest(), settings, SearchCheckpoint.Open(path, fingerprint, out _), dailyBars: market.Daily);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search.RunAsync(
                e =>
                {
                    if (e.Kind == SearchEventKind.GenerationDone && ++generations == 2)
                    {
                        cut.Cancel();
                    }
                },
                cut.Token));
        }

        var resumed = SearchCheckpoint.Open(path, fingerprint, out var start);
        Assert.Equal(CheckpointStart.Resumed, start);
        var rest = new RuleSearch(market.Minutes, market.Watchlist, Backtest(), settings with { Threads = 1 }, resumed, dailyBars: market.Daily);
        var outcome = await rest.RunAsync(null, Ct);

        Assert.True(rest.BacktestsReused > 0);
        Assert.Equal(SearchReportWriter.FormatRanking(whole), SearchReportWriter.FormatRanking(outcome));
        Assert.Equal(SearchReportWriter.FormatRecipe(whole, Stamp()), SearchReportWriter.FormatRecipe(outcome, Stamp()));
    }

    [Fact]
    public async Task WithTheFastInterpreter_EveryBacktestOfTheSearch_IsTheReferenceInterpreters_ToTheByte()
    {
        // Issue #129: with a holding the search now runs the fast interpreter (FastBlockRule) and skips the bars on which
        // it surely makes no signal. Every backtest it saves, the ranking and the recipe must be what the reference
        // interpreter (BlockRule, on every bar) gives.
        var markets = new[] { Choppy(41), NDays() };
        for (var m = 0; m < markets.Length; m++)
        {
            var market = markets[m];
            var settings = Settings(seed: 9) with { Population = 16, Generations = 3 };
            var fingerprint = new RuleSearch(market.Minutes, market.Watchlist, Backtest(), settings, dailyBars: market.Daily).Fingerprint();
            async Task<(SearchOutcome Outcome, string Backtests)> Run(bool screen, string name)
            {
                var path = Path.Combine(_root, name, SearchCheckpoint.FileName);
                var checkpoint = SearchCheckpoint.Create(path, fingerprint);
                var outcome = await new RuleSearch(market.Minutes, market.Watchlist, Backtest(), settings with { ScreenEntries = screen }, checkpoint, dailyBars: market.Daily)
                    .RunAsync(null, Ct);
                checkpoint.Save();
                using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(path, Ct));
                var entries = saved.RootElement.GetProperty("Entries").EnumerateArray()
                    .Select(e => e.GetRawText())
                    .Order(StringComparer.Ordinal)
                    .ToList();
                return (outcome, string.Join("\n", entries));
            }

            var fast = await Run(screen: true, $"fast-{m}");
            var reference = await Run(screen: false, $"reference-{m}");

            Assert.Equal(reference.Backtests, fast.Backtests);
            Assert.Equal(SearchReportWriter.FormatRanking(reference.Outcome), SearchReportWriter.FormatRanking(fast.Outcome));
            Assert.Equal(SearchReportWriter.FormatRecipe(reference.Outcome, Stamp()), SearchReportWriter.FormatRecipe(fast.Outcome, Stamp()));

            // The comparison is not empty: many backtests, among them minute-engine ones that held, same-day and over night.
            var backtests = fast.Backtests.Split('\n').Select(e => JsonDocument.Parse(e).RootElement).ToList();
            var held = backtests
                .Where(e => e.GetProperty("Result").GetProperty("Engine").GetString() == "minute" && e.GetProperty("Result").GetProperty("HoldingIntervals").GetInt32() > 0)
                .Select(e => e.GetProperty("Candidate").GetString()!)
                .ToList();
            TestContext.Current.TestOutputHelper?.WriteLine($"market {m}: {backtests.Count} backtests, {held.Count} minute-engine ones with a holding");
            Assert.True(backtests.Count >= 40, $"only {backtests.Count} backtests compared");
            Assert.Contains(held, c => c.EndsWith("|holding=same-day", StringComparison.Ordinal) || !c.Contains("|holding=", StringComparison.Ordinal));
            Assert.Contains(held, c => c.Contains("|holding=days", StringComparison.Ordinal) || c.Contains("|holding=open", StringComparison.Ordinal) || c.Contains("|holding=rebalance", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void TheFingerprint_CoversTheHoldingDimension_AndTheDailyBars()
    {
        var market = NDays();
        string Of(SearchSettings settings, DailyBarHistory? daily) =>
            new RuleSearch(market.Minutes, market.Watchlist, Backtest(), settings, dailyBars: daily).Fingerprint();

        var holding = Of(Settings(), market.Daily);
        Assert.NotEqual(holding, Of(Settings() with { Holding = false }, market.Daily));
        Assert.NotEqual(holding, Of(Settings() with { HoldoutMonths = 7 }, market.Daily));
        Assert.NotEqual(holding, Of(Settings(), RisingMarket().Daily));
        Assert.Equal(holding, Of(Settings() with { Threads = 1 }, market.Daily));

        // Without the holding dimension the daily bars are not read.
        Assert.Equal(Of(Settings() with { Holding = false }, market.Daily), Of(Settings() with { Holding = false }, null));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task OnNoise_TheRecipeIsAlwaysNoTrade(int salt)
    {
        var outcome = await Search(Noisy(salt), Settings(seed: salt));

        Assert.Null(outcome.Chosen);
        Assert.Null(SearchReportWriter.RuleToWrite(outcome));
        var recipe = RecipeFile.Parse(SearchReportWriter.FormatRecipe(outcome, Stamp()), acceptHoldingFormat: true);
        Assert.Equal(RuleCatalog.NoTrade, recipe.Recipe!.RuleType);
    }

    // ---- each pattern is chosen by its own holding style ----

    [Fact]
    public async Task ASameDayPattern_IsChosenWithASameDayHolding_AndWrittenAsFormat2()
    {
        var outcome = await Search(SameDay(), Settings(types: [BlockCatalog.OpeningRangeBreakout, BlockCatalog.GapUp, BlockCatalog.MfRank]) with { Population = 24, Generations = 6 });

        var chosen = Assert.IsType<SearchCandidate>(outcome.Chosen);
        Assert.True(chosen.Blocks!.Holding is null or { Kind: HoldingStyle.SameDay }, SearchReportWriter.FormatReport(outcome, Stamp()));
        var rule = Assert.IsType<RecipeRule>(SearchReportWriter.RuleToWrite(outcome));
        Assert.Equal(chosen.Blocks.Holding is null ? RecipeFile.BlocksFormatVersion : RecipeFile.HoldingFormatVersion, rule.FormatVersion);
        Assert.NotNull(RecipeFile.Parse(SearchReportWriter.FormatRecipe(outcome, Stamp()), acceptHoldingFormat: true).Recipe);
    }

    [Fact]
    public async Task AnNDayPattern_IsChosenWithADaysHolding_AndWrittenAsFormat3()
    {
        // A search of 48 x 8 with gap-up as the only entry block: maxHoldDays is drawn evenly from 1 to 250 as any other
        // number (docs/holding-period.md 8.1), so a small search needs a seed that reaches 40 days or fewer.
        var outcome = await Search(NDays(), Settings(seed: 4, types: [BlockCatalog.GapUp]) with { Population = 48, Generations = 8 });

        var chosen = Assert.IsType<SearchCandidate>(outcome.Chosen);
        Assert.True(chosen.Blocks!.Holding is { Kind: HoldingStyle.Days, MaxHoldDays: <= 40 }, SearchReportWriter.FormatReport(outcome, Stamp()));
        var recipe = RecipeFile.Parse(SearchReportWriter.FormatRecipe(outcome, Stamp()), acceptHoldingFormat: true).Recipe!;
        Assert.Equal(RecipeFile.HoldingFormatVersion, recipe.FormatVersion);
        Assert.Equal(HoldingStyle.Days, recipe.Blocks!.Holding!.Kind);
        Assert.Equal(RuleSearch.KeyOf(chosen.Blocks), RuleSearch.KeyOf(recipe.Blocks));
    }

    [Fact]
    public async Task AHoldOnlyPattern_IsChosenWithAnOpenHolding()
    {
        var outcome = await Search(HoldOnly(), Settings(types: [BlockCatalog.MfRank, BlockCatalog.Momentum, BlockCatalog.GapUp]) with { Population = 24, Generations = 6 });

        // A holding that keeps what it bought: open, or a rebalance or a day limit that never sells in the check part.
        var chosen = Assert.IsType<SearchCandidate>(outcome.Chosen);
        var report = SearchReportWriter.FormatReport(outcome, Stamp());
        Assert.True(chosen.Blocks!.Holding is { IsMultiDay: true }, report);
        Assert.Equal(chosen.Check!.Days, chosen.Check.HeldDays);
        Assert.True(chosen.Check.HoldingIntervals <= chosen.Check.HeldSymbols, report); // nothing sold and bought again
        Assert.Null(chosen.Baseline); // the baselines buy the falling half too

        // Nothing sold: zero closed trades, yet the holdings count toward the minimum, and the report says so.
        Assert.True(chosen.Check.OpenIntervals > 0, report);
        Assert.Contains("(끝난 매도만)", report, StringComparison.Ordinal);
        Assert.Contains($"보유 중 {chosen.Check.OpenIntervals}개", report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMarketThatOnlyRises_IsChosenByABaseline_NotByMoreBlocks()
    {
        // Daily blocks only, so every multi-day candidate runs on the same engine, and money enough that whole shares
        // leave no difference the ranking sees (0.001 %p): every way of holding the rising market then has the same score.
        var outcome = await Search(RisingMarket(), Settings(types: [BlockCatalog.MfRank, BlockCatalog.Momentum, BlockCatalog.AboveMovingAverage]), cash: 1_000_000_000m);

        var chosen = Assert.IsType<SearchCandidate>(outcome.Chosen);
        Assert.True(chosen.Baseline is not null, SearchReportWriter.FormatReport(outcome, Stamp()));
        Assert.Single(chosen.Blocks!.Entry);
        Assert.Contains(outcome.Baselines, b => b.Name == chosen.Baseline && b.Rank == 1);
    }
}
