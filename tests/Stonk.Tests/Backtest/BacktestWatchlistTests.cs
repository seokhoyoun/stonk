using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Core.Feeds;
using Stonk.Core.MarketData;
using static Stonk.Tests.Backtest.BacktestTestKit;

namespace Stonk.Tests.Backtest;

/// <summary>The watchlist of a past day must be one that was known that morning.</summary>
public sealed class BacktestWatchlistTests : IDisposable
{
    private static readonly TimeOnly Open = new(9, 0);
    private readonly string _directory;

    public BacktestWatchlistTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"stonk-backtest-feed-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private void WriteFeed(string fileName, string asOfDate, string generatedAt, params string[] symbols)
    {
        var items = string.Join(",\n", symbols.Select((symbol, index) => $$"""
            {
              "rank": {{index + 1}},
              "symbol": "{{symbol}}",
              "name": "종목{{index + 1}}",
              "market": "KOSPI",
              "combinedScore": {{(index + 1) * 10}},
              "rocRank": {{index + 1}},
              "eyRank": {{index + 1}},
              "rocPercent": 25.0,
              "eyPercent": 12.5,
              "adjustedEbitKrw": 1000000000000,
              "investedTangibleCapitalKrw": 4000000000000,
              "enterpriseValueKrw": 8000000000000,
              "marketCapKrw": 9000000000000
            }
            """));
        File.WriteAllText(Path.Combine(_directory, fileName), $$"""
            {
              "schemaVersion": "1.0",
              "producer": "malphite",
              "methodology": "selffund-4196-classic-magic-formula",
              "asOfDate": "{{asOfDate}}",
              "generatedAt": "{{generatedAt}}",
              "items": [
            {{items}}
              ]
            }
            """);
    }

    private Task<DatedFeedWatchlist> LoadAsync(int topN = 30, IWatchlistSource? fallback = null) =>
        DatedFeedWatchlist.LoadAsync(_directory, topN, fallback, MarketTimeZone.Seoul, Open, TestContext.Current.CancellationToken);

    [Fact]
    public async Task EachDayUsesTheNewestFeedGeneratedBeforeThatDaysOpen_NeverALaterOne()
    {
        WriteFeed("2026-12-15.json", "2026-12-15", "2026-12-15T08:15:00+09:00", A, B);
        WriteFeed("2026-12-17.json", "2026-12-17", "2026-12-17T08:15:00+09:00", C);
        var watchlist = await LoadAsync();

        var monday = watchlist.GetWatchlist(new DateOnly(2026, 12, 14), []);
        var tuesday = watchlist.GetWatchlist(new DateOnly(2026, 12, 15), []);
        var wednesday = watchlist.GetWatchlist(Wednesday, []);
        var thursday = watchlist.GetWatchlist(Thursday, []);
        var friday = watchlist.GetWatchlist(new DateOnly(2026, 12, 18), []);

        Assert.Empty(monday.Symbols);                 // no feed existed yet
        Assert.Equal("no-feed", monday.Origin);
        Assert.Equal([A, B], tuesday.Symbols);
        Assert.Equal([A, B], wednesday.Symbols);      // the 12-17 feed did not exist on the 16th
        Assert.Equal("feed 2026-12-15", wednesday.Origin);
        Assert.Equal([C], thursday.Symbols);
        Assert.Equal([C], friday.Symbols);
        Assert.Equal(2, watchlist.FeedCount);
    }

    [Fact]
    public async Task AFeedGeneratedAfterTheOpen_IsNotUsedForThatDay()
    {
        WriteFeed("morning.json", "2026-12-15", "2026-12-15T08:15:00+09:00", A);
        WriteFeed("midday.json", "2026-12-16", "2026-12-16T10:00:00+09:00", B);
        WriteFeed("exactly-at-open.json", "2026-12-17", "2026-12-17T09:00:00+09:00", C);
        var watchlist = await LoadAsync();

        Assert.Equal([A], watchlist.GetWatchlist(Wednesday, []).Symbols);
        Assert.Equal([B], watchlist.GetWatchlist(Thursday, []).Symbols); // 09:00:00 is not before the open
        Assert.Equal([C], watchlist.GetWatchlist(new DateOnly(2026, 12, 18), []).Symbols);
    }

