using System.Formats.Tar;
using System.IO.Compression;
using Stonk.Backtest;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Data;
using Stonk.Backtest.Synthetic;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Worker.MarketData;
using static Stonk.Tests.MarketData.MarketDataHarness;

namespace Stonk.Tests.MarketData;

/// <summary>
/// Price data from the server to the research machine (docs/data-sync.md): the worker's
/// daily archives in the outbox, and <c>import-days</c> on the other side. Synthetic bars only.
/// </summary>
public sealed class DataSyncTests : IDisposable
{
    private static readonly DateOnly Friday = new(2026, 12, 11);
    private static readonly DateOnly Monday = new(2026, 12, 14);
    private static readonly DateOnly Tuesday = new(2026, 12, 15);
    private static readonly DateOnly Wednesday = new(2026, 12, 16);

    private readonly string _research = Path.Combine(Path.GetTempPath(), $"stonk-research-tests-{Guid.NewGuid():N}");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Archives => Path.Combine(_research, "archives");

    private string Data => Path.Combine(_research, "data");

    public void Dispose()
    {
        if (Directory.Exists(_research))
        {
            Directory.Delete(_research, recursive: true);
        }
    }

    private static MarketDataHarness Server(Action<DataOutboxOptions>? outbox = null) => new(
        o =>
        {
            o.BackfillEnabled = false;
            o.ExactBarsAfterClose = false;
        },
        outbox: outbox ?? (x => x.Enabled = true),
        symbols: [A, B]);

    private static void WriteSyntheticDays(MarketDataHarness h, DateOnly from, int days, int seed = 11) =>
        SyntheticBarGenerator.WriteTo(h.Store, new SyntheticDataSettings { Seed = seed, Symbols = [A, B], From = from, Days = days });

