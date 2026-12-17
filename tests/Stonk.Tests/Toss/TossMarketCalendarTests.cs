using System.Net;
using Microsoft.Extensions.Logging;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;
using Stonk.Core.Risk;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.Toss;

/// <summary>Trading days and holidays from the exchange calendar, and what RiskGuard does with them.</summary>
public sealed class TossMarketCalendarTests
{
    private const string Path = "/api/v1/market-calendar/KR";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ABusinessDay_IsOpen_WithItsRegularSessionHours()
    {
        using var h = new TossHarness();
        h.Server.On("GET", Path, TossExamples.BusinessDay);
        var calendar = h.Calendar();
        var date = new DateOnly(2026, 3, 25);
        Assert.Equal(TradingDayStatus.Unknown, calendar.GetDay(date).Status); // before anyone asked

        await calendar.RefreshAsync(date, Ct);

        Assert.Equal(
            new TradingDay(date, TradingDayStatus.Open, new TimeOnly(9, 0), new TimeOnly(15, 30), new DateOnly(2026, 3, 24)),
            calendar.GetDay(date));
        var request = Assert.Single(h.Server.ApiRequests);
        Assert.Equal("date=2026-03-25", request.Query);
        Assert.Null(request.Account);

        // The neighbours came with the same answer; none of the three is asked for again.
        Assert.Equal(TradingDayStatus.Open, calendar.GetDay(new DateOnly(2026, 3, 24)).Status);
        Assert.Equal(TradingDayStatus.Open, calendar.GetDay(new DateOnly(2026, 3, 26)).Status);
        await calendar.RefreshAsync(date, Ct);
        await calendar.RefreshAsync(new DateOnly(2026, 3, 26), Ct);
        Assert.Single(h.Server.ApiRequests);
        Assert.Single(h.Logs.Entries, e => e.Message == "Exchange calendar for 2026-03-25: trading day, regular session 09:00-15:30.");
    }

    [Fact]
    public async Task AHoliday_IsClosed()
    {
        using var h = new TossHarness();
        h.Server.On("GET", Path, TossExamples.HolidayToday);
        var calendar = h.Calendar();
        var date = new DateOnly(2026, 5, 5);

        await calendar.RefreshAsync(date, Ct);

        Assert.Equal(TradingDayStatus.Closed, calendar.GetDay(date).Status);
        Assert.Null(calendar.GetDay(date).RegularOpen);
        Assert.Equal(new DateOnly(2026, 5, 4), calendar.GetDay(date).PreviousBusinessDay);
        Assert.Contains(h.Logs.Entries, e => e.Message == "Exchange calendar for 2026-05-05: no regular session (holiday).");
    }

    [Fact]
    public async Task ADayWithoutPreMarketButWithARegularSession_IsOpen()
    {
        using var h = new TossHarness();
        h.Server.On("GET", Path, TossExamples.NxtPreMarketHoliday);
        var calendar = h.Calendar();

        await calendar.RefreshAsync(new DateOnly(2026, 3, 25), Ct);

        Assert.Equal(TradingDayStatus.Open, calendar.GetDay(new DateOnly(2026, 3, 25)).Status);
    }

    [Fact]
    public async Task ADayWithChangedHours_KeepsTheHoursTheExchangeGives()
    {
        using var h = new TossHarness();
        h.Server.On("GET", Path, TossExamples.CalendarAnswer(
            TossExamples.CalendarDay("2026-11-19", open: "10:00:00", close: "16:30:00"),
            TossExamples.CalendarDay("2026-11-18"),
            TossExamples.CalendarDay("2026-11-20")));
        var calendar = h.Calendar();

        await calendar.RefreshAsync(new DateOnly(2026, 11, 19), Ct);

        var day = calendar.GetDay(new DateOnly(2026, 11, 19));
        Assert.Equal((new TimeOnly(10, 0), new TimeOnly(16, 30)), (day.RegularOpen!.Value, day.RegularClose!.Value));
    }

    [Theory]
    [InlineData("""{"today":{"date":"2026-12-16","integrated":{"preMarket":null,"regularMarket":null,"afterMarket":null}}}""", TradingDayStatus.Closed)]
    [InlineData("""{"today":{"date":"2026-12-16","integrated":{"regularMarket":{"startTime":null,"endTime":null}}}}""", TradingDayStatus.Unknown)]
    [InlineData("""{"today":{"date":"2026-12-17","integrated":null}}""", TradingDayStatus.Unknown)] // an answer about another day
    [InlineData("""{}""", TradingDayStatus.Unknown)]
    public async Task AnAnswerThatDoesNotSayTheDayIsOpen_DoesNotOpenIt(string result, TradingDayStatus expected)
    {
        using var h = new TossHarness();
        h.Server.On("GET", Path, result);
        var calendar = h.Calendar();

        await calendar.RefreshAsync(new DateOnly(2026, 12, 16), Ct);

        Assert.Equal(expected, calendar.GetDay(new DateOnly(2026, 12, 16)).Status);
    }

