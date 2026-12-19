using System.Net;
using Stonk.Broker.Toss;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Tests.Toss;

/// <summary>
/// Daily candles (<c>interval=1d</c>, docs/daily-bar-format.md). The answers are the official OpenAPI document's own
/// examples for <c>GET /api/v1/candles</c> (version 1.2.32, examples <c>dailyCandles</c> and <c>lastPage</c>), copied as
/// they are: what this client reads from them, and what it writes to a daily-bar file, is pinned here.
/// </summary>
public sealed class TossDailyCandleTests
{
    private const string Symbol = "005930";

    /// <summary>openapi.json, <c>/api/v1/candles</c> → 200 → examples → <c>dailyCandles</c> → value.result.</summary>
    internal const string OfficialDailyCandles = """
        {
          "candles": [
            {
              "timestamp": "2026-03-25T00:00:00+09:00",
              "openPrice": "71600",
              "highPrice": "72300",
              "lowPrice": "71500",
              "closePrice": "72000",
              "volume": "3521000",
              "currency": "KRW"
            },
            {
              "timestamp": "2026-03-24T00:00:00+09:00",
              "openPrice": "71200",
              "highPrice": "71800",
              "lowPrice": "71000",
              "closePrice": "71600",
              "volume": "2984000",
              "currency": "KRW"
            }
          ],
          "nextBefore": "2026-03-24T00:00:00+09:00"
        }
        """;