    [Fact]
    public async Task TheOffsetInGeneratedAt_IsHonoured()
    {
        // 23:30 UTC on the 15th is 08:30 KST on the 16th: before Wednesday's open.
        WriteFeed("utc.json", "2026-12-15", "2026-12-15T23:30:00Z", A);
        // 00:30 UTC on the 16th is 09:30 KST: after it.
        WriteFeed("late.json", "2026-12-16", "2026-12-16T00:30:00Z", B);
        var watchlist = await LoadAsync();

        Assert.Equal([A], watchlist.GetWatchlist(Wednesday, []).Symbols);
    }

    [Fact]
    public async Task TopN_CutsTheList_AndFallbackCoversDaysWithoutAFeed()
    {
        WriteFeed("2026-12-16.json", "2026-12-16", "2026-12-16T08:15:00+09:00", A, B, C);
        var watchlist = await LoadAsync(topN: 2, fallback: new FixedWatchlist([C]));

        Assert.Equal([A, B], watchlist.GetWatchlist(Wednesday, []).Symbols);
        var before = watchlist.GetWatchlist(new DateOnly(2026, 12, 15), []);
        Assert.Equal([C], before.Symbols);
        Assert.Equal("no-feed/fixed", before.Origin);
    }

    [Fact]
    public async Task ABrokenFeedFile_StopsTheLoad()
    {
        File.WriteAllText(Path.Combine(_directory, "bad.json"), """{ "schemaVersion": "2.0", "items": [] }""");

        await Assert.ThrowsAsync<MagicFormulaFeedValidationException>(() => LoadAsync());
    }

    [Fact]
    public async Task AMissingFolder_IsAnError()
    {
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => DatedFeedWatchlist.LoadAsync(
            Path.Combine(_directory, "nope"), 30, null, MarketTimeZone.Seoul, Open, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheEngine_EvaluatesOnlyTheWatchlistOfTheDay()
    {
        WriteFeed("2026-12-15.json", "2026-12-15", "2026-12-15T08:15:00+09:00", A);
        WriteFeed("2026-12-17.json", "2026-12-17", "2026-12-17T08:15:00+09:00", B);
        var watchlist = await LoadAsync();
        var data = new InMemoryMinuteBarSource()
            .Add(A, Wednesday, [Flat(A, Wednesday, "09:00", 10_000)])
            .Add(B, Wednesday, [Flat(B, Wednesday, "09:00", 5_000)])
            .Add(A, Thursday, [Flat(A, Thursday, "09:00", 10_000)])
            .Add(B, Thursday, [Flat(B, Thursday, "09:00", 5_000)]);
        var strategy = new ScriptedStrategy(_ => null);

        var result = await RunAsync(data, strategy, Settings(), watchlist);

        Assert.Equal([(16, A), (17, B)], strategy.Contexts.Select(c => (c.AsOf.Day, c.Symbol)));
        Assert.Equal(["feed 2026-12-15", "feed 2026-12-17"], result.Days.Select(d => d.WatchlistOrigin));
        Assert.All(result.Days, d => Assert.Equal(1, d.WatchedSymbolsWithData));
    }

    [Fact]
    public void FixedWatchlist_KeepsItsOrder_DropsRepeats_AndRejectsBadCodes()
    {
        var watchlist = new FixedWatchlist([B, " " + A, B]);

        Assert.Equal([B, A], watchlist.GetWatchlist(Wednesday, []).Symbols);
        Assert.Throws<ArgumentException>(() => new FixedWatchlist(["12345"]));
    }

    [Fact]
    public async Task WatchedSymbolsWithoutDataOnTheDay_AreSkippedAndCounted()
    {
        var data = new InMemoryMinuteBarSource().Add(A, Wednesday, [Flat(A, Wednesday, "09:00", 10_000)]);
        var strategy = new ScriptedStrategy(_ => null);

        var result = await RunAsync(data, strategy, Settings(), new FixedWatchlist([B, A]));

        Assert.Equal(2, result.Days[0].WatchedSymbols);
        Assert.Equal(1, result.Days[0].WatchedSymbolsWithData);
        Assert.Equal(A, Assert.Single(strategy.Contexts).Symbol);
    }
}
