using System.Net;
using Stonk.Broker.Toss;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Tests.TestDoubles;
using Stonk.Worker.MarketData;

namespace Stonk.Tests.MarketData;

/// <summary>
/// The long daily history (docs/long-history.md L3): the per-symbol file, the bundle, and the fetch's pages, pace,
/// resuming, 404 and the hours it keeps away from.
/// </summary>
public sealed class DailyHistoryTests : IDisposable
{
    private const string A = "005930";
    private const string B = "000660";
    private const string Gone = "999990";

    private static readonly DateOnly From = new(2000, 1, 4);
    private static readonly DateOnly Through = new(2002, 12, 30);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-daily-history-tests-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Folder => Path.Combine(_root, "history");

    /// <summary>Saturday night: every hour of a weekend is allowed.</summary>
    private static AutoAdvanceTimeProvider Night() => AutoAdvanceTimeProvider.FromKst(2026, 12, 19, 21, 0);

    private DailyHistoryFetch Fetch(IDailyHistoryClient client, TimeProvider time, Func<DateTimeOffset, string?>? whyNotNow = null, double perSecond = 5) =>
        new(Folder, From, Through, perSecond, client, time, whyNotNow ?? (_ => null));

    [Fact]
    public void TheFile_WritesAndReadsBack_ByteForByte_AndRefusesACutOne()
    {
        var bars = new[]
        {
            new DailyBar(A, new DateOnly(2000, 1, 5), 5800m, 6060m, 5520m, 5800m, 1_000),
            new DailyBar(A, new DateOnly(2000, 1, 4), 6000m, 6110m, 5660m, 6110m, 1_483_967)
        };
        var path = Path.Combine(_root, "raw", A + ".csv");

        DailyHistoryFile.Write(path, A, adjusted: false, DailyBarFile.SourceTossDaily, bars);

        var text = File.ReadAllText(path);
        Assert.Equal(
            "#stonk-daily-history v1 symbol=005930 adjusted=false tz=Asia/Seoul source=toss-daily\n" +
            "date,open,high,low,close,volume\n" +
            "2000-01-04,6000,6110,5660,6110,1483967\n" +
            "2000-01-05,5800,6060,5520,5800,1000\n",
            text);
        var read = DailyHistoryFile.Read(path);
        Assert.Equal(bars.OrderBy(b => b.Date), read.Bars);
        Assert.False(read.Adjusted);
        Assert.Throws<FormatException>(() => DailyHistoryFile.Parse(text[..^1]));
        Assert.Throws<FormatException>(() => DailyHistoryFile.Parse(text.Replace("2000-01-05", "2000-01-04", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AFetch_GoesBackPageByPageToTheFirstDay_InBothKinds_AndStopsThere()
    {
        var client = new FakeHistoryClient { Listed = { [A] = new DateOnly(1999, 6, 1), [B] = new DateOnly(2001, 3, 2) } };
        var fetch = Fetch(client, Night());

        var result = await fetch.RunAsync(fetch.Prepare([A, B]), Ct);

        Assert.Equal(DailyHistoryOutcome.Done, result.Outcome);
        Assert.Equal(0, result.Remaining);
        foreach (var adjusted in new[] { false, true })
        {
            var a = DailyHistoryFile.Read(fetch.PathOf(A, adjusted));
            Assert.Equal(adjusted, a.Adjusted);
            Assert.Equal(From, a.First); // listed before 2000: cut at the first day asked for
            Assert.Equal(Through, a.Last);
            Assert.Equal(Weekdays(From, Through), a.Bars.Count); // no day twice, none missing across the pages
            var b = DailyHistoryFile.Read(fetch.PathOf(B, adjusted));
            Assert.Equal(new DateOnly(2001, 3, 2), b.First); // listed later: its own first day, the last page
        }

        // A: about 780 weekdays → 4 pages a kind, and nothing asked for before 2000-01-04 once a page reaches it.
        Assert.Equal(4, client.Calls.Count(c => c.Symbol == A && !c.Adjusted));
        Assert.All(client.Calls, c => Assert.True(c.Through >= From));
        Assert.Equal(result.Calls, client.Calls.Count);
    }

    [Fact]
    public async Task ThePace_IsNeverAboveTheGivenQueriesASecond()
    {
        var client = new FakeHistoryClient { Listed = { [A] = new DateOnly(1999, 6, 1), [B] = new DateOnly(1999, 6, 1) } };
        var time = Night();
        client.Clock = time;
        var fetch = Fetch(client, time, perSecond: 5);

        await fetch.RunAsync(fetch.Prepare([A, B]), Ct);

        var stamps = client.Calls.Select(c => c.At).ToList();
        Assert.True(stamps.Count >= 16);
        for (var i = 1; i < stamps.Count; i++)
        {
            Assert.True(stamps[i] - stamps[i - 1] >= TimeSpan.FromMilliseconds(200), $"call {i} came {(stamps[i] - stamps[i - 1]).TotalMilliseconds}ms after the one before");
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => Fetch(client, time, perSecond: 7));
    }

    [Fact]
    public async Task A404_IsWrittenDownOnce_AndNeverAskedAgain()
    {
        var client = new FakeHistoryClient { Listed = { [A] = new DateOnly(1999, 6, 1) } };
        var fetch = Fetch(client, Night());
        var state = fetch.Prepare([Gone, A]);

        var first = await fetch.RunAsync(state, Ct);
        var again = Fetch(client, Night());
        var callsBefore = client.Calls.Count;
        var second = await again.RunAsync(again.Prepare(null), Ct);

        Assert.Equal(DailyHistoryOutcome.Done, first.Outcome);
        Assert.Equal([Gone], first.NotFound);
        Assert.Equal([Gone], DailyHistoryFetch.LoadState(Folder)!.NotFound);
        Assert.False(File.Exists(fetch.PathOf(Gone, false)));
        Assert.Equal(DailyHistoryOutcome.Done, second.Outcome);
        Assert.Equal(callsBefore, client.Calls.Count); // everything was there: not one more query
    }

    [Fact]
    public async Task WhenTheAllowedHoursEnd_ItStopsBeforeTheNextQuery_AndTheNextRunPicksUp()
    {
        var client = new FakeHistoryClient { Listed = { [A] = new DateOnly(1999, 6, 1), [B] = new DateOnly(1999, 6, 1) } };
        var asked = 0;
        var fetch = Fetch(client, Night(), _ => ++asked > 6 ? "평일 낮" : null);

        var stopped = await fetch.RunAsync(fetch.Prepare([A, B]), Ct);

        Assert.Equal(DailyHistoryOutcome.Stopped, stopped.Outcome);
        Assert.Equal("평일 낮", stopped.StopReason);
        Assert.Equal(6, client.Calls.Count); // nothing went out once the answer was "not now"
        Assert.True(File.Exists(fetch.PathOf(A, false))); // a whole file for what was finished,
        Assert.False(File.Exists(fetch.PathOf(A, true))); // none for what was not
        Assert.Equal(2, stopped.Remaining);

        var later = Fetch(client, Night());
        var done = await later.RunAsync(later.Prepare(null), Ct);

        Assert.Equal(DailyHistoryOutcome.Done, done.Outcome);
        Assert.Equal(4, client.Calls.Count(c => c.Symbol == A && !c.Adjusted)); // the raw kind of A was not asked again
        Assert.Equal(Weekdays(From, Through), DailyHistoryFile.Read(later.PathOf(B, true)).Bars.Count);
    }

    [Fact]
    public async Task AFailingSymbol_IsTriedAFewTimes_ThenLeftForTheNextRun()
    {
        var client = new FakeHistoryClient { Listed = { [A] = new DateOnly(1999, 6, 1), [B] = new DateOnly(1999, 6, 1) }, Failing = { B } };
        var fetch = Fetch(client, Night());

        var result = await fetch.RunAsync(fetch.Prepare([B, A]), Ct);

        Assert.Equal(DailyHistoryOutcome.Stopped, result.Outcome);
        Assert.Equal([B], result.FailedThisRun);
        Assert.Equal(DailyHistoryFetch.AttemptsPerQuery, client.Calls.Count(c => c.Symbol == B));
        Assert.True(File.Exists(fetch.PathOf(A, true))); // the others go on
        Assert.Equal(1, result.Remaining);
    }

    [Fact]
    public void AFolder_KeepsItsListAndDays_AnotherListOrRangeIsRefused()
    {
        var client = new FakeHistoryClient();
        Fetch(client, Night()).Prepare([A, B]);

        Assert.Throws<InvalidOperationException>(() => Fetch(client, Night()).Prepare([B, A]));
        Assert.Throws<InvalidOperationException>(() =>
            new DailyHistoryFetch(Folder, From.AddDays(1), Through, 5, client, Night(), _ => null).Prepare(null));
        Assert.Equal([A, B], Fetch(client, Night()).Prepare(null).Symbols);
        Assert.Throws<InvalidOperationException>(() =>
            new DailyHistoryFetch(Path.Combine(_root, "empty"), From, Through, 5, client, Night(), _ => null).Prepare(null));
    }

    [Fact]
    public async Task TheBundle_CarriesExactlyTheFiles_AndIsCheckedWhenUnpacked()
    {
        var client = new FakeHistoryClient { Listed = { [A] = new DateOnly(2002, 6, 3), [B] = new DateOnly(2002, 9, 2) } };
        var fetch = Fetch(client, Night());
        var state = fetch.Prepare([A, Gone, B]);
        await fetch.RunAsync(state, Ct);
        state = DailyHistoryFetch.LoadState(Folder)!;
        var bundle = Path.Combine(_root, "out", "history.tar.gz");

        var packed = DailyHistoryBundle.Pack(Folder, state.Symbols, state.NotFound.ToHashSet(), From, Through, state.Source, bundle);
        var unpacked = DailyHistoryBundle.Extract(bundle, Path.Combine(_root, "unpacked"));

        Assert.Equal(4, packed.Files.Count);
        Assert.Equal([Gone], unpacked.NotFound);
        Assert.Empty(unpacked.Unfinished);
        Assert.True(unpacked.SurvivorOnly);
        Assert.Equal(
            File.ReadAllBytes(fetch.PathOf(B, true)),
            File.ReadAllBytes(Path.Combine(_root, "unpacked", "adjusted", B + ".csv")));
        Assert.Throws<InvalidDataException>(() => DailyHistoryBundle.Extract(bundle, Path.Combine(_root, "unpacked")));

        // A bundle whose file does not match its manifest is refused.
        var tampered = Path.Combine(_root, "tampered");
        Directory.CreateDirectory(tampered);
        TamperedCopy(bundle, Path.Combine(tampered, "t.tar.gz"));
        Assert.Throws<InvalidDataException>(() => DailyHistoryBundle.Extract(Path.Combine(tampered, "t.tar.gz"), Path.Combine(_root, "t-out")));
    }

    /// <summary>A copy of the bundle with one byte of one data file changed (the manifest left as it was).</summary>
    private static void TamperedCopy(string bundle, string target)
    {
        using var input = new System.IO.Compression.GZipStream(File.OpenRead(bundle), System.IO.Compression.CompressionMode.Decompress);
        using var reader = new System.Formats.Tar.TarReader(input);
        using var output = new System.IO.Compression.GZipStream(File.Create(target), System.IO.Compression.CompressionLevel.Fastest);
        using var writer = new System.Formats.Tar.TarWriter(output, System.Formats.Tar.TarEntryFormat.Pax);
        var changed = false;
        while (reader.GetNextEntry(copyData: true) is { } entry)
        {
            if (entry.EntryType != System.Formats.Tar.TarEntryType.RegularFile)
            {
                continue;
            }

            using var buffer = new MemoryStream();
            entry.DataStream!.CopyTo(buffer);
            var bytes = buffer.ToArray();
            if (!changed && entry.Name.StartsWith("raw/", StringComparison.Ordinal))
            {
                bytes[^3] = bytes[^3] == (byte)'1' ? (byte)'2' : (byte)'1';
                changed = true;
            }

            writer.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, entry.Name) { DataStream = new MemoryStream(bytes) });
        }
    }

    private static int Weekdays(DateOnly from, DateOnly through)
    {
        var count = 0;
        for (var d = from; d <= through; d = d.AddDays(1))
        {
            count += d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? 0 : 1;
        }

        return count;
    }

    /// <summary>
    /// Every weekday from the symbol's listing day is a trading day; a page is the newest 200 up to the day asked for,
    /// and its next page starts the day before its oldest (what the Toss client makes of <c>nextBefore</c>).
    /// </summary>
    private sealed class FakeHistoryClient : IDailyHistoryClient
    {
        public Dictionary<string, DateOnly> Listed { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Failing { get; } = new(StringComparer.Ordinal);

        public List<(string Symbol, DateOnly Through, bool Adjusted, DateTimeOffset At)> Calls { get; } = [];

        public Task<DailyHistoryPage> GetDailyHistoryPageAsync(string symbol, DateOnly through, bool adjusted, CancellationToken cancellationToken = default)
        {
            Calls.Add((symbol, through, adjusted, Clock?.GetUtcNow() ?? DateTimeOffset.MinValue));
            if (Failing.Contains(symbol))
            {
                throw new HttpRequestException("connection reset");
            }

            if (!Listed.TryGetValue(symbol, out var listed))
            {
                throw new TossApiException(HttpStatusCode.NotFound, "stock-not-found", null, null, "daily candle query");
            }

            var bars = new List<DailyBar>();
            for (var d = through; d >= listed && bars.Count < 200; d = d.AddDays(-1))
            {
                if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                {
                    var price = adjusted ? 1000m : 5000m;
                    bars.Add(new DailyBar(symbol, d, price, price + 10m, price - 10m, price, 100));
                }
            }

            bars.Reverse();
            DateOnly? next = bars.Count > 0 && bars[0].Date > listed ? bars[0].Date.AddDays(-1) : null;
            return Task.FromResult(new DailyHistoryPage(bars, next));
        }

        public TimeProvider? Clock { get; set; }
    }
}