    /// <summary>openapi.json, <c>/api/v1/candles</c> → 200 → examples → <c>lastPage</c> → value.result.</summary>
    internal const string OfficialLastPage = """
        {
          "candles": [
            {
              "timestamp": "2026-03-20T00:00:00+09:00",
              "openPrice": "70800",
              "highPrice": "71200",
              "lowPrice": "70500",
              "closePrice": "71000",
              "volume": "2112000",
              "currency": "KRW"
            }
          ],
          "nextBefore": null
        }
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TossDailyBarClient Daily(TossHarness h) => new(h.Api, h.Logs.For<TossDailyBarClient>());

    private static Dictionary<string, string> Query(FakeTossServer.Request request) =>
        request.Query.Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1], StringComparer.Ordinal);

    [Fact]
    public async Task TheOfficialExample_ReadsAsTheDaysItNames_InThePricesAsTheyAre_OldestFirst()
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/candles", OfficialDailyCandles);

        var bars = await Daily(h).GetDailyBarsAsync(Symbol, new DateOnly(2026, 3, 25), 2, Ct);

        Assert.Equal(
            [
                new DailyBar(Symbol, new DateOnly(2026, 3, 24), 71200m, 71800m, 71000m, 71600m, 2_984_000),
                new DailyBar(Symbol, new DateOnly(2026, 3, 25), 71600m, 72300m, 71500m, 72000m, 3_521_000)
            ],
            bars);

        // One query: the daily interval, the prices that really traded, and nothing after the day asked for.
        var request = Assert.Single(h.Server.ApiRequests);
        Assert.Equal("/api/v1/candles", request.Path);
        Assert.Equal("symbol=005930&interval=1d&count=2&adjusted=false&before=2026-03-25T00:00:00%2B09:00", request.Query);
        Assert.Null(request.Account); // market data: no account header
    }

    [Fact]
    public async Task MorePagesFollowNextBefore_AndStopOnTheLastPage()
    {
        using var h = new TossHarness();
        h.Server.OnSequence("GET", "/api/v1/candles",
            _ => FakeTossServer.Result(OfficialDailyCandles),
            _ => FakeTossServer.Result(OfficialLastPage));

        var bars = await Daily(h).GetDailyBarsAsync(Symbol, new DateOnly(2026, 3, 25), 260, Ct);

        Assert.Equal(
            [new DateOnly(2026, 3, 20), new DateOnly(2026, 3, 24), new DateOnly(2026, 3, 25)],
            bars.Select(b => b.Date));
        var queries = h.Server.ApiRequests.Select(r => r.Query).ToList();
        Assert.Equal(2, queries.Count); // nextBefore null: no third question
        Assert.Equal("symbol=005930&interval=1d&count=200&adjusted=false&before=2026-03-25T00:00:00%2B09:00", queries[0]);
        Assert.Equal("symbol=005930&interval=1d&count=200&adjusted=false&before=2026-03-24T00:00:00%2B09:00", queries[1]);
    }

    [Fact]
    public async Task ACandleAfterTheDayAskedFor_IsNeverReturned_EvenIfTheAnswerHoldsIt()
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/candles", OfficialDailyCandles); // holds 03-25 although 03-24 was asked for

        var bars = await Daily(h).GetDailyBarsAsync(Symbol, new DateOnly(2026, 3, 24), 5, Ct);

        Assert.Equal([new DateOnly(2026, 3, 24)], bars.Select(b => b.Date));
        Assert.Equal("2026-03-24T00:00:00%2B09:00", Query(h.Server.ApiRequests[0])["before"]);
    }

    [Fact]
    public async Task WhatItReads_IsWhatTheDailyBarFileWrites_ByteForByte()
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/candles", OfficialDailyCandles);
        var bars = await Daily(h).GetDailyBarsAsync(Symbol, new DateOnly(2026, 3, 25), 2, Ct);

        var folder = Path.Combine(h.Root, "daily");
        var store = new DailyBarStore(folder, DailyBarFile.SourceTossDaily);
        store.Merge(bars);

        Assert.Equal(
            "#stonk-daily-bars v1 date=2026-03-25 tz=Asia/Seoul source=toss-daily\n" +
            "symbol,open,high,low,close,volume\n" +
            "005930,71600,72300,71500,72000,3521000\n",
            File.ReadAllText(store.GetPath(new DateOnly(2026, 3, 25))));
        Assert.Equal(bars[0], store.TryRead(new DateOnly(2026, 3, 24))!.Find(Symbol));
        Assert.Equal([new DateOnly(2026, 3, 24), new DateOnly(2026, 3, 25)], store.ListDates());
    }

    [Theory]
    [InlineData("""{"timestamp":"2026-03-25T13:00:00+09:00","openPrice":"1","highPrice":"1","lowPrice":"1","closePrice":"1","volume":"1"}""")] // a US trading day
    [InlineData("""{"timestamp":"2026-03-25T00:00:00+09:00","openPrice":"0","highPrice":"1","lowPrice":"1","closePrice":"1","volume":"1"}""")]
    [InlineData("""{"timestamp":"2026-03-25T00:00:00+09:00","openPrice":"2","highPrice":"1","lowPrice":"1","closePrice":"1","volume":"1"}""")]
    [InlineData("""{"timestamp":"2026-03-25T00:00:00+09:00","openPrice":"1","highPrice":"1","lowPrice":"1","closePrice":"1","volume":"-1"}""")]
    [InlineData("""{"openPrice":"1","highPrice":"1","lowPrice":"1","closePrice":"1","volume":"1"}""")]
    public void ACandleThatIsNotADomesticDailyBar_IsDropped(string candle)
    {
        Assert.Null(TossDailyBarClient.ToBar(Symbol, System.Text.Json.JsonDocument.Parse(candle).RootElement));
    }

    [Fact]
    public async Task ADelistedSymbol_Is404_AndThatReachesTheCaller()
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/candles", _ => FakeTossServer.Error(HttpStatusCode.NotFound, "stock-not-found", "종목을 찾을 수 없습니다."));

        var error = await Assert.ThrowsAsync<TossApiException>(() => Daily(h).GetDailyBarsAsync(Symbol, new DateOnly(2026, 3, 25), 10, Ct));

        Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
        Assert.Equal("stock-not-found", error.Code);
    }

    /// <summary>
    /// Toss allows one access token per client. The daily queries go through the very same API client, token manager
    /// and rate limiter as the minute bars (the client has no token or limiter of its own to hold): no second token is
    /// ever asked for.
    /// </summary>
    [Fact]
    public async Task DailyAndMinuteQueries_ShareOneToken_AndOneRateLimitGroup()
    {
        using var h = new TossHarness();
        h.Time.SetKst(2026, 12, 16, 21, 0, 0);
        h.Server.On("GET", "/api/v1/candles", request =>
            FakeTossServer.Result(Query(request)["interval"] == "1d" ? OfficialDailyCandles : """{"candles":[],"nextBefore":null}"""));

        await h.Bars().GetMinuteBarsAsync(Symbol, new DateOnly(2026, 12, 16), Ct);
        await Daily(h).GetDailyBarsAsync(Symbol, new DateOnly(2026, 3, 25), 2, Ct);
        await h.Bars().GetMinuteBarsAsync(Symbol, new DateOnly(2026, 12, 15), Ct);

        Assert.Equal(1, h.Server.TokensIssued);
        Assert.All(h.Server.ApiRequests, r => Assert.Equal(h.Server.CurrentToken, r.Bearer));

        h.AssertNothingSecretWasLogged();
    }

    [Fact]
    public void ADailyBarFile_RefusesWhatIsNotOne()
    {
        const string good = "#stonk-daily-bars v1 date=2026-03-25 tz=Asia/Seoul source=toss-daily\nsymbol,open,high,low,close,volume\n000660,1,2,1,2,5\n005930,71600,72300,71500,72000,3521000\n";
        var parsed = DailyBarFile.Parse(good);
        Assert.Equal(2, parsed.Bars.Count);
        Assert.Equal("toss-daily", parsed.Source);
        Assert.Equal(good, DailyBarFile.Format(parsed.Date, parsed.Source, parsed.Bars.Reverse()));

        string[] bad =
        [
            good[..^1],                                                    // cut off: no last line break
            good.Replace("v1", "v2", StringComparison.Ordinal),            // unknown version
            good.Replace("Asia/Seoul", "UTC", StringComparison.Ordinal),   // another time zone
            good.Replace("000660,1,2,1,2,5\n", string.Empty, StringComparison.Ordinal) + "000660,1,2,1,2,5\n", // out of order
            good.Replace("000660,1,2,1,2,5", "000660,3,2,1,2,5", StringComparison.Ordinal), // open above high
            good.Replace("000660,1,2,1,2,5", "000660,1,2,1,2,-5", StringComparison.Ordinal),
            good.Replace("000660,1,2,1,2,5", "00066,1,2,1,2,5", StringComparison.Ordinal),
            good.Replace("symbol,open", "code,open", StringComparison.Ordinal),
            good + "\n"                                                    // an empty line
        ];
        foreach (var text in bad)
        {
            Assert.Throws<FormatException>(() => DailyBarFile.Parse(text, "test"));
        }

        Assert.Equal(new DateOnly(2026, 3, 25), parsed.Date);
        Assert.Equal(72000m, parsed.Find("005930")!.Close);
        Assert.Null(parsed.Find("000020"));
    }
}
