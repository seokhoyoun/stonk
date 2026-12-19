using System.Text.Json;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Cli.MfHistory;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.MarketData;

/// <summary>
/// <c>stonk-research mf-history adjustments</c> (docs/holding-period.md H1): the price adjustment table built from
/// made-up data.go.kr stock-price files shaped like the real ones. Every price, code and ISIN is invented; the real
/// checks (에코프로 2024-04-25, DART ratios, 4 years of rows) are for the research PC and are listed in the PR.
/// </summary>
public sealed class MfHistoryAdjustmentsTests : IDisposable
{
    private const string Split = "100010";     // 5:1 split after a halt
    private const string Bonus = "100020";     // 1:1 bonus issue (권리락), shares listed later
    private const string Merge = "100030";     // 10:1 reverse split after a halt
    private const string Relist = "100040";    // halted, relisted with the open as base price (spin-off?)
    private const string IsinSwap = "100050";  // ISIN changes on an ordinary day
    private const string Jump = "100060";      // opens 40% above the previous close with no factor: a missing factor
    private const string Quiet = "100070";     // nothing happens

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-mf-adj-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = FakeTimeProvider.FromKst(2024, 6, 3, 9, 0);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static DateOnly Day(int month, int day) => new(2024, month, day);

    private string Folder => Path.Combine(_root, "mf-history");

    private string Data => Path.Combine(_root, "data");

    private string ConfigPath => Path.Combine(_root, "config", "config.json");

    private string TableFile => Path.Combine(Folder, "derived", "adjustments", "factors.csv");

    private string ReportFile => Path.Combine(Folder, "reports", "adjustments.md");

    private MfHistoryStore Store() => new(Folder, new SecretRedactor([]));

    private ResearchEnvironment Environment() => new()
    {
        DefaultConfigPath = ConfigPath,
        Time = _time,
        CurrentVersion = "1.0.0",
        UpdateCheckDisabledByEnvironment = true,
        GetEnvironmentVariable = _ => null,
        Delay = (_, _) => Task.CompletedTask
    };

