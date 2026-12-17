using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Tests;

/// <summary>
/// Which finished bar a rule is asked about: each bar at most once, only the bar
/// that just finished, and never a bar that is old or not over yet.
/// </summary>
public sealed class LiveBarTrackerTests
{
    private const string Symbol = "005930";
    private static readonly DateOnly Day = new(2026, 12, 16);

    private static LiveBarTracker Tracker(int maxDelaySeconds = 30) =>
        new(MarketTimeZone.Seoul, new TimeOnly(9, 0), TimeSpan.FromSeconds(maxDelaySeconds));

    private static DateTimeOffset At(int hour, int minute, int second = 0) => new(2026, 12, 16, hour, minute, second, TimeSpan.FromHours(9));

    private static MinuteBar Bar(int hour, int minute, decimal close = 70_000m, long volume = 100, string symbol = Symbol, DateOnly? date = null) =>
        new(symbol, date ?? Day, new TimeOnly(hour, minute), 70_000m, 70_500m, 69_500m, close, volume);

    [Fact]
    public void TheBarThatJustFinished_IsHandedOver_WithHowLateItCame()
    {
        var tracker = Tracker();

        var update = tracker.Update(Symbol, [Bar(9, 0)], At(9, 1, 4), previousClose: 69_000m);

        Assert.Equal([Bar(9, 0)], update.NewBars);
        Assert.Equal([Bar(9, 0)], update.ToEvaluate!.Bars);
        Assert.Equal(TimeSpan.FromSeconds(4), update.Lateness);
        Assert.Equal(new SessionSummary(70_000m, 70_500m, 69_500m, 100, 69_000m), update.ToEvaluate.Session);
        Assert.Equal(0, update.SkippedLateBars);
        Assert.True(tracker.HasBarClosedAt(Symbol, At(9, 1)));
        Assert.False(tracker.HasBarClosedAt(Symbol, At(9, 2)));
    }

    [Fact]
    public void TheSameBar_IsNeverHandedOverTwice()
    {
        var tracker = Tracker();
        Assert.NotNull(tracker.Update(Symbol, [Bar(9, 0)], At(9, 1, 4), null).ToEvaluate);

        for (var second = 5; second < 60; second += 5)
        {
            var again = tracker.Update(Symbol, [Bar(9, 0)], At(9, 1, second), null);
            Assert.Null(again.ToEvaluate);
            Assert.Empty(again.NewBars);
        }

        // Not even when the broker shows it with other values afterwards: it is recorded again, not decided again.
        var changed = tracker.Update(Symbol, [Bar(9, 0, close: 70_200m)], At(9, 1, 20), null);
        Assert.Null(changed.ToEvaluate);
        Assert.Equal([Bar(9, 0, close: 70_200m)], changed.NewBars);
    }

    [Fact]
    public void ABarWhoseMinuteIsNotOver_IsIgnored_WhateverTheCallerThought()
    {
        var tracker = Tracker();

        var update = tracker.Update(Symbol, [Bar(9, 0), Bar(9, 1)], At(9, 1, 20), null);

        Assert.Equal([Bar(9, 0)], update.NewBars);
        Assert.Equal(new TimeOnly(9, 0), update.ToEvaluate!.Bars[^1].Time);
        Assert.False(tracker.HasBarClosedAt(Symbol, At(9, 2)));
    }

    [Fact]
    public void ABarThatComesTooLate_JoinsTheHistory_ButIsNotDecidedOn_EvenLater()
    {
        var tracker = Tracker(maxDelaySeconds: 30);
        tracker.Update(Symbol, [Bar(9, 0)], At(9, 1, 4), null);

        // The 09:01 bar shows up 45 seconds after its minute ended.
        var late = tracker.Update(Symbol, [Bar(9, 0), Bar(9, 1)], At(9, 2, 45), null);
        Assert.Equal([Bar(9, 1)], late.NewBars);
        Assert.Null(late.ToEvaluate);
        Assert.Equal(1, late.SkippedLateBars);

        // The next bar is on time: the rule sees it with the late one in its history.
        var next = tracker.Update(Symbol, [Bar(9, 1), Bar(9, 2)], At(9, 3, 5), null);
        Assert.Equal([new TimeOnly(9, 0), new TimeOnly(9, 1), new TimeOnly(9, 2)], next.ToEvaluate!.Bars.Select(b => b.Time));
        Assert.Equal(0, next.SkippedLateBars);
    }

