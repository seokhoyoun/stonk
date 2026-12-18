using Stonk.Core.MarketData;
using Stonk.Worker.MarketData;
using static Stonk.Tests.MarketData.MarketDataHarness;

namespace Stonk.Tests.MarketData;

/// <summary>
/// The server keeps a bounded window of recorded bars; Google Drive and the research machine
/// are the long-term store (docs/market-data.md, docs/data-sync.md). A day leaves the server
/// only after stonk-data-sync confirmed its archive. Made-up bars only.
/// </summary>
public sealed class ServerWindowTests
{
    // The harness clock is 2026-12-16 (a Wednesday); 20:00 is after the close.
    private static readonly DateOnly Today = new(2026, 12, 16);
    private static readonly DateOnly Recent = new(2026, 12, 15);
    private static readonly DateOnly Old = new(2026, 11, 2); // 44 days back, a Monday

    private static MarketDataHarness Server(Action<MarketDataOptions>? configure = null, string? feedFile = null, params string[] symbols) => new(
        o =>
        {
            o.BackfillEnabled = false;
            o.ExactBarsAfterClose = false;
            o.KeepDays = 30;
            configure?.Invoke(o);
        },
        outbox: x => x.Enabled = true,
        feedFile: feedFile,
        symbols: symbols.Length == 0 ? [A] : symbols);

    private static string ArchiveOf(MarketDataHarness h, DateOnly date) =>
        Path.Combine(h.OutboxOptions.Directory, DailyArchive.FileName(date));

