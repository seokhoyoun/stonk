using Microsoft.Extensions.Logging;
using Stonk.Core.MarketData;
using Stonk.Worker.MarketData;
using static Stonk.Tests.MarketData.MarketDataHarness;

namespace Stonk.Tests.MarketData;

/// <summary>The recording service on a fake clock, a temporary folder and a stub broker.</summary>
public sealed class MarketDataServiceTests
{
    private static readonly DateOnly Wednesday = new(2026, 12, 16);
    private static readonly DateOnly Tuesday = new(2026, 12, 15);
    private static readonly DateOnly Monday = new(2026, 12, 14);
    private static readonly DateOnly Friday = new(2026, 12, 11);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WithoutCredentials_NothingIsRecorded_NoFolderIsMade_NoBrokerCallIsMade()
    {
        using var h = new MarketDataHarness(withCredentials: false);
        h.Recorder.Offer(Bar(A, Wednesday, 9, 0));
        h.Time.SetKst(2026, 12, 16, 16, 0);

        for (var i = 0; i < 5; i++)
        {
            Assert.False(await h.Service.TickAsync(Ct));
        }

        Assert.Empty(h.Client.Requests);
        Assert.False(Directory.Exists(h.Options.DataDirectory));
        Assert.Equal(0, h.Recorder.QueuedCount);
        Assert.Single(h.Log.Entries, e => e.Message.Contains("KIS credentials are not configured", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhenRecordingIsOff_NothingHappens()
    {
        using var h = new MarketDataHarness(o => o.Enabled = false);
        h.Time.SetKst(2026, 12, 16, 16, 0);

        Assert.False(await h.Service.TickAsync(Ct));

        Assert.Empty(h.Client.Requests);
        Assert.False(Directory.Exists(h.Options.DataDirectory));
    }

    [Fact]
    public async Task WhenTheParentFolderIsMissing_ItWarnsOnce_MakesNothing_AndKeepsGoing()
    {
        // A server whose unit does not have StateDirectory yet.
        using var h = new MarketDataHarness(createParent: false);
        h.Time.SetKst(2026, 12, 16, 16, 0);

        for (var i = 0; i < 20; i++)
        {
            h.Recorder.Offer(Bar(A, Wednesday, 9, i));
            Assert.False(await h.Service.TickAsync(Ct));
        }

        var warning = Assert.Single(h.Warnings);
        Assert.Contains("Market data is NOT being recorded", warning.Message, StringComparison.Ordinal);
        Assert.Contains("The trading loop is not affected", warning.Message, StringComparison.Ordinal);
        Assert.Contains("StateDirectory=stonk-worker", warning.Message, StringComparison.Ordinal);
        Assert.Empty(h.Client.Requests);
        Assert.False(Directory.Exists(h.Root)); // nothing was created anywhere
        Assert.Equal(0, h.Recorder.QueuedCount);
    }

    [Fact]
    public async Task OnceTheFolderAppears_RecordingStartsWithoutARestart()
    {
        using var h = new MarketDataHarness(createParent: false);
        await h.Service.TickAsync(Ct);
        Assert.Single(h.Warnings);

        Directory.CreateDirectory(Path.GetDirectoryName(h.Options.DataDirectory)!); // install.sh was run again
        h.Recorder.Offer(Bar(A, Wednesday, 9, 0));
        await h.Service.TickAsync(Ct);

        Assert.NotNull(h.Store.TryRead(Wednesday, A));
        Assert.Contains(h.Log.Entries, e => e.Level == LogLevel.Information && e.Message.StartsWith("Recording minute bars under", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DuringMarketHours_PolledBarsAreWritten_AndTheBrokerIsNotAsked()
    {
        using var h = new MarketDataHarness();
        h.Client.Bars[(A, Tuesday)] = Day(A, Tuesday);
        h.Recorder.Offer(Bar(A, Wednesday, 9, 58));
        h.Recorder.Offer(Bar(A, Wednesday, 9, 59));

        Assert.False(await h.Service.TickAsync(Ct));

        var file = h.Store.TryRead(Wednesday, A)!;
        Assert.Equal(MinuteBarFile.SourcePollAggregate, file.Source);
        Assert.Equal(2, file.Bars.Count);
        Assert.Empty(h.Client.Requests);
        Assert.True(Directory.Exists(h.Storage.StateDirectory));
    }

    [Fact]
    public async Task AfterTheClose_TodaysPolledBarsAreReplacedByExactOnes_OneSymbolPerTick()
    {
        using var h = new MarketDataHarness(o => o.BackfillEnabled = false, symbols: [A, B]);
        h.Recorder.Offer(Bar(A, Wednesday, 9, 0, 70_050m));
        await h.Service.TickAsync(Ct);
        h.Client.Bars[(A, Wednesday)] = Day(A, Wednesday, 5);
        h.Client.Bars[(B, Wednesday)] = Day(B, Wednesday, 4, 150_000m);

        // 15:35: closed, but not yet ten minutes after the close.
        h.Time.SetKst(2026, 12, 16, 15, 35);
        Assert.False(await h.Service.TickAsync(Ct));
        Assert.Empty(h.Client.Requests);

        h.Time.SetKst(2026, 12, 16, 15, 40);
        Assert.True(await h.Service.TickAsync(Ct));
        Assert.Single(h.Client.Requests);
        Assert.True(await h.Service.TickAsync(Ct));
        Assert.False(await h.Service.TickAsync(Ct));

        Assert.Equal([(A, Wednesday, Wednesday), (B, Wednesday, Wednesday)], h.Client.Requests);
        var a = h.Store.TryRead(Wednesday, A)!;
        Assert.Equal(MinuteBarFile.SourceKisMinuteApi, a.Source);
        Assert.Equal(5, a.Bars.Count);
        Assert.Equal(MinuteBarFile.SourceKisMinuteApi, h.Store.TryRead(Wednesday, B)!.Source);
        Assert.Contains(h.Log.Entries, e => e.Message.Contains("Against the poll-sampled bars: polled=1 exact=5", StringComparison.Ordinal));

        // Asked once: later ticks, and a restart, do not ask again.
        await h.TickUntilIdleAsync();
        h.Restart();
        await h.TickUntilIdleAsync();
        Assert.Equal(2, h.Client.Requests.Count);
    }

    [Fact]
    public async Task ADayWithNoExactBars_KeepsThePolledFile()
    {
        using var h = new MarketDataHarness(o => o.BackfillEnabled = false);
        h.Recorder.Offer(Bar(A, Wednesday, 9, 0));
        await h.Service.TickAsync(Ct);
        h.Time.SetKst(2026, 12, 16, 16, 0);

        await h.TickUntilIdleAsync();

        Assert.Single(h.Client.Requests);
        Assert.Equal(MinuteBarFile.SourcePollAggregate, h.Store.TryRead(Wednesday, A)!.Source);
    }

    [Fact]
    public async Task Backfill_FetchesPastWeekdays_NewestFirst_OnlyWhileTheMarketIsClosed()
    {
        using var h = new MarketDataHarness(o =>
        {
            o.BackfillDays = 5; // back to Friday 12-11
            o.ExactBarsAfterClose = false;
        });
        foreach (var date in new[] { Tuesday, Monday, Friday })
        {
            h.Client.Bars[(A, date)] = Day(A, date);
        }

        // 10:00, market open: nothing is asked.
        Assert.False(await h.Service.TickAsync(Ct));
        Assert.Empty(h.Client.Requests);

        h.Time.SetKst(2026, 12, 16, 20, 0);
        Assert.Equal(3, await h.TickUntilIdleAsync());

        // Saturday 12-13 and Sunday 12-12 are skipped without a query.
        Assert.Equal([(A, Tuesday, Wednesday), (A, Monday, Wednesday), (A, Friday, Wednesday)], h.Client.Requests);
        Assert.Equal([Friday, Monday, Tuesday], h.Store.ListDates());
        Assert.All(h.Store.ListDates(), d => Assert.Equal(MinuteBarFile.SourceKisMinuteApi, h.Store.TryRead(d, A)!.Source));
        Assert.Contains(h.Log.Entries, e => e.Message.Contains("3 symbol-day(s) to fetch", StringComparison.Ordinal));
        Assert.Contains(h.Log.Entries, e => e.Message.Contains("Backfill of past minute bars is complete", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Backfill_ContinuesAfterARestart_WithoutAskingAgainForWhatItHas()
    {
        using var h = new MarketDataHarness(o =>
        {
            o.BackfillDays = 5;
            o.ExactBarsAfterClose = false;
        });
        h.Client.Bars[(A, Tuesday)] = Day(A, Tuesday);
        h.Client.Bars[(A, Friday)] = Day(A, Friday);
        // Monday: the broker has nothing (say, a holiday).
        h.Time.SetKst(2026, 12, 16, 20, 0);

        Assert.True(await h.Service.TickAsync(Ct)); // Tuesday
        h.Restart();                                // the worker is replaced in the middle
        await h.TickUntilIdleAsync();

        Assert.Equal([(A, Tuesday, Wednesday), (A, Monday, Wednesday), (A, Friday, Wednesday)], h.Client.Requests);

        // Another restart: Tuesday and Friday have files, and Monday is remembered as empty.
        h.Restart();
        Assert.Equal(0, await h.TickUntilIdleAsync());
        Assert.Equal(3, h.Client.Requests.Count);
        Assert.True(File.Exists(Path.Combine(h.Storage.StateDirectory, BackfillState.FileName)));
        Assert.True(BackfillState.Load(h.Storage.StateDirectory).IsKnownEmpty(A, Monday));
    }

    [Fact]
    public async Task Backfill_ReplacesAPolledFileOfAPastDay_WithExactBars()
    {
        using var h = new MarketDataHarness(o =>
        {
            o.BackfillDays = 1;
            o.ExactBarsAfterClose = false;
        });
        h.Store.Write(Tuesday, A, MinuteBarFile.SourcePollAggregate, [Bar(A, Tuesday, 9, 0)]);
        h.Client.Bars[(A, Tuesday)] = Day(A, Tuesday, 4);
        h.Time.SetKst(2026, 12, 16, 20, 0);

        await h.TickUntilIdleAsync();

        var file = h.Store.TryRead(Tuesday, A)!;
        Assert.Equal(MinuteBarFile.SourceKisMinuteApi, file.Source);
        Assert.Equal(4, file.Bars.Count);
    }

    [Fact]
    public async Task Backfill_DoesNotFetchDaysThatRetentionWouldDelete()
    {
        using var h = new MarketDataHarness(o =>
        {
            o.BackfillDays = 30;
            o.RetentionDays = 2; // keeps 12-14 and later
            o.ExactBarsAfterClose = false;
        });
        h.Time.SetKst(2026, 12, 16, 20, 0);

        await h.TickUntilIdleAsync();

        Assert.Equal([Tuesday, Monday], h.Client.Requests.Select(r => r.Date));
    }

    [Fact]
    public async Task AfterAFailure_ItBacksOff_ThenGoesOnWithTheRest()
    {
        using var h = new MarketDataHarness(o =>
        {
            o.BackfillDays = 5;
            o.ExactBarsAfterClose = false;
        });
        h.Client.Bars[(A, Tuesday)] = Day(A, Tuesday);
        h.Client.Bars[(A, Monday)] = Day(A, Monday);
        h.Client.FailuresToThrow = 1;
        h.Time.SetKst(2026, 12, 16, 20, 0);

        Assert.False(await h.Service.TickAsync(Ct)); // fails
        var warning = Assert.Single(h.Warnings);
        Assert.Contains("Fetching minute bars failed (1 in a row)", warning.Message, StringComparison.Ordinal);
        Assert.Contains("Trying again in 1 minutes", warning.Message, StringComparison.Ordinal);

        // Within the pause nothing is asked.
        h.Time.Advance(TimeSpan.FromSeconds(30));
        Assert.False(await h.Service.TickAsync(Ct));
        Assert.Single(h.Client.Requests);

        h.Time.Advance(TimeSpan.FromSeconds(31));
        await h.TickUntilIdleAsync();

        // The failed day went to the back of the line and was fetched in the end.
        Assert.Equal([Tuesday, Monday, Friday, Tuesday], h.Client.Requests.Select(r => r.Date));
        Assert.NotNull(h.Store.TryRead(Tuesday, A));
        Assert.NotNull(h.Store.TryRead(Monday, A));
    }

    [Fact]
    public async Task RepeatedFailures_WaitLongerEachTime_UpToAnHour()
    {
        using var h = new MarketDataHarness(o =>
        {
            o.BackfillDays = 5;
            o.ExactBarsAfterClose = false;
        });
        h.Client.FailWhen = (_, _) => true; // e.g. the past-date query is not available to this account
        h.Time.SetKst(2026, 12, 14, 18, 0); // Monday evening: a long night ahead, still closed

        // Nine tries, 61 minutes apart: Monday 18:00 to Tuesday 02:08, closed all the while.
        var waits = new List<string>();
        for (var i = 0; i < 9; i++)
        {
            await h.Service.TickAsync(Ct);
            waits.Add(h.Warnings.Last().Message.Split("Trying again in ")[1].Split(' ')[0]);
            h.Time.Advance(TimeSpan.FromMinutes(61));
        }

        Assert.Equal(["1", "2", "4", "8", "16", "32", "60", "60", "60"], waits);
        Assert.Equal(9, h.Client.Requests.Count);
        Assert.Empty(h.Store.ListDates());
    }

    [Fact]
    public async Task ASymbolThatKeepsFailingToday_IsGivenUp_SoTheOthersAreNotHeldBack()
    {
        using var h = new MarketDataHarness(o => o.BackfillEnabled = false, symbols: [A, B]);
        h.Client.FailWhen = (symbol, _) => symbol == A;
        h.Client.Bars[(B, Wednesday)] = Day(B, Wednesday);
        h.Time.SetKst(2026, 12, 16, 16, 0);

        for (var i = 0; i < 10; i++)
        {
            await h.Service.TickAsync(Ct);
            h.Time.Advance(TimeSpan.FromMinutes(10));
        }

        Assert.Equal(3, h.Client.Requests.Count(r => r.Symbol == A));
        Assert.Equal(MinuteBarFile.SourceKisMinuteApi, h.Store.TryRead(Wednesday, B)!.Source);
    }

    [Fact]
    public async Task Retention_RunsOnceADay_AndDeletesOldDays()
    {
        using var h = new MarketDataHarness(o =>
        {
            o.RetentionDays = 30;
            o.BackfillEnabled = false;
        });
        await h.Service.TickAsync(Ct); // makes the folders
        var old = Wednesday.AddDays(-45);
        h.Store.Write(old, A, MinuteBarFile.SourceKisMinuteApi, Day(A, old));
        h.Store.Write(Tuesday, A, MinuteBarFile.SourceKisMinuteApi, Day(A, Tuesday));

        await h.Service.TickAsync(Ct); // same day: retention already ran
        Assert.Contains(old, h.Store.ListDates());

        h.Time.SetKst(2026, 12, 17, 8, 0);
        await h.Service.TickAsync(Ct);

        Assert.Equal([Tuesday], h.Store.ListDates());
        Assert.Contains(h.Log.Entries, e => e.Message.Contains("retention deleted 1 day(s)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhenTheDiskIsNearlyFull_NothingIsWritten_AndItWarnsOnceADay()
    {
        using var h = new MarketDataHarness(o => o.MinFreeMegabytes = int.MaxValue);
        h.Time.SetKst(2026, 12, 16, 20, 0);

        for (var i = 0; i < 5; i++)
        {
            h.Recorder.Offer(Bar(A, Wednesday, 9, i));
            Assert.False(await h.Service.TickAsync(Ct));
        }

        Assert.Contains("below MarketData:MinFreeMegabytes", Assert.Single(h.Warnings).Message, StringComparison.Ordinal);
        Assert.Empty(h.Store.ListDates());
        Assert.Empty(h.Client.Requests);
    }

    [Fact]
    public async Task FetchRange_ForTheManualCommand_WritesExactBars_AndSkipsWhatIsThere()
    {
        using var h = new MarketDataHarness(symbols: [A, B]);
        h.Client.Bars[(A, Tuesday)] = Day(A, Tuesday);
        h.Client.Bars[(B, Tuesday)] = Day(B, Tuesday);
        h.Client.Bars[(A, Monday)] = Day(A, Monday);
        h.Store.Write(Tuesday, A, MinuteBarFile.SourceKisMinuteApi, Day(A, Tuesday, 1));
        var lines = new List<string>();

        var (written, empty, skipped) = await h.Service.FetchRangeAsync([A, B], Friday.AddDays(1), Tuesday, overwrite: false, lines.Add, Ct);

        // Sat and Sun skipped; Tuesday A already there; Monday B has no bars.
        Assert.Equal((2, 1, 1), (written, empty, skipped));
        Assert.Equal([(B, Tuesday), (A, Monday), (B, Monday)], h.Client.Requests.Select(r => (r.Symbol, r.Date)));
        Assert.Single(h.Store.TryRead(Tuesday, A)!.Bars);
        Assert.Contains("2026-12-15 000660: 3 (09:00~09:02)", lines);
        Assert.Contains("2026-12-14 000660: 0", lines);

        (written, _, skipped) = await h.Service.FetchRangeAsync([A], Tuesday, Tuesday, overwrite: true, lines.Add, Ct);
        Assert.Equal((1, 0), (written, skipped));
        Assert.Equal(3, h.Store.TryRead(Tuesday, A)!.Bars.Count);
    }
}