    private static string[] OutboxFiles(MarketDataHarness h) =>
        Directory.Exists(h.OutboxOptions.Directory)
            ? Directory.GetFiles(h.OutboxOptions.Directory).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal).ToArray()
            : [];

    /// <summary>What the research machine's rclone does: copy the outbox into its archive folder.</summary>
    private void Fetch(MarketDataHarness h)
    {
        Directory.CreateDirectory(Archives);
        foreach (var file in Directory.GetFiles(h.OutboxOptions.Directory, DailyArchive.FilePattern))
        {
            File.Copy(file, Path.Combine(Archives, Path.GetFileName(file)), overwrite: true);
        }
    }

    private static async Task<(int ExitCode, string Output, string Error)> Cli(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await BacktestCommandLine.RunAsync(args, output, error, cancellationToken: Ct);
        return (exitCode, output.ToString(), error.ToString());
    }

    private Task<(int ExitCode, string Output, string Error)> ImportAsync() =>
        Cli("import-days", "--archives", Archives, "--data", Data);

    private static Dictionary<string, DateTime> Snapshot(string directory) =>
        Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(directory, f), File.GetLastWriteTimeUtc, StringComparer.Ordinal);

    [Fact]
    public async Task RoundTrip_ServerArchives_ResearchFolder_BacktestReadsTheSameBarsAndWatchlists()
    {
        using var h = Server();
        WriteSyntheticDays(h, Monday, 3); // Monday, Tuesday, Wednesday
        h.Calendar.Days[Wednesday] = new TradingDay(Wednesday, TradingDayStatus.Open, new TimeOnly(9, 0), new TimeOnly(15, 30), Tuesday);

        // Monday: the worker watched only A, from the feed. Tuesday: the worker was not running.
        h.DayLog.Observe(new TradingDay(Monday, TradingDayStatus.Open, new TimeOnly(9, 0), new TimeOnly(15, 30), Friday),
            [A], "feed 2026-12-11", "Asia/Seoul", h.Time.GetUtcNow().AddDays(-2));

        // Wednesday during the session: the worker notes what it watches, and writes no archive.
        await h.Service.TickAsync(Ct);
        Assert.Empty(OutboxFiles(h));

        // After the close but before the day's final bars: the earlier days go out, today does not.
        h.Time.SetKst(2026, 12, 16, 15, 45);
        await h.TickUntilIdleAsync();
        Assert.Equal([DailyArchive.FileName(Monday), DailyArchive.FileName(Tuesday)], OutboxFiles(h));

        // Once the day is final (close + 40 minutes here), today goes out too.
        h.Time.SetKst(2026, 12, 16, 16, 15);
        await h.TickUntilIdleAsync();
        Assert.Equal(
            [DailyArchive.FileName(Monday), DailyArchive.FileName(Tuesday), DailyArchive.FileName(Wednesday)],
            OutboxFiles(h));
        Assert.True(File.Exists(h.DayLog.GetPath(Wednesday)));

        Fetch(h);
        var (code, output, error) = await ImportAsync();
        Assert.True(code == 0, output + error);
        Assert.Contains("더함 3", output, StringComparison.Ordinal);
        Assert.Contains("빠진 거래일 1일: 2026-12-11", output, StringComparison.Ordinal); // Monday's previous business day

        // The same bars, file by file.
        var research = new MinuteBarStore(Data);
        Assert.Equal(h.Store.ListDates(), research.ListDates());
        foreach (var date in h.Store.ListDates())
        {
            Assert.Equal(h.Store.ListSymbols(date), research.ListSymbols(date));
            foreach (var symbol in h.Store.ListSymbols(date))
            {
                var server = h.Store.TryRead(date, symbol)!;
                var local = research.TryRead(date, symbol)!;
                Assert.Equal(server.Source, local.Source);
                Assert.Equal(server.Bars, local.Bars);
            }
        }

        // The watchlists of each day.
        var watchlist = RecordedDayWatchlist.TryLoad(Data, new AllDataSymbolsWatchlist());
        Assert.NotNull(watchlist);
        AssertSelection([A], "recorded feed 2026-12-11", watchlist.GetWatchlist(Monday, [A, B]));
        AssertSelection([A, B], "no-record/all-data", watchlist.GetWatchlist(Tuesday, [A, B]));
        AssertSelection([A, B], "recorded watch-symbols", watchlist.GetWatchlist(Wednesday, [A, B]));

        // The backtest command runs on the folder as it is, with those watchlists.
        var reports = Path.Combine(_research, "out");
        (code, output, error) = await Cli(
            "run", "--data", Data, "--out", reports, "--strategy", "framework-check-do-nothing", "--cash", "1000000");
        Assert.True(code == 0, output + error);
        var daily = File.ReadAllText(Path.Combine(reports, "daily.csv"));
        Assert.Contains("recorded feed 2026-12-11", daily, StringComparison.Ordinal);
        Assert.Contains("no-record/all-data", daily, StringComparison.Ordinal);
        Assert.Contains("recorded watch-symbols", daily, StringComparison.Ordinal);

        // A second round on both sides changes nothing.
        var outboxBefore = Snapshot(h.OutboxOptions.Directory);
        var dataBefore = Snapshot(Data);
        h.Time.SetKst(2026, 12, 16, 20, 0);
        await h.TickUntilIdleAsync();
        h.Restart();
        await h.TickUntilIdleAsync();
        Assert.Equal(outboxBefore, Snapshot(h.OutboxOptions.Directory));

        Fetch(h);
        (code, output, _) = await ImportAsync();
        Assert.Equal(0, code);
        Assert.Contains("더함 0, 바꿈 0, 이미 있음 3", output, StringComparison.Ordinal);
        Assert.Equal(dataBefore, Snapshot(Data));
    }

    private static void AssertSelection(string[] symbols, string origin, WatchlistSelection actual)
    {
        Assert.Equal(symbols, actual.Symbols);
        Assert.Equal(origin, actual.Origin);
    }

    [Fact]
    public async Task DaysMissedWhileTheWorkerWasDown_AreCaughtUp_AndADayTheBackfillChangedIsWrittenAgain()
    {
        using var h = Server();

        // A week of bars written while no archive was made (the outbox was off, or the worker down).
        WriteSyntheticDays(h, new DateOnly(2026, 12, 7), 7); // Mon 7th .. Tue 15th
        h.Time.SetKst(2026, 12, 15, 20, 0);
        await h.TickUntilIdleAsync();
        Assert.Equal(7, OutboxFiles(h).Length);
        Assert.Contains(h.OutboxLog.Entries, e => e.Message.Contains("7 trading day(s) to write", StringComparison.Ordinal));

        Fetch(h);
        Assert.Equal(0, (await ImportAsync()).ExitCode);

        // Later the backfill adds a symbol to an old day: the next day's pass writes that day again, only it.
        var old = new DateOnly(2026, 12, 9);
        var before = Snapshot(h.OutboxOptions.Directory);
        h.Store.Write(old, "035420", MinuteBarFile.SourceTossCandles, Day("035420", old));
        h.Time.SetKst(2026, 12, 16, 8, 0);
        h.Restart();
        await h.TickUntilIdleAsync();
        var after = Snapshot(h.OutboxOptions.Directory);
        var changed = after.Where(kv => before[kv.Key] != kv.Value).Select(kv => kv.Key).ToList();
        Assert.Equal([DailyArchive.FileName(old)], changed);

        // The research side replaces that day with the newer archive.
        Fetch(h);
        var (code, output, _) = await ImportAsync();
        Assert.Equal(0, code);
        Assert.Contains("바꿈 1", output, StringComparison.Ordinal);
        Assert.NotNull(new MinuteBarStore(Data).TryRead(old, "035420"));
    }

    [Fact]
    public async Task ADamagedArchive_IsRefused_AndTheGoodDataStaysAsItWas()
    {
        using var h = Server();
        WriteSyntheticDays(h, Monday, 2);
        h.Time.SetKst(2026, 12, 16, 20, 0);
        await h.TickUntilIdleAsync();
        Fetch(h);
        Assert.Equal(0, (await ImportAsync()).ExitCode);
        var good = Snapshot(Data);

        // 1. Cut off in transfer.
        var monday = Path.Combine(Archives, DailyArchive.FileName(Monday));
        var bytes = File.ReadAllBytes(monday);
        File.WriteAllBytes(monday, bytes[..(bytes.Length / 2)]);

        // 2. A readable archive whose bar file no longer matches its hash.
        var tuesday = Path.Combine(Archives, DailyArchive.FileName(Tuesday));
        var unpacked = Path.Combine(_research, "tamper");
        Directory.CreateDirectory(unpacked);
        using (var input = File.OpenRead(tuesday))
        using (var gzip = new GZipStream(input, CompressionMode.Decompress))
        {
            TarFile.ExtractToDirectory(gzip, unpacked, overwriteFiles: false);
        }

        var csv = Path.Combine(unpacked, "bars", "2026-12-15", A + ".csv");
        File.WriteAllText(csv, File.ReadAllText(csv).Replace("\n09:00,", "\n09:00,1", StringComparison.Ordinal));
        using (var output = File.Create(tuesday))
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax))
        {
            foreach (var file in Directory.GetFiles(unpacked, "*", SearchOption.AllDirectories))
            {
                tar.WriteEntry(file, Path.GetRelativePath(unpacked, file).Replace('\\', '/'));
            }
        }

        // 3. A day the folder does not have yet, damaged as well: it must not appear half-way.
        var wednesday = Path.Combine(Archives, DailyArchive.FileName(Wednesday));
        File.WriteAllBytes(wednesday, bytes[..100]);

        var (code, text, _) = await ImportAsync();

        Assert.Equal(BacktestCommandLine.ExitFailed, code);
        Assert.Contains("거절 3", text, StringComparison.Ordinal);
        Assert.Contains("does not match its hash", text, StringComparison.Ordinal);
        Assert.Equal(good, Snapshot(Data));
        Assert.Empty(Directory.GetDirectories(Data, ".import-*"));
        Assert.False(Directory.Exists(Path.Combine(Data, "2026-12-16")));
    }

    [Fact]
    public async Task TheDaysWatchlist_IsTheFirstListOfTheSession_WithLaterChangesNoted_AndWrittenOnlyWhenItChanges()
    {
        using var h = Server();
        h.Calendar.Days[Wednesday] = new TradingDay(Wednesday, TradingDayStatus.Open, new TimeOnly(9, 0), new TimeOnly(15, 30), Tuesday);
        h.Time.SetKst(2026, 12, 16, 9, 0, 5);
        await h.Service.TickAsync(Ct);
        var path = h.DayLog.GetPath(Wednesday);
        var firstWrite = File.GetLastWriteTimeUtc(path);

        h.Time.SetKst(2026, 12, 16, 10, 0);
        await h.Service.TickAsync(Ct);
        Assert.Equal(firstWrite, File.GetLastWriteTimeUtc(path)); // nothing changed, nothing written

        h.Symbols.Remove(B); // the list the worker watches changes during the day
        h.Restart();
        h.Time.SetKst(2026, 12, 16, 11, 0);
        await h.Service.TickAsync(Ct);

        var record = TradingDayRecordFile.TryRead(path, Wednesday)!;
        Assert.Equal([A, B], record.Watchlist!.Symbols);
        Assert.Equal("watch-symbols", record.Watchlist.Origin);
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 9, 0, 5, TimeSpan.FromHours(9)), record.Watchlist.FirstSeenAt);
        var change = Assert.Single(record.Watchlist.Changes);
        Assert.Equal([A], change.Symbols);
        Assert.Equal(TradingDaySession.StatusOpen, record.Session.Status);
        Assert.Equal("09:00", record.Session.RegularOpen);
        Assert.Equal(Tuesday, record.Session.PreviousBusinessDay);

        // Outside the session nothing more is noted.
        h.Symbols.Add("035420");
        h.Restart();
        h.Time.SetKst(2026, 12, 16, 15, 45);
        await h.Service.TickAsync(Ct);
        Assert.Single(TradingDayRecordFile.TryRead(path, Wednesday)!.Watchlist!.Changes);
    }

    [Fact]
    public void AVersionOneBundle_ThatHoldsADayRecord_IsRefused()
    {
        var folder = Path.Combine(_research, "v1");
        Directory.CreateDirectory(Path.Combine(folder, "bars", "2026-12-16"));
        File.WriteAllText(Path.Combine(folder, "bars", "2026-12-16", "day.json"), "{}");
        File.WriteAllText(Path.Combine(folder, "manifest.json"), """
            {"format":"stonk-minute-bar-bundle","version":1,"createdAt":"2026-12-16T08:00:00+00:00","requestedFrom":"2026-12-16","requestedTo":"2026-12-16",
             "firstDate":null,"lastDate":null,"dateCount":0,"symbolCount":0,"fileCount":0,"barCount":0,"totalBytes":0,"sources":[],"files":[]}
            """);

        var error = Assert.Throws<MinuteBarBundleException>(() => MinuteBarBundle.VerifyDirectory(folder));
        Assert.Contains("is in the bundle but not in the manifest", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheOutboxIsOffByDefault()
    {
        using var h = Server(outbox: _ => { });
        WriteSyntheticDays(h, Monday, 2);
        h.Time.SetKst(2026, 12, 16, 20, 0);
        await h.TickUntilIdleAsync();

        Assert.False(Directory.Exists(h.OutboxOptions.Directory));
        Assert.False(File.Exists(Path.Combine(h.Storage.StateDirectory, DataOutbox.LedgerFileName)));
    }

    [Fact]
    public async Task AtItsCap_TheOutboxWaitsForUploads_AndNeverDeletesAnArchiveThatIsNotConfirmed()
    {
        using var h = Server(o =>
        {
            o.Enabled = true;
            o.MaxTotalMegabytes = 1;
        });
        Directory.CreateDirectory(h.OutboxOptions.Directory);
        var oldest = Path.Combine(h.OutboxOptions.Directory, DailyArchive.FileName(new DateOnly(2026, 1, 5)));
        var older = Path.Combine(h.OutboxOptions.Directory, DailyArchive.FileName(new DateOnly(2026, 1, 6)));
        File.WriteAllBytes(oldest, new byte[800 * 1024]);
        File.WriteAllBytes(older, new byte[300 * 1024]);
        File.SetLastWriteTimeUtc(oldest, DateTime.UtcNow.AddDays(-30));
        File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddDays(-30));

        WriteSyntheticDays(h, Monday, 1);
        h.Time.SetKst(2026, 12, 16, 20, 0);
        await h.TickUntilIdleAsync();
        await h.TickUntilIdleAsync();

        // Nothing deleted, nothing new: the two waiting archives fill the outbox.
        Assert.True(File.Exists(oldest));
        Assert.True(File.Exists(older));
        Assert.False(File.Exists(Path.Combine(h.OutboxOptions.Directory, DailyArchive.FileName(Monday))));
        Assert.Single(h.OutboxLog.Entries, e => e.Message.Contains("No new archive is written until stonk-data-sync confirms uploads", StringComparison.Ordinal));

        // The upload unit confirms them: they leave the outbox and Monday's archive follows.
        WriteReceipts(h, oldest, older);
        h.Time.Advance(TimeSpan.FromMinutes(1));
        await h.TickUntilIdleAsync();

        Assert.False(File.Exists(oldest));
        Assert.False(File.Exists(older));
        Assert.True(File.Exists(Path.Combine(h.OutboxOptions.Directory, DailyArchive.FileName(Monday))));
    }

    /// <summary>What stonk-data-sync writes after its check: name, size, SHA-256, time.</summary>
    internal static void WriteReceipts(MarketDataHarness h, params string[] archives)
    {
        var lines = archives.Select(path =>
            $"{Path.GetFileName(path)}\t{new FileInfo(path).Length}\t{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)))}\t2026-12-16T11:20:00Z\n");
        Directory.CreateDirectory(Path.GetDirectoryName(h.OutboxOptions.UploadReceiptsFile)!);
        var existing = File.Exists(h.OutboxOptions.UploadReceiptsFile) ? File.ReadAllText(h.OutboxOptions.UploadReceiptsFile) : string.Empty;
        File.WriteAllText(h.OutboxOptions.UploadReceiptsFile, existing + string.Concat(lines));
        File.SetLastWriteTimeUtc(h.OutboxOptions.UploadReceiptsFile, DateTime.UtcNow.AddSeconds(existing.Length + lines.Count()));
    }

    [Fact]
    public async Task ABundleOfVersionTwo_StillPassesVerifyBundle_AndTheBacktestReadsItDirectly()
    {
        using var h = Server();
        WriteSyntheticDays(h, Monday, 1);
        h.Time.SetKst(2026, 12, 14, 20, 0);
        await h.TickUntilIdleAsync();
        var archive = Path.Combine(h.OutboxOptions.Directory, DailyArchive.FileName(Monday));

        var (code, output, error) = await Cli("verify-bundle", "--bundle", archive);
        Assert.True(code == 0, output + error);

        var reports = Path.Combine(_research, "out-direct");
        (code, output, error) = await Cli(
            "run", "--data", archive, "--out", reports, "--strategy", "framework-check-do-nothing", "--cash", "1000000");
        Assert.True(code == 0, output + error);
    }
}
