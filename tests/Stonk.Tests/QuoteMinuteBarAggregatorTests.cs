using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Tests;

public sealed class QuoteMinuteBarAggregatorTests
{
    private const string Symbol = "005930";

    private static StockQuote Quote(
        int hour, int minute, int second, decimal price, long accumulatedVolume,
        int day = 16, string symbol = Symbol, decimal dayHigh = 0m, decimal dayLow = 0m) => new(
        Symbol: symbol,
        CurrentPrice: price,
        OpenPrice: 70_000m,
        HighPrice: dayHigh,
        LowPrice: dayLow,
        PreviousClosePrice: 69_500m,
        ChangeRate: 0m,
        AccumulatedVolume: accumulatedVolume,
        Timestamp: new DateTimeOffset(2026, 12, day, hour, minute, second, TimeSpan.FromHours(9)).ToUniversalTime());

    [Fact]
    public void ABarCompletes_OnlyWhenAQuoteFromALaterMinuteArrives()
    {
        var aggregator = new QuoteMinuteBarAggregator(MarketTimeZone.Seoul);

        Assert.Null(aggregator.Add(Quote(9, 0, 5, 70_000m, 1_000)));
        Assert.Null(aggregator.Add(Quote(9, 0, 25, 70_300m, 1_400)));
        Assert.Null(aggregator.Add(Quote(9, 0, 45, 69_900m, 1_900, dayHigh: 70_300m, dayLow: 69_900m)));
        var completed = aggregator.Add(Quote(9, 1, 5, 70_100m, 2_500));

        Assert.NotNull(completed);
        var bar = Assert.Single(completed.Bars);
        Assert.Equal(new MinuteBar(Symbol, new DateOnly(2026, 12, 16), new TimeOnly(9, 0), 70_000m, 70_300m, 69_900m, 69_900m, 900), bar);

        // The day's figures are those of the last quote inside the bar, not of the quote that completed it.
        Assert.Equal(new SessionSummary(70_000m, 70_300m, 69_900m, 1_900, 69_500m), completed.Session);
    }

    [Fact]
    public void LaterBars_TakeTheirVolumeFromTheRunningTotal_AndHistoryGrows()
    {
        var aggregator = new QuoteMinuteBarAggregator(MarketTimeZone.Seoul);
        aggregator.Add(Quote(9, 0, 5, 70_000m, 1_000));
        aggregator.Add(Quote(9, 0, 55, 70_100m, 1_800));
        var first = aggregator.Add(Quote(9, 1, 5, 70_200m, 2_000));
        aggregator.Add(Quote(9, 1, 55, 70_400m, 2_600));
        var second = aggregator.Add(Quote(9, 2, 5, 70_300m, 2_700));

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(800, first.Bars[0].Volume);

        // 09:01: from the last sample of 09:00 (1,800) to the last sample of 09:01 (2,600).
        Assert.Equal(2, second.Bars.Count);
        Assert.Equal(new MinuteBar(Symbol, new DateOnly(2026, 12, 16), new TimeOnly(9, 1), 70_200m, 70_400m, 70_200m, 70_400m, 800), second.Bars[1]);

        // A list handed out earlier does not grow afterwards.
        Assert.Single(first.Bars);
    }

    [Fact]
    public void AMinuteWithNoQuote_LeavesNoBar()
    {
        var aggregator = new QuoteMinuteBarAggregator(MarketTimeZone.Seoul);
        aggregator.Add(Quote(9, 0, 5, 70_000m, 1_000));
        var completed = aggregator.Add(Quote(9, 3, 5, 70_500m, 5_000));
        var next = aggregator.Add(Quote(9, 4, 5, 70_500m, 5_100));

        Assert.NotNull(completed);
        Assert.Equal(new TimeOnly(9, 0), Assert.Single(completed.Bars).Time);
        Assert.NotNull(next);
        Assert.Equal([new TimeOnly(9, 0), new TimeOnly(9, 3)], next.Bars.Select(b => b.Time));
    }

    [Fact]
    public void ANewDay_StartsAfresh_AndSymbolsAreSeparate()
    {
        var aggregator = new QuoteMinuteBarAggregator(MarketTimeZone.Seoul);
        aggregator.Add(Quote(15, 29, 5, 70_000m, 9_000));
        aggregator.Add(Quote(9, 0, 5, 50_000m, 100, symbol: "000660"));

        // The next quote for the first symbol is on the next day: yesterday's unfinished bar is dropped.
        Assert.Null(aggregator.Add(Quote(9, 0, 5, 71_000m, 500, day: 17)));
        var completed = aggregator.Add(Quote(9, 1, 5, 71_100m, 900, day: 17));

        Assert.NotNull(completed);
        var bar = Assert.Single(completed.Bars);
        Assert.Equal(new DateOnly(2026, 12, 17), bar.Date);
        Assert.Equal(Symbol, bar.Symbol);
    }

    [Fact]
    public void BadOrOutOfOrderQuotes_AreIgnored()
    {
        var aggregator = new QuoteMinuteBarAggregator(MarketTimeZone.Seoul);
        aggregator.Add(Quote(9, 1, 5, 70_000m, 1_000));

        Assert.Null(aggregator.Add(Quote(9, 0, 55, 99_000m, 900)));   // stamped before the bar being built
        Assert.Null(aggregator.Add(Quote(9, 1, 30, 0m, 1_100)));      // no price
        var completed = aggregator.Add(Quote(9, 2, 5, 70_100m, 1_200));

        Assert.NotNull(completed);
        Assert.Equal(70_000m, completed.Bars[0].High);
    }
}
