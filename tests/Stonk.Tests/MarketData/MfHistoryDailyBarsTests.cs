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

        // Telling the causes apart (issue #85), in counts only. Monday's Toss day against Tuesday's data.go.kr and the other
        // way round: the same three closes are equal shifted as unshifted (made-up prices that do not move).
        Assert.Contains("같은 날(0) 같음 4/6 (66.7%)", output, StringComparison.Ordinal);
        Assert.Contains("하루 앞 날(-1) 같음 2/3 (66.7%)", output, StringComparison.Ordinal);
        Assert.Contains("하루 뒤 날(+1) 같음 2/3 (66.7%)", output, StringComparison.Ordinal);
        // 20,250 against 20,100: 150 at a tick of 50 is 3 ticks, 0.75%, Toss higher.
        Assert.Contains("토스 ↔ 공공데이터포털 종가 어긋남 크기(호가 단위): 1틱 0, 2틱 0, 3~5틱 2,", output, StringComparison.Ordinal);
        Assert.Contains("0.5~1% 2,", output, StringComparison.Ordinal);
        Assert.Contains("토스 종가가 높음 2, 낮음 0", output, StringComparison.Ordinal);
        // Same: Toss 6,000 against KRX 5,000 (1.2x) and equal closes; Nxt: 9,000 against 7,000; NoMinute: equal volume.
        Assert.Contains("거래량(토스 ÷ 공공데이터포털)별 종가 같음: 같음 2/2 (100.0%), 토스가 적음 -, 1.05배까지 -, 1.05~1.5배 2/4 (50.0%), 1.5배 넘음 -", output, StringComparison.Ordinal);
        Assert.Contains("토스 거래량이 더 많은 날이 있는 종목(NXT로 보임) 2/3, 그런 날이 없는 종목 1 (그 종목들의 종가 같음 2/2 (100.0%))", output, StringComparison.Ordinal);
        Assert.Contains("종목별 종가가 어긋난 날의 비율: 0% 2, 25%까지 0, 25~50% 0, 50~75% 0, 75% 넘음 1", output, StringComparison.Ordinal);
        Assert.Contains("공공데이터포털 ↔ 분봉 어긋남: 날 0, 종목 0, 한 날 가장 많이 0, 마지막 봉이 15:30이 아님 0", output, StringComparison.Ordinal);
        Assert.DoesNotContain("공공데이터포털 ↔ 분봉 어긋난 날", output, StringComparison.Ordinal);
        // Which fields agree. NoMinute's four prices are one, so its close is also data.go.kr's open, high and low.
        Assert.Contains("토스 종가가 공공데이터포털의 어느 값과 같은가: 시가(mkp) 2/6 (33.3%), 고가(hipr) 2/6 (33.3%), 저가(lopr) 2/6 (33.3%), 종가(clpr) 4/6 (66.7%)", output, StringComparison.Ordinal);
        Assert.Contains("토스 종가가 공공데이터포털 저가~고가 밖: 고가보다 높음 0/6 (0.0%), 저가보다 낮음 0/6 (0.0%); 토스 고가가 더 높음 2/6 (33.3%), 토스 저가가 더 낮음 0/6 (0.0%)", output, StringComparison.Ordinal);
        Assert.Contains("토스 ↔ 공공데이터포털 같은 칸 같음 (전체): 시가 6/6 (100.0%), 고가 4/6 (66.7%), 저가 6/6 (100.0%), 종가 4/6 (66.7%), 시가·고가·저가 모두 4/6 (66.7%), 시가·고가·저가는 같고 종가만 다름 0/6 (0.0%)", output, StringComparison.Ordinal);
        Assert.Contains("토스 ↔ 공공데이터포털 같은 칸 같음 (거래량 같은 쌍): 시가 2/2 (100.0%)", output, StringComparison.Ordinal);
        Assert.Contains("토스 ↔ 공공데이터포털 같은 칸 같음 (NXT로 안 보이는 종목): 시가 2/2 (100.0%)", output, StringComparison.Ordinal);
        // Same's Toss close is its 15:30 close; Nxt's after-market close is in no minute bar and above its only one.
        Assert.Contains("토스 종가 ↔ 그날 분봉: 어느 분봉 종가와 같음 2/4 (50.0%), 분봉 저가~고가 안 2/4 (50.0%), 15:30 봉 시가와 같음 2/4 (50.0%)", output, StringComparison.Ordinal);
        Assert.Contains("토스 종가와 종가가 같은 분봉이 많은 시각: 15:30 2/4 (50.0%), 09:00 0/2 (0.0%)", output, StringComparison.Ordinal);

        var report = File.ReadAllText(Path.Combine(Folder, "reports", "daily-compare.md"));
        Assert.Contains("| 2024-04-08 | 100020 | 20250 | 20100 | +150 |", report, StringComparison.Ordinal);
        Assert.Contains("KRX·NXT 통합 마지막 체결가", report, StringComparison.Ordinal);
        Assert.Contains("## 까닭 가르기", report, StringComparison.Ordinal);
        Assert.Contains("**날짜 밀림**", report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DailyCompare_ShowsADayReadOneTradingDayEarly_AsAMatchOnTheDayAfter()
    {
        // The Toss bar stamped Monday carries Tuesday's prices: as if its date were read a day early.
        WriteDataGo(Monday, new P(Same, 10_000, 10_500, 9_900, 10_200, 5_000), new P(Nxt, 20_000, 20_400, 19_800, 20_100, 7_000));
        WriteDataGo(Tuesday, new P(Same, 10_200, 10_800, 10_100, 10_700, 5_000), new P(Nxt, 20_100, 21_500, 20_000, 21_300, 7_000));
        var minutes = new MinuteBarStore(Data);
        foreach (var day in new[] { Monday, Tuesday })
        {
            minutes.Write(day, Same, MinuteBarFile.SourceTossCandles, [new MinuteBar(Same, day, new TimeOnly(15, 30), 1, 1, 1, 1, 1)]);
        }

        DailyBarFile.Write(DailyBarSources.TossPath(Data, Monday), Monday, DailyBarFile.SourceTossDaily,
        [
            new DailyBar(Same, Monday, 10_200, 10_800, 10_100, 10_700, 5_000),
            new DailyBar(Nxt, Monday, 20_100, 21_500, 20_000, 21_300, 7_000)
        ]);

        var (code, output, _) = await Run("mf-history", "daily-compare");

        Assert.Equal(BacktestCommandLine.ExitOk, code);
        Assert.Contains("하루 앞 날(-1) 같음 -, 같은 날(0) 같음 0/2 (0.0%), 하루 뒤 날(+1) 같음 2/2 (100.0%)", output, StringComparison.Ordinal);
        // Equal volumes and still different closes: not an NXT trade.
        Assert.Contains("같음 0/2 (0.0%)", output, StringComparison.Ordinal);
        Assert.Contains("토스 거래량이 더 많은 날이 있는 종목(NXT로 보임) 0/2", output, StringComparison.Ordinal);
        // The last minute bars (made up at 1) all differ from data.go.kr on Monday, ending at 15:30.
        Assert.Contains("공공데이터포털 ↔ 분봉 어긋남: 날 1, 종목 1, 한 날 가장 많이 1, 마지막 봉이 15:30이 아님 0", output, StringComparison.Ordinal);
        Assert.Contains("공공데이터포털 ↔ 분봉 어긋난 날(많은 순): 2024-04-08(월) 1", output, StringComparison.Ordinal);
        Assert.Contains("그 어긋남 가운데 토스 종가가 공공데이터포털 종가와 같음 0/1 (0.0%)", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DailyCompare_TellsACloseFromAfterTheSession_FromAnOpenReadAsTheClose()
    {
        // Late: open, high, low and volume as on data.go.kr, only the close differs (a trade after the regular session).
        // Swapped: the Toss close is data.go.kr's open (a field read into the wrong place).
        const string Late = Same, Swapped = Nxt;
        WriteDataGo(Monday, new P(Late, 10_000, 10_500, 9_900, 10_200, 5_000), new P(Swapped, 20_000, 20_400, 19_800, 20_100, 7_000));
        var minutes = new MinuteBarStore(Data);
        minutes.Write(Monday, Late, MinuteBarFile.SourceTossCandles,
        [
            new MinuteBar(Late, Monday, new TimeOnly(15, 19), 10_250, 10_250, 10_250, 10_250, 1),
            new MinuteBar(Late, Monday, new TimeOnly(15, 30), 10_200, 10_200, 10_200, 10_200, 1)
        ]);
        DailyBarFile.Write(DailyBarSources.TossPath(Data, Monday), Monday, DailyBarFile.SourceTossDaily,
        [
            new DailyBar(Late, Monday, 10_000, 10_500, 9_900, 10_250, 5_000),
            new DailyBar(Swapped, Monday, 20_100, 20_400, 19_800, 20_000, 7_000)
        ]);

        var (code, output, _) = await Run("mf-history", "daily-compare");

        Assert.Equal(BacktestCommandLine.ExitOk, code);
        Assert.Contains("토스 종가가 공공데이터포털의 어느 값과 같은가: 시가(mkp) 1/2 (50.0%), 고가(hipr) 0/2 (0.0%), 저가(lopr) 0/2 (0.0%), 종가(clpr) 0/2 (0.0%)", output, StringComparison.Ordinal);
        Assert.Contains("토스 ↔ 공공데이터포털 같은 칸 같음 (거래량 같은 쌍): 시가 1/2 (50.0%), 고가 2/2 (100.0%), 저가 2/2 (100.0%), 종가 0/2 (0.0%), 시가·고가·저가 모두 1/2 (50.0%), 시가·고가·저가는 같고 종가만 다름 1/2 (50.0%)", output, StringComparison.Ordinal);
        // Late's close is the 15:19 bar's: that minute matches best, 15:30 does not.
        Assert.Contains("토스 종가 ↔ 그날 분봉: 어느 분봉 종가와 같음 1/1 (100.0%), 분봉 저가~고가 안 1/1 (100.0%), 15:30 봉 시가와 같음 0/1 (0.0%)", output, StringComparison.Ordinal);
        Assert.Contains("토스 종가와 종가가 같은 분봉이 많은 시각: 15:19 1/1 (100.0%), 15:30 0/1 (0.0%)", output, StringComparison.Ordinal);
        var report = File.ReadAllText(Path.Combine(Folder, "reports", "daily-compare.md"));
        Assert.Contains("**칸이 뒤바뀜**", report, StringComparison.Ordinal);
        Assert.Contains("**장 마감 뒤 체결**", report, StringComparison.Ordinal);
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
    public void TheSources_GiveTheRegularSessionBar_NeverTheTossClose()
    {
        PlaceDataGo();
        PlaceServerDay(Monday);
        var wednesday = new DateOnly(2024, 4, 10); // no data.go.kr day yet
        PlaceServerDay(wednesday);
        new DailyBarsBuild(Store(), TextWriter.Null).Build(null, null, force: false);

        var sources = new DailyBarSources(Data, Path.Combine(Folder, "derived", "daily"));
        var monday = sources.Read(Monday);
        Assert.Equal(DailyBarFile.SourceDataGoKr, monday[Nxt].Source);
        Assert.Equal(20_100m, monday[Nxt].Bar.Close); // Toss's 20,250 is an after-market close
        Assert.Equal(DailyBarFile.SourceDataGoKr, monday[Delisted].Source);
        Assert.Equal(4, monday.Count);
        Assert.All(sources.Read(Tuesday).Values, v => Assert.Equal(DailyBarFile.SourceDataGoKr, v.Source));

        // A day data.go.kr does not have: the regular-session minute bars folded into one bar.
        var fresh = sources.Read(wednesday);
        Assert.Equal(2, fresh.Count);
        Assert.All(fresh.Values, v => Assert.Equal(DailyBarFile.SourceMinuteBars, v.Source));
        Assert.Equal(new DailyBar(Same, wednesday, 10_000, 10_200, 9_950, 10_200, 1_000), fresh[Same].Bar);
        Assert.Equal(20_100m, fresh[Nxt].Bar.Close);
    }
}
