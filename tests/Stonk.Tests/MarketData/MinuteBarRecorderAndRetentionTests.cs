using Microsoft.Extensions.Options;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Tests.TestDoubles;
using Stonk.Worker.MarketData;
using static Stonk.Tests.MarketData.MarketDataHarness;

namespace Stonk.Tests.MarketData;

public sealed class MinuteBarRecorderAndRetentionTests : IDisposable
{
    private static readonly DateOnly Wednesday = new(2026, 12, 16);
    private static readonly DateOnly Thursday = new(2026, 12, 17);
    private readonly string _root;
    private readonly MinuteBarStore _store;

    public MinuteBarRecorderAndRetentionTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"stonk-recorder-tests-{Guid.NewGuid():N}");
        _store = new MinuteBarStore(Path.Combine(_root, "minute"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static MinuteBarRecorder Recorder(bool enabled = true) => new(
        Options.Create(new MarketDataOptions { Enabled = enabled }),
        new CapturingLogger<MinuteBarRecorder>());

    [Fact]
    public void OfferedBars_AreWrittenOnFlush_AsPollAggregate()
    {
        var recorder = Recorder();
        recorder.Offer(Bar(A, Wednesday, 9, 0));
        recorder.Offer(Bar(A, Wednesday, 9, 1));
        recorder.Offer(Bar(B, Wednesday, 9, 0, 150_000m));

        Assert.False(Directory.Exists(_root)); // Offer does no disk work
        var written = recorder.Flush(_store);

        Assert.Equal(2, written);
        var file = _store.TryRead(Wednesday, A)!;
        Assert.Equal(MinuteBarFile.SourcePollAggregate, file.Source);
        Assert.Equal([new TimeOnly(9, 0), new TimeOnly(9, 1)], file.Bars.Select(b => b.Time));
        Assert.Single(_store.TryRead(Wednesday, B)!.Bars);
        Assert.Equal(0, recorder.Flush(_store)); // nothing new
    }

    [Fact]
    public void MinutesWithoutATrade_AreNotRecorded_SoAHolidayLeavesNoFile()
    {
        var recorder = Recorder();
        for (var minute = 0; minute < 30; minute++)
        {
            recorder.Offer(Bar(A, Wednesday, 9, minute, volume: 0));
        }

        Assert.Equal(0, recorder.Flush(_store));
        Assert.Empty(_store.ListDates());
    }

    [Fact]
    public void AfterARestart_TheMorningsBarsAreKept()
    {
        var before = Recorder();
        before.Offer(Bar(A, Wednesday, 9, 0));
        before.Offer(Bar(A, Wednesday, 9, 1));
        before.Flush(_store);

        var after = Recorder(); // a new process
        after.Offer(Bar(A, Wednesday, 10, 30));
        after.Flush(_store);

        Assert.Equal(
            [new TimeOnly(9, 0), new TimeOnly(9, 1), new TimeOnly(10, 30)],
            _store.TryRead(Wednesday, A)!.Bars.Select(b => b.Time));
    }

    [Fact]
    public void ExactBarsAlreadyOnDisk_AreNeverOverwrittenByPolledBars()
    {
        _store.Write(Wednesday, A, MinuteBarFile.SourceKisMinuteApi, [Bar(A, Wednesday, 9, 0, 71_000m)]);
        var recorder = Recorder();
        recorder.Offer(Bar(A, Wednesday, 9, 0, 99_000m));
        recorder.Offer(Bar(A, Wednesday, 9, 1, 99_000m));

        Assert.Equal(0, recorder.Flush(_store));

        var file = _store.TryRead(Wednesday, A)!;
        Assert.Equal(MinuteBarFile.SourceKisMinuteApi, file.Source);
        Assert.Equal(71_000m, Assert.Single(file.Bars).Close);
    }

    [Fact]
    public void ANewDay_StartsANewFile()
    {
        var recorder = Recorder();
        recorder.Offer(Bar(A, Wednesday, 15, 19));
        recorder.Flush(_store);
        recorder.Offer(Bar(A, Thursday, 9, 0));
        recorder.Flush(_store);

        Assert.Equal([Wednesday, Thursday], _store.ListDates());
        Assert.Single(_store.TryRead(Thursday, A)!.Bars);
    }

    [Fact]
    public void WhenRecordingIsOff_NothingIsQueued()
    {
        var recorder = Recorder(enabled: false);
        recorder.Offer(Bar(A, Wednesday, 9, 0));

        Assert.Equal(0, recorder.QueuedCount);
        Assert.Equal(0, recorder.Flush(_store));
    }

    [Fact]
    public void Offer_NeverBlocksOrThrows_AndDropsBarsWhenNothingFlushes()
    {
        var recorder = Recorder();
        for (var i = 0; i < MinuteBarRecorder.QueueCapacity + 500; i++)
        {
            recorder.Offer(Bar(A, Wednesday, 9, i % 60));
        }

        recorder.Offer(null!);

        Assert.Equal(MinuteBarRecorder.QueueCapacity, recorder.QueuedCount);
        Assert.Equal(500, recorder.DroppedCount);
        recorder.Discard();
        Assert.Equal(0, recorder.QueuedCount);
    }

    [Fact]
    public void Flush_ToAFolderThatCannotBeWritten_LogsAndGoesOn()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "minute"), "a file where the folder should be");
        var recorder = Recorder();
        recorder.Offer(Bar(A, Wednesday, 9, 0));

        Assert.Equal(0, recorder.Flush(_store)); // no exception
    }

    [Fact]
    public void Flush_ReplacesAnUnreadableFile()
    {
        var path = _store.GetPath(Wednesday, A);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "not a minute-bar file\n");
        var recorder = Recorder();
        recorder.Offer(Bar(A, Wednesday, 9, 0));

        Assert.Equal(1, recorder.Flush(_store));
        Assert.Single(_store.TryRead(Wednesday, A)!.Bars);
    }

    // ---- retention ----

    private void WriteDay(DateOnly date, int bars = 3) => _store.Write(date, A, MinuteBarFile.SourceKisMinuteApi, Day(A, date, bars));

    [Fact]
    public void Retention_DeletesDaysOlderThanThePeriod_AndKeepsTheRest()
    {
        var today = new DateOnly(2026, 12, 17);
        WriteDay(today.AddDays(-401));
        WriteDay(today.AddDays(-400));
        WriteDay(today.AddDays(-1));
        WriteDay(today);

        var result = MarketDataRetention.Apply(_store.RootDirectory, retentionDays: 400, maxTotalBytes: 0, today, DateTime.UtcNow);

        Assert.Equal([today.AddDays(-401)], result.DeletedDates);
        Assert.Equal([today.AddDays(-400), today.AddDays(-1), today], _store.ListDates());
        Assert.True(result.BytesAfter < result.BytesBefore);
    }

    [Fact]
    public void Retention_DeletesTheOldestDays_WhileTheTotalIsAboveTheCap()
    {
        var today = new DateOnly(2026, 12, 17);
        for (var back = 4; back >= 0; back--)
        {
            WriteDay(today.AddDays(-back), bars: 50);
        }

        var perDay = new FileInfo(_store.GetPath(today, A)).Length;

        // Room for a bit more than two days: the three oldest go.
        var result = MarketDataRetention.Apply(_store.RootDirectory, retentionDays: 0, maxTotalBytes: perDay * 2 + 10, today, DateTime.UtcNow);

        Assert.Equal([today.AddDays(-4), today.AddDays(-3), today.AddDays(-2)], result.DeletedDates);
        Assert.Equal([today.AddDays(-1), today], _store.ListDates());
        Assert.True(result.BytesAfter <= perDay * 2 + 10);
    }

    [Fact]
    public void Retention_NeverDeletesToday_EvenWhenItAloneIsAboveTheCap()
    {
        var today = new DateOnly(2026, 12, 17);
        WriteDay(today, bars: 50);

        var result = MarketDataRetention.Apply(_store.RootDirectory, retentionDays: 1, maxTotalBytes: 1, today, DateTime.UtcNow);

        Assert.Empty(result.DeletedDates);
        Assert.Equal([today], _store.ListDates());
    }

    [Fact]
    public void Retention_TouchesOnlyDateFolders_AndOldTemporaryFiles()
    {
        var today = new DateOnly(2026, 12, 17);
        WriteDay(today.AddDays(-500));
        WriteDay(today);
        var other = Path.Combine(_store.RootDirectory, "keep-me");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "file.txt"), "x");
        File.WriteAllText(Path.Combine(_store.RootDirectory, "loose.txt"), "x");

        var oldTemp = Path.Combine(_store.GetDateDirectory(today), ".005930.csv.aaaa.tmp");
        var newTemp = Path.Combine(_store.GetDateDirectory(today), ".005930.csv.bbbb.tmp");
        File.WriteAllText(oldTemp, "half");
        File.WriteAllText(newTemp, "half");
        File.SetLastWriteTimeUtc(oldTemp, DateTime.UtcNow.AddHours(-3));

        var result = MarketDataRetention.Apply(_store.RootDirectory, 400, 0, today, DateTime.UtcNow);

        Assert.Equal([today.AddDays(-500)], result.DeletedDates);
        Assert.Equal(1, result.DeletedTemporaryFiles);
        Assert.False(File.Exists(oldTemp));
        Assert.True(File.Exists(newTemp)); // may still be in use
        Assert.True(File.Exists(Path.Combine(other, "file.txt")));
        Assert.True(File.Exists(Path.Combine(_store.RootDirectory, "loose.txt")));
    }

    [Fact]
    public void Retention_OnAMissingFolder_DoesNothing()
    {
        var result = MarketDataRetention.Apply(Path.Combine(_root, "nope"), 400, 1024, new DateOnly(2026, 12, 17), DateTime.UtcNow);

        Assert.Empty(result.DeletedDates);
    }

    [Fact]
    public void Comparison_ReportsHowFarPolledBarsAreFromExactOnes_AndWhetherAShiftFitsBetter()
    {
        MinuteBar[] exact =
        [
            new(A, Wednesday, new TimeOnly(9, 0), 100m, 110m, 95m, 105m, 1_000),
            new(A, Wednesday, new TimeOnly(9, 1), 105m, 120m, 105m, 118m, 2_000),
            new(A, Wednesday, new TimeOnly(9, 2), 118m, 119m, 110m, 111m, 500)
        ];
        MinuteBar[] polled =
        [
            new(A, Wednesday, new TimeOnly(9, 0), 100m, 108m, 97m, 105m, 900),   // close matches, range narrower
            new(A, Wednesday, new TimeOnly(9, 1), 105m, 120m, 105m, 117m, 2_050) // range matches, close off by 1
        ];

        var text = MinuteBarComparison.Describe(polled, exact);

        Assert.Equal(
            "polled=2 exact=3 common=2 sameClose=1 sameHighLow=1 largestCloseGap=1 polledVolume=2950 exactVolume=3500 " +
            "sameCloseIfExactOneMinuteEarlier=0 sameCloseIfExactOneMinuteLater=0",
            text);

        // If the broker stamped each bar with its end instead of its start, the polled
        // bars would line up with the exact ones moved one minute earlier.
        var stampedAtEnd = exact.Select(b => b with { Time = b.Time.AddMinutes(1) }).ToArray();
        Assert.Contains("sameCloseIfExactOneMinuteEarlier=3", MinuteBarComparison.Describe(exact, stampedAtEnd), StringComparison.Ordinal);
        Assert.Contains("sameClose=0 ", MinuteBarComparison.Describe(exact, stampedAtEnd), StringComparison.Ordinal);
    }
}
