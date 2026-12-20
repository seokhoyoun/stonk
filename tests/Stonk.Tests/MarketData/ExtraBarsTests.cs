using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Stonk.Broker.Toss;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Worker.MarketData;
using static Stonk.Tests.MarketData.MarketDataHarness;

namespace Stonk.Tests.MarketData;

/// <summary>
/// The server fetching the research PC's list of missing minute bars (docs/magic-formula-history.md section 7,
/// step 11): off by default and then not even read; when on, only after the server's own work, into
/// <c>extra/</c> and its own archives, never into <c>minute/</c>, the window or the daily archives, and
/// nothing deleted before stonk-data-sync's receipt. Made-up symbols and bars only.
/// </summary>
public sealed class ExtraBarsTests
{
    private const string X = "000100";
    private const string Y = "000200";
    private const string Z = "000300";

    private static readonly DateOnly Today = new(2026, 12, 16); // the harness's Wednesday
    private static readonly DateOnly Tuesday = new(2026, 12, 15);
    private static readonly DateOnly D1 = new(2023, 3, 2);
    private static readonly DateOnly D2 = new(2023, 3, 3);
    private static readonly DateOnly D3 = new(2023, 3, 6);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MarketDataHarness Server(bool extra = true, bool outbox = true, Action<MarketDataOptions>? configure = null)
    {
        var h = new MarketDataHarness(
            o =>
            {
                o.BackfillEnabled = false;
                o.ExactBarsAfterClose = false;
                o.ExtraBarsEnabled = extra;
                configure?.Invoke(o);
            },
            outbox: x => x.Enabled = outbox);
        h.Options.ExtraRequestFile = Path.Combine(h.Root, "bar-requests", "current.json");
        return h;
    }

