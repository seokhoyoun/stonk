using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Data;
using Stonk.Broker.Toss;
using Stonk.Core.Feeds;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Trading;
using Stonk.Tests.Backtest;
using Stonk.Tests.TestDoubles;
using Stonk.Worker;
using Stonk.Worker.MarketData;
using Stonk.Worker.Services;
using static Stonk.Tests.MarketData.MarketDataHarness;

namespace Stonk.Tests.MarketData;

/// <summary>
/// Holding period step H2 (docs/holding-period.md 5.7, docs/daily-bar-format.md): the server's daily bars, the daily
/// archive of version 3 that carries them, and <c>import-days</c> taking versions 2 and 3. Off by default; when on,
/// never during the session or the hour before it, never in the way of the trading loop, and a failure only logs.
/// Symbols and prices are made up.
/// </summary>
public sealed class DailyBarsTests
{
    private const string Held = "000100";
    private static readonly DateOnly Wednesday = new(2026, 12, 16); // the harness's day
    private static readonly DateOnly Tuesday = new(2026, 12, 15);
    private static readonly DateOnly Thursday = new(2026, 12, 17);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MarketDataHarness Server(bool daily = true, bool outbox = false, Action<MarketDataOptions>? configure = null, params string[] symbols) =>
        new(
            o =>
            {
                o.BackfillEnabled = false;
                o.ExactBarsAfterClose = false;
                o.DailyBarsEnabled = daily;
                configure?.Invoke(o);
            },
            outbox: x => x.Enabled = outbox,
            symbols: symbols);

    private static string ArchivePath(MarketDataHarness h, DateOnly date) => Path.Combine(h.OutboxOptions.Directory, DailyArchive.FileName(date));

    private static MinuteBarBundleManifest Unpack(MarketDataHarness h, string archive, out string folder)
    {
        folder = Path.Combine(h.Root, "unpacked", Guid.NewGuid().ToString("N"));
        return MinuteBarBundle.Extract(archive, folder);
    }

    private static MinuteBarBundleManifest Unpack(MarketDataHarness h, string archive) => Unpack(h, archive, out _);

    // ---- off by default

