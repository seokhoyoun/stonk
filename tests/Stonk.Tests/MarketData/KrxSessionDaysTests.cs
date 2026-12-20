using Stonk.Backtest.Cli;
using Stonk.Backtest.Cli.MfHistory;
using Stonk.Backtest.Data;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.MarketData;

/// <summary>
/// The days whose KRX regular session is not 09:00~15:30 (docs/market-data.md, "장 시간이 다른 날"), and what the
/// research tools do with them: sync's close check uses the day's closing bar, and a file of a CSAT day that stops at
/// 15:30 is left out as "no closing bar" (not as a close mismatch), to be added once a whole day comes. Made-up codes
/// and prices; nothing here touches a network.
/// </summary>
public sealed class KrxSessionDaysTests : IDisposable
{
    private const string A = "100010";
    private const string B = "100020";

    private static readonly DateOnly Csat = new(2024, 11, 14);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-krx-session-{Guid.NewGuid():N}");

    private readonly Dictionary<string, decimal> _closes = new(StringComparer.Ordinal);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData("2022-11-17")]
    [InlineData("2023-11-16")]
    [InlineData("2024-11-14")]
    [InlineData("2025-11-13")]
    [InlineData("2026-11-19")]
    public void ACsatDay_Opens10_AndCloses1630(string date)
    {
        var hours = KrxSessionDays.For(DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(new TimeOnly(10, 0), hours.Open);
        Assert.Equal(new TimeOnly(16, 30), hours.Close);
        Assert.True(hours.ClosesLate);
        Assert.True(hours.IsSpecial);
    }

    [Theory]
    [InlineData("2023-01-02")]
    [InlineData("2024-01-02")]
    [InlineData("2025-01-02")]
    [InlineData("2026-01-02")]
    [InlineData("2027-01-04")]
    public void TheYearsFirstTradingDay_Opens10_AndCloses1530(string date)
    {
        var hours = KrxSessionDays.For(DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(new TimeOnly(10, 0), hours.Open);
        Assert.Equal(new TimeOnly(15, 30), hours.Close);
        Assert.False(hours.ClosesLate);
        Assert.True(hours.IsSpecial);
    }

    [Fact]
    public void ADayNotInTheTable_Is0900To1530_AndOtherConfiguredHoursAreKept()
    {
        var ordinary = new DateOnly(2024, 11, 15);
        Assert.Same(KrxSessionDays.Standard, KrxSessionDays.For(ordinary));
        Assert.False(KrxSessionDays.For(ordinary).IsSpecial);
        Assert.Equal(10, KrxSessionDays.All.Count);
        Assert.Equal(KrxSessionDays.All.OrderBy(d => d.Date).Select(d => d.Date), KrxSessionDays.All.Select(d => d.Date));

        Assert.Equal((new TimeOnly(10, 0), new TimeOnly(16, 30)), KrxSessionDays.ForConfigured(Csat, new TimeOnly(9, 0), new TimeOnly(15, 30)));
        Assert.Equal((new TimeOnly(9, 0), new TimeOnly(15, 0)), KrxSessionDays.ForConfigured(Csat, new TimeOnly(9, 0), new TimeOnly(15, 0)));
        Assert.Equal((new TimeOnly(9, 0), new TimeOnly(15, 30)), KrxSessionDays.ForConfigured(ordinary, new TimeOnly(9, 0), new TimeOnly(15, 30)));
    }

    [Fact]
    public void DailyCompare_TakesTheDaysClose_AsTheLastRegularMinute()
    {
        Assert.Equal(new TimeOnly(16, 30), DailyCompareDiagnosis.LastRegularMinute(Csat));
        Assert.Equal(new TimeOnly(15, 30), DailyCompareDiagnosis.LastRegularMinute(new DateOnly(2024, 1, 2)));
        Assert.Equal(new TimeOnly(15, 30), DailyCompareDiagnosis.LastRegularMinute(new DateOnly(2024, 11, 15)));
    }

    [Fact]
    public void TheClosingBar_IsTheLastBarAtOrBeforeTheDaysClose()
    {
        var hours = KrxSessionDays.For(Csat);
        MinuteBar[] bars =
        [
            new(A, Csat, new TimeOnly(10, 0), 100m, 100m, 100m, 100m, 1),
            new(A, Csat, new TimeOnly(16, 30), 103m, 103m, 103m, 103m, 1),
            new(A, Csat, new TimeOnly(16, 40), 104m, 104m, 104m, 104m, 1) // after the close (an after-hours bar): not it
        ];
        Assert.Equal(new TimeOnly(16, 30), ExtraArchiveImporter.ClosingBar(bars, hours)!.Time);
        Assert.Equal(new TimeOnly(10, 0), ExtraArchiveImporter.ClosingBar(bars, KrxSessionDays.Standard)!.Time);
        Assert.Null(ExtraArchiveImporter.ClosingBar([], hours));
    }

    private string Archives => Path.Combine(_root, "archives");

    private string Data => Path.Combine(_root, "data");

    private decimal? Close(DateOnly date, string symbol) => date == Csat && _closes.TryGetValue(symbol, out var c) ? c : null;

    /// <summary>A CSAT day's bars: from 10:00, the 15:30 bar closing at <paramref name="at1530"/>, and when given the 16:30 closing bar.</summary>
    private static MinuteBar[] CsatBars(string symbol, decimal at1530, decimal? at1630)
    {
        var bars = new List<MinuteBar>
        {
            new(symbol, Csat, new TimeOnly(10, 0), 100m, 101m, 99m, 100m, 10),
            new(symbol, Csat, new TimeOnly(15, 30), at1530, at1530, at1530, at1530, 10)
        };
        if (at1630 is { } close)
        {
            bars.Add(new(symbol, Csat, new TimeOnly(16, 29), close, close, close, close, 10));
            bars.Add(new(symbol, Csat, new TimeOnly(16, 30), close, close, close, close, 10));
        }

        return bars.ToArray();
    }

    private void PlaceExtra(int number, params (string Symbol, decimal At1530, decimal? At1630)[] symbols)
    {
        var scratch = new MinuteBarStore(Path.Combine(_root, $"server-extra-{Guid.NewGuid():N}"));
        foreach (var (symbol, at1530, at1630) in symbols)
        {
            scratch.Write(Csat, symbol, MinuteBarFile.SourceTossCandles, CsatBars(symbol, at1530, at1630));
        }

        var path = Path.Combine(Archives, DailyArchiveImporter.ExtraFolder, ExtraArchive.FileName(Csat, number));
        MinuteBarBundle.Export(scratch, Csat, Csat, path, new FakeTimeProvider(DateTimeOffset.UnixEpoch.AddYears(55)),
            new Dictionary<DateOnly, TradingDayRecord>(), kind: ExtraArchive.Kind);
    }

    private (int ExitCode, string Output) Import()
    {
        Directory.CreateDirectory(Archives);
        var output = new StringWriter();
        var code = BacktestCommandLine.ImportDays(Archives, Data, Close, output);
        return (code, output.ToString());
    }

    private string[] Symbols() => new MinuteBarStore(Data).ListSymbols(Csat).ToArray();

    [Fact]
    public void Sync_OnACsatDay_ComparesThe1630Close_AndLeavesOutAFileCutAt1530_UntilAWholeDayComes()
    {
        _closes[A] = 103m;
        _closes[B] = 103m;

        // A: the whole day, the 15:30 bar 3% below the close (the session was still trading) and the 16:30 bar on it.
        // B: cut at 15:30, as the server's fetch keeps 09:00~15:30 only.
        PlaceExtra(1, (A, 100m, 103m), (B, 100m, null));
        var first = Import();
        Assert.True(first.ExitCode == 0, first.Output);
        Assert.Equal([A], Symbols());
        Assert.Contains("종목·날 1개 더함, 이미 있음 0, 거절 0, 종가 어긋남 0.", first.Output, StringComparison.Ordinal);
        Assert.Contains("마감 봉이 없어 더하지 않은 종목·날 1개", first.Output, StringComparison.Ordinal);
        Assert.Contains("마감 봉 없음: " + B, first.Output, StringComparison.Ordinal);

        // Nothing about B was written down: the next import checks it again, and a later archive with the whole day adds it.
        Assert.Contains("마감 봉이 없어 더하지 않은 종목·날 1개", Import().Output, StringComparison.Ordinal);
        PlaceExtra(2, (B, 100m, 103m));
        var second = Import();
        Assert.True(second.ExitCode == 0, second.Output);
        Assert.Equal([A, B], Symbols());
        Assert.Equal(new TimeOnly(16, 30), new MinuteBarStore(Data).TryRead(Csat, B)!.Bars[^1].Time);
    }

    [Fact]
    public void APairLeftOutAsAMismatch_IsCheckedAgainOnTheNextSync_AndAddedOnceItMatches()
    {
        _closes[A] = 110m; // 103 is about 6% off
        PlaceExtra(1, (A, 100m, 103m));
        var first = Import();
        Assert.Contains("종가 어긋남 1.", first.Output, StringComparison.Ordinal);
        Assert.Empty(Symbols());

        _closes[A] = 103m; // e.g. the close check was wrong (as it was on CSAT days before), or the close was fixed
        var second = Import();
        Assert.Contains("종목·날 1개 더함", second.Output, StringComparison.Ordinal);
        Assert.Equal([A], Symbols());
    }

    /// <summary>A daily archive of the CSAT day as the old server wrote it: its own recording, cut at 15:30.</summary>
    private void PlaceDaily(params string[] symbols)
    {
        var scratch = new MinuteBarStore(Path.Combine(_root, $"server-{Guid.NewGuid():N}"));
        foreach (var symbol in symbols)
        {
            scratch.Write(Csat, symbol, MinuteBarFile.SourceTossCandles, CsatBars(symbol, 100m, null));
        }

        var record = TradingDayRecord.Create(Csat, TradingDaySession.Unknown("Asia/Seoul"), null);
        MinuteBarBundle.Export(scratch, Csat, Csat, Path.Combine(Archives, DailyArchive.FileName(Csat)), new FakeTimeProvider(DateTimeOffset.UnixEpoch.AddYears(55)),
            new Dictionary<DateOnly, TradingDayRecord> { [Csat] = record });
    }

    [Fact]
    public void Sync_OnACsatDay_ReplacesAFileCutAt1530_WithAWholeDayThatPassesTheCloseCheck_AndOnlyThat()
    {
        _closes[A] = 103m;
        _closes[B] = 110m; // B's whole day does not match the close: its cut file stays
        PlaceDaily(A, B);
        Assert.Equal(0, Import().ExitCode);
        Assert.Equal(new TimeOnly(15, 30), new MinuteBarStore(Data).TryRead(Csat, A)!.Bars[^1].Time);

        // The fixed server fetched the day again, to 16:30.
        PlaceExtra(1, (A, 100m, 103m), (B, 100m, 103m));
        var first = Import();
        Assert.True(first.ExitCode == 0, first.Output);
        Assert.Contains("종목·날 1개 더함", first.Output, StringComparison.Ordinal);
        Assert.Contains("종가 어긋남 1.", first.Output, StringComparison.Ordinal);
        Assert.Contains("1개는 수능 날(16:30 마감)의 15:30에서 끊긴 파일을", first.Output, StringComparison.Ordinal);
        Assert.Equal(new TimeOnly(16, 30), new MinuteBarStore(Data).TryRead(Csat, A)!.Bars[^1].Time);
        Assert.Equal(new TimeOnly(15, 30), new MinuteBarStore(Data).TryRead(Csat, B)!.Bars[^1].Time);

        // Again: nothing changes; A's file is whole now and counts as already there.
        var again = Import();
        Assert.Contains("종목·날 0개 더함, 이미 있음 1,", again.Output, StringComparison.Ordinal);
        Assert.Equal(new TimeOnly(16, 30), new MinuteBarStore(Data).TryRead(Csat, A)!.Bars[^1].Time);
    }

    [Fact]
    public void Sync_OnAnOrdinaryDay_NeverReplacesAFileThatIsThere()
    {
        var ordinary = new DateOnly(2024, 11, 15);
        Assert.False(KrxSessionDays.For(ordinary).LacksLateClose([new MinuteBar(A, ordinary, new TimeOnly(9, 0), 1m, 1m, 1m, 1m, 1)]));
        Assert.True(KrxSessionDays.For(Csat).LacksLateClose(CsatBars(A, 100m, null)));
        Assert.False(KrxSessionDays.For(Csat).LacksLateClose(CsatBars(A, 100m, 103m)));
        Assert.True(KrxSessionDays.For(Csat).LacksLateClose([]));
    }
}
