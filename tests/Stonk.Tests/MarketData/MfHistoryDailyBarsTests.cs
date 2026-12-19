using System.Globalization;
using System.Text.Json;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Cli.MfHistory;
using Stonk.Backtest.Data;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.MarketData;

/// <summary>
/// The research PC's side of holding period step H2 (docs/holding-period.md 5.7): <c>mf-history daily-bars</c> fills
/// past days from the data.go.kr prices already fetched, and <c>mf-history daily-compare</c> compares the server's Toss
/// daily bars, the data.go.kr ones and the last minute close. Made-up codes and prices; the real run is on the research PC.
/// </summary>
public sealed class MfHistoryDailyBarsTests : IDisposable
{
    private const string Same = "100010";     // all three agree
    private const string Nxt = "100020";      // Toss's close differs (an NXT after-market trade)
    private const string NoMinute = "100030"; // no minute file that day
    private const string Halted = "100040";   // halted on data.go.kr: no open
    private const string Delisted = "100050"; // only in data.go.kr

    private static readonly DateOnly Monday = new(2024, 4, 8);
    private static readonly DateOnly Tuesday = new(2024, 4, 9);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-mf-daily-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = FakeTimeProvider.FromKst(2024, 4, 10, 9, 0);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string Folder => Path.Combine(_root, "mf-history");

    private string Data => Path.Combine(_root, "data");

    private string ConfigPath => Path.Combine(_root, "config", "config.json");

    private MfHistoryStore Store() => new(Folder, new SecretRedactor([]));