    private static string DayFolder(MarketDataHarness h, DateOnly date) =>
        Path.Combine(h.Storage.MinuteDirectory, date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));

    private static async Task AfterCloseAsync(MarketDataHarness h, int minutesLater = 1)
    {
        h.Time.Advance(TimeSpan.FromMinutes(minutesLater));
        await h.TickUntilIdleAsync();
    }

    [Fact]
    public async Task AnOldDay_LeavesTheServer_OnlyAfterItsArchiveIsConfirmedUploaded()
    {
        using var h = Server();
        Assert.Null(h.Storage.TryPrepare());
        h.Store.Write(Old, A, MinuteBarFile.SourceTossCandles, Day(A, Old));
        h.Store.Write(Recent, A, MinuteBarFile.SourceTossCandles, Day(A, Recent));
        h.Time.SetKst(2026, 12, 16, 20, 0);

        await h.TickUntilIdleAsync();

        // Archived, but not confirmed: everything stays, however old.
        Assert.True(File.Exists(ArchiveOf(h, Old)));
        Assert.True(Directory.Exists(DayFolder(h, Old)));

        DataSyncTests.WriteReceipts(h, ArchiveOf(h, Old));
        await AfterCloseAsync(h);

        Assert.False(Directory.Exists(DayFolder(h, Old)));
        Assert.False(File.Exists(ArchiveOf(h, Old))); // on the remote now
        Assert.True(Directory.Exists(DayFolder(h, Recent)));
        Assert.True(File.Exists(ArchiveOf(h, Recent))); // still waiting for its upload
        Assert.True(ReleasedDays.Load(h.Storage.StateDirectory).Contains(Old));
        Assert.Contains(h.Log.Entries, e => e.Message.StartsWith("Freed 1 recorded day(s) from the server", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AReceiptForOtherBytes_OrFilesChangedAfterTheUpload_FreeNothing()
    {
        using var h = Server();
        Assert.Null(h.Storage.TryPrepare());
        h.Store.Write(Old, A, MinuteBarFile.SourceTossCandles, Day(A, Old));
        h.Time.SetKst(2026, 12, 16, 20, 0);
        await h.TickUntilIdleAsync();

        // A receipt whose hash is not the archive's.
        var forged = Path.Combine(h.Root, "other", DailyArchive.FileName(Old));
        Directory.CreateDirectory(Path.GetDirectoryName(forged)!);
        File.WriteAllBytes(forged, [1, 2, 3]);
        DataSyncTests.WriteReceipts(h, forged);
        await AfterCloseAsync(h);
        Assert.True(Directory.Exists(DayFolder(h, Old)));
        Assert.True(File.Exists(ArchiveOf(h, Old)));

        // The right receipt, but the day's files changed since that archive was written.
        var uploaded = Path.Combine(h.Root, "uploaded-copy.tar.gz");
        File.Copy(ArchiveOf(h, Old), uploaded);
        h.Store.Write(Old, B, MinuteBarFile.SourceTossCandles, Day(B, Old));
        DataSyncTests.WriteReceipts(h, uploaded);
        h.Time.Advance(TimeSpan.FromMinutes(1));
        await h.Service.TickAsync(TestContext.Current.CancellationToken); // reads the receipt before the new archive

        Assert.True(File.Exists(h.Store.GetPath(Old, A)));
        Assert.True(File.Exists(h.Store.GetPath(Old, B)));
    }

    [Fact]
    public async Task TheLastSevenDays_StayEvenAboveTheCap_AndTheWaitIsSaidOnceADay()
    {
        using var h = Server(o =>
        {
            o.KeepDays = 0;
            o.MaxTotalMegabytes = 1;
        });
        Assert.Null(h.Storage.TryPrepare());
        h.Store.Write(Recent, A, MinuteBarFile.SourceTossCandles, Day(A, Recent));
        File.WriteAllBytes(Path.Combine(DayFolder(h, Recent), "filler.bin"), new byte[1_200_000]);
        h.Store.Write(Old, A, MinuteBarFile.SourceTossCandles, Day(A, Old));
        File.WriteAllBytes(Path.Combine(DayFolder(h, Old), "filler.bin"), new byte[1_200_000]);
        h.Time.SetKst(2026, 12, 16, 20, 0);
        await h.TickUntilIdleAsync();

        // Above the cap with nothing confirmed: nothing goes, and it is said once.
        await AfterCloseAsync(h);
        Assert.True(Directory.Exists(DayFolder(h, Old)));
        Assert.Single(h.Warnings, e => e.Message.Contains("wait for stonk-data-sync to confirm their upload", StringComparison.Ordinal));

        DataSyncTests.WriteReceipts(h, ArchiveOf(h, Old), ArchiveOf(h, Recent));
        await AfterCloseAsync(h);

        Assert.False(Directory.Exists(DayFolder(h, Old)));   // oldest first, to get under the cap
        Assert.True(Directory.Exists(DayFolder(h, Recent))); // within the last seven days: stays
    }

    [Fact]
    public async Task TheBackfill_WaitsAtTheCap_GoesOnOnceUploadsFreeOldDays_AndNeverFetchesAFreedDayAgain()
    {
        using var h = Server(o =>
        {
            o.BackfillEnabled = true;
            o.BackfillDays = 50;
            o.KeepDays = 10;
            o.MaxTotalMegabytes = 1;
        });
        Assert.Null(h.Storage.TryPrepare());
        h.Store.Write(Old, A, MinuteBarFile.SourceTossCandles, Day(A, Old));
        File.WriteAllBytes(Path.Combine(DayFolder(h, Old), "filler.bin"), new byte[1_200_000]);
        h.Time.SetKst(2026, 12, 16, 20, 0);

        await h.TickUntilIdleAsync();
        await AfterCloseAsync(h);

        Assert.Empty(h.Client.Requests);
        Assert.Single(h.Log.Entries, e => e.Message.StartsWith("Backfill of past minute bars is waiting", StringComparison.Ordinal));

        DataSyncTests.WriteReceipts(h, ArchiveOf(h, Old));
        await AfterCloseAsync(h);

        Assert.False(Directory.Exists(DayFolder(h, Old)));
        Assert.NotEmpty(h.Client.Requests);
        Assert.DoesNotContain(h.Client.Requests, r => r.Date == Old);
        Assert.Contains(h.Client.Requests, r => r.Date == Recent);
    }

    [Fact]
    public async Task BelowTheFreeDiskFloor_TheBackfillPauses_AndAfterTheCloseOnlyTheTradingListIsFetchedAgain()
    {
        var feed = Path.Combine(Path.GetTempPath(), $"stonk-window-feed-{Guid.NewGuid():N}.json");
        File.WriteAllText(feed, RecordingListTests.FeedJson("2026-12-15", [A, B, "035420"]));
        try
        {
            using var h = Server(
                o =>
                {
                    o.BackfillEnabled = true;
                    o.BackfillDays = 5;
                    o.ExactBarsAfterClose = true;
                    o.RecordTopN = 3;
                },
                feedFile: feed);
            h.FeedOptions.TopN = 1; // trading: A only; recording: A, B, 035420
            h.Restart();
            h.FreeBytes = 10L * 1024 * 1024;
            foreach (var symbol in new[] { A, B, "035420" })
            {
                h.Client.Bars[(symbol, Today)] = Day(symbol, Today);
            }

            h.Time.SetKst(2026, 12, 16, 16, 20);
            await h.TickUntilIdleAsync();

            Assert.Equal([(A, Today)], h.Client.Requests);
            Assert.Single(h.DiskLog.Entries, e => e.Message.Contains("LowDiskFreeMegabytes", StringComparison.Ordinal));

            // Room again: the others' day and the backfill go on.
            h.FreeBytes = null;
            await AfterCloseAsync(h);
            Assert.Contains((B, Today), h.Client.Requests);
            Assert.Contains(h.Client.Requests, r => r.Date < Today);
        }
        finally
        {
            File.Delete(feed);
        }
    }

    [Fact]
    public async Task WithTheArchivesOff_TheOldRetentionStillApplies_WithoutWaitingForUploads()
    {
        using var h = new MarketDataHarness(o =>
        {
            o.BackfillEnabled = false;
            o.ExactBarsAfterClose = false;
            o.RetentionDays = 30;
        });
        Assert.Null(h.Storage.TryPrepare());
        h.Store.Write(Old, A, MinuteBarFile.SourceTossCandles, Day(A, Old));
        h.Time.SetKst(2026, 12, 16, 20, 0);

        await h.TickUntilIdleAsync();

        Assert.False(h.Service.DeletesOnlyUploadedDays);
        Assert.False(Directory.Exists(DayFolder(h, Old)));
    }

    [Fact]
    public void TheReceipts_OnlyCountWellFormedLinesForDailyArchives()
    {
        var sha = new string('a', 64);
        var receipts = UploadReceipts.Parse(
            $"stonk-day-2026-12-15.tar.gz\t100\t{sha}\t2026-12-16T11:20:00Z\n" +
            $"../../etc/passwd\t100\t{sha}\tx\n" +
            $"stonk-day-2026-12-14.tar.gz\t-1\t{sha}\tx\n" +
            "stonk-day-2026-12-13.tar.gz\t100\tnot-a-hash\tx\n" +
            $"stonk-day-2026-12-15.tar.gz\t200\t{new string('B', 64)}\t2026-12-16T13:20:00Z\r\n");

        var only = Assert.Single(receipts);
        Assert.Equal("stonk-day-2026-12-15.tar.gz", only.Key);
        Assert.Equal((200L, new string('b', 64)), only.Value); // the last line for a name wins
    }
}
