using System.Text.Json;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Cli.MfHistory;
using Stonk.Backtest.Data;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.MarketData;

/// <summary>
/// Step 12 of docs/magic-formula-history.md, 9, the import side: <c>import-days</c> adds the server's extra archives
/// (<c>stonk-extra-YYYY-MM-DD-NN.tar.gz</c>) symbol file by symbol file, only where the day lacks the symbol, after the
/// data.go.kr close check; a daily archive that replaces the day does not lose them; running it twice changes nothing;
/// <c>sync</c> brings <c>extra/</c>. Made-up codes and prices; nothing here touches a network.
/// </summary>
public sealed class MfHistoryExtraBarsTests : IDisposable
{
    private const string A = "100010";
    private const string B = "100020";
    private const string C = "100030";
    private const string E = "100050";
    private const string F = "100060";

    private static readonly DateOnly Day = new(2025, 11, 18);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-mf-extra-{Guid.NewGuid():N}");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string Archives => Path.Combine(_root, "archives");

    private string ExtraFolder => Path.Combine(Archives, DailyArchiveImporter.ExtraFolder);

    private string Data => Path.Combine(_root, "data");

    private string DayFolder => Path.Combine(Data, "2025-11-18");

    /// <summary>The official closes the check compares with. A close of 100 for every symbol unless set.</summary>
    private readonly Dictionary<string, decimal> _closes = new(StringComparer.Ordinal) { [A] = 100m, [B] = 100m, [C] = 100m, [F] = 100m };

    private decimal? Close(DateOnly date, string symbol) => date == Day && _closes.TryGetValue(symbol, out var c) ? c : null;

    private static MinuteBar[] Bars(string symbol, decimal lastClose, decimal open = 99m) =>
    [
        new(symbol, Day, new TimeOnly(9, 0), open, open + 1, open - 1, open, 10),
        new(symbol, Day, new TimeOnly(15, 29), lastClose, lastClose + 1, lastClose - 1, lastClose, 20)
    ];

    /// <summary>A daily archive as the server writes it: version 2, the day's record, made at <paramref name="createdAt"/>.</summary>
    private void PlaceDaily(DateTimeOffset createdAt, params (string Symbol, decimal Close)[] symbols)
    {
        var scratch = new MinuteBarStore(Path.Combine(_root, $"server-{Guid.NewGuid():N}"));
        foreach (var (symbol, close) in symbols)
        {
            scratch.Write(Day, symbol, MinuteBarFile.SourceTossCandles, Bars(symbol, close, open: 98m));
        }

        var record = TradingDayRecord.Create(Day, TradingDaySession.Unknown("Asia/Seoul"), null);
        MinuteBarBundle.Export(scratch, Day, Day, Path.Combine(Archives, DailyArchive.FileName(Day)), new FakeTimeProvider(createdAt),
            new Dictionary<DateOnly, TradingDayRecord> { [Day] = record });
    }

    /// <summary>An extra archive as the server's worker writes it: version 2, no day record, marked "extra".</summary>
    private string PlaceExtra(int number, params (string Symbol, decimal Close)[] symbols)
    {
        var scratch = new MinuteBarStore(Path.Combine(_root, $"server-extra-{Guid.NewGuid():N}"));
        foreach (var (symbol, close) in symbols)
        {
            scratch.Write(Day, symbol, MinuteBarFile.SourceTossCandles, Bars(symbol, close));
        }

        var path = Path.Combine(ExtraFolder, ExtraArchive.FileName(Day, number));
        MinuteBarBundle.Export(scratch, Day, Day, path, new FakeTimeProvider(DateTimeOffset.UnixEpoch.AddYears(55)),
            new Dictionary<DateOnly, TradingDayRecord>(), kind: ExtraArchive.Kind);
        return path;
    }

    private (int ExitCode, string Output) Import(bool withCloses = true)
    {
        var output = new StringWriter();
        var code = BacktestCommandLine.ImportDays(Archives, Data, withCloses ? Close : null, output);
        return (code, output.ToString());
    }