    private static void WriteList(MarketDataHarness h, string id, params (string Symbol, DateOnly[] Dates)[] items)
    {
        var request = new BarRequest(
            id,
            new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.FromHours(9)),
            items.Select(i => new BarRequestItem(i.Symbol, i.Dates)).ToList());
        Directory.CreateDirectory(Path.GetDirectoryName(h.Options.ExtraRequestFile)!);
        File.WriteAllBytes(h.Options.ExtraRequestFile, BarRequestFile.Serialize(request));
        File.SetLastWriteTimeUtc(h.Options.ExtraRequestFile, DateTime.UtcNow.AddSeconds(id.Length));
    }

    private static void Script(MarketDataHarness h, string symbol, params DateOnly[] dates)
    {
        foreach (var date in dates)
        {
            h.Client.Bars[(symbol, date)] = Day(symbol, date, 5, 10_000m);
        }
    }

    private static string Outbox(MarketDataHarness h, string name) => Path.Combine(h.OutboxOptions.Directory, name);

    private static string ExtraArchiveOf(MarketDataHarness h, DateOnly date, int number) => Outbox(h, ExtraArchive.FileName(date, number));

    private static MinuteBarStore ExtraStore(MarketDataHarness h) => new(h.Storage.ExtraDirectory);

    private static JsonElement Status(MarketDataHarness h) =>
        JsonDocument.Parse(File.ReadAllText(Outbox(h, ExtraArchive.StatusFileName))).RootElement;

    private static string StatusOf(MarketDataHarness h, string symbol, DateOnly date) =>
        Status(h).GetProperty("pairs").EnumerateArray()
            .Single(p => p.GetProperty("symbol").GetString() == symbol && p.GetProperty("date").GetString() == date.ToString("yyyy-MM-dd"))
            .GetProperty("status").GetString()!;

    /// <summary>Every file under a folder, by relative path, with its bytes.</summary>
    /// <remarks>
    /// Leaves out the daily archives' ledger: it holds the files' write times, which differ between two
    /// servers whatever they do.
    /// </remarks>
    private static Dictionary<string, byte[]> Tree(string root) =>
        Directory.Exists(root)
            ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Where(p => Path.GetFileName(p) != DataOutbox.LedgerFileName)
                .ToDictionary(p => Path.GetRelativePath(root, p).Replace('\\', '/'), File.ReadAllBytes, StringComparer.Ordinal)
            : new Dictionary<string, byte[]>(StringComparer.Ordinal);

    private static void AssertSameTree(Dictionary<string, byte[]> expected, Dictionary<string, byte[]> actual)
    {
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        foreach (var (path, bytes) in expected)
        {
            Assert.True(bytes.AsSpan().SequenceEqual(actual[path]), $"{path} differs");
        }
    }

    private static MinuteBarBundleManifest Unpack(MarketDataHarness h, string archive)
    {
        var target = Path.Combine(h.Root, "unpacked", Guid.NewGuid().ToString("N"));
        MinuteBarBundle.Extract(archive, target);
        return MinuteBarBundle.VerifyDirectory(target);
    }

    private static TossApiException NotFound() =>
        new(HttpStatusCode.NotFound, "not-found", "stub: no such symbol", null, "candle query");

    [Fact]
    public void ItIsOffByDefault_EverywhereTheWorkerReadsSettings()
    {
        Assert.False(new MarketDataOptions().ExtraBarsEnabled);
        Assert.Equal("/var/lib/stonk/bar-requests/current.json", new MarketDataOptions().ExtraRequestFile);
        Assert.Equal(512, new MarketDataOptions().ExtraMaxMegabytes);
        var shipped = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "appsettings.json"))).RootElement;
        Assert.False(shipped.GetProperty("MarketData").GetProperty("ExtraBarsEnabled").GetBoolean());
    }

    [Fact]
    public async Task WhenOff_TheListIsNotEvenRead_AndTheServerDoesExactlyWhatItDidBefore()
    {
        // The same server twice, one with a list in place (and an unreadable one at that), the other without.
        using var without = Server(extra: false);
        using var with = Server(extra: false);
        Directory.CreateDirectory(Path.GetDirectoryName(with.Options.ExtraRequestFile)!);
        File.WriteAllText(with.Options.ExtraRequestFile, "{ not a list");
        foreach (var h in new[] { without, with })
        {
            Assert.Null(h.Storage.TryPrepare());
            h.Store.Write(Tuesday, A, MinuteBarFile.SourceTossCandles, Day(A, Tuesday));
            Script(h, X, D1);
            h.Time.SetKst(2026, 12, 16, 20, 0);
            await h.TickUntilIdleAsync();
        }

        Assert.Equal(without.Client.Requests, with.Client.Requests);
        Assert.DoesNotContain(with.Client.Requests, r => r.Symbol == X);
        AssertSameTree(Tree(without.Options.DataDirectory), Tree(with.Options.DataDirectory));
        Assert.Equal(
            Tree(without.OutboxOptions.Directory).Keys.Order(StringComparer.Ordinal),
            Tree(with.OutboxOptions.Directory).Keys.Order(StringComparer.Ordinal));
        Assert.False(Directory.Exists(with.Storage.ExtraDirectory));
        Assert.False(File.Exists(Path.Combine(with.Storage.StateDirectory, ExtraBarsState.FileName)));
        Assert.Empty(with.ExtraLog.Entries);
    }

    [Fact]
    public async Task WhenOn_DuringTheSession_ItAsksTheBrokerNothing_AndTheRecordingIsUnchanged()
    {
        using var off = Server(extra: false);
        using var on = Server();
        foreach (var h in new[] { off, on })
        {
            WriteList(h, "r1", (X, [D1, D2]));
            Script(h, X, D1, D2);
            h.Time.SetKst(2026, 12, 16, 9, 30);
            for (var minute = 0; minute < 30; minute++)
            {
                h.Recorder.Offer(Bar(A, Today, 9, minute));
                await h.Service.TickAsync(Ct);
                h.Time.Advance(TimeSpan.FromMinutes(1));
            }
        }

        Assert.Empty(on.Client.Requests);
        Assert.Empty(on.Client.RecentRequests);
        Assert.Equal(off.Client.Requests, on.Client.Requests);
        AssertSameTree(Tree(off.Storage.MinuteDirectory), Tree(on.Storage.MinuteDirectory));
        Assert.False(Directory.Exists(on.Storage.ExtraDirectory));
    }

    [Fact]
    public async Task WhenOn_TheServersOwnWorkComesFirst_AndItsMinuteBarsWindowAndDailyArchivesStayTheSame()
    {
        static MarketDataHarness Make(bool extra) => Server(extra, configure: o =>
        {
            o.BackfillEnabled = true;
            o.BackfillDays = 10;
        });

        using var off = Make(extra: false);
        using var on = Make(extra: true);
        var released = new DateOnly(2026, 12, 1);
        foreach (var h in new[] { off, on })
        {
            Assert.Null(h.Storage.TryPrepare());
            var freed = ReleasedDays.Load(h.Storage.StateDirectory);
            freed.Add(released, 1);
            freed.Save();
            h.Store.Write(Tuesday, A, MinuteBarFile.SourceTossCandles, Day(A, Tuesday));
            h.Client.Bars[(A, new DateOnly(2026, 12, 14))] = Day(A, new DateOnly(2026, 12, 14));

            // The list names a day the server already has (A, Tuesday), a released day, and old days.
            WriteList(h, "r1", (A, [Tuesday]), (X, [D1, released, Tuesday]), (Y, [D2]));
            Script(h, X, D1, released, Tuesday);
            Script(h, Y, D2);
            h.Time.SetKst(2026, 12, 16, 20, 0);
            await h.TickUntilIdleAsync();
        }

        // What the server did of its own is the same call for call, and every extra call comes after it.
        Assert.Equal(off.Client.Requests, on.Client.Requests.Take(off.Client.Requests.Count));
        Assert.Equal(
            [(X, Tuesday), (X, released), (Y, D2), (X, D1)],
            on.Client.Requests.Skip(off.Client.Requests.Count).ToList());
        Assert.DoesNotContain((A, Tuesday), on.Client.Requests.Skip(off.Client.Requests.Count));

        // minute/, the backfill's state, the released days: byte for byte.
        AssertSameTree(Tree(off.Storage.MinuteDirectory), Tree(on.Storage.MinuteDirectory));
        foreach (var file in new[] { BackfillState.FileName, ReleasedDays.FileName })
        {
            Assert.Equal(
                File.ReadAllBytes(Path.Combine(off.Storage.StateDirectory, file)),
                File.ReadAllBytes(Path.Combine(on.Storage.StateDirectory, file)));
        }

        // The daily archives: the same names and the same contents (only A, nothing fetched for the list).
        var dailyOff = Directory.GetFiles(off.OutboxOptions.Directory, DailyArchive.FilePattern).Select(Path.GetFileName).Order().ToList();
        var dailyOn = Directory.GetFiles(on.OutboxOptions.Directory, DailyArchive.FilePattern).Select(Path.GetFileName).Order().ToList();
        Assert.Equal(dailyOff, dailyOn);
        Assert.NotEmpty(dailyOn);
        foreach (var name in dailyOn)
        {
            var a = Unpack(off, Outbox(off, name!));
            var b = Unpack(on, Outbox(on, name!));
            Assert.Equal(a.Files.Select(f => (f.Path, f.Sha256)), b.Files.Select(f => (f.Path, f.Sha256)));
            Assert.Equal(a.Days!.Select(d => (d.Path, d.Sha256)), b.Days!.Select(d => (d.Path, d.Sha256)));
            Assert.Null(b.Kind);
            Assert.DoesNotContain(b.Files, f => f.Symbol == X);
        }

        Assert.DoesNotContain("\"kind\"", ReadManifestText(on, Outbox(on, dailyOn[0]!)), StringComparison.Ordinal);

        // The list's bars went to extra/ and out as extra archives, the day the server has was not asked for.
        Assert.Equal("on-server", StatusOf(on, A, Tuesday));
        Assert.Equal("fetched", StatusOf(on, X, D1));
        Assert.True(ExtraStore(on).Exists(released, X));
        Assert.True(ExtraStore(on).Exists(Tuesday, X));
        Assert.False(on.Store.Exists(Tuesday, X));
        Assert.True(File.Exists(ExtraArchiveOf(on, Tuesday, 1)));
        Assert.True(File.Exists(ExtraArchiveOf(on, released, 1)));
    }

    // ---- days that close after 15:30 (KrxSessionDays: a CSAT day closes at 16:30)

    private static readonly DateOnly Csat = new(2025, 11, 13);
    private static readonly DateOnly RecentCsat = new(2026, 11, 19);

    /// <summary>A day's bars from <paramref name="first"/> to <paramref name="last"/>, one a minute.</summary>
    private static IReadOnlyList<MinuteBar> Session(string symbol, DateOnly date, TimeOnly first, TimeOnly last)
    {
        var bars = new List<MinuteBar>();
        for (var t = first; t <= last; t = t.AddMinutes(1))
        {
            bars.Add(Bar(symbol, date, t.Hour, t.Minute, 10_000m));
        }

        return bars;
    }

    /// <summary>The state file as a version without the day's own hours wrote it: no <c>through</c> on any pair.</summary>
    private static void ForgetThrough(MarketDataHarness h)
    {
        var path = Path.Combine(h.Storage.StateDirectory, ExtraBarsState.FileName);
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        foreach (var (_, dates) in node["pairs"]!.AsObject())
        {
            foreach (var (_, entry) in dates!.AsObject())
            {
                entry!.AsObject().Remove("through");
            }
        }

        File.WriteAllText(path, node.ToJsonString());
    }

    [Fact]
    public async Task ACsatPairFetchedWithTheOld1530Cut_IsFetchedAgainWhenANewListNamesIt_AndGoesOutInANewArchive()
    {
        using var h = Server();
        WriteList(h, "r1", (X, [Csat, D1]));
        h.Client.Bars[(X, Csat)] = Session(X, Csat, new TimeOnly(10, 0), new TimeOnly(15, 30)); // what the old server kept
        Script(h, X, D1);
        h.Time.SetKst(2026, 12, 16, 20, 0);
        await h.TickUntilIdleAsync();
        var oldArchive = ExtraArchiveOf(h, Csat, 1);
        DataSyncTests.WriteReceipts(h, oldArchive, ExtraArchiveOf(h, D1, 1));
        h.Time.Advance(TimeSpan.FromMinutes(1));
        await h.TickUntilIdleAsync();
        Assert.False(ExtraStore(h).Exists(Csat, X)); // uploaded and freed, as on the real server

        // The state as the old version left it, then a new list that names the pairs again.
        ForgetThrough(h);
        h.Restart();
        h.Client.Bars[(X, Csat)] = Session(X, Csat, new TimeOnly(10, 0), new TimeOnly(16, 30));
        WriteList(h, "r2", (X, [Csat, D1]));
        h.Time.Advance(TimeSpan.FromMinutes(1));
        await h.TickUntilIdleAsync();

        Assert.Equal(2, h.Client.Requests.Count(r => r == (X, Csat)));
        Assert.Equal(1, h.Client.Requests.Count(r => r == (X, D1))); // an ordinary day stays answered
        Assert.Contains(h.ExtraLog.Entries, e => e.Message.Contains("1 of them are fetched again", StringComparison.Ordinal));
        var again = Unpack(h, ExtraArchiveOf(h, Csat, 2));
        Assert.Equal([X], again.Files.Select(f => f.Symbol));
        Assert.Equal(new TimeOnly(16, 30), ExtraStore(h).TryRead(Csat, X)!.Bars[^1].Time);
        Assert.False(File.Exists(ExtraArchiveOf(h, D1, 2)));
        Assert.Equal("fetched", StatusOf(h, X, Csat));
        var state = File.ReadAllText(Path.Combine(h.Storage.StateDirectory, ExtraBarsState.FileName));
        Assert.Contains("\"through\": \"16:30\"", state, StringComparison.Ordinal);
        Assert.DoesNotContain("refetch", state, StringComparison.OrdinalIgnoreCase); // archived: nothing left to carry

        // Answered to 16:30 now: a third list asks nothing.
        var asked = h.Client.Requests.Count;
        WriteList(h, "r3", (X, [Csat, D1]));
        h.Time.Advance(TimeSpan.FromMinutes(1));
        await h.TickUntilIdleAsync();
        Assert.Equal(asked, h.Client.Requests.Count);
        Assert.False(File.Exists(ExtraArchiveOf(h, Csat, 3)));
    }

    [Fact]
    public async Task ACsatFetchedAgainBeforeTheOldArchiveIsConfirmed_KeepsItsNewFile_WhenTheOldReceiptComes()
    {
        using var h = Server();
        WriteList(h, "r1", (X, [Csat]));
        h.Client.Bars[(X, Csat)] = Session(X, Csat, new TimeOnly(10, 0), new TimeOnly(15, 30));
        h.Time.SetKst(2026, 12, 16, 20, 0);
        await h.TickUntilIdleAsync();
        var oldArchive = ExtraArchiveOf(h, Csat, 1);
        var oldCopy = Path.Combine(h.Root, "old-copy", ExtraArchive.FileName(Csat, 1));
        Directory.CreateDirectory(Path.GetDirectoryName(oldCopy)!);
        File.Copy(oldArchive, oldCopy);

        ForgetThrough(h);
        h.Restart();
        h.Client.Bars[(X, Csat)] = Session(X, Csat, new TimeOnly(10, 0), new TimeOnly(16, 30));
        WriteList(h, "r2", (X, [Csat]));
        h.Time.Advance(TimeSpan.FromMinutes(1));
        await h.TickUntilIdleAsync();
        Assert.True(File.Exists(ExtraArchiveOf(h, Csat, 2)));

        // The receipt of the old archive deletes the old archive, not the new file that the new archive carries.
        DataSyncTests.WriteReceipts(h, oldCopy);
        h.Time.Advance(TimeSpan.FromMinutes(1));
        await h.TickUntilIdleAsync();
        Assert.False(File.Exists(oldArchive));
        Assert.True(ExtraStore(h).Exists(Csat, X));

        DataSyncTests.WriteReceipts(h, ExtraArchiveOf(h, Csat, 2));
        h.Time.Advance(TimeSpan.FromMinutes(1));
        await h.TickUntilIdleAsync();
        Assert.False(ExtraStore(h).Exists(Csat, X));
    }

    [Fact]
    public async Task OnACsatDay_AMinuteFileCutAt1530_IsNotTheServersAnswer_OneToTheCloseIs()
    {
        using var h = Server();
        Assert.Null(h.Storage.TryPrepare());
        h.Store.Write(RecentCsat, X, MinuteBarFile.SourceTossCandles, Session(X, RecentCsat, new TimeOnly(10, 0), new TimeOnly(15, 30)));
        h.Store.Write(RecentCsat, Y, MinuteBarFile.SourceTossCandles, Session(Y, RecentCsat, new TimeOnly(10, 0), new TimeOnly(16, 30)));
        h.Store.Write(Tuesday, A, MinuteBarFile.SourceTossCandles, Day(A, Tuesday)); // an ordinary day: any file counts, as before
        h.Client.Bars[(X, RecentCsat)] = Session(X, RecentCsat, new TimeOnly(10, 0), new TimeOnly(16, 30));
        WriteList(h, "r1", (X, [RecentCsat]), (Y, [RecentCsat]), (A, [Tuesday]));
        h.Time.SetKst(2026, 12, 16, 20, 0);
        await h.TickUntilIdleAsync();

        Assert.Contains((X, RecentCsat), h.Client.Requests);
        Assert.DoesNotContain((Y, RecentCsat), h.Client.Requests);
        Assert.DoesNotContain((A, Tuesday), h.Client.Requests);
        Assert.Equal("fetched", StatusOf(h, X, RecentCsat));
        Assert.Equal("on-server", StatusOf(h, Y, RecentCsat));
        Assert.Equal("on-server", StatusOf(h, A, Tuesday));
        Assert.True(ExtraStore(h).Exists(RecentCsat, X));
        Assert.Equal(new TimeOnly(15, 30), h.Store.TryRead(RecentCsat, X)!.Bars[^1].Time); // minute/ is not touched
    }

    private static string ReadManifestText(MarketDataHarness h, string archive)
    {
        var target = Path.Combine(h.Root, "manifest-text", Guid.NewGuid().ToString("N"));
        MinuteBarBundle.Extract(archive, target);
        return File.ReadAllText(Path.Combine(target, MinuteBarBundle.ManifestName));
    }

    [Fact]
    public async Task AnExtraArchive_IsOneDayOfVersionTwo_MarkedExtra_AndLaterBarsOfTheDayGetTheNextNumber()
    {
        using var h = Server();
        WriteList(h, "r1", (X, [D1]));
        Script(h, X, D1);
        Script(h, Y, D1);
        h.Time.SetKst(2026, 12, 16, 20, 0);
        await h.TickUntilIdleAsync();

        var first = Unpack(h, ExtraArchiveOf(h, D1, 1));
        Assert.Equal(MinuteBarBundle.FormatVersionWithDays, first.Version);
        Assert.Equal(ExtraArchive.Kind, first.Kind);
        Assert.Empty(first.Days!);
        Assert.Equal([X], first.Files.Select(f => f.Symbol));
        Assert.All(first.Files, f => Assert.Equal(D1, f.Date));

        // A new list adds Y on the same day: a new archive with Y only; 01 is not written again.
        var before = File.ReadAllBytes(ExtraArchiveOf(h, D1, 1));
        WriteList(h, "r2", (X, [D1]), (Y, [D1]));
        h.Time.Advance(TimeSpan.FromMinutes(1));
        await h.TickUntilIdleAsync();

        Assert.Equal(before, File.ReadAllBytes(ExtraArchiveOf(h, D1, 1)));
        var second = Unpack(h, ExtraArchiveOf(h, D1, 2));
        Assert.Equal([Y], second.Files.Select(f => f.Symbol));
        Assert.Equal(1, h.Client.Requests.Count(r => r == (X, D1))); // answered once, not asked again
        Assert.Equal("r2", Status(h).GetProperty("requestId").GetString());
        Assert.Equal(2, Status(h).GetProperty("totals").GetProperty("fetched").GetInt32());
    }

    [Fact]
    public async Task NothingIsDeleted_BeforeTheUploadReceiptConfirmsTheArchive()
    {
        using var h = Server();
        WriteList(h, "r1", (X, [D1, D2]));
        Script(h, X, D1, D2);
        h.Time.SetKst(2026, 12, 16, 20, 0);
        await h.TickUntilIdleAsync();
        var d1 = ExtraArchiveOf(h, D1, 1);
        var d2 = ExtraArchiveOf(h, D2, 1);
        Assert.True(File.Exists(d1));
        Assert.True(File.Exists(d2));

        // Time passes, the daily archives are confirmed, a receipt names the archive with other bytes: all stays.
        for (var i = 0; i < 10; i++)
        {
            h.Time.Advance(TimeSpan.FromMinutes(30));
            await h.TickUntilIdleAsync();
        }

        var forged = Path.Combine(h.Root, "forged", ExtraArchive.FileName(D1, 1));
        Directory.CreateDirectory(Path.GetDirectoryName(forged)!);
        File.WriteAllBytes(forged, [1, 2, 3]);
        DataSyncTests.WriteReceipts(h, forged);
        h.Time.Advance(TimeSpan.FromMinutes(1));
        await h.TickUntilIdleAsync();
        Assert.True(File.Exists(d1));
        Assert.True(ExtraStore(h).Exists(D1, X));

        // The right receipt for D1 only: D1's archive and file go, D2's stay.
        DataSyncTests.WriteReceipts(h, d1);
        h.Time.Advance(TimeSpan.FromMinutes(1));
        await h.TickUntilIdleAsync();

        Assert.False(File.Exists(d1));
        Assert.False(ExtraStore(h).Exists(D1, X));
        Assert.False(Directory.Exists(ExtraStore(h).GetDateDirectory(D1)));
        Assert.True(File.Exists(d2));
        Assert.True(ExtraStore(h).Exists(D2, X));
        Assert.Contains(h.ExtraLog.Entries, e => e.Message.Contains("1 archive(s) confirmed uploaded", StringComparison.Ordinal));

        // Confirmed and gone is not lost: nothing is fetched or archived again.
        var asked = h.Client.Requests.Count;
        h.Restart();
        h.Time.Advance(TimeSpan.FromMinutes(1));
        await h.TickUntilIdleAsync();
        Assert.Equal(asked, h.Client.Requests.Count);
        Assert.False(File.Exists(ExtraArchiveOf(h, D1, 2)));
    }

    [Fact]
    public async Task ASymbolTheBrokerDoesNotKnow_CostsTwoQuestions_AndAllItsDaysAreNoted()
    {
        using var h = Server();
        h.Client.ThrowFor = (symbol, _) => symbol == Z ? NotFound() : null;
        WriteList(h, "r1", (Z, [D1, D2, D3]), (X, [D1]));
        Script(h, X, D1);
        h.Time.SetKst(2026, 12, 16, 20, 0);
        await h.TickUntilIdleAsync();

        Assert.Equal(2, h.Client.Requests.Count(r => r.Symbol == Z));
        Assert.All(new[] { D1, D2, D3 }, d => Assert.Equal("unknown-symbol", StatusOf(h, Z, d)));
        Assert.Equal("fetched", StatusOf(h, X, D1));
        Assert.Equal(3, Status(h).GetProperty("totals").GetProperty("unknown-symbol").GetInt32());

        // A later list with a new day of the same symbol: not asked either.
        WriteList(h, "r2", (Z, [D1, new DateOnly(2023, 3, 7)]));
        h.Time.Advance(TimeSpan.FromMinutes(1));
        await h.TickUntilIdleAsync();
        Assert.Equal(2, h.Client.Requests.Count(r => r.Symbol == Z));
        Assert.Equal("unknown-symbol", StatusOf(h, Z, new DateOnly(2023, 3, 7)));
    }

    [Fact]
    public async Task A4xxThatIsNotAboutTheSymbol_CountsAsOneFailedAttempt()
    {
        using var h = Server();
        // D2 (the newest, asked first) is answered; then D1 is refused once. The broker knows X, so that
        // is no reason to ask again or give X up: D1 is one failed attempt and comes again.
        h.Client.ThrowFor = (symbol, date) => symbol == X && date == D1 && h.Client.Requests.Count(r => r == (X, D1)) == 1 ? NotFound() : null;
        WriteList(h, "r1", (X, [D1, D2]));
        Script(h, X, D1, D2);
        h.Time.SetKst(2026, 12, 16, 20, 0);
        await h.TickUntilIdleAsync();

        Assert.Equal("fetched", StatusOf(h, X, D1));
        Assert.Equal("fetched", StatusOf(h, X, D2));
        Assert.Equal(1, h.Client.Requests.Count(r => r == (X, D2)));
    }

    [Fact]
    public async Task A4xxForANewSymbol_ThatTheConfirmingQuestionAnswers_IsThatDaysAnswer()
    {
        using var h = Server();
        h.Client.ThrowFor = (symbol, _) => symbol == X && h.Client.Requests.Count(r => r.Symbol == X) == 1 ? NotFound() : null;
        WriteList(h, "r1", (X, [D1]));
        Script(h, X, D1);
        h.Time.SetKst(2026, 12, 16, 20, 0);
        await h.TickUntilIdleAsync();

        Assert.Equal(2, h.Client.Requests.Count(r => r == (X, D1)));
        Assert.Equal("fetched", StatusOf(h, X, D1));
        Assert.True(File.Exists(ExtraArchiveOf(h, D1, 1)));
    }

    [Fact]
    public async Task OtherErrors_BackOff_AndAPairIsGivenUpAfterFiveAttempts_UntilANewListNamesIt()
    {
        using var h = Server();
        h.Client.FailWhen = (symbol, date) => symbol == X && date == D1;
        WriteList(h, "r1", (X, [D1, D2]));
        Script(h, X, D1, D2);
        h.Time.SetKst(2026, 12, 16, 20, 0);
        for (var round = 0; round < 10; round++)
        {
            await h.TickUntilIdleAsync();
            h.Time.Advance(TimeSpan.FromMinutes(61));
        }

        Assert.Equal(ExtraBars.AttemptsBeforeGivingUp, h.Client.Requests.Count(r => r == (X, D1)));
        Assert.Equal("failed", StatusOf(h, X, D1));
        Assert.Equal("fetched", StatusOf(h, X, D2));
        Assert.True(File.Exists(ExtraArchiveOf(h, D2, 1)));
        Assert.Contains(h.Warnings, e => e.Message.StartsWith("Fetching minute bars failed", StringComparison.Ordinal));

        // A new list that names it again: one more round of attempts.
        h.Client.FailWhen = null;
        WriteList(h, "r2", (X, [D1]));
        await h.TickUntilIdleAsync();
        Assert.Equal("fetched", StatusOf(h, X, D1));
        Assert.True(File.Exists(ExtraArchiveOf(h, D1, 1)));
    }

    [Fact]
    public async Task AtTheCap_FetchingWaits_UntilAnUploadRunMakesRoom()
    {
        using var h = Server(configure: o => o.ExtraMaxMegabytes = 1);
        Assert.Null(h.Storage.TryPrepare());
        Directory.CreateDirectory(h.Storage.ExtraDirectory);
        var filler = Path.Combine(h.Storage.ExtraDirectory, "filler.bin");
        File.WriteAllBytes(filler, new byte[1_100_000]);
        WriteList(h, "r1", (X, [D1]));
        Script(h, X, D1);
        h.Time.SetKst(2026, 12, 16, 20, 0);
        await h.TickUntilIdleAsync();
        h.Time.Advance(TimeSpan.FromMinutes(5));
        await h.TickUntilIdleAsync();

        Assert.Empty(h.Client.Requests);
        Assert.Single(h.ExtraLog.Entries, e => e.Message.StartsWith("Extra minute bars are waiting", StringComparison.Ordinal));

        File.Delete(filler);
        DataSyncTests.WriteReceipts(h); // an upload run: the receipts file changes
        h.Time.Advance(TimeSpan.FromMinutes(1));
        await h.TickUntilIdleAsync();
        Assert.Equal([(X, D1)], h.Client.Requests);
    }

    [Fact]
    public async Task WithoutTheDailyArchives_NothingIsFetched_AndItIsSaidOnce()
    {
        using var h = Server(outbox: false);
        WriteList(h, "r1", (X, [D1]));
        Script(h, X, D1);
        h.Time.SetKst(2026, 12, 16, 20, 0);
        for (var i = 0; i < 5; i++)
        {
            await h.TickUntilIdleAsync();
            h.Time.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.Empty(h.Client.Requests);
        Assert.Single(h.ExtraLog.Entries, e => e.Message.Contains("DataOutbox:Enabled", StringComparison.Ordinal));
        Assert.False(Directory.Exists(h.Storage.ExtraDirectory));
    }

    [Fact]
    public async Task AfterARestart_ItGoesOn_AndAFileInExtraCountsAsFetchedEvenWithoutTheState()
    {
        using var h = Server();
        WriteList(h, "r1", (X, [D1, D2]));
        Script(h, X, D1, D2);
        h.Time.SetKst(2026, 12, 16, 20, 0);
        await h.TickUntilIdleAsync();
        Assert.Equal(2, h.Client.Requests.Count);

        File.Delete(Path.Combine(h.Storage.StateDirectory, ExtraBarsState.FileName));
        foreach (var file in Directory.GetFiles(h.OutboxOptions.Directory, ExtraArchive.FilePattern))
        {
            File.Delete(file); // as if the archives had not been written yet
        }

        h.Restart();
        h.Time.Advance(TimeSpan.FromMinutes(1));
        await h.TickUntilIdleAsync();

        Assert.Equal(2, h.Client.Requests.Count);
        Assert.True(File.Exists(ExtraArchiveOf(h, D1, 1)));
        Assert.Equal("fetched", StatusOf(h, X, D2));
    }

    [Fact]
    public async Task AListThatDoesNotPassTheCheck_IsNotUsed()
    {
        using var h = Server();
        Directory.CreateDirectory(Path.GetDirectoryName(h.Options.ExtraRequestFile)!);
        File.WriteAllText(h.Options.ExtraRequestFile, "{\"format\":\"stonk-bar-request\",\"version\":1,\"requestId\":\"r\",\"createdAt\":\"2026-12-16T09:00:00+09:00\",\"items\":[],\"price\":1}");
        h.Time.SetKst(2026, 12, 16, 20, 0);
        await h.TickUntilIdleAsync();

        Assert.Empty(h.Client.Requests);
        Assert.Contains(h.ExtraLog.Entries, e => e.Message.StartsWith("Extra minute bars: the list is not used", StringComparison.Ordinal));
    }

    [Fact]
    public void TheReceipts_KeepTheDailyAndTheExtraArchivesApart()
    {
        var sha = Convert.ToHexStringLower(SHA256.HashData([1]));
        var text = $"stonk-day-2026-12-16.tar.gz\t10\t{sha}\tt\nstonk-extra-2023-03-02-01.tar.gz\t20\t{sha}\tt\nstonk-extra-status.json\t5\t{sha}\tt\n";

        Assert.Equal(["stonk-day-2026-12-16.tar.gz"], UploadReceipts.Parse(text).Keys);
        Assert.Equal(["stonk-extra-2023-03-02-01.tar.gz"], UploadReceipts.ParseExtra(text).Keys);
        Assert.True(ExtraArchive.TryParseFileName("stonk-extra-2023-03-02-01.tar.gz", out var date, out var number));
        Assert.Equal((D1, 1), (date, number));
        Assert.False(ExtraArchive.TryParseFileName("stonk-extra-2023-03-02-00.tar.gz", out _, out _));
        Assert.False(DailyArchive.TryParseFileName("stonk-extra-2023-03-02-01.tar.gz", out _));
    }
}