    private async Task<(int ExitCode, string Output, string Error)> Run(bool withData, params string[] args)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        File.WriteAllText(ConfigPath, withData
            ? JsonSerializer.Serialize(new { mfHistory = Folder, data = Data })
            : JsonSerializer.Serialize(new { mfHistory = Folder }));
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await ResearchCommandLine.RunAsync(args, output, error, Environment(), Ct);
        return (code, output.ToString(), error.ToString());
    }

    /// <summary>One data.go.kr stock-price row. <paramref name="open"/> 0 and <paramref name="volume"/> 0 is a halted day.</summary>
    private sealed record P(string Code, decimal Close, decimal Vs, decimal Open, long Volume, long Shares, string? Isin = null, decimal? Rate = null);

    private void WriteDay(DateOnly day, params P[] prices)
    {
        var rows = prices.Select(p => new Dictionary<string, string>
        {
            ["basDt"] = day.ToString("yyyyMMdd"),
            ["srtnCd"] = p.Code,
            ["isinCd"] = p.Isin ?? $"KR7{p.Code}003",
            ["itmsNm"] = "가상회사" + p.Code,
            ["mrktCtg"] = "KOSDAQ",
            ["clpr"] = p.Close.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["vs"] = p.Vs.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["fltRt"] = (p.Rate ?? (p.Close - p.Vs == 0 ? 0 : Math.Round(p.Vs / (p.Close - p.Vs) * 100m, 2)))
                .ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["mkp"] = p.Open.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["trqu"] = p.Volume.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["lstgStCnt"] = p.Shares.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["mrktTotAmt"] = (p.Close * p.Shares).ToString(System.Globalization.CultureInfo.InvariantCulture)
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

    private static P Traded(string code, decimal close, decimal previousBase, long shares, decimal? open = null, string? isin = null) =>
        new(code, close, close - previousBase, open ?? previousBase, 1_000, shares, isin);

    private static P Halted(string code, decimal close, long shares) => new(code, close, 0, 0, 0, shares);

    /// <summary>
    /// 2024-04-08 (Mon) to 04-12 (Fri), 04-13/14 a weekend (a closed day file with no rows on 04-13).
    /// <list type="bullet">
    /// <item>Split: 50,000 on 04-08, halted 04-09 and 04-10, 04-11 base 10,000 (r = 0.2), shares ×5, open 10,100.</item>
    /// <item>Bonus: 20,000 on 04-08, 04-09 base 10,000 (r = 0.5), shares unchanged that day (listed on 04-12).</item>
    /// <item>Merge: 1,000 on 04-08, halted 04-09, 04-10 base 10,000 (r = 10), shares ÷10.</item>
    /// <item>Relist: 30,000 on 04-08, halted 04-09 and 04-10, 04-11 base = open = 18,000, shares unchanged.</item>
    /// <item>IsinSwap: same price every day; the ISIN changes on 04-10.</item>
    /// <item>Jump: 10,000 on 04-09; 04-10 opens at 14,000 with base 10,000 (vs from the unchanged base): a gap the table cannot explain.</item>
    /// </list>
    /// </summary>
    private void PlaceDays()
    {
        WriteDay(Day(4, 8),
            Traded(Split, 50_000, 50_000, 1_000_000),
            Traded(Bonus, 20_000, 20_000, 2_000_000),
            Traded(Merge, 1_000, 1_000, 10_000_000),
            Traded(Relist, 30_000, 30_000, 3_000_000),
            Traded(IsinSwap, 5_000, 5_000, 500_000),
            Traded(Jump, 10_000, 10_000, 100_000),
            Traded(Quiet, 7_000, 7_000, 700_000));
        WriteDay(Day(4, 9),
            Halted(Split, 50_000, 1_000_000),
            Traded(Bonus, 10_300, 10_000, 2_000_000, open: 10_100),
            Halted(Merge, 1_000, 10_000_000),
            Halted(Relist, 30_000, 3_000_000),
            Traded(IsinSwap, 5_000, 5_000, 500_000),
            Traded(Jump, 10_000, 10_000, 100_000),
            Traded(Quiet, 7_100, 7_000, 700_000));
        WriteDay(Day(4, 10),
            Halted(Split, 50_000, 1_000_000),
            Traded(Bonus, 10_400, 10_300, 2_000_000),
            Traded(Merge, 10_200, 10_000, 1_000_000, open: 10_050),
            Halted(Relist, 30_000, 3_000_000),
            Traded(IsinSwap, 5_000, 5_000, 500_000, isin: "KR7100050004"),
            Traded(Jump, 13_000, 10_000, 100_000, open: 14_000),
            Traded(Quiet, 7_100, 7_100, 700_000));
        WriteDay(Day(4, 11),
            Traded(Split, 10_500, 10_000, 5_000_000, open: 10_100),
            Traded(Bonus, 10_400, 10_400, 2_000_000),
            Traded(Merge, 10_200, 10_200, 1_000_000),
            Traded(Relist, 18_500, 18_000, 3_000_000, open: 18_000),
            Traded(IsinSwap, 5_000, 5_000, 500_000, isin: "KR7100050004"),
            Traded(Jump, 13_000, 13_000, 100_000),
            Traded(Quiet, 7_100, 7_100, 700_000));
        WriteDay(Day(4, 12),
            Traded(Split, 10_500, 10_500, 5_000_000),
            Traded(Bonus, 10_400, 10_400, 4_000_000),
            Traded(Merge, 10_200, 10_200, 1_000_000),
            Traded(Relist, 18_500, 18_500, 3_000_000),
            Traded(IsinSwap, 5_000, 5_000, 500_000, isin: "KR7100050004"),
            Traded(Jump, 13_000, 13_000, 100_000),
            Traded(Quiet, 7_100, 7_100, 700_000));
        WriteDay(Day(4, 13));
    }

    [Fact]
    public async Task Adjustments_WritesOnlyTheDaysWhoseFactorIsNotOne_WithKindsAndMarks()
    {
        PlaceDays();

        var (code, output, error) = await Run(false, "mf-history", "adjustments");

        Assert.True(code == 0, output + error);
        Assert.Contains("거래일 5일, 1이 아닌 날 4행", output, StringComparison.Ordinal);
        var rows = PriceAdjustmentFile.Read(TableFile).ToDictionary(r => r.Symbol);
        Assert.Equal([Split, Bonus, Merge, Relist], rows.Keys.Order(StringComparer.Ordinal));

        var split = rows[Split];
        Assert.Equal((Day(4, 11), Day(4, 8), 50_000m, 10_000m, 0.2m, 5m), (split.Date, split.PreviousDate, split.PreviousClose, split.BasePrice, split.Factor, split.ShareRatio));
        Assert.Equal(PriceAdjustmentKind.SplitMerge, split.Kind);
        Assert.Empty(split.Flags);

        var bonus = rows[Bonus];
        Assert.Equal((Day(4, 9), Day(4, 8), 0.5m, 1m), (bonus.Date, bonus.PreviousDate, bonus.Factor, bonus.ShareRatio));
        Assert.Equal(PriceAdjustmentKind.Rights, bonus.Kind);
        Assert.Empty(bonus.Flags);

        var merge = rows[Merge];
        Assert.Equal((Day(4, 10), 10m, 0.1m), (merge.Date, merge.Factor, merge.ShareRatio));
        Assert.Equal(PriceAdjustmentKind.SplitMerge, merge.Kind);

        var relist = rows[Relist];
        Assert.Equal((Day(4, 11), Day(4, 8), 0.6m), (relist.Date, relist.PreviousDate, relist.Factor));
        Assert.Equal(PriceAdjustmentKind.Relisting, relist.Kind);
        Assert.Equal([PriceAdjustmentFlags.RelistOpen, PriceAdjustmentFlags.SpinOffSuspect, PriceAdjustmentFlags.Review], relist.Flags);

        // The table reads back through the Stonk.Core reader, and the split is gone on its morning.
        var view = PriceAdjustments.Load(TableFile).AsOf(Day(4, 11));
        Assert.Equal(10_000m, view.BasePrice(Split, Day(4, 8), 50_000m));
        Assert.Equal(50_000m, PriceAdjustments.Load(TableFile).AsOf(Day(4, 10)).BasePrice(Split, Day(4, 8), 50_000m));
    }

    [Fact]
    public async Task Adjustments_Report_CountsRows_ListsTheUnexplainedGap_TheIsinChange_AndSaysTheKnownDayIsOutOfRange()
    {
        PlaceDays();

        var (code, output, _) = await Run(false, "mf-history", "adjustments");

        Assert.Equal(0, code);
        Assert.Contains("일봉 시가 ±30% 밖 (재상장 뺌): 1", output, StringComparison.Ordinal);
        Assert.Contains("분봉 갭 검사: 시세 폴더가 없어 하지 않음", output, StringComparison.Ordinal);
        Assert.Contains("알려진 일 에코프로(086520) 2024-04-25: 기간 밖이라 보지 않음", output, StringComparison.Ordinal);
        var report = File.ReadAllText(ReportFile);
        Assert.Contains("**표의 행 수 (계수가 1이 아닌 종목·날): 4**", report, StringComparison.Ordinal);
        Assert.Contains("| 100060 | 2024-04-10 | 14,000 | 10,000 | 40% | data.go.kr 일봉 |", report, StringComparison.Ordinal);
        Assert.Contains("- 100050 2024-04-10: KR7100050003 → KR7100050004 (계수 1)", report, StringComparison.Ordinal);
        Assert.Contains("| 100020 | 2024-04-09 | 2024-04-08 | 20,000 | 10,000 | 0.5 | 1 | 1 |  |", report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Adjustments_TheSameFilesGiveTheSameBytes_AndNoPriceFileIsChanged()
    {
        PlaceDays();
        var raw = Directory.EnumerateFiles(Path.Combine(Folder, "raw"), "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal).Select(File.ReadAllBytes).ToList();

        await Run(false, "mf-history", "adjustments");
        var first = File.ReadAllBytes(TableFile);
        var firstReport = File.ReadAllBytes(ReportFile);
        await Run(false, "mf-history", "adjustments");

        Assert.Equal(first, File.ReadAllBytes(TableFile));
        Assert.Equal(firstReport, File.ReadAllBytes(ReportFile));
        Assert.Equal(raw, Directory.EnumerateFiles(Path.Combine(Folder, "raw"), "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal).Select(File.ReadAllBytes).ToList());
    }

    [Fact]
    public async Task Adjustments_KnownDay_Ecopro_2024_04_25_IsCheckedWhenThePeriodCoversIt()
    {
        // Shaped like the real case (docs/holding-period.md 5.3): 517,000 on 04-08, halted until 04-24, base 103,400 on 04-25.
        // The prices are the ones written in the design document, the volumes and share counts are made up.
        WriteDay(Day(4, 8), Traded("086520", 517_000, 520_000, 26_600_000));
        for (var day = Day(4, 9); day <= Day(4, 24); day = day.AddDays(1))
        {
            if (day.DayOfWeek is not DayOfWeek.Saturday and not DayOfWeek.Sunday)
            {
                WriteDay(day, Halted("086520", 517_000, 26_600_000));
            }
        }

        WriteDay(Day(4, 25), Traded("086520", 110_000, 103_400, 133_000_000, open: 105_000));

        var (code, output, _) = await Run(false, "mf-history", "adjustments");

        Assert.Equal(0, code);
        Assert.Contains("알려진 일 에코프로(086520) 2024-04-25: 맞음 r = 0.2, 종류 split-merge, 상장주식수 비 5", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Adjustments_MarksAFirstTradeAfterMoreThan30TradingDays_AndAChangeRateThatDoesNotAddUp()
    {
        // 100010 trades on day 1, is halted 31 trading days, then trades with a factor; 100020 has a wrong fltRt.
        var day = Day(4, 1);
        var index = 0;
        while (index < 33)
        {
            if (day.DayOfWeek is not DayOfWeek.Saturday and not DayOfWeek.Sunday)
            {
                var other = index == 5
                    ? new P(Bonus, 1_000, 0, 1_000, 10, 1_000, Rate: 5m)
                    : Traded(Bonus, 1_000, 1_000, 1_000);
                WriteDay(day,
                    index == 0 ? Traded(Split, 9_000, 9_000, 1_000) : index == 32 ? Traded(Split, 8_000, 8_000, 1_000, open: 8_100) : Halted(Split, 9_000, 1_000),
                    other);
                index++;
            }

            day = day.AddDays(1);
        }

        await Run(false, "mf-history", "adjustments");

        var row = Assert.Single(PriceAdjustmentFile.Read(TableFile), r => r.Symbol == Split);
        Assert.Equal(PriceAdjustmentKind.Rights, row.Kind);
        Assert.Equal([PriceAdjustmentFlags.LongGap, PriceAdjustmentFlags.Review], row.Flags);
        var report = File.ReadAllText(ReportFile);
        Assert.Contains("등락률 검산(`fltRt` ≈ `vs ÷ 기준가 × 100`, ±0.05%p) 어긋남: 1", report, StringComparison.Ordinal);
        Assert.Contains("- 100020 2024-04-08: fltRt 5 / vs ÷ 기준가 × 100 = 0", report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Adjustments_WithAPriceFolder_ChecksTheMinuteBarsAgainstTheTable()
    {
        PlaceDays();
        var bars = new MinuteBarStore(Data);
        void Bars(DateOnly day, string symbol, decimal open, decimal close) =>
            bars.Write(day, symbol, "test", [new MinuteBar(symbol, day, new TimeOnly(9, 0), open, Math.Max(open, close), Math.Min(open, close), close, 10)]);

        Bars(Day(4, 8), Split, 50_000, 50_000);
        Bars(Day(4, 11), Split, 10_100, 10_500);   // split day: 10,100 / (50,000 × 0.2) − 1 = +1%: fine thanks to the factor
        Bars(Day(4, 8), Bonus, 20_000, 20_000);
        Bars(Day(4, 9), Bonus, 10_100, 10_300);    // bonus: fine
        Bars(Day(4, 8), Relist, 30_000, 30_000);
        Bars(Day(4, 11), Relist, 18_000, 18_500);  // −40% but the factor covers it (and it is a relisting anyway)
        Bars(Day(4, 9), Jump, 10_000, 10_000);
        Bars(Day(4, 10), Jump, 14_000, 13_000);    // +40% with no factor: reported
        Bars(Day(4, 8), Quiet, 7_000, 7_000);
        Bars(Day(4, 12), Quiet, 7_100, 7_100);     // days missing in between: still one pair

        var (code, output, error) = await Run(true, "mf-history", "adjustments");

        Assert.True(code == 0, output + error);
        Assert.Contains("분봉 갭 검사: 이어진 5쌍, ±30% 밖 (재상장 뺌) 1", output, StringComparison.Ordinal);
        Assert.Contains("| 100060 | 2024-04-10 | 14,000 | 10,000 | 40% | 분봉 (앞 기록일 2024-04-09) |", File.ReadAllText(ReportFile), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Adjustments_WithoutFetchedPrices_SaysWhatToRunFirst()
    {
        var (code, output, _) = await Run(false, "mf-history", "adjustments");

        Assert.Equal(BacktestCommandLine.ExitFailed, code);
        Assert.Contains("mf-history fetch --datago", output, StringComparison.Ordinal);
        Assert.False(File.Exists(TableFile));
    }

    [Fact]
    public async Task Adjustments_FromAndTo_LimitTheDaysRead()
    {
        PlaceDays();

        var (code, output, _) = await Run(false, "mf-history", "adjustments", "--from", "2024-04-09", "--to", "2024-04-10");

        Assert.Equal(0, code);
        // 04-08 is not read, so no symbol has a traded day before its factor day inside the range.
        Assert.Contains("거래일 2일, 1이 아닌 날 0행", output, StringComparison.Ordinal);
        Assert.Empty(PriceAdjustmentFile.Read(TableFile));

        var (bad, _, error) = await Run(false, "mf-history", "adjustments", "--from", "2024-04-10", "--to", "2024-04-09");
        Assert.Equal(BacktestCommandLine.ExitUsage, bad);
        Assert.Contains("--from 이 --to 보다 늦습니다", error, StringComparison.Ordinal);
    }
}