    private static Dictionary<string, string> Snapshot(string directory) =>
        Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(directory, f), f => Convert.ToHexString(File.ReadAllBytes(f)), StringComparer.Ordinal);

    private string[] Symbols() => new MinuteBarStore(Data).ListSymbols(Day).ToArray();

    private JsonElement ImportJson()
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(DayFolder, DailyArchiveImporter.ImportFileName)));
        return json.RootElement.Clone();
    }

    [Fact]
    public void AnExtraArchive_AddsOnlyTheSymbolsTheDayLacks_AndANewerDailyArchive_ThatReplacesTheDay_KeepsThem()
    {
        var t1 = new DateTimeOffset(2025, 11, 18, 7, 15, 0, TimeSpan.Zero);
        PlaceDaily(t1, (A, 100m));
        PlaceExtra(1, (A, 100m), (C, 100m)); // A again, with other bytes: the daily archive's file must stay

        var first = Import();
        Assert.True(first.ExitCode == 0, first.Output);
        Assert.Contains("더하는 묶음 1개: 종목·날 1개 더함, 이미 있음 1, 거절 0, 종가 어긋남 0.", first.Output, StringComparison.Ordinal);
        Assert.Equal([A, C], Symbols());
        Assert.Equal(98m, new MinuteBarStore(Data).TryRead(Day, A)!.Bars[0].Open); // the daily archive's A, untouched
        var extras = ImportJson().GetProperty("extras");
        Assert.Equal(ExtraArchive.FileName(Day, 1), extras[0].GetProperty("archive").GetString());
        Assert.Equal([C], extras[0].GetProperty("symbols").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal(DailyArchive.FileName(Day), ImportJson().GetProperty("archiveFile").GetString());

        // The server writes the day again, newer, with B as well: the day is replaced, and C is added back.
        PlaceDaily(t1.AddHours(2), (A, 100m), (B, 100m));
        var second = Import();
        Assert.True(second.ExitCode == 0, second.Output);
        Assert.Contains("바꿈 1", second.Output, StringComparison.Ordinal);
        Assert.Contains("종목·날 1개 더함", second.Output, StringComparison.Ordinal);
        Assert.Equal([A, B, C], Symbols());
        Assert.Equal([C], ImportJson().GetProperty("extras")[0].GetProperty("symbols").EnumerateArray().Select(s => s.GetString()));

        // Twice: not a byte changes.
        var before = Snapshot(Data);
        var third = Import();
        Assert.Equal(0, third.ExitCode);
        Assert.Contains("더함 0, 바꿈 0, 이미 있음 1", third.Output, StringComparison.Ordinal);
        Assert.Contains("종목·날 0개 더함, 이미 있음 2", third.Output, StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(Data));
    }

    [Fact]
    public void AnExtraArchive_ForADayWithoutAFolder_MakesTheDay_AndTheDailyArchiveLaterTakesItOver_KeepingTheSymbol()
    {
        PlaceExtra(1, (C, 100m));
        var first = Import();
        Assert.True(first.ExitCode == 0, first.Output);
        Assert.Equal([C], Symbols());
        Assert.False(ImportJson().TryGetProperty("archiveFile", out _)); // made by extra archives alone
        Assert.False(File.Exists(Path.Combine(DayFolder, TradingDayRecord.FileName)));

        // The day's own archive comes later: it takes the day over (the folder was not a daily archive's), and C stays.
        PlaceDaily(new DateTimeOffset(2025, 11, 18, 7, 15, 0, TimeSpan.Zero), (A, 100m));
        var second = Import();
        Assert.True(second.ExitCode == 0, second.Output);
        Assert.Contains("더함 1", second.Output, StringComparison.Ordinal);
        Assert.Contains("종목·날 1개 더함", second.Output, StringComparison.Ordinal);
        Assert.Equal([A, C], Symbols());
        Assert.True(File.Exists(Path.Combine(DayFolder, TradingDayRecord.FileName)));
        Assert.Equal(DailyArchive.FileName(Day), ImportJson().GetProperty("archiveFile").GetString());

        // A later extra archive of the same day adds its symbol next to the others.
        PlaceExtra(2, (F, 100m));
        Assert.Equal(0, Import().ExitCode);
        Assert.Equal([A, C, F], Symbols());
        Assert.Equal(2, ImportJson().GetProperty("extras").GetArrayLength());

        var before = Snapshot(Data);
        var again = Import();
        Assert.Equal(0, again.ExitCode);
        Assert.Contains("더하는 묶음 2개: 종목·날 0개 더함, 이미 있음 2", again.Output, StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(Data));
    }

    [Fact]
    public void TheCloseCheck_LeavesOutAFileMoreThanOnePercentOff_AndWithoutACloseNothingIsAddedYet()
    {
        _closes[C] = 102m;  // the bars end at 100: 2% off, maybe another company's bars under a reused code
        _closes[F] = 100.5m; // within 1%
        PlaceExtra(1, (C, 100m), (E, 100m), (F, 100m)); // E: no close known

        var without = Import(withCloses: false);
        Assert.Equal(0, without.ExitCode);
        Assert.False(Directory.Exists(DayFolder));
        Assert.Contains("종가를 대조할 시세가 없어 더하지 않은 종목·날 3개", without.Output, StringComparison.Ordinal);

        var with = Import();
        Assert.True(with.ExitCode == 0, with.Output);
        Assert.Equal([F], Symbols());
        Assert.Contains("종목·날 1개 더함, 이미 있음 0, 거절 0, 종가 어긋남 1.", with.Output, StringComparison.Ordinal);
        Assert.Contains("종가 어긋남: " + C, with.Output, StringComparison.Ordinal);
        Assert.Contains("그날 data.go.kr 종가가 없어 더하지 않은 종목·날 1개", with.Output, StringComparison.Ordinal);

        // Once E's close is fetched, the next import adds it.
        _closes[E] = 100m;
        Assert.Equal(0, Import().ExitCode);
        Assert.Equal([E, F], Symbols());
    }

    [Fact]
    public void ADamagedOrWrongExtraArchive_IsRefused_AndChangesNothing()
    {
        PlaceDaily(new DateTimeOffset(2025, 11, 18, 7, 15, 0, TimeSpan.Zero), (A, 100m));
        Assert.Equal(0, Import().ExitCode);
        var before = Snapshot(Data);

        // A daily archive under an extra archive's name (no "kind": "extra", a day record): refused.
        Directory.CreateDirectory(ExtraFolder);
        File.Copy(Path.Combine(Archives, DailyArchive.FileName(Day)), Path.Combine(ExtraFolder, ExtraArchive.FileName(Day, 1)));
        // A cut-off one.
        var cut = PlaceExtra(2, (C, 100m));
        var bytes = File.ReadAllBytes(cut);
        File.WriteAllBytes(cut, bytes[..(bytes.Length / 2)]);
        // One named for another day.
        var other = PlaceExtra(3, (F, 100m));
        File.Move(other, Path.Combine(ExtraFolder, ExtraArchive.FileName(Day.AddDays(1), 1)));

        var (code, output) = Import();
        Assert.Equal(BacktestCommandLine.ExitFailed, code);
        Assert.Contains("거절 3", output, StringComparison.Ordinal);
        Assert.Contains("not an extra archive", output, StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(Data));
    }

    // ---- sync ----

    private string RemoteFolder => Path.Combine(_root, "remote");

    private string CallLog => Path.Combine(_root, "rclone-calls.txt");

    /// <summary>A stand-in for rclone's "copy": copies the files of the fake remote folder its source names (<c>…/daily</c>, <c>…/extra</c>).</summary>
    private string FakeRclone()
    {
        if (OperatingSystem.IsWindows())
        {
            var cmd = Path.Combine(_root, "fake-rclone.cmd");
            File.WriteAllText(cmd, $"""
                @echo off
                echo %* >> "{CallLog}"
                set "SRC=%~2"
                set "SUB=%SRC:~-5%"
                if not exist "{RemoteFolder}\%SUB%" exit /b 3
                copy "{RemoteFolder}\%SUB%\*" %3 > nul
                exit /b 0
                """);
            return cmd;
        }

        var sh = Path.Combine(_root, "fake-rclone");
        File.WriteAllText(sh, $$"""
            #!/usr/bin/env bash
            printf '%s\n' "$*" >> '{{CallLog}}'
            sub="${2##*/}"
            [ -d '{{RemoteFolder}}'/"$sub" ] || exit 3
            cp '{{RemoteFolder}}'/"$sub"/* "$3"/
            """);
        File.SetUnixFileMode(sh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return sh;
    }

    /// <summary>The mf-history folder with data.go.kr's prices of the day (step 2's raw file).</summary>
    private string PlaceMfHistory(params (string Symbol, string Close)[] rows)
    {
        var folder = Path.Combine(_root, "mf-history");
        var items = rows.Select(r => new { basDt = "20251118", srtnCd = r.Symbol, mrktCtg = "KOSPI", clpr = r.Close, trqu = "1000" }).ToList();
        new MfHistoryStore(folder, new SecretRedactor([])).WriteGzipAtomic(DataGoApi.StockPrice.RawPath(Day), JsonSerializer.SerializeToUtf8Bytes(new
        {
            response = new
            {
                header = new { resultCode = "00", resultMsg = "NORMAL SERVICE." },
                body = new { numOfRows = 10000, pageNo = 1, totalCount = items.Count, items = new { item = items } }
            }
        }));
        return folder;
    }

    private async Task<(int ExitCode, string Output, string Error)> Sync(params string[] extra)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var environment = new ResearchEnvironment
        {
            DefaultConfigPath = Path.Combine(_root, "no-such-config.json"),
            UpdateCheckDisabledByEnvironment = true,
            CurrentVersion = "1.0.0"
        };
        var code = await ResearchCommandLine.RunAsync(
            ["sync", "--remote", "testremote", "--archives", Archives, "--data", Data, "--rclone", FakeRclone(), .. extra],
            output, error, environment, Ct);
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task Sync_AlsoCopiesTheExtraFolder_WithTheStatusFile_AndAddsTheExtraSymbols_CheckedAgainstDataGo()
    {
        // The remote: the day's archive in daily/, an extra archive and the server's status file in extra/.
        PlaceDaily(new DateTimeOffset(2025, 11, 18, 7, 15, 0, TimeSpan.Zero), (A, 100m));
        PlaceExtra(1, (C, 100m));
        Directory.CreateDirectory(Path.Combine(RemoteFolder, "daily"));
        Directory.CreateDirectory(Path.Combine(RemoteFolder, "extra"));
        File.Move(Path.Combine(Archives, DailyArchive.FileName(Day)), Path.Combine(RemoteFolder, "daily", DailyArchive.FileName(Day)));
        File.Move(Path.Combine(ExtraFolder, ExtraArchive.FileName(Day, 1)), Path.Combine(RemoteFolder, "extra", ExtraArchive.FileName(Day, 1)));
        File.WriteAllText(Path.Combine(RemoteFolder, "extra", ExtraArchive.StatusFileName),
            """{ "format": "stonk-extra-status", "version": 1, "pairs": [ { "symbol": "100030", "date": "2025-11-18", "status": "fetched" } ] }""");
        var mfHistory = PlaceMfHistory((A, "100"), (C, "100"));

        var (code, output, error) = await Sync("--mf-history", mfHistory);

        Assert.True(code == 0, output + error);
        var calls = await File.ReadAllTextAsync(CallLog, Ct);
        Assert.Contains("testremote:stonk-data/daily", calls, StringComparison.Ordinal);
        Assert.Contains("testremote:stonk-data/extra", calls, StringComparison.Ordinal);
        Assert.Contains(SyncCommand.ExtraPattern, calls, StringComparison.Ordinal);
        Assert.True(File.Exists(ExtraStatus.PathIn(Archives)));
        Assert.Equal([A, C], Symbols());
        Assert.Contains("더하는 묶음 1개: 종목·날 1개 더함", output, StringComparison.Ordinal);

        var before = Snapshot(Data);
        var again = await Sync("--mf-history", mfHistory);
        Assert.Equal(0, again.ExitCode);
        Assert.Equal(before, Snapshot(Data));
    }

    [Fact]
    public async Task Sync_WhenTheRemoteHasNoExtraFolderYet_ImportsTheDailyArchives_AndSaysSo()
    {
        PlaceDaily(new DateTimeOffset(2025, 11, 18, 7, 15, 0, TimeSpan.Zero), (A, 100m));
        Directory.CreateDirectory(Path.Combine(RemoteFolder, "daily"));
        File.Move(Path.Combine(Archives, DailyArchive.FileName(Day)), Path.Combine(RemoteFolder, "daily", DailyArchive.FileName(Day)));

        var (code, output, error) = await Sync();

        Assert.True(code == 0, output + error);
        Assert.Contains("원격에 extra/ 가 아직 없습니다", output, StringComparison.Ordinal);
        Assert.Equal([A], Symbols());
    }
}
