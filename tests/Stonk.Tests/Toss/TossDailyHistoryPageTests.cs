using Stonk.Broker.Toss;
using Stonk.Core.Models;

namespace Stonk.Tests.Toss;

/// <summary>
/// One page of the long daily history (docs/long-history.md L3) on the official OpenAPI examples (1.2.32,
/// <c>dailyCandles</c> and <c>lastPage</c>), the same answers <see cref="TossDailyCandleTests"/> pins.
/// </summary>
public sealed class TossDailyHistoryPageTests
{
    private const string Symbol = "005930";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TossDailyBarClient Daily(TossHarness h) => new(h.Api, h.Logs.For<TossDailyBarClient>());

    [Theory]
    [InlineData(false, "false")]
    [InlineData(true, "true")]
    public async Task OnePage_AsksForTheKindOfPrices_AndTheNextPageIsTheDayBeforeTheOldestRead(bool adjusted, string expected)
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/candles", TossDailyCandleTests.OfficialDailyCandles);

        var page = await Daily(h).GetDailyHistoryPageAsync(Symbol, new DateOnly(2026, 3, 25), adjusted, Ct);

        Assert.Equal([new DateOnly(2026, 3, 24), new DateOnly(2026, 3, 25)], page.Bars.Select(b => b.Date));
        Assert.Equal(new DailyBar(Symbol, new DateOnly(2026, 3, 24), 71200m, 71800m, 71000m, 71600m, 2_984_000), page.Bars[0]);

        // nextBefore (03-24) is the oldest candle read: the next page starts the day before, so pages never repeat.
        Assert.Equal(new DateOnly(2026, 3, 23), page.NextThrough);
        var request = Assert.Single(h.Server.ApiRequests);
        Assert.Equal($"symbol=005930&interval=1d&count=200&adjusted={expected}&before=2026-03-25T00:00:00%2B09:00", request.Query);
        Assert.Null(request.Account);
    }

    [Fact]
    public async Task TheLastPage_HasNoNextPage()
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/candles", TossDailyCandleTests.OfficialLastPage);

        var page = await Daily(h).GetDailyHistoryPageAsync(Symbol, new DateOnly(2026, 3, 23), adjusted: false, Ct);

        Assert.Equal([new DateOnly(2026, 3, 20)], page.Bars.Select(b => b.Date));
        Assert.Null(page.NextThrough);
    }

    [Fact]
    public async Task ACandleAfterTheDayAskedFor_IsNotInThePage()
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/candles", TossDailyCandleTests.OfficialDailyCandles);

        var page = await Daily(h).GetDailyHistoryPageAsync(Symbol, new DateOnly(2026, 3, 24), adjusted: true, Ct);

        Assert.Equal([new DateOnly(2026, 3, 24)], page.Bars.Select(b => b.Date));
    }

    [Fact]
    public async Task ADelistedSymbol_Is404_ToTheCaller()
    {
        using var h = new TossHarness();
        h.Server.On("GET", "/api/v1/candles", _ => FakeTossServer.Error(System.Net.HttpStatusCode.NotFound, "stock-not-found"));

        var error = await Assert.ThrowsAsync<TossApiException>(() => Daily(h).GetDailyHistoryPageAsync(Symbol, new DateOnly(2026, 3, 24), false, Ct));

        Assert.Equal(System.Net.HttpStatusCode.NotFound, error.StatusCode);
    }
}
