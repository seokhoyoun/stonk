using System.Collections.Concurrent;
using System.Globalization;
using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Backtest.Search;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;
using Stonk.Core.Strategies;

namespace Stonk.Tests.Backtest;

/// <summary>
/// Equivalence, look-ahead isolation, concurrency, and skeleton fast-path tests for <see cref="IndexedDailyBars"/>,
/// <see cref="DailySkeletonSource"/>, and <see cref="BacktestEngine"/>'s <c>FastStrategyDayData</c>.
/// </summary>
public sealed class IndexedDailyBarsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Before_matches_DailyBarHistory_with_and_without_splits_and_dividends()
    {
        var dates = Enumerable.Range(0, 60)
            .Select(i => new DateOnly(2024, 1, 2).AddDays(i))
            .Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            .ToArray();

        var raw = new Dictionary<DateOnly, IReadOnlyDictionary<string, DailyBar>>();
        for (var i = 0; i < dates.Length; i++)
        {
            var d = dates[i];
            var map = new Dictionary<string, DailyBar>(StringComparer.Ordinal)
            {
                ["000001"] = new("000001", d, 10_000m + i * 100m, 10_200m + i * 100m, 9_900m + i * 100m, 10_100m + i * 100m, 100_000 + i * 1_000),
                ["000002"] = new("000002", d, 50_000m + i * 50m, 50_500m + i * 50m, 49_500m + i * 50m, 50_200m + i * 50m, 200_000 + i * 500)
            };
            // Symbol 000003 has trading halts / gaps on every 3rd day.
            if (i % 3 != 1)
            {
                map["000003"] = new("000003", d, 20_000m + i * 30m, 20_100m + i * 30m, 19_800m + i * 30m, 20_050m + i * 30m, 50_000);
            }

            raw[d] = map;
        }

        // Price splits + timely and late-disclosed cash dividends on 000002 and 000003; none on 000001.
        var adjustments = new PriceAdjustments(
        [
            new PriceAdjustment("000002", dates[10], dates[9], 50_000m, 25_000m, 0.5m, 2m, null, PriceAdjustmentKind.SplitMerge, []),
            new PriceAdjustment("000002", dates[20], dates[19], 25_500m, 25_500m, 1m, null, 500m, PriceAdjustmentKind.CashDividend, [])
            {
                DividendFactor = PriceAdjustmentFile.ComputeDividendFactor(25_500m, 500m),
                RecordDate = dates[21],
                PayDate = dates[25],
                DisclosedDate = dates[18]
            },
            new PriceAdjustment("000002", dates[28], dates[27], 26_000m, 6_500m, 0.25m, 4m, 120m, PriceAdjustmentKind.SplitMerge, [])
            {
                DividendFactor = PriceAdjustmentFile.ComputeDividendFactor(26_000m, 120m),
                RecordDate = dates[29],
                PayDate = dates[35],
                DisclosedDate = dates[31] // disclosed after ex-date
            },
            new PriceAdjustment("000003", dates[15], dates[14], 20_000m, 40_000m, 2m, 0.5m, null, PriceAdjustmentKind.SplitMerge, [])
        ]);

        var history = new DailyBarHistory(dates, d => raw.GetValueOrDefault(d), adjustments);
        var indexed = IndexedDailyBars.For(history);

        var queryDates = new[]
        {
            dates[0].AddDays(-1),
            dates[0],
            dates[1],
            dates[10],
            dates[11],
            dates[20],
            dates[21],
            dates[28],
            dates[30], // before late disclosure
            dates[31], // on late disclosure
            dates[32], // morning after late disclosure
            dates[^1],
            dates[^1].AddDays(5)
        };

        foreach (var day in queryDates)
        {
            foreach (var symbol in new[] { "000001", "000002", "000003", "999999" })
            {
                foreach (var maxDays in new[] { 1, 5, 12, 260 })
                {
                    var expected = history.Before(symbol, day, maxDays);
                    var actual = indexed.Before(symbol, day, maxDays);
                    Assert.Equal(expected.Count, actual.Count);
                    for (var k = 0; k < expected.Count; k++)
                    {
                        Assert.Equal(expected[k], actual[k]);
                    }
                }
            }
        }
    }

    [Fact]
    public void Watermark_is_strictly_lazy_and_never_reads_cut_or_future_dates()
    {
        var dates = Enumerable.Range(0, 20)
            .Select(i => new DateOnly(2025, 1, 2).AddDays(i))
            .Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            .ToArray();
        var cut = dates[6];
        var readDates = new ConcurrentBag<DateOnly>();

        var history = new DailyBarHistory(dates, d =>
        {
            readDates.Add(d);
            return new Dictionary<string, DailyBar>(StringComparer.Ordinal)
            {
                ["000001"] = new("000001", d, 10_000m, 10_100m, 9_900m, 10_050m, 100_000)
            };
        });

        var indexed = IndexedDailyBars.For(history);

        // Before(cut) must never touch cut or any date after cut.
        var before = indexed.Before("000001", cut);
        Assert.Equal(6, before.Count);
        Assert.DoesNotContain(readDates, d => d >= cut);

        // TryGetRawBar(cut) / ListSymbols(cut) may read cut, never after cut.
        var barOnCut = indexed.TryGetRawBar(cut, "000001");
        Assert.NotNull(barOnCut);
        Assert.Equal(["000001"], indexed.ListSymbols(cut));
        Assert.DoesNotContain(readDates, d => d > cut);

        // DateLimitedMinuteBarSource wrapping DailySkeletonSource must also refuse dates after LastDate.
        var limited = new DateLimitedMinuteBarSource(
            DailyBacktest.SkeletonSource(history, new MarketSessionConfig(), new TimeOnly(9, 10)),
            cut);
        var unwrapped = FastSkeletonHelper.TryUnwrap(limited);
        Assert.NotNull(unwrapped);
        Assert.Null(unwrapped!.TryReadSessionBars(dates[7], "000001"));
        Assert.Null(unwrapped.TryGetLastClose(dates[7], "000001"));
        Assert.DoesNotContain(readDates, d => d > cut);
    }

    [Fact]
    public async Task Concurrent_watermark_advancement_and_reads_match_DailyBarHistory()
    {
        var dates = Enumerable.Range(0, 120)
            .Select(i => new DateOnly(2023, 1, 2).AddDays(i))
            .Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            .ToArray();
        var symbols = Enumerable.Range(0, 25).Select(i => (100_000 + i).ToString(CultureInfo.InvariantCulture)).ToArray();

        var raw = new Dictionary<DateOnly, IReadOnlyDictionary<string, DailyBar>>(dates.Length);
        for (var i = 0; i < dates.Length; i++)
        {
            var d = dates[i];
            var map = new Dictionary<string, DailyBar>(symbols.Length, StringComparer.Ordinal);
            foreach (var sym in symbols)
            {
                var p = 10_000m + (i + int.Parse(sym, CultureInfo.InvariantCulture) % 7) * 50m;
                map[sym] = new DailyBar(sym, d, p, p + 100m, p - 100m, p + 50m, 50_000);
            }

            raw[d] = map;
        }

        var history = new DailyBarHistory(dates, d => raw.GetValueOrDefault(d));
        var indexed = IndexedDailyBars.For(history);

        var tasks = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (var i = worker; i < dates.Length; i += 2)
            {
                var d = dates[i];
                var sym = symbols[(i + worker) % symbols.Length];
                var actual = indexed.Before(sym, d, 30);
                var expected = history.Before(sym, d, 30);
                Assert.Equal(expected.Count, actual.Count);
                for (var k = 0; k < expected.Count; k++)
                {
                    Assert.Equal(expected[k], actual[k]);
                }
            }
        }, Ct)).ToArray();

        await Task.WhenAll(tasks);
    }

    [Fact]
    public async Task Fast_skeleton_path_matches_opaque_wrapper_byte_for_byte()
    {
        var dates = Enumerable.Range(0, 45)
            .Select(i => new DateOnly(2024, 1, 2).AddDays(i))
            .Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            .ToArray();
        var symbols = new[] { "000001", "000002", "000003", "000004" };

        var raw = new Dictionary<DateOnly, IReadOnlyDictionary<string, DailyBar>>();
        var ranks = new Dictionary<DateOnly, IReadOnlyDictionary<string, int>>();
        for (var i = 0; i < dates.Length; i++)
        {
            var d = dates[i];
            var map = new Dictionary<string, DailyBar>(StringComparer.Ordinal);
            var rankMap = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var s = 0; s < symbols.Length; s++)
            {
                var sym = symbols[s];
                var basePrice = 10_000m + (i * (s + 1)) * 100m;
                map[sym] = new DailyBar(sym, d, basePrice, basePrice + 200m, basePrice - 100m, basePrice + 150m, 500_000);
                rankMap[sym] = s + 1;
            }

            raw[d] = map;
            ranks[d] = rankMap;
        }

        var history = new DailyBarHistory(dates, d => raw.GetValueOrDefault(d));
        var watchlist = FrozenWatchlist.Freeze(new RankedWatchlist(ranks, 4), history);
        var settings = new BacktestSettings { InitialCash = 10_000_000m };
        var ruleSettings = new RuleSettings(settings.Risk.MaxSingleOrderAmount, settings.Risk.MarketSession.MarketOpenTime);
        var holding = new HoldingSetting(
            HoldingStyle.Rebalance,
            new Dictionary<string, decimal>(StringComparer.Ordinal)
            {
                [HoldingCatalog.TargetPositions.Name] = 2m,
                [HoldingCatalog.DecisionMinute.Name] = 10m
            },
            RebalanceCadence.Weekly);
        var rule = new BlockRule(
            [new MfRankBlock(3)],
            holding,
            new Dictionary<string, decimal>(StringComparer.Ordinal) { [HoldingCatalog.MultiDayStopLoss.Name] = 10m },
            [],
            ruleSettings);
        var fastRule = FastBlockRule.TryCreate(rule)!;

        var skeleton = DailyBacktest.SkeletonSource(history, settings.Risk.MarketSession, rule.DecisionBar!.Value);
        var opaque = new OpaqueMinuteBarSource(skeleton);

        var fastResult = await DailyBacktest.RunOnAsync(skeleton, history, watchlist, settings, fastRule, cancellationToken: Ct);
        var refResult = await DailyBacktest.RunOnAsync(opaque, history, watchlist, settings, rule, cancellationToken: Ct);

        Assert.Equal(refResult.Signals, fastResult.Signals);
        Assert.Equal(refResult.Fills, fastResult.Fills);
        Assert.Equal(refResult.Trades, fastResult.Trades);
        Assert.Equal(refResult.Days, fastResult.Days);
        Assert.Equal(refResult.DataSources, fastResult.DataSources);
        Assert.Equal(refResult.Notes, fastResult.Notes);
    }

    private sealed class OpaqueMinuteBarSource(IMinuteBarSource inner) : IMinuteBarSource
    {
        public IReadOnlyList<DateOnly> ListDates() => inner.ListDates();

        public IReadOnlyList<string> ListSymbols(DateOnly date) => inner.ListSymbols(date);

        public MinuteBarFileContent? TryRead(DateOnly date, string symbol) => inner.TryRead(date, symbol);
    }
}
