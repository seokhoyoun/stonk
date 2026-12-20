using Microsoft.Extensions.Options;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Tests.TestDoubles;
using Stonk.Worker.MarketData;
using Stonk.Worker.Services;
using static Stonk.Tests.MarketData.MarketDataHarness;

namespace Stonk.Tests.MarketData;

/// <summary>
/// Issue #85 on the server: Toss's daily close is the last trade after the regular session, so what the trading side
/// reads as a day's close (the recipes' daily blocks, the size of a buy and the multi-day exits, the morning base price's
/// previous close) is the regular-session close: data.go.kr's daily bar, else the server's own minute bars folded into a
/// day, else Toss's bar marked as such. The day's close time comes from one place (<see cref="IRegularSessionCloses"/>).
/// Symbols and prices are made up.
/// </summary>
public sealed class RegularDailyCloseTests
{
    private const string C = "000100";
    private static readonly DateOnly Tuesday = new(2026, 12, 15);
    private static readonly DateOnly Wednesday = new(2026, 12, 16); // the harness's day
    private static readonly DateOnly Thursday = new(2026, 12, 17);
    private static readonly TimeOnly Close1530 = new(15, 30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A whole session 09:00..<paramref name="last"/>, rising by 10 a minute from <paramref name="open"/>.</summary>
    private static List<MinuteBar> Session(string symbol, DateOnly date, decimal open, TimeOnly? last = null)
    {
        var end = last ?? Close1530;
        var bars = new List<MinuteBar>();
        for (var time = new TimeOnly(9, 0); time <= end; time = time.AddMinutes(1))
        {
            var price = open + bars.Count * 10m;
            bars.Add(new MinuteBar(symbol, date, time, price, price + 5m, price - 5m, price, 10));
        }

        return bars;
    }

    private static decimal LastClose(List<MinuteBar> bars) => bars[^1].Close;

    private static MarketDataHarness Server(params string[] symbols) =>
        new(
            o =>
            {
                o.BackfillEnabled = false;
                o.ExactBarsAfterClose = false;
                o.DailyBarsEnabled = true;
            },
            symbols: symbols);

    // ---- the closing bar and the fold

    [Fact]
    public void TheFold_IsTheResearchRule_OpenFirst_HighLowExtremes_CloseOfTheClosingBar_VolumeSum()
    {
        var bars = Session(A, Wednesday, 20_000m);
        var day = RegularSessionBars.Fold(A, Wednesday, bars, Close1530)!;

        Assert.Equal(new DailyBar(A, Wednesday, 20_000m, LastClose(bars) + 5m, 19_995m, LastClose(bars), 10L * bars.Count), day);
        Assert.Null(DailyBarFile.DescribeProblem(day.Open, day.High, day.Low, day.Close, day.Volume));
    }

    [Theory]
    [InlineData(15, 30, true)]  // the closing auction's bar
    [InlineData(15, 29, true)]  // a symbol not on NXT: its closing auction lands in the bar before the close
    [InlineData(15, 28, false)] // stops before the close: an intraday price
    [InlineData(12, 0, false)]
    public void OnlyBarsThatReachTheClose_GiveADailyBar(int hour, int minute, bool folds)
    {
        var bars = Session(A, Wednesday, 20_000m, new TimeOnly(hour, minute));
        Assert.Equal(folds, RegularSessionBars.Fold(A, Wednesday, bars, Close1530) is not null);
        Assert.Equal(folds, RegularSessionBars.ClosingBar(bars, Close1530) is not null);
    }

    [Fact]
    public void OnADayThatClosesLate_TheCloseIsTheLateBar_AndAFileCutAt1530HasNone()
    {
        var csatClose = new TimeOnly(16, 30);
        var cut = Session(A, Wednesday, 20_000m); // the server kept 09:00~15:30
        Assert.Null(RegularSessionBars.Fold(A, Wednesday, cut, csatClose));

        var whole = Session(A, Wednesday, 20_000m, csatClose);
        Assert.Equal(LastClose(whole), RegularSessionBars.Fold(A, Wednesday, whole, csatClose)!.Close);

        // Bars after the close (an after-market bar that got in) never count.
        var withAfter = Session(A, Wednesday, 20_000m);
        var close = LastClose(withAfter);
        withAfter.Add(new MinuteBar(A, Wednesday, new TimeOnly(16, 0), 99_000m, 99_000m, 99_000m, 99_000m, 1));
        var folded = RegularSessionBars.Fold(A, Wednesday, withAfter, Close1530)!;
        Assert.Equal(close, folded.Close);
        Assert.True(folded.High < 99_000m);
    }

    // ---- the close time comes from one place

    [Fact]
    public void TheCloseOfADay_IsTheCalendarsRecordedClose_ElseTheCalendars_ElseTheConfiguredOne()
    {
        using var h = Server(A);
        var risk = Options.Create(new RiskConfig());
        var calendar = new FakeCalendar();
        calendar.Days[Thursday] = new TradingDay(Thursday, TradingDayStatus.Open, new TimeOnly(10, 0), new TimeOnly(16, 30));
        h.DayLog.Observe(
            new TradingDay(Wednesday, TradingDayStatus.Open, new TimeOnly(10, 0), new TimeOnly(16, 30)),
            [A], "test", MarketTimeZone.SeoulId, DateTimeOffset.UtcNow);

        var closes = new ServerRegularSessionCloses(risk, h.DayLog, calendar);
        Assert.Equal(new TimeOnly(16, 30), closes.CloseOf(Wednesday)); // recorded in state/days
        Assert.Equal(new TimeOnly(16, 30), closes.CloseOf(Thursday));  // the calendar knows it
        Assert.Equal(Close1530, closes.CloseOf(Tuesday));              // the calendar's ordinary day

        var configured = new RiskConfig();
        configured.MarketSession.MarketCloseTime = new TimeOnly(15, 0);
        Assert.Equal(new TimeOnly(15, 0), new ServerRegularSessionCloses(Options.Create(configured)).CloseOf(Tuesday));

        // Days the worker never saw: the table of days with other hours (KrxSessionDays), else 15:30.
        var table = new ServerRegularSessionCloses(Options.Create(new RiskConfig()));
        Assert.Equal(new TimeOnly(16, 30), table.CloseOf(new DateOnly(2023, 11, 16))); // a CSAT day
        Assert.Equal(new TimeOnly(16, 30), table.CloseOf(new DateOnly(2026, 11, 19)));
        Assert.Equal(Close1530, table.CloseOf(new DateOnly(2027, 1, 4)));               // the year's first day: opens late, closes as usual
        Assert.Equal(Close1530, table.CloseOf(Tuesday));                                // an ordinary day
        Assert.Equal(new TimeOnly(15, 0), new ServerRegularSessionCloses(Options.Create(configured)).CloseOf(new DateOnly(2026, 11, 19)));
    }

    // ---- storing: daily/ stays Toss's, daily-minute/ gets the regular-session bars

    [Fact]
    public async Task InTheEvening_TheDayOfASymbolWithFinalMinuteBars_GetsItsRegularSessionClose_AndTheOthersAreMarked()
    {
        using var h = Server(A, B, C);
        Assert.Null(h.Storage.TryPrepare());
        var a = Session(A, Wednesday, 20_000m);
        h.Store.Write(Wednesday, A, MinuteBarFile.SourceTossCandles, a);
        // B: only the bars seen during the session (not final). C: no minute bars at all.
        h.Store.Write(Wednesday, B, MinuteBarFile.SourceTossCandlesLive, Session(B, Wednesday, 30_000m));

        h.Time.SetKst(2026, 12, 16, 21, 0);
        await h.TickUntilIdleAsync();

        // Toss's file is kept as fetched (the daily archive carries it; the research PC compares it).
        Assert.Equal(FakeDailyBarClient.Generated(A, Wednesday), h.Storage.DailyStore.TryRead(Wednesday)!.Find(A));

        var minute = h.Storage.DailyMinuteStore.TryRead(Wednesday)!;
        Assert.Equal(DailyBarFile.SourceMinuteBars, minute.Source);
        Assert.Equal(RegularSessionBars.Fold(A, Wednesday, a, Close1530), Assert.Single(minute.Bars));

        var day = new RegularDailyBars(h.Storage).Day(Wednesday)!;
        Assert.Equal(DailyBarFile.SourceMinuteBars, day[A].Source);
        Assert.Equal(LastClose(a), day[A].Bar.Close);
        Assert.True(day[B].IsTossClose);
        Assert.True(day[C].IsTossClose);
        Assert.Contains(h.DailyLog.Entries, e => e.Message.Contains("read with Toss's close", StringComparison.Ordinal));
        Assert.DoesNotContain(h.DailyLog.Entries, e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Warning);

        // B's final bars come later (the backfill): the next day's run folds them.
        var b = Session(B, Wednesday, 30_000m);
        h.Store.Write(Wednesday, B, MinuteBarFile.SourceTossCandles, b);
        h.Time.SetKst(2026, 12, 17, 21, 0);
        await h.TickUntilIdleAsync();
        Assert.Equal(LastClose(b), new RegularDailyBars(h.Storage).Day(Wednesday)![B].Bar.Close);
    }

    [Fact]
    public void DaysStoredBeforeThisChange_AreFoldedFromTheMinuteBarsStillOnTheServer()
    {
        using var h = Server(A);
        var tuesday = Session(A, Tuesday, 20_000m);
        h.Store.Write(Tuesday, A, MinuteBarFile.SourceTossCandles, tuesday);
        h.Storage.DailyStore.Merge([FakeDailyBarClient.Generated(A, Tuesday), FakeDailyBarClient.Generated(B, Tuesday)]);
        var regular = new RegularDailyBars(h.Storage);
        Assert.Equal((2, 1), regular.CountTossCloses());

        Assert.Equal(1, regular.FoldMissing());
        Assert.Equal(0, regular.FoldMissing()); // done once
        Assert.Equal(LastClose(tuesday), regular.Day(Tuesday)![A].Bar.Close);
        Assert.Equal((1, 1), regular.CountTossCloses()); // B: no minute bars on the server
    }

    [Fact]
    public void OnADayThatClosesLate_AFileCutAt1530IsNotFolded()
    {
        using var h = Server(A);
        h.Store.Write(Tuesday, A, MinuteBarFile.SourceTossCandles, Session(A, Tuesday, 20_000m));
        h.Storage.DailyStore.Merge([FakeDailyBarClient.Generated(A, Tuesday)]);
        var closes = new Dictionary<DateOnly, TimeOnly> { [Tuesday] = new(16, 30) };

        var regular = new RegularDailyBars(h.Storage, new DayCloses(closes));
        Assert.Equal(0, regular.FoldMissing());
        Assert.True(regular.Day(Tuesday)![A].IsTossClose);
    }

    [Fact]
    public void DataGoKrFiles_CopiedIn_ComeFirst_ThenTheMinuteBars_ThenToss()
    {
        using var h = Server(A);
        var toss = FakeDailyBarClient.Generated(A, Tuesday);
        h.Storage.DailyStore.Merge([toss, FakeDailyBarClient.Generated(B, Tuesday), FakeDailyBarClient.Generated(C, Tuesday)]);
        var fromMinutes = new DailyBar(A, Tuesday, 20_000m, 20_100m, 19_900m, 20_050m, 500);
        h.Storage.DailyMinuteStore.Merge([fromMinutes, fromMinutes with { Symbol = B }]);
        var dataGo = new DailyBar(A, Tuesday, 20_000m, 20_100m, 19_900m, 20_040m, 400);
        h.Storage.DailyDataGoStore.Write(Tuesday, [dataGo]);

        var day = new RegularDailyBars(h.Storage).Day(Tuesday)!;
        Assert.Equal((dataGo, DailyBarFile.SourceDataGoKr), (day[A].Bar, day[A].Source));
        Assert.Equal(DailyBarFile.SourceMinuteBars, day[B].Source);
        Assert.Equal((toss with { Symbol = C }).Symbol, day[C].Bar.Symbol);
        Assert.True(day[C].IsTossClose);

        // A damaged data.go.kr file counts as not there.
        File.WriteAllText(h.Storage.DailyDataGoStore.GetPath(Tuesday), "broken");
        Assert.Equal(DailyBarFile.SourceMinuteBars, new RegularDailyBars(h.Storage).Day(Tuesday)![A].Source);
    }

    // ---- reading: the rule's daily bars (daily blocks, the size of a buy, multi-day exits)

    [Fact]
    public void TheRulesDailyBars_HaveTheRegularSessionClose()
    {
        using var h = Server(A);
        h.Storage.DailyStore.Merge([FakeDailyBarClient.Generated(A, Tuesday), FakeDailyBarClient.Generated(A, Wednesday)]);
        var tuesday = Session(A, Tuesday, 20_000m);
        h.Store.Write(Tuesday, A, MinuteBarFile.SourceTossCandles, tuesday);
        new RegularDailyBars(h.Storage).FoldMissing();

        var history = new LiveDailyBarHistory(Options.Create(h.Options), h.Storage).For(Thursday)!;
        var bars = history.Before(A, Thursday);
        Assert.Equal([Tuesday, Wednesday], bars.Select(b => b.Date));
        Assert.Equal(LastClose(tuesday), bars[0].Close);                                  // regular-session close
        Assert.Equal(FakeDailyBarClient.Generated(A, Wednesday).Close, bars[1].Close);    // no minute bars: Toss's, marked
    }

    [Fact]
    public void WithDailyBarsOff_TheRuleSeesNone()
    {
        using var h = Server(A);
        h.Options.DailyBarsEnabled = false;
        h.Storage.DailyStore.Merge([FakeDailyBarClient.Generated(A, Tuesday)]);
        Assert.Null(new LiveDailyBarHistory(Options.Create(h.Options), h.Storage).For(Thursday));
    }

    // ---- the morning base price's previous close

    private static MarketDataHarness Morning(params string[] symbols) =>
        new(
            o =>
            {
                o.BackfillEnabled = false;
                o.ExactBarsAfterClose = false;
                o.BasePriceEstimateEnabled = true;
            },
            symbols: symbols);

    private static async Task<BasePriceEstimate> EstimateAsync(MarketDataHarness h, string symbol)
    {
        h.Time.SetKst(2026, 12, 16, 8, 35);
        await h.TickUntilIdleAsync();
        return Assert.Single(h.Storage.BasePriceStore.TryRead(Wednesday)!.Estimates, e => e.Symbol == symbol);
    }

    [Fact]
    public async Task TheMorningsPreviousClose_WithoutMinuteBars_IsNotTossesClose()
    {
        using var h = Morning(A);
        h.Storage.DailyStore.Merge([FakeDailyBarClient.Generated(A, Tuesday)]);

        var estimate = await EstimateAsync(h, A);

        // Before issue #85 this was Toss's close, which a base price of 70,000 then read as a price change.
        Assert.Null(estimate.PreviousClose);
        Assert.Null(estimate.EstimatedFactor);
        Assert.False(estimate.HasFlag(BasePriceEstimateFlags.Changed));
    }

    [Fact]
    public async Task TheMorningsPreviousClose_IsTheClosingBar_ElseTheRegularSessionDailyBar()
    {
        using var h = Morning(A, B);
        h.Store.Write(Tuesday, A, MinuteBarFile.SourceTossCandles, Session(A, Tuesday, 66_100m)); // closes at 70,000
        h.Storage.DailyStore.Merge([FakeDailyBarClient.Generated(B, Tuesday)]);
        h.Storage.DailyDataGoStore.Write(Tuesday, [new DailyBar(B, Tuesday, 70_000m, 70_000m, 70_000m, 70_000m, 1)]);

        Assert.Equal(70_000m, (await EstimateAsync(h, A)).PreviousClose);
        var b = Assert.Single(h.Storage.BasePriceStore.TryRead(Wednesday)!.Estimates, e => e.Symbol == B);
        Assert.Equal(70_000m, b.PreviousClose);
        Assert.Equal(1m, b.EstimatedFactor);
    }

    [Fact]
    public async Task TheMorningsPreviousClose_OfMinuteBarsThatStopBeforeTheClose_IsNotAnIntradayPrice()
    {
        using var h = Morning(A);
        h.Store.Write(Tuesday, A, MinuteBarFile.SourceTossCandles, Session(A, Tuesday, 60_000m, new TimeOnly(11, 0)));

        Assert.Null((await EstimateAsync(h, A)).PreviousClose);
    }

    private sealed class DayCloses(Dictionary<DateOnly, TimeOnly> days) : IRegularSessionCloses
    {
        public TimeOnly CloseOf(DateOnly date) => days.GetValueOrDefault(date, Close1530);
    }
}