    [Fact]
    public void AfterAGap_OnlyTheNewestBarIsDecidedOn_AndTheOthersCountAsSkipped()
    {
        var tracker = Tracker();
        tracker.Update(Symbol, [Bar(9, 0)], At(9, 1, 4), null);

        var update = tracker.Update(Symbol, [Bar(9, 1), Bar(9, 2), Bar(9, 3), Bar(9, 4)], At(9, 5, 4), null);

        Assert.Equal(4, update.NewBars.Count);
        Assert.Equal(new TimeOnly(9, 4), update.ToEvaluate!.Bars[^1].Time);
        Assert.Equal(5, update.ToEvaluate.Bars.Count);
        Assert.Equal(3, update.SkippedLateBars);
    }

    [Fact]
    public void TheFirstAnswerOfTheDay_IsHistory_NotLateBars()
    {
        var tracker = Tracker();
        var morning = Enumerable.Range(0, 90).Select(i => Bar(9 + i / 60, i % 60)).ToList(); // 09:00 to 10:29

        var update = tracker.Update(Symbol, morning, At(10, 30, 5), null); // a restart at 10:30

        Assert.Equal(90, update.NewBars.Count);
        Assert.Equal(new TimeOnly(10, 29), update.ToEvaluate!.Bars[^1].Time);
        Assert.Equal(0, update.SkippedLateBars);
    }

    [Fact]
    public void BarsOfAnotherDayOrAnotherSymbol_AreNotPartOfTheDay()
    {
        var tracker = Tracker();

        var update = tracker.Update(
            Symbol,
            [Bar(15, 30, date: Day.AddDays(-1)), Bar(9, 0, symbol: "000660"), Bar(9, 0)],
            At(9, 1, 4),
            null);

        Assert.Equal([Bar(9, 0)], update.NewBars);
        Assert.Single(update.ToEvaluate!.Bars);
    }

    [Fact]
    public void WithNoBarYet_NothingIsHandedOver()
    {
        var update = Tracker().Update(Symbol, [], At(9, 1, 4), null);

        Assert.Empty(update.NewBars);
        Assert.Null(update.ToEvaluate);
    }

    [Fact]
    public void AContextAlreadyHandedOut_DoesNotGrowWhenLaterBarsArrive()
    {
        var tracker = Tracker();
        var first = tracker.Update(Symbol, [Bar(9, 0)], At(9, 1, 4), null).ToEvaluate!;

        tracker.Update(Symbol, [Bar(9, 1)], At(9, 2, 4), null);

        Assert.Single(first.Bars); // no look-ahead through a shared list
    }

    [Fact]
    public void ANewDay_StartsFromNothing()
    {
        var tracker = Tracker();
        tracker.Update(Symbol, [Bar(9, 0)], At(9, 1, 4), null);
        var nextDay = Day.AddDays(1);

        var update = tracker.Update(Symbol, [Bar(9, 0, date: nextDay)], At(9, 1, 4).AddDays(1), null);

        Assert.Single(update.ToEvaluate!.Bars);
        Assert.Equal(nextDay, update.ToEvaluate.Bars[0].Date);
    }

    [Theory]
    [InlineData(9, 1, 3, false, 4)]     // one minute into the session: that minute and a little more
    [InlineData(10, 30, 5, false, 93)]  // nothing known yet at 10:30: the whole morning, plus a little
    [InlineData(15, 30, 0, false, 392)]
    [InlineData(10, 30, 5, true, 4)]    // the 10:28 bar is known: just the newest few
    public void TheNumberOfBarsToAskFor_CoversWhatIsMissing(int hour, int minute, int second, bool knowsUpTo1028, int expected)
    {
        var tracker = Tracker();
        if (knowsUpTo1028)
        {
            tracker.Update(Symbol, [Bar(10, 28)], At(10, 29, 4), null);
        }

        Assert.Equal(expected, tracker.BarsToRequest(Symbol, At(hour, minute, second)));
    }

    [Fact]
    public void TheNumberOfBarsToAskFor_NeverExceedsOneRequestsLimit()
    {
        Assert.Equal(LiveBarTracker.MaxBarsPerRequest, Tracker().BarsToRequest(Symbol, At(23, 0)));
    }
}