    private async Task<(int ExitCode, string Output, string Error)> Run(params string[] args)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(new { mfHistory = Folder, data = Data }));
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await ResearchCommandLine.RunAsync(args, output, error, new ResearchEnvironment
        {
            DefaultConfigPath = ConfigPath,
            Time = _time,
            CurrentVersion = "1.0.0",
            UpdateCheckDisabledByEnvironment = true,
            GetEnvironmentVariable = _ => null,
            Delay = (_, _) => Task.CompletedTask
        }, Ct);
        return (code, output.ToString(), error.ToString());
    }

    private sealed record P(string Code, decimal Open, decimal High, decimal Low, decimal Close, long Volume);

    private void WriteDataGo(DateOnly day, params P[] prices)
    {
        static string N(decimal v) => v.ToString(CultureInfo.InvariantCulture);
        var rows = prices.Select(p => new Dictionary<string, string>
        {
            ["basDt"] = day.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
            ["srtnCd"] = p.Code,
            ["isinCd"] = $"KR7{p.Code}003",
            ["itmsNm"] = "가상회사" + p.Code,
            ["mrktCtg"] = "KOSPI",
            ["clpr"] = N(p.Close),
            ["vs"] = "0",
            ["fltRt"] = "0",
            ["mkp"] = N(p.Open),
            ["hipr"] = N(p.High),
            ["lopr"] = N(p.Low),
            ["trqu"] = p.Volume.ToString(CultureInfo.InvariantCulture),
            ["lstgStCnt"] = "1000000"
        }).ToList();
        Store().WriteGzipAtomic(DataGoApi.StockPrice.RawPath(day), JsonSerializer.SerializeToUtf8Bytes(new
        {
            response = new
            {
                header = new { resultCode = "00", resultMsg = "NORMAL SERVICE." },
                body = new { numOfRows = 10000, pageNo = 1, totalCount = rows.Count, items = rows.Count == 0 ? (object)"" : new { item = rows } }
            }
        }));
    }

    private void PlaceDataGo()
    {
        foreach (var day in new[] { Monday, Tuesday })
        {
            WriteDataGo(day,
                new P(Same, 10_000, 10_500, 9_900, 10_200, 5_000),
                new P(Nxt, 20_000, 20_400, 19_800, 20_100, 7_000),
                new P(NoMinute, 30_000, 30_000, 30_000, 30_000, 10),
                new P(Halted, 0, 0, 0, 40_000, 0),
                new P(Delisted, 500, 510, 490, 505, 1_000));
        }

        WriteDataGo(new DateOnly(2024, 4, 13)); // a Saturday file without rows
    }

    /// <summary>The server's day as <c>import-days</c> leaves it: minute files and the Toss daily bars beside them.</summary>
    private void PlaceServerDay(DateOnly day)
    {
        var minutes = new MinuteBarStore(Data);
        minutes.Write(day, Same, MinuteBarFile.SourceTossCandles,
            [new MinuteBar(Same, day, new TimeOnly(9, 0), 10_000, 10_100, 9_950, 10_050, 100), new MinuteBar(Same, day, new TimeOnly(15, 30), 10_200, 10_200, 10_200, 10_200, 900)]);
        minutes.Write(day, Nxt, MinuteBarFile.SourceTossCandles,
            [new MinuteBar(Nxt, day, new TimeOnly(15, 30), 20_100, 20_100, 20_100, 20_100, 500)]);
        DailyBarFile.Write(DailyBarSources.TossPath(Data, day), day, DailyBarFile.SourceTossDaily,
        [
            new DailyBar(Same, day, 10_000, 10_500, 9_900, 10_200, 6_000),
            new DailyBar(Nxt, day, 20_000, 20_600, 19_800, 20_250, 9_000), // NXT: after-market high and close
            new DailyBar(NoMinute, day, 30_000, 30_000, 30_000, 30_000, 10)
        ]);
    }

    [Fact]
    public async Task DailyBars_WritesOneFilePerTradingDay_FromTheDataGoPrices_AsTheyTraded()
    {
        PlaceDataGo();

        var (code, output, _) = await Run("mf-history", "daily-bars");

        Assert.Equal(BacktestCommandLine.ExitOk, code);
        var store = new DailyBarStore(Path.Combine(Folder, "derived", "daily"), DailyBarFile.SourceDataGoKr);
        Assert.Equal([Monday, Tuesday], store.ListDates()); // the Saturday without rows has no file
        var monday = store.TryRead(Monday)!;
        Assert.Equal([Same, Nxt, NoMinute, Delisted], monday.Bars.Select(b => b.Symbol));
        Assert.Equal(new DailyBar(Same, Monday, 10_000, 10_500, 9_900, 10_200, 5_000), monday.Find(Same));
        Assert.Null(monday.Find(Halted));
        Assert.Contains("쓴 날 2", output, StringComparison.Ordinal);
        Assert.Contains("거래정지 등으로 뺀 행(가격 0): 2", output, StringComparison.Ordinal);

        // Up to date: nothing written again without --force.
        (_, output, _) = await Run("mf-history", "daily-bars");
        Assert.Contains("쓴 날 0, 이미 최신 2", output, StringComparison.Ordinal);
        (_, output, _) = await Run("mf-history", "daily-bars", "--force", "--from", "2024-04-09", "--to", "2024-04-09");
        Assert.Contains("쓴 날 1", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DailyCompare_CountsWhatDiffers_BetweenTossDataGoAndTheLastMinuteClose()
    {
        PlaceDataGo();
        PlaceServerDay(Monday);
        PlaceServerDay(Tuesday);
        await Run("mf-history", "daily-bars", "--to", "2024-04-08"); // Tuesday is read from the raw prices

        var (code, output, error) = await Run("mf-history", "daily-compare");

        Assert.Equal(BacktestCommandLine.ExitOk, code);
        Assert.Equal(string.Empty, error);
        Assert.Contains("토스 일봉이 있는 날 2일, 종목·날 6개", output, StringComparison.Ordinal);
        Assert.Contains("토스 일봉 종가 ↔ 공공데이터포털 종가(clpr): 견준 6, 어긋남 2", output, StringComparison.Ordinal);
        Assert.Contains("토스 일봉 종가 ↔ 분봉 마지막 봉 종가: 견준 4, 어긋남 2", output, StringComparison.Ordinal);
        Assert.Contains("공공데이터포털 종가 ↔ 분봉 마지막 봉 종가: 견준 4, 어긋남 0", output, StringComparison.Ordinal);
        Assert.Contains("분봉 파일이 없는 종목·날 2", output, StringComparison.Ordinal);
        Assert.Contains("어긋난 수가 0이 아닙니다", output, StringComparison.Ordinal);

        var report = File.ReadAllText(Path.Combine(Folder, "reports", "daily-compare.md"));
        Assert.Contains("| 2024-04-08 | 100020 | 20250 | 20100 | +150 |", report, StringComparison.Ordinal);
        Assert.Contains("KRX·NXT 통합 마지막 체결가", report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DailyCompare_WithoutTheServersDailyBars_SaysSo_AndNeedsAPriceFolder()
    {
        Directory.CreateDirectory(Data);
        var (code, output, _) = await Run("mf-history", "daily-compare");
        Assert.Equal(BacktestCommandLine.ExitOk, code);
        Assert.Contains("토스 일봉(하루 묶음 형식 3의 daily.csv)이 있는 날이 없습니다", output, StringComparison.Ordinal);

        var (missing, _, missingError) = await Run("mf-history", "daily-compare", "--data", Path.Combine(_root, "nowhere"));
        Assert.Equal(BacktestCommandLine.ExitUsage, missing);
        Assert.Contains("없습니다", missingError, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSources_PreferTheServersBar_AndFillTheRestFromDataGo()
    {
        PlaceDataGo();
        PlaceServerDay(Monday);
        new DailyBarsBuild(Store(), TextWriter.Null).Build(null, null, force: false);

        var sources = new DailyBarSources(Data, Path.Combine(Folder, "derived", "daily"));
        var monday = sources.Read(Monday);
        Assert.Equal(DailyBarFile.SourceTossDaily, monday[Nxt].Source);
        Assert.Equal(20_250m, monday[Nxt].Bar.Close);
        Assert.Equal(DailyBarFile.SourceDataGoKr, monday[Delisted].Source);
        Assert.Equal(4, monday.Count);
        Assert.All(sources.Read(Tuesday).Values, v => Assert.Equal(DailyBarFile.SourceDataGoKr, v.Source));
    }
}
