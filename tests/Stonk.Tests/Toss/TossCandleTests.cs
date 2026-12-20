using System.Globalization;
using System.Net;
using System.Text.Json;
using Stonk.Broker.Toss;
using Stonk.Core.Models;

namespace Stonk.Tests.Toss;

/// <summary>
/// One-minute candles. The API stamps a candle with the END of its minute; the
/// program's bars are stamped with the START. That conversion lives in one place
/// and is pinned here, together with "only finished bars" and "regular session only".
/// </summary>
public sealed class TossCandleTests
{
    private const string Symbol = "005930";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    private static string Stamp(DateOnly date, int hour, int minute) =>
        $"{date:yyyy-MM-dd}T{hour:00}:{minute:00}:00+09:00";

    /// <summary>A candle whose prices say which minute it is, so a shifted minute shows.</summary>
    private static string CandleEndingAt(DateOnly date, int hour, int minute, long volume = 100)
    {
        var price = 70_000m + hour * 100 + minute;
        return TossExamples.Candle(Stamp(date, hour, minute), price, price + 50, price - 50, price + 10, volume);
    }

    private static string Page(IEnumerable<string> candlesNewestFirst, string? nextBefore) =>
        $"{{\"candles\":[{string.Join(",", candlesNewestFirst)}],\"nextBefore\":{(nextBefore is null ? "null" : $"\"{nextBefore}\"")}}}";

    // ---- the conversion

    [Theory]
    // candle timestamp (end of the minute)      -> bar date, bar time (start of the minute)
    [InlineData("2026-03-25T09:01:00+09:00", "2026-03-25", "09:00")] // the opening auction is in this candle
    [InlineData("2026-03-25T09:32:00+09:00", "2026-03-25", "09:31")]
    [InlineData("2026-03-25T15:30:00+09:00", "2026-03-25", "15:29")]
    [InlineData("2026-03-25T15:31:00+09:00", "2026-03-25", "15:30")] // the closing auction of a symbol that trades on NXT
    [InlineData("2026-03-25T10:00:00+09:00", "2026-03-25", "09:59")] // across the hour
    [InlineData("2026-03-25T00:01:00Z", "2026-03-25", "09:00")]      // whatever offset the API writes it with
    [InlineData("2026-03-24T20:01:00-04:00", "2026-03-25", "09:00")]
    public void ACandleStampedWithTheEndOfItsMinute_BecomesABarStampedWithItsStart(string timestamp, string date, string time)
    {
        var bar = TossCandleConverter.ToBar(Symbol, Parse(TossExamples.Candle(timestamp, 71_950m, 72_050m, 71_900m, 72_000m, 18_400)));

        Assert.Equal(
            new MinuteBar(Symbol, DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture), TimeOnly.ParseExact(time, "HH\\:mm", CultureInfo.InvariantCulture), 71_950m, 72_050m, 71_900m, 72_000m, 18_400),
            bar);

        // The bar's own close time is the candle's timestamp again.
        Assert.Equal(DateTimeOffset.Parse(timestamp, CultureInfo.InvariantCulture).ToOffset(TimeSpan.FromHours(9)).TimeOfDay, bar!.CloseTime.ToTimeSpan());
    }

    [Fact]
    public void TheDocumentsOwnExample_ConvertsAsItsFaqSays()
    {
        // FAQ: the candle stamped 09:01 holds the trades of 09:00:00.000 to 09:00:59.999.
        var candles = Parse(TossExamples.MinuteCandles).GetProperty("candles");

        var bars = candles.EnumerateArray().Select(c => TossCandleConverter.ToBar(Symbol, c)!).ToList();

        Assert.Equal(new MinuteBar(Symbol, new DateOnly(2026, 3, 25), new TimeOnly(9, 31), 72_000m, 72_100m, 71_950m, 72_050m, 15_200), bars[0]);
        Assert.Equal(new MinuteBar(Symbol, new DateOnly(2026, 3, 25), new TimeOnly(9, 30), 71_950m, 72_050m, 71_900m, 72_000m, 18_400), bars[1]);
    }

    [Theory]
    [InlineData("08:59", false)] // the candle stamped 09:00: NXT pre-market
    [InlineData("09:00", true)]
    [InlineData("12:00", true)]
    [InlineData("15:29", true)]
    [InlineData("15:30", true)]
    [InlineData("15:31", false)] // after-market
    [InlineData("19:59", false)]
    [InlineData("08:00", false)]
    public void OnlyBarsOfTheRegularSession_Count(string startTime, bool expected)
    {
        var bar = new MinuteBar(Symbol, new DateOnly(2026, 3, 25), TimeOnly.ParseExact(startTime, "HH\\:mm", CultureInfo.InvariantCulture), 1m, 1m, 1m, 1m, 1);

        Assert.Equal(expected, TossCandleConverter.IsRegularSession(bar));
    }

    [Theory]
    [InlineData("""{"timestamp":"2026-03-25T09:32:00+09:00","openPrice":"72000","highPrice":"72100","lowPrice":"71950","volume":"1"}""")] // no close
    [InlineData("""{"openPrice":"72000","highPrice":"72100","lowPrice":"71950","closePrice":"72050","volume":"1"}""")]                    // no time
    [InlineData("""{"timestamp":"not a time","openPrice":"72000","highPrice":"72100","lowPrice":"71950","closePrice":"72050","volume":"1"}""")]
    [InlineData("""{"timestamp":"2026-03-25T09:32:00+09:00","openPrice":"72000","highPrice":"71000","lowPrice":"71950","closePrice":"72050","volume":"1"}""")] // high below low
    [InlineData("""{"timestamp":"2026-03-25T09:32:00+09:00","openPrice":"0","highPrice":"72100","lowPrice":"0","closePrice":"72050","volume":"1"}""")]         // no price
    [InlineData("""{"timestamp":"2026-03-25T09:32:00+09:00","openPrice":"72000","highPrice":"72100","lowPrice":"71950","closePrice":"72050","volume":"-1"}""")]
    [InlineData("""{"timestamp":"2026-03-25T09:32:00+09:00","openPrice":"abc","highPrice":"72100","lowPrice":"71950","closePrice":"72050","volume":"1"}""")]
    public void ACandleThatDoesNotFormABar_IsDropped_NotGuessedAt(string candle)
    {
        Assert.Null(TossCandleConverter.ToBar(Symbol, Parse(candle)));
    }

    [Fact]
    public void AMinuteWithoutATrade_IsABarWithVolumeZero()
    {
        // FAQ: filled with the previous close, volume 0; not an error.
        var bar = TossCandleConverter.ToBar(Symbol, Parse(TossExamples.Candle("2026-03-25T15:25:00+09:00", 72_000m, 72_000m, 72_000m, 72_000m, 0)));

        Assert.Equal(0, bar!.Volume);
        Assert.Equal(new TimeOnly(15, 24), bar.Time);
    }

    // ---- recent bars: only finished ones

    [Fact]
    public async Task TheMinuteThatIsStillTrading_IsNeverReturnedAsABar()
    {
        using var h = new TossHarness();
        var day = new DateOnly(2026, 12, 16);
        h.Time.SetKst(2026, 12, 16, 9, 32, 30);
        h.Server.On("GET", "/api/v1/candles", Page(
            [CandleEndingAt(day, 9, 33), CandleEndingAt(day, 9, 32), CandleEndingAt(day, 9, 31)], Stamp(day, 9, 31)));

        var bars = await h.Bars().GetRecentMinuteBarsAsync(Symbol, 2, Ct);

        // The candle stamped 09:33 is the minute 09:32, which is not over at 09:32:30.
        Assert.Equal([new TimeOnly(9, 30), new TimeOnly(9, 31)], bars.Select(b => b.Time));
        Assert.Equal(70_000m + 900 + 32, bars[^1].Open); // the candle stamped 09:32, not its neighbour

        var request = Assert.Single(h.Server.ApiRequests);
        Assert.Equal("symbol=005930&interval=1m&count=3&adjusted=false", request.Query);
        Assert.Null(request.Account); // market data: no account header
    }

    [Theory]
    [InlineData(1, false)] // one second after the minute ended: not yet (the margin is two seconds)
    [InlineData(2, true)]
    [InlineData(30, true)]
    public async Task ACandleCountsAsFinished_OnlyOnceItsEndIsTheMarginBehind(int secondsAfterTheMinute, bool expected)
    {
        using var h = new TossHarness();
        var day = new DateOnly(2026, 12, 16);
        h.Time.SetKst(2026, 12, 16, 9, 32, secondsAfterTheMinute);
        h.Server.On("GET", "/api/v1/candles", Page([CandleEndingAt(day, 9, 33), CandleEndingAt(day, 9, 32), CandleEndingAt(day, 9, 31)], null));

        var bars = await h.Bars().GetRecentMinuteBarsAsync(Symbol, 3, Ct);

        Assert.Equal(expected, bars.Any(b => b.Time == new TimeOnly(9, 31)));
        Assert.Contains(bars, b => b.Time == new TimeOnly(9, 30));
    }

    [Fact]
    public async Task WhenThisMachinesClockRunsAhead_TheServersClockDecidesWhatIsFinished()
    {
        using var h = new TossHarness();
        var day = new DateOnly(2026, 12, 16);
        h.Time.SetKst(2026, 12, 16, 9, 33, 20);                                   // this machine: 09:33:20
        var serverNow = new DateTimeOffset(2026, 12, 16, 9, 32, 50, TimeSpan.FromHours(9)); // the API: 09:32:50
        h.Server.ServerClock = () => serverNow;
        h.Server.On("GET", "/api/v1/candles", Page([CandleEndingAt(day, 9, 33), CandleEndingAt(day, 9, 32)], null));

        var bars = await h.Bars().GetRecentMinuteBarsAsync(Symbol, 2, Ct);

        // By the local clock the candle stamped 09:33 looks finished. It is still trading.
        Assert.Equal([new TimeOnly(9, 31)], bars.Select(b => b.Time));
    }

    [Fact]
    public async Task WhenThisMachinesClockRunsBehind_NothingUnfinishedSlipsThroughEither()
    {
        using var h = new TossHarness();
        var day = new DateOnly(2026, 12, 16);
        h.Time.SetKst(2026, 12, 16, 9, 32, 40);
        h.Server.ServerClock = () => new DateTimeOffset(2026, 12, 16, 9, 34, 0, TimeSpan.FromHours(9));
        h.Server.On("GET", "/api/v1/candles", Page([CandleEndingAt(day, 9, 33), CandleEndingAt(day, 9, 32)], null));

        var bars = await h.Bars().GetRecentMinuteBarsAsync(Symbol, 2, Ct);

        // The earlier of the two clocks is used: the bar shows up a little later, never too early.
        Assert.Equal([new TimeOnly(9, 31)], bars.Select(b => b.Time));
    }

    [Fact]
    public async Task CandlesOutsideTheRegularSession_NeverLeaveTheClient()
    {
        using var h = new TossHarness();
        var day = new DateOnly(2026, 12, 16);
        h.Time.SetKst(2026, 12, 16, 19, 0, 30);
        h.Server.On("GET", "/api/v1/candles", Page(
            [
                CandleEndingAt(day, 19, 0),  // NXT after-market
                CandleEndingAt(day, 15, 32), // after-market
                CandleEndingAt(day, 15, 31), // 15:30: kept
                CandleEndingAt(day, 15, 30),
                CandleEndingAt(day, 9, 1),   // 09:00: kept
                CandleEndingAt(day, 9, 0),   // NXT pre-market
                CandleEndingAt(day, 8, 1)
            ], null));

        var bars = await h.Bars().GetRecentMinuteBarsAsync(Symbol, 10, Ct);

        Assert.Equal([new TimeOnly(9, 0), new TimeOnly(15, 29), new TimeOnly(15, 30)], bars.Select(b => b.Time));
    }

    [Fact]
    public async Task ALongRequest_IsPaged_WithTheNextBeforeOfTheAnswer_AndPlusEncoded()
    {
        using var h = new TossHarness();
        var day = new DateOnly(2026, 12, 16);
        h.Time.SetKst(2026, 12, 16, 14, 0, 30);

        // Candles stamped 14:01 (still trading) back to 09:01: 301 of them.
        var all = Enumerable.Range(0, 301).Select(i => new TimeOnly(14, 1).AddMinutes(-i)).ToList();
        h.Server.On("GET", "/api/v1/candles", request =>
        {
            var query = request.Query.Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => p[1]);
            var count = int.Parse(query["count"], CultureInfo.InvariantCulture);
            var before = query.TryGetValue("before", out var b)
                ? TimeOnly.FromTimeSpan(DateTimeOffset.Parse(Uri.UnescapeDataString(b), CultureInfo.InvariantCulture).TimeOfDay)
                : new TimeOnly(23, 59);
            var page = all.Where(t => t <= before).Take(count).ToList(); // "before" is inclusive
            var more = all.Any(t => t < page[^1]);
            return FakeTossServer.Result(Page(
                page.Select(t => CandleEndingAt(day, t.Hour, t.Minute)),
                more ? Stamp(day, page[^1].Hour, page[^1].Minute) : null));
        });

        var bars = await h.Bars().GetRecentMinuteBarsAsync(Symbol, 300, Ct);

        // Every finished bar of the day so far, 09:00 to 13:59, none twice and none missing.
        Assert.Equal(300, bars.Count);
        Assert.Equal(new TimeOnly(9, 0), bars[0].Time);
        Assert.Equal(new TimeOnly(13, 59), bars[^1].Time);
        Assert.Equal(Enumerable.Range(0, 300).Select(i => new TimeOnly(9, 0).AddMinutes(i)), bars.Select(b => b.Time));

        var queries = h.Server.ApiRequests.Select(r => r.Query).ToList();
        Assert.Equal(2, queries.Count);
        Assert.Equal("symbol=005930&interval=1m&count=200&adjusted=false", queries[0]);
        Assert.Equal("symbol=005930&interval=1m&count=102&adjusted=false&before=2026-12-16T10:42:00%2B09:00", queries[1]);
    }

    [Fact]
    public async Task AnAnswerThatDoesNotMoveBackInTime_DoesNotMakeItAskForever()
    {
        using var h = new TossHarness();
        var day = new DateOnly(2026, 12, 16);
        h.Time.SetKst(2026, 12, 16, 14, 0, 30);
        h.Server.On("GET", "/api/v1/candles", Page([CandleEndingAt(day, 14, 0), CandleEndingAt(day, 13, 59)], Stamp(day, 13, 59)));

        var bars = await h.Bars().GetRecentMinuteBarsAsync(Symbol, 300, Ct);

        Assert.Equal(2, bars.Count);
        Assert.Equal(2, h.Server.ApiRequests.Count);
    }

    // ---- a whole past day

    [Fact]
    public async Task AWholeDay_IsAskedFromItsLastCandleBackToItsFirst_AndOnlyThatDayIsKept()
    {
        using var h = new TossHarness();
        var day = new DateOnly(2026, 12, 15);
        h.Time.SetKst(2026, 12, 16, 20, 0, 0);

        // The symbol trades on NXT: candles from 08:01 to 20:00, and the day before behind them.
        var candles = new List<(DateOnly Date, TimeOnly End)>();
        for (var t = new TimeOnly(20, 0); t >= new TimeOnly(8, 1); t = t.AddMinutes(-1))
        {
            candles.Add((day, t));
        }

        candles.Add((day.AddDays(-1), new TimeOnly(15, 31)));
        h.Server.On("GET", "/api/v1/candles", request =>
        {
            var query = request.Query.Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => p[1]);
            var before = DateTimeOffset.Parse(Uri.UnescapeDataString(query["before"]), CultureInfo.InvariantCulture);
            var page = candles
                .Where(c => new DateTimeOffset(c.Date.ToDateTime(c.End), TimeSpan.FromHours(9)) <= before)
                .Take(int.Parse(query["count"], CultureInfo.InvariantCulture))
                .ToList();
            return FakeTossServer.Result(Page(
                page.Select(c => CandleEndingAt(c.Date, c.End.Hour, c.End.Minute)),
                Stamp(page[^1].Date, page[^1].End.Hour, page[^1].End.Minute)));
        });

        var bars = await h.Bars().GetMinuteBarsAsync(Symbol, day, Ct);

        // 09:00 to 15:30: 391 bars, all of that day, none of the pre-market or after-market.
        Assert.Equal(391, bars.Count);
        Assert.Equal(new TimeOnly(9, 0), bars[0].Time);
        Assert.Equal(new TimeOnly(15, 30), bars[^1].Time);
        Assert.All(bars, b => Assert.Equal(day, b.Date));
        Assert.Equal(70_000m + 900 + 1, bars[0].Open);   // the candle stamped 09:01
        Assert.Equal(70_000m + 1500 + 31, bars[^1].Open); // the candle stamped 15:31

        var queries = h.Server.ApiRequests.Select(r => r.Query).ToList();
        Assert.Equal("symbol=005930&interval=1m&count=200&adjusted=false&before=2026-12-15T15:31:00%2B09:00", queries[0]);
        Assert.Equal("symbol=005930&interval=1m&count=200&adjusted=false&before=2026-12-15T12:12:00%2B09:00", queries[1]);
        Assert.Equal(2, queries.Count); // it stops once it has reached the open
        Assert.All(queries, q => Assert.Contains("adjusted=false", q, StringComparison.Ordinal));
    }

    [Theory]
    // a CSAT day: the regular session is 10:00 to 16:30 (KrxSessionDays), its closing auction in the candle stamped 16:31
    [InlineData("2025-11-13", "10:00", "16:30", 391, "2025-11-13T16:31:00%2B09:00")]
    [InlineData("2023-11-16", "10:00", "16:30", 391, "2023-11-16T16:31:00%2B09:00")]
    // the year's first trading day: opens at 10:00, closes at 15:30 as usual
    [InlineData("2026-01-02", "10:00", "15:30", 331, "2026-01-02T15:31:00%2B09:00")]
    // an ordinary day, as before
    [InlineData("2025-11-12", "09:00", "15:30", 391, "2025-11-12T15:31:00%2B09:00")]
    public async Task AWholeDay_KeepsThatDaysOwnRegularSession(string date, string first, string last, int count, string firstBefore)
    {
        using var h = new TossHarness();
        var day = DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        h.Time.SetKst(2026, 12, 16, 20, 0, 0);

        var candles = new List<TimeOnly>();
        for (var t = new TimeOnly(20, 0); t >= new TimeOnly(8, 1); t = t.AddMinutes(-1))
        {
            candles.Add(t);
        }

        h.Server.On("GET", "/api/v1/candles", request =>
        {
            var query = request.Query.Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => p[1]);
            var before = DateTimeOffset.Parse(Uri.UnescapeDataString(query["before"]), CultureInfo.InvariantCulture);
            var page = candles
                .Where(t => new DateTimeOffset(day.ToDateTime(t), TimeSpan.FromHours(9)) <= before)
                .Take(int.Parse(query["count"], CultureInfo.InvariantCulture))
                .ToList();
            return FakeTossServer.Result(Page(page.Select(t => CandleEndingAt(day, t.Hour, t.Minute)), Stamp(day, page[^1].Hour, page[^1].Minute)));
        });

        var bars = await h.Bars().GetMinuteBarsAsync(Symbol, day, Ct);

        Assert.Equal(count, bars.Count);
        Assert.Equal(TimeOnly.ParseExact(first, "HH\\:mm", CultureInfo.InvariantCulture), bars[0].Time);
        Assert.Equal(TimeOnly.ParseExact(last, "HH\\:mm", CultureInfo.InvariantCulture), bars[^1].Time);
        Assert.Equal("symbol=005930&interval=1m&count=200&adjusted=false&before=" + firstBefore, h.Server.ApiRequests[0].Query);
    }

    [Theory]
    [InlineData("2026-11-19", "09:59", false)] // CSAT day: opens at 10:00
    [InlineData("2026-11-19", "10:00", true)]
    [InlineData("2026-11-19", "15:31", true)]
    [InlineData("2026-11-19", "16:30", true)]  // its closing auction (a symbol that trades on NXT)
    [InlineData("2026-11-19", "16:31", false)]
    [InlineData("2027-01-04", "09:00", false)] // the year's first trading day: opens at 10:00
    [InlineData("2027-01-04", "10:00", true)]
    [InlineData("2027-01-04", "15:30", true)]
    [InlineData("2027-01-04", "15:31", false)]
    public void OnADayWithOtherHours_TheRegularSessionIsThatDays(string date, string startTime, bool expected)
    {
        var bar = new MinuteBar(Symbol, DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture), TimeOnly.ParseExact(startTime, "HH\\:mm", CultureInfo.InvariantCulture), 1m, 1m, 1m, 1m, 1);

        Assert.Equal(expected, TossCandleConverter.IsRegularSession(bar));
    }

    [Fact]
    public async Task ADayBeforeTheApisFirstMinuteCandle_IsNotAskedFor()
    {
        using var h = new TossHarness();
        var client = h.Bars();

        Assert.Equal(new DateOnly(2022, 11, 23), client.EarliestAvailableDate);
        Assert.Empty(await client.GetMinuteBarsAsync(Symbol, new DateOnly(2022, 11, 22), Ct));
        Assert.Empty(h.Server.Requests);
    }

    [Fact]
    public async Task ADayWithoutCandles_IsEmpty_AndAnErrorReachesTheCaller()
    {
        using var h = new TossHarness();
        h.Time.SetKst(2026, 12, 16, 20, 0, 0);
        h.Server.OnSequence("GET", "/api/v1/candles",
            _ => FakeTossServer.Result(Page([], null)),
            _ => FakeTossServer.Error(HttpStatusCode.NotFound, "stock-not-found", "종목을 찾을 수 없습니다."));
        var client = h.Bars();

        Assert.Empty(await client.GetMinuteBarsAsync(Symbol, new DateOnly(2026, 12, 15), Ct));
        var error = await Assert.ThrowsAsync<TossApiException>(() => client.GetMinuteBarsAsync(Symbol, new DateOnly(2026, 12, 15), Ct));
        Assert.Equal("stock-not-found", error.Code);
    }
}
