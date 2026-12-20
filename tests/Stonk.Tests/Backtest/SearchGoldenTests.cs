using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Backtest.Search;
using Stonk.Backtest.Synthetic;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Strategies;

namespace Stonk.Tests.Backtest;

/// <summary>
/// Issue #129: the search was made faster (the longest backtests first, the fast interpreter for holding candidates,
/// bars held as struct arrays) and must give the same results to the byte. Three searches with a fixed seed on
/// made-up prices, read through <see cref="PreloadedMinuteBarSource"/> as the command does: the ranking file, the
/// recipe and every backtest the checkpoint saved are hashed and compared with the hashes the search gave before the
/// change (v0.36.1, commit 944f9ab). A changed hash means a changed result: find out why before changing the number.
/// </summary>
public sealed class SearchGoldenTests : IDisposable
{
    private static readonly string[] Symbols = ["010000", "010100", "010200", "010300", "010400", "010500"];

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-search-golden-{Guid.NewGuid():N}");

    public SearchGoldenTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RecipeStamp Stamp() => new("golden", new DateTimeOffset(2026, 12, 20, 18, 0, 0, TimeSpan.FromHours(9)), new DateOnly(2026, 12, 21), new DateOnly(2027, 1, 3));

    private static BacktestSettings Backtest() => new()
    {
        InitialCash = 10_000_000m,
        Risk = new RiskConfig { MaxSingleOrderAmount = 1_000_000m, MaxDailyLoss = 1_000_000_000m, MaxPositionWeightPercent = 100m }
    };

    /// <summary><see cref="SyntheticBarGenerator"/>'s noise, each symbol-day moved up or down a little so days gap.</summary>
    private static InMemoryMinuteBarSource Minutes(int days)
    {
        var source = new InMemoryMinuteBarSource();
        var settings = new SyntheticDataSettings { Seed = 42, Symbols = Symbols, From = new DateOnly(2025, 1, 6), Days = days };
        foreach (var (date, symbol, bars) in SyntheticBarGenerator.Generate(settings))
        {
            var ticks = (date.DayNumber * 7 + symbol[3] * 13) % 41 - 20;
            source.Add(symbol, date, bars.Select(b => b with
            {
                Open = Step(b.Open, ticks),
                High = Step(b.High, ticks),
                Low = Step(b.Low, ticks),
                Close = Step(b.Close, ticks)
            }), MinuteBarFile.SourceSynthetic);
        }

        return source;
    }

    private static decimal Step(decimal price, int ticks) =>
        ticks >= 0 ? KrxTickSize.StepUp(price, ticks) : KrxTickSize.StepDown(price, -ticks);

    /// <summary>Each day's minute bars folded into one daily bar, as the command does for a day without data.go.kr's.</summary>
    private static DailyBarHistory Daily(IMinuteBarSource minutes)
    {
        var days = minutes.ListDates().ToDictionary(
            d => d,
            d => (IReadOnlyDictionary<string, DailyBar>)minutes.ListSymbols(d)
                .Select(s => minutes.TryRead(d, s)!.Bars)
                .ToDictionary(
                    b => b[0].Symbol,
                    b => new DailyBar(b[0].Symbol, d, b[0].Open, b.Max(x => x.High), b.Min(x => x.Low), b[^1].Close, b.Sum(x => x.Volume)),
                    StringComparer.Ordinal));
        return new DailyBarHistory(days.Keys, d => days.TryGetValue(d, out var bars) ? bars : null);
    }

    private async Task<string> HashOf(string name, IMinuteBarSource raw, SearchSettings settings, bool daily)
    {
        // The bars as the command holds them.
        var bars = PreloadedMinuteBarSource.Load(raw, null, null);
        var watchlist = new AllDataSymbolsWatchlist();
        var dailyBars = daily ? Daily(raw) : null;
        var path = Path.Combine(_root, name, SearchCheckpoint.FileName);
        var checkpoint = SearchCheckpoint.Create(path, "golden");
        var outcome = await new RuleSearch(bars, watchlist, Backtest(), settings, checkpoint, dailyBars: dailyBars).RunAsync(null, Ct);
        checkpoint.Save();

        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(path, Ct));
        var backtests = saved.RootElement.GetProperty("Entries").EnumerateArray().Select(e => e.GetRawText()).Order(StringComparer.Ordinal).ToList();
        var text = new StringBuilder()
            .Append(SearchReportWriter.FormatRanking(outcome).ReplaceLineEndings("\n"))
            .Append('\n')
            .Append(Encoding.UTF8.GetString(SearchReportWriter.FormatRecipe(outcome, Stamp())).ReplaceLineEndings("\n"))
            .Append('\n')
            .AppendJoin('\n', backtests)
            .ToString();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        TestContext.Current.TestOutputHelper?.WriteLine($"{name}: {backtests.Count} backtests, {outcome.Ranked.Count} ranked, sha256 {hash}");
        Assert.True(backtests.Count >= 40, $"{name}: only {backtests.Count} backtests");
        return hash;
    }

    private static SearchSettings Common => new()
    {
        Seed = 7,
        Population = 16,
        Generations = 3,
        MinTrades = 2,
        MinTradedDays = 1,
        MinTradedSymbols = 1,
        KeepPerType = 3,
        StallGenerations = 0,
        TimeLimit = null,
        Threads = 4
    };

    [Fact]
    public async Task TheHoldingSearch_GivesTheSameResultsAsBefore()
    {
        var hash = await HashOf("holding", Minutes(200), Common with { Folds = 1, Blocks = true, Holding = true, BaselineTopN = Symbols.Length }, daily: true);
        // hash changed only by the report wording and openIntervals (#111): same 53 backtests, 4 ranked
        Assert.Equal("3c4b929497bb2399cabefc4d2fdcc6623553d6bd8473818a04d88b1205c4fce4", hash);
    }

    [Fact]
    public async Task TheBlockSearch_GivesTheSameResultsAsBefore()
    {
        var hash = await HashOf("blocks", Minutes(80), Common with { Folds = 2, Blocks = true }, daily: false);
        Assert.Equal("51e0c4868c17dc0aabef3f4ea4a76bf770e46a137941a371115610898b51b808", hash);
    }

    [Fact]
    public async Task TheRuleTypeSearch_GivesTheSameResultsAsBefore()
    {
        var hash = await HashOf("types", Minutes(80), Common with { Folds = 2 }, daily: false);
        Assert.Equal("21cf69a0595cca23436be0d5b519bbf1b2affab61e8d1ed1e1d8c1fcea13ef6c", hash);
    }
}