    [Fact]
    public void ItIsOffByDefault_EverywhereTheWorkerReadsSettings()
    {
        var defaults = new MarketDataOptions();
        Assert.False(defaults.DailyBarsEnabled);
        Assert.Equal(new TimeOnly(20, 30), defaults.DailyBarsFetchAfter);
        Assert.Equal(60, defaults.DailyBarsQuietMinutesBeforeOpen);
        Assert.Equal(260, defaults.DailyBarsHistoryDays);
        var shipped = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "appsettings.json"))).RootElement;
        var marketData = shipped.GetProperty("MarketData");
        Assert.False(marketData.GetProperty("DailyBarsEnabled").GetBoolean());
        Assert.Equal("20:30:00", marketData.GetProperty("DailyBarsFetchAfter").GetString());
    }

    [Fact]
    public async Task WhenOff_NothingIsAskedReadOrWritten_AndTheArchivesStayVersionTwo()
    {
        using var h = Server(daily: false, outbox: true);
        Assert.Null(h.Storage.TryPrepare());
        h.Store.Write(Tuesday, A, MinuteBarFile.SourceTossCandles, Day(A, Tuesday));
        h.Store.Write(Wednesday, A, MinuteBarFile.SourceTossCandles, Day(A, Wednesday));

        foreach (var (hour, minute) in new[] { (16, 30), (21, 0), (23, 30) })
        {
            h.Time.SetKst(2026, 12, 16, hour, minute);
            await h.TickUntilIdleAsync();
        }

        Assert.Empty(h.DailyClient.Requests);
        Assert.False(Directory.Exists(h.Storage.DailyDirectory));
        Assert.False(File.Exists(h.Daily.StatePath));
        Assert.Empty(h.DailyLog.Entries);
        foreach (var date in new[] { Tuesday, Wednesday })
        {
            var manifest = Unpack(h, ArchivePath(h, date));
            Assert.Equal(MinuteBarBundle.FormatVersionWithDays, manifest.Version);
            Assert.Null(manifest.DailyBars);
        }

        Assert.DoesNotContain("dailies", File.ReadAllText(h.Outbox.LedgerPath), StringComparison.OrdinalIgnoreCase);
    }

    // ---- when it asks

    [Theory]
    [InlineData(9, 30)]  // the session
    [InlineData(15, 45)] // after the close, NXT still trading
    [InlineData(16, 30)] // the after-close fetch's time
    [InlineData(20, 29)] // NXT just ended
    [InlineData(8, 0)]   // the hour before the open
    [InlineData(8, 59)]
    public async Task WhenOn_ItAsksNothing_DuringTheSession_BeforeTheEvening_OrInTheHourBeforeTheOpen(int hour, int minute)
    {
        using var h = Server(symbols: [A, B]);
        h.Time.SetKst(2026, 12, 16, hour, minute);
        for (var i = 0; i < 20; i++)
        {
            await h.Service.TickAsync(Ct);
            h.Time.Advance(TimeSpan.FromSeconds(2));
        }

        Assert.Empty(h.DailyClient.Requests);
        Assert.False(Directory.Exists(h.Storage.DailyDirectory));
    }

    [Fact]
    public async Task InTheEvening_ItFetchesTheRecordingListAndTheHeld_AYearTheFirstTime_ThenOnlyTheNewDay()
    {
        using var h = Server(symbols: [A, B]);
        h.Held.Add(Held);
        h.Held.Add(A); // held and on the list: asked once
        h.Time.SetKst(2026, 12, 16, 21, 0);
        await h.TickUntilIdleAsync();

        Assert.Equal(
            [(A, Wednesday, 260), (B, Wednesday, 260), (Held, Wednesday, 260)],
            h.DailyClient.Requests.Select(r => (r.Symbol, r.Through, r.Count)).ToList());
        var day = h.Storage.DailyStore.TryRead(Wednesday)!;
        Assert.Equal(DailyBarFile.SourceTossDaily, day.Source);
        Assert.Equal(new[] { B, A, Held }.Order(StringComparer.Ordinal), day.Bars.Select(b => b.Symbol));
        Assert.Equal(FakeDailyBarClient.Generated(A, Wednesday), day.Find(A));
        Assert.Equal(260, h.Storage.DailyStore.ListDates().Count);

        // Again the same evening: nothing more.
        h.Time.Advance(TimeSpan.FromHours(1));
        await h.TickUntilIdleAsync();
        Assert.Equal(3, h.DailyClient.Requests.Count);

        // A restart the next morning before the quiet hour: the state says Wednesday is done.
        h.Restart();
        h.Time.SetKst(2026, 12, 17, 6, 30);
        await h.TickUntilIdleAsync();
        Assert.Equal(3, h.DailyClient.Requests.Count);

        // Thursday evening: one day each.
        h.Time.SetKst(2026, 12, 17, 21, 0);
        await h.TickUntilIdleAsync();
        Assert.Equal(
            [(A, Thursday, 1), (B, Thursday, 1), (Held, Thursday, 1)],
            h.DailyClient.Requests.Skip(3).Select(r => (r.Symbol, r.Through, r.Count)).ToList());
        Assert.Equal(3, h.Storage.DailyStore.TryRead(Thursday)!.Bars.Count);
    }

    [Fact]
    public async Task BeforeTheEvening_OutsideTheQuietHour_TheNewestDayIsTheWeekdayBefore()
    {
        using var h = Server(symbols: [A]);
        h.Time.SetKst(2026, 12, 21, 7, 0); // a Monday morning: the newest day is Friday the 18th
        await h.TickUntilIdleAsync();

        Assert.Equal([(A, new DateOnly(2026, 12, 18))], h.DailyClient.Requests.Select(r => (r.Symbol, r.Through)).ToList());
        Assert.Null(h.Daily.FetchThrough(new DateTimeOffset(2026, 12, 21, 8, 30, 0, TimeSpan.FromHours(9))));
        Assert.Equal(new DateOnly(2026, 12, 18), h.Daily.FetchThrough(new DateTimeOffset(2026, 12, 20, 22, 0, 0, TimeSpan.FromHours(9)))); // Sunday
    }

    // ---- failures only log

    [Fact]
    public async Task AFailure_IsLoggedAndSkipped_NeverThrown_AndTheMinuteBarsDoNotBackOff()
    {
        using var h = Server(symbols: [A, B], configure: o =>
        {
            o.BackfillEnabled = true;
            o.BackfillDays = 3;
        });
        h.DailyClient.ThrowFor = s => s == A ? new HttpRequestException("stub: connection reset") : null;
        h.Time.SetKst(2026, 12, 16, 21, 0);

        await h.TickUntilIdleAsync();

        // A failed and waits; the backfill of minute bars went on all the same.
        Assert.Equal([A], h.DailyClient.Requests.Select(r => r.Symbol).ToList());
        Assert.NotEmpty(h.Client.Requests);
        var warning = Assert.Single(h.DailyLog.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("The trading loop is not affected", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(h.Log.Entries, e => e.Message.Contains("Fetching minute bars failed", StringComparison.Ordinal));

        // After the pause B goes, then A again; after three failures A is left until tomorrow.
        for (var i = 0; i < 4; i++)
        {
            h.Time.Advance(DailyBars.PauseAfterFailure);
            await h.TickUntilIdleAsync();
        }

        Assert.Equal(DailyBars.AttemptsPerDay, h.DailyClient.Requests.Count(r => r.Symbol == A));
        Assert.Single(h.DailyClient.Requests, r => r.Symbol == B);
        Assert.Contains(h.DailyLog.Entries, e => e.Message.Contains("Left until tomorrow", StringComparison.Ordinal));
        Assert.NotNull(h.Storage.DailyStore.TryRead(Wednesday)!.Find(B));
        Assert.Null(h.Storage.DailyStore.TryRead(Wednesday)!.Find(A));
    }

    [Fact]
    public async Task ADelistedSymbol_Answering404_IsNotedOnce_AndAskedAgainOnlyTheNextDay()
    {
        using var h = Server(symbols: [A, B]);
        h.DailyClient.ThrowFor = s => s == B
            ? new TossApiException(System.Net.HttpStatusCode.NotFound, "stock-not-found", "종목을 찾을 수 없습니다.", null, "daily candle query")
            : null;
        h.Time.SetKst(2026, 12, 16, 21, 0);
        await h.TickUntilIdleAsync();
        h.Time.Advance(TimeSpan.FromHours(1));
        await h.TickUntilIdleAsync();

        Assert.Single(h.DailyClient.Requests, r => r.Symbol == B);
        Assert.Single(h.DailyLog.Entries, e => e.Message.Contains("does not know " + B, StringComparison.Ordinal));
        Assert.DoesNotContain(h.DailyLog.Entries, e => e.Level >= LogLevel.Warning);

        h.Time.SetKst(2026, 12, 17, 21, 0);
        await h.TickUntilIdleAsync();
        Assert.Equal(2, h.DailyClient.Requests.Count(r => r.Symbol == B));
        Assert.Single(h.DailyLog.Entries, e => e.Message.Contains("does not know " + B, StringComparison.Ordinal));
    }

    [Fact]
    public async Task OldDailyFiles_LeaveAfterTheirOwnWindow_NotTheMinuteBarsWindow()
    {
        using var h = Server(symbols: [A], configure: o => o.DailyBarsKeepDays = 30);
        h.Time.SetKst(2026, 12, 16, 21, 0);
        await h.TickUntilIdleAsync();

        var dates = h.Storage.DailyStore.ListDates();
        Assert.True(dates[0] >= Wednesday.AddDays(-30));
        Assert.Equal(Wednesday, dates[^1]);
    }

    // ---- the daily archive, version 3

    [Fact]
    public async Task TheDaysArchive_CarriesItsDailyBars_AsVersionThree_AndANewSymbolsHistoryDoesNotSendOldDaysAgain()
    {
        using var h = Server(outbox: true, symbols: [A]);
        Assert.Null(h.Storage.TryPrepare());
        h.Store.Write(Tuesday, A, MinuteBarFile.SourceTossCandles, Day(A, Tuesday));
        h.Store.Write(Wednesday, A, MinuteBarFile.SourceTossCandles, Day(A, Wednesday));

        // After the close: the archives as before (no daily bars yet), version 2.
        h.Time.SetKst(2026, 12, 16, 16, 30);
        await h.TickUntilIdleAsync();
        Assert.Equal(MinuteBarBundle.FormatVersionWithDays, Unpack(h, ArchivePath(h, Wednesday)).Version);

        // The evening: the daily bars come, and each day of the window goes out once more with its own.
        h.Time.SetKst(2026, 12, 16, 21, 0);
        await h.TickUntilIdleAsync();
        foreach (var date in new[] { Tuesday, Wednesday })
        {
            var manifest = Unpack(h, ArchivePath(h, date), out var folder);
            Assert.Equal(MinuteBarBundle.FormatVersionWithDailyBars, manifest.Version);
            var daily = Assert.Single(manifest.DailyBars!);
            Assert.Equal($"bars/{date:yyyy-MM-dd}/daily.csv", daily.Path);
            Assert.Equal(DailyBarFile.SourceTossDaily, daily.Source);
            Assert.Equal(1, daily.Rows);
            Assert.Equal(
                File.ReadAllBytes(h.Storage.DailyStore.GetPath(date)),
                File.ReadAllBytes(Path.Combine(folder, "bars", date.ToString("yyyy-MM-dd"), "daily.csv")));
            Assert.Equal([A], manifest.Files.Select(f => f.Symbol)); // the minute bars as they were
        }

        var before = new[] { Tuesday, Wednesday }.ToDictionary(d => d, d => File.ReadAllBytes(ArchivePath(h, d)));

        // A symbol held from now on: its year of history goes into the old daily files, but the days' archives
        // already carried daily bars, so the window is not sent again.
        h.Held.Add(Held);
        h.Time.Advance(TimeSpan.FromMinutes(10));
        await h.TickUntilIdleAsync();
        Assert.Contains(h.DailyClient.Requests, r => r.Symbol == Held && r.Count == 260);
        Assert.Equal(2, h.Storage.DailyStore.TryRead(Tuesday)!.Bars.Count);
        foreach (var (date, bytes) in before)
        {
            Assert.Equal(bytes, File.ReadAllBytes(ArchivePath(h, date)));
        }
    }

    // ---- reading archives: version 3 checked as closely as 2

    [Fact]
    public void AVersionThreeManifest_MustListItsDailyFile_AndAnOlderVersionMustNot()
    {
        using var h = Server();
        var (archive, _) = MakeArchive(h, Wednesday, withDaily: true);

        var folder = Path.Combine(h.Root, "v3");
        var manifest = MinuteBarBundle.Extract(archive, folder);
        Assert.Equal(3, manifest.Version);
        var manifestPath = Path.Combine(folder, MinuteBarBundle.ManifestName);
        var original = File.ReadAllText(manifestPath);

        void Expect(Func<JsonObject, JsonObject> change, string fragment)
        {
            var node = JsonNode.Parse(original)!.AsObject();
            File.WriteAllText(manifestPath, change(node).ToJsonString());
            var error = Assert.Throws<MinuteBarBundleException>(() => MinuteBarBundle.VerifyDirectory(folder));
            Assert.Contains(fragment, error.Message, StringComparison.Ordinal);
        }

        Expect(n => { n["version"] = 2; return n; }, "must not list daily-bar files");
        Expect(n => { n.Remove("dailyBars"); return n; }, "has no list of daily-bar files");
        Expect(n => { n["version"] = 4; return n; }, "not supported");
        Expect(n => { n["dailyBars"]![0]!["rows"] = 5; return n; }, "does not hold what the manifest says");
        Expect(n => { n["dailyBars"]![0]!["sha256"] = new string('0', 64); return n; }, "does not match its hash");
        Expect(n => { n["dailyBars"]!.AsArray().Clear(); return n; }, "is in the bundle but not in the manifest");

        File.WriteAllText(manifestPath, original);
        Assert.Equal(3, MinuteBarBundle.VerifyDirectory(folder).Version);
    }

    [Fact]
    public void ImportDays_TakesVersionTwoAndThree_AndLeavesTheServersDailyBarsInTheDayFolder()
    {
        using var h = Server();
        var archives = Path.Combine(h.Root, "archives");
        var data = Path.Combine(h.Root, "data");
        var (v2, _) = MakeArchive(h, Tuesday, withDaily: false);
        var (v3, daily) = MakeArchive(h, Wednesday, withDaily: true);
        Directory.CreateDirectory(archives);
        File.Copy(v2, Path.Combine(archives, DailyArchive.FileName(Tuesday)));
        File.Copy(v3, Path.Combine(archives, DailyArchive.FileName(Wednesday)));

        var output = new StringWriter();
        var code = Stonk.Backtest.Cli.BacktestCommandLine.ImportDays(archives, data, null, output);

        Assert.Equal(Stonk.Backtest.Cli.BacktestCommandLine.ExitOk, code);
        Assert.Contains("더함  stonk-day-2026-12-15.tar.gz", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("더함  stonk-day-2026-12-16.tar.gz", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("토스 일봉 2종목", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("거절 0.", output.ToString(), StringComparison.Ordinal);

        // The minute bars as before; the daily file beside them, read by the research side, skipped by the bar readers.
        var store = new MinuteBarStore(data);
        Assert.Equal([A], store.ListSymbols(Tuesday));
        Assert.Equal([A], store.ListSymbols(Wednesday));
        Assert.False(File.Exists(DailyBarSources.TossPath(data, Tuesday)));
        var sources = new DailyBarSources(data, null);
        Assert.Equal(daily, sources.Toss(Wednesday)!.Bars);
        // The Toss close is not the regular-session close (issue #85): with no data.go.kr day, the minute bars are the bar.
        Assert.Equal(DailyBarFile.SourceMinuteBars, sources.Read(Wednesday)[A].Source);
    }

    /// <summary>
    /// Issue #85: the research PC's day folders had no import.json, so every version 3 archive was kept out ("둠") and
    /// no daily.csv reached the folder. A folder that is the archive's own files (an earlier copy without import.json)
    /// is taken as the archive's and replaced; a folder with anything of its own keeps every file and only gets the
    /// side files it lacks.
    /// </summary>
    [Fact]
    public void ImportDays_ADayFolderWithoutImportJson_ThatIsACopyOfTheArchive_IsReplaced_AndGetsItsDailyBars()
    {
        using var h = Server();
        var archives = Path.Combine(h.Root, "archives-copy");
        var data = Path.Combine(h.Root, "data-copy");
        var (v2, _) = MakeArchive(h, Wednesday, withDaily: false);
        var (v3, daily) = MakeArchive(h, Wednesday, withDaily: true);

        // The day as an older copy left it: the version 2 archive's files, no import.json.
        Unpack(h, v2, out var unpacked);
        var day = Path.Combine(data, "2026-12-16");
        Directory.CreateDirectory(day);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(unpacked, "bars", "2026-12-16")))
        {
            File.Copy(file, Path.Combine(day, Path.GetFileName(file)));
        }

        Assert.False(File.Exists(Path.Combine(day, DailyArchiveImporter.ImportFileName)));
        Directory.CreateDirectory(archives);
        File.Copy(v3, Path.Combine(archives, DailyArchive.FileName(Wednesday)));

        var output = new StringWriter();
        Assert.Equal(Stonk.Backtest.Cli.BacktestCommandLine.ExitOk, Stonk.Backtest.Cli.BacktestCommandLine.ImportDays(archives, data, null, output));
        Assert.Contains("바꿈  stonk-day-2026-12-16.tar.gz", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("바꿈 1,", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(daily, new DailyBarSources(data, null).Toss(Wednesday)!.Bars);
        Assert.True(File.Exists(Path.Combine(day, DailyArchiveImporter.ImportFileName)));

        // From now on it is the archive's day: the next run finds it unchanged.
        var again = DailyArchiveImporter.Import(archives, data);
        Assert.Equal(DailyArchiveOutcome.Unchanged, Assert.Single(again.Results).Outcome);
    }

    [Fact]
    public void ImportDays_ADayFolderWithoutImportJson_WithFilesOfItsOwn_KeepsThem_AndGetsOnlyTheDailyFile()
    {
        using var h = Server();
        var archives = Path.Combine(h.Root, "archives-own");
        var data = Path.Combine(h.Root, "data-own");
        var (v3, daily) = MakeArchive(h, Wednesday, withDaily: true);

        // A day folder put together by hand: A's bars from elsewhere (other bytes) and a symbol the archive does not have.
        var store = new MinuteBarStore(data);
        store.Write(Wednesday, A, MinuteBarFile.SourceTossCandles, Day(A, Wednesday, count: 2));
        store.Write(Wednesday, B, MinuteBarFile.SourceTossCandles, Day(B, Wednesday));
        var day = Path.Combine(data, "2026-12-16");
        var before = Directory.EnumerateFiles(day).ToDictionary(f => Path.GetFileName(f), File.ReadAllBytes);
        Directory.CreateDirectory(archives);
        File.Copy(v3, Path.Combine(archives, DailyArchive.FileName(Wednesday)));

        var output = new StringWriter();
        Assert.Equal(Stonk.Backtest.Cli.BacktestCommandLine.ExitOk, Stonk.Backtest.Cli.BacktestCommandLine.ImportDays(archives, data, null, output));
        Assert.Contains("일봉만 더함  stonk-day-2026-12-16.tar.gz", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("일봉만 더함 1,", output.ToString(), StringComparison.Ordinal);

        // Every file of its own is as it was; daily.csv is beside them; it is still not the archive's day.
        foreach (var (fileName, bytes) in before)
        {
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(day, fileName)));
        }

        Assert.Equal(before.Keys.Append(DailyBarFile.DayFolderFileName).Order(StringComparer.Ordinal),
            Directory.EnumerateFiles(day).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal));
        Assert.Equal(daily, new DailyBarSources(data, null).Toss(Wednesday)!.Bars);
        Assert.Equal(2, store.TryRead(Wednesday, A)!.Bars.Count);

        // The next run has nothing to add and leaves the folder alone.
        var again = DailyArchiveImporter.Import(archives, data);
        Assert.Equal(DailyArchiveOutcome.Kept, Assert.Single(again.Results).Outcome);
    }

    [Fact]
    public void ADamagedDailyFile_RefusesTheWholeArchive_AndTheDataFolderIsUntouched()
    {
        using var h = Server();
        var (v3, _) = MakeArchive(h, Wednesday, withDaily: true);

        // Unpack, damage daily.csv (same length, other bytes), pack again with the manifest as it was.
        var folder = Path.Combine(h.Root, "damaged");
        MinuteBarBundle.Extract(v3, folder);
        var dailyPath = Path.Combine(folder, "bars", "2026-12-16", "daily.csv");
        var text = File.ReadAllText(dailyPath);
        File.WriteAllText(dailyPath, text.Replace(",1", ",2", StringComparison.Ordinal));
        var archives = Path.Combine(h.Root, "archives-damaged");
        Directory.CreateDirectory(archives);
        Repack(folder, Path.Combine(archives, DailyArchive.FileName(Wednesday)));

        var data = Path.Combine(h.Root, "data-damaged");
        var result = DailyArchiveImporter.Import(archives, data);

        var item = Assert.Single(result.Results);
        Assert.Equal(DailyArchiveOutcome.Refused, item.Outcome);
        Assert.Contains("daily.csv", item.Detail, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(data, "2026-12-16")));
    }

    // ---- the trading loop

    /// <summary>
    /// The proof that the daily bars leave trading as it is: the same trading loop on the same bars, with the market-data
    /// side ticking next to it as in the worker (one shared minute-bar client), once with the daily bars off and once on.
    /// The rule sees the same bars at the same moments, the loop sends the same candle queries and the same orders, the
    /// flatten does the same, and not one daily query is made from before the open until after the close.
    /// </summary>
    [Fact]
    public async Task TheTradingLoopsCalls_AreTheSame_WithTheDailyBarsOn()
    {
        var off = await RunDayAsync(daily: false);
        var on = await RunDayAsync(daily: true);

        Assert.NotEmpty(off.Decisions);
        Assert.Equal(off.Decisions, on.Decisions);
        Assert.Equal(off.RecentQueries, on.RecentQueries);
        Assert.Equal(off.DayQueries, on.DayQueries);
        Assert.Equal(off.Signals, on.Signals);
        Assert.NotEmpty(off.Signals);
        Assert.Equal(off.Orders, on.Orders);

        // Off: none at all. On: early in the morning (up to the day before) and in the evening (the day itself),
        // never from an hour before the open until 20:30.
        Assert.Empty(off.DailyQueries);
        Assert.Contains(on.DailyQueries, q => q.Through == Tuesday && Local(q.At) < new TimeSpan(8, 0, 0));
        Assert.Contains(on.DailyQueries, q => q.Through == Wednesday && Local(q.At) >= new TimeSpan(20, 30, 0));
        Assert.All(on.DailyQueries, q =>
            Assert.True(Local(q.At) < new TimeSpan(8, 0, 0) || Local(q.At) >= new TimeSpan(20, 30, 0), $"daily query at {Local(q.At)}"));

        static TimeSpan Local(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, MarketTimeZone.Seoul).TimeOfDay;
    }

    private sealed record DayRun(
        List<(DateTimeOffset AsOf, string Symbol, string Bars)> Decisions,
        List<(string Symbol, int Count, DateTimeOffset At)> RecentQueries,
        List<(string Symbol, DateOnly Date)> DayQueries,
        List<string> Signals,
        List<string> Orders,
        List<(DateOnly Through, DateTimeOffset At)> DailyQueries);

    private static async Task<DayRun> RunDayAsync(bool daily)
    {
        using var h = Server(daily, symbols: [A, B]);
        h.Held.Add(Held);
        h.Client.VisibleAfter = TimeSpan.FromSeconds(1);
        h.Time.SetKst(2026, 12, 16, 7, 50);
        var riskConfig = new RiskConfig();
        using var orders = new OrderPathKit(h.Time, riskConfig: riskConfig, persistent: false);
        var feedOptions = new MagicFormulaFeedOptions { Enabled = false };
        var strategy = new ScriptedStrategy(c => c.LastBar.Time.Minute % 10 == 3
            ? new TradeSignal(c.Symbol, OrderSide.Buy, OrderType.Market, 1, null, "test", c.AsOf)
            : null);
        var loop = new TradingHostedService(
            brokerClient: orders.GatedBroker,
            barClient: h.Client,
            calendar: orders.Calendar,
            brokerInfo: new FakeBrokerInfo(true),
            orderGate: orders.Gate,
            strategy: strategy,
            riskGuard: orders.RiskGuard,
            tradeJournal: orders.Journal,
            executor: orders.Executor,
            orderMonitor: orders.Monitor,
            flattener: orders.Flattener,
            ledger: orders.Ledger,
            feedProvider: new JsonMagicFormulaFeedProvider(Options.Create(feedOptions), new CapturingLogger<JsonMagicFormulaFeedProvider>(), h.Time),
            riskConfig: Options.Create(riskConfig),
            workerOptions: Options.Create(new WorkerOptions { WatchSymbols = [A, B] }),
            feedOptions: Options.Create(feedOptions),
            timeProvider: h.Time,
            logger: new CapturingLogger<TradingHostedService>(),
            barSink: h.Recorder);

        // Before the open, the first minutes, the end of the day with the flatten, then the evening.
        foreach (var (from, to) in new[] { ((7, 50), (9, 6)), ((15, 10), (15, 35)), ((20, 25), (21, 0)) })
        {
            h.Time.SetKst(2026, 12, 16, from.Item1, from.Item2);
            var end = new DateTimeOffset(2026, 12, 16, to.Item1, to.Item2, 0, TimeSpan.FromHours(9));
            while (h.Time.GetUtcNow() <= end)
            {
                await loop.RunMarketCycleAsync(Ct);
                await h.Service.TickAsync(Ct);
                h.Time.Advance(TimeSpan.FromSeconds(5));
            }
        }

        return new DayRun(
            strategy.Snapshots.Select(s => (s.AsOf, s.Symbol, string.Join(';', s.Bars.Select(b => $"{b.Time:HHmm}:{b.Close}")))).ToList(),
            h.Client.RecentRequests.ToList(),
            h.Client.Requests.ToList(),
            orders.Journal.Signals.Select(s => $"{s.Symbol} {s.Side} {s.Quantity} {s.GeneratedAt:O}").ToList(),
            orders.Ledger.Orders.Select(o => $"{o.Symbol} {o.Side} {o.Quantity} {o.Price} {o.Purpose} {o.DecidedAt:O} {o.State} dry={o.IsDryRun}")
                .Append($"broker orders={orders.Broker.Orders.Count} price calls={orders.Broker.PriceCalls} balance calls={orders.Broker.BalanceCalls}")
                .ToList(),
            h.DailyClient.Requests.Select(r => (r.Through, r.At)).ToList());
    }

    // ---- helpers

    /// <summary>A one-day archive as the server writes it: A's minute bars, the day record, and (with daily bars) two symbols' daily bars.</summary>
    private static (string Path, IReadOnlyList<DailyBar> Daily) MakeArchive(MarketDataHarness h, DateOnly date, bool withDaily)
    {
        var root = Path.Combine(h.Root, "make-" + Guid.NewGuid().ToString("N"));
        var minutes = new MinuteBarStore(Path.Combine(root, "minute"));
        minutes.Write(date, A, MinuteBarFile.SourceTossCandles, Day(A, date));
        var dailyStore = new DailyBarStore(Path.Combine(root, "daily"), DailyBarFile.SourceTossDaily);
        IReadOnlyList<DailyBar> daily = [FakeDailyBarClient.Generated(B, date), FakeDailyBarClient.Generated(A, date)];
        if (withDaily)
        {
            dailyStore.Write(date, daily);
        }

        var record = TradingDayRecord.Create(date, new TradingDaySession("open", "09:00", "15:30", date.AddDays(-1), "Asia/Seoul"), null);
        var path = Path.Combine(root, DailyArchive.FileName(date));
        MinuteBarBundle.Export(minutes, date, date, path, h.Time,
            new Dictionary<DateOnly, TradingDayRecord> { [date] = record },
            dailyBarPath: withDaily ? dailyStore.GetPath : null);
        return (path, daily.OrderBy(b => b.Symbol, StringComparer.Ordinal).ToList());
    }

    private static void Repack(string folder, string output)
    {
        using var file = File.Create(output);
        using var gzip = new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionLevel.Fastest);
        using var tar = new System.Formats.Tar.TarWriter(gzip, System.Formats.Tar.TarEntryFormat.Pax);
        foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            tar.WriteEntry(path, Path.GetRelativePath(folder, path).Replace('\\', '/'));
        }
    }
}