    [Fact]
    public async Task WhenTheLookupFails_TheDayStaysUnknown_ItIsSaidOnce_AndAskedAgainAMinuteLater()
    {
        using var h = new TossHarness();
        h.Server.OnSequence("GET", Path,
            _ => FakeTossServer.Error(HttpStatusCode.InternalServerError, "internal-error"),
            _ => FakeTossServer.Result(TossExamples.CalendarAnswer(
                TossExamples.CalendarDay("2026-12-16"), TossExamples.CalendarDay("2026-12-15"), TossExamples.CalendarDay("2026-12-17"))));
        var calendar = h.Calendar();
        var date = new DateOnly(2026, 12, 16);

        await calendar.RefreshAsync(date, Ct); // does not throw
        for (var i = 0; i < 10; i++)
        {
            h.Time.Advance(TimeSpan.FromSeconds(5));
            await calendar.RefreshAsync(date, Ct);
        }

        Assert.Equal(TradingDayStatus.Unknown, calendar.GetDay(date).Status);
        Assert.Single(h.Server.ApiRequests);
        var warning = Assert.Single(h.Logs.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("Until it is known the day counts as closed: no trading", warning.Message, StringComparison.Ordinal);

        h.Time.Advance(TimeSpan.FromSeconds(11));
        await calendar.RefreshAsync(date, Ct);

        Assert.Equal(TradingDayStatus.Open, calendar.GetDay(date).Status);
        Assert.Equal(2, h.Server.ApiRequests.Count);
    }

    [Fact]
    public async Task WhenTheLookupKeepsFailing_ItAsksLessAndLessOften()
    {
        using var h = new TossHarness();
        h.Server.On("GET", Path, _ => FakeTossServer.Error(HttpStatusCode.Forbidden, "ip-not-allowed", "허용되지 않은 IP 입니다."));
        var calendar = h.Calendar();
        var date = new DateOnly(2026, 12, 16);
        var start = h.Time.GetUtcNow();
        var askedAt = new List<int>();

        // The trading loop asks every five seconds for six and a half hours.
        for (var second = 0; second <= 6 * 3600 + 1800; second += 5)
        {
            var before = h.Server.ApiRequests.Count;
            await calendar.RefreshAsync(date, Ct);
            if (h.Server.ApiRequests.Count > before)
            {
                askedAt.Add((int)(h.Time.GetUtcNow() - start).TotalMinutes);
            }

            h.Time.Advance(TimeSpan.FromSeconds(5));
        }

        // After 1, 2, 4 and 8 minutes, then every 15 minutes: about thirty questions, not four hundred.
        Assert.Equal([0, 1, 3, 7, 15, 30, 45], askedAt.Take(7));
        Assert.InRange(askedAt.Count, 25, 35);
        Assert.Equal(TradingDayStatus.Unknown, calendar.GetDay(date).Status);
    }

    [Fact]
    public async Task WithoutCredentials_NothingIsAsked()
    {
        using var h = new TossHarness();
        h.Options.ClientId = string.Empty;

        await h.Calendar().RefreshAsync(new DateOnly(2026, 12, 16), Ct);

        Assert.Empty(h.Server.Requests);
    }

    // ---- RiskGuard with a calendar

    private static readonly DateOnly Wednesday = new(2026, 12, 16);

    [Fact]
    public void OnAHoliday_TheMarketIsNotOpen_ThoughTheClockSaysSessionHours()
    {
        var time = FakeTimeProvider.FromKst(2026, 12, 16, 10, 0);
        var calendar = new FakeCalendar();
        calendar.Days[Wednesday] = new TradingDay(Wednesday, TradingDayStatus.Closed);
        var guard = new RiskGuard(new RiskConfig(), time, calendar);

        Assert.True(guard.IsWithinSessionHours());
        Assert.False(guard.IsMarketOpen());

        var check = guard.EvaluateOrder(new OrderRequest("005930", OrderSide.Sell, OrderType.Market, 1), 70_000m, 0m, 0m);
        Assert.False(check.IsAllowed);
    }

    [Fact]
    public void WhenTheCalendarDoesNotKnowTheDay_TheMarketIsNotOpen()
    {
        var time = FakeTimeProvider.FromKst(2026, 12, 16, 10, 0);
        var guard = new RiskGuard(new RiskConfig(), time, new FakeCalendar { Default = TradingDayStatus.Unknown });

        Assert.True(guard.IsWithinSessionHours());
        Assert.False(guard.IsMarketOpen());
        Assert.False(guard.EvaluateOrder(new OrderRequest("005930", OrderSide.Buy, OrderType.Limit, 1, 70_000m), 70_000m, 0m, 0m).IsAllowed);
    }

    [Theory]
    [InlineData(9, 30, false)]  // the exchange opens at 10:00 that day
    [InlineData(10, 0, true)]
    [InlineData(15, 29, true)]
    [InlineData(15, 45, false)] // the exchange is still open, but this program trades until 15:30 only
    public void OnADayWithChangedHours_BothTheProgramsHoursAndTheExchangesMustSayOpen(int hour, int minute, bool expected)
    {
        var time = FakeTimeProvider.FromKst(2026, 12, 16, hour, minute);
        var calendar = new FakeCalendar();
        calendar.Days[Wednesday] = new TradingDay(Wednesday, TradingDayStatus.Open, new TimeOnly(10, 0), new TimeOnly(16, 30));

        Assert.Equal(expected, new RiskGuard(new RiskConfig(), time, calendar).IsMarketOpen());
    }

    [Fact]
    public void WithoutACalendar_RiskGuardBehavesAsBefore()
    {
        var time = FakeTimeProvider.FromKst(2026, 12, 16, 10, 0);

        Assert.True(new RiskGuard(new RiskConfig(), time).IsMarketOpen()); // the backtest: its data says which days traded
    }
}
