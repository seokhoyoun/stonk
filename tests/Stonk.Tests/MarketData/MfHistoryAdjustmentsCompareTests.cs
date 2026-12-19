using System.Globalization;
using System.Text;
using System.Text.Json;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Cli.MfHistory;
using Stonk.Core.MarketData;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.MarketData;

/// <summary>
/// Research PC side of holding period step H3 (docs/holding-period.md 5.4, H3):
/// <c>mf-history adjustments-compare</c> compares archived server morning base-price estimates
/// (<c>&lt;data&gt;/YYYY-MM-DD/base-prices.csv</c>) against <c>derived/adjustments/factors.csv</c>
/// and <c>raw/datago/stock-price/</c>, and writes <c>reports/adjustments-compare.md</c>.
/// </summary>
public sealed class MfHistoryAdjustmentsCompareTests : IDisposable
{
    private const string ExactSplit = "100010";
    private const string AmbiguousSplit = "100020";
    private const string WrongEstimate = "100030";
    private const string FailedQuery = "100040";
    private const string FalseChanged = "100050";
    private const string NormalMatch = "100060";

    private static readonly DateOnly Day = new(2024, 4, 25);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-mf-adj-cmp-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = FakeTimeProvider.FromKst(2024, 4, 26, 14, 0);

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

    [Fact]
    public async Task AdjustmentsCompare_ReportsExact_WithinCandidates_Mismatches_Skipped_AndFalseChanged()
    {
        // 1. Write factors.csv covering 4 adjusted symbols on 2024-04-25.
        var tableRows = new PriceAdjustment[]
        {
            new(ExactSplit, Day, Day.AddDays(-1), 517_000m, 103_400m, 0.2m, 5m, null, PriceAdjustmentKind.SplitMerge, []),
            new(AmbiguousSplit, Day, Day.AddDays(-1), 39_860m, 19_930m, 0.5m, 2m, null, PriceAdjustmentKind.SplitMerge, []),
            new(WrongEstimate, Day, Day.AddDays(-1), 100_000m, 50_000m, 0.5m, 2m, null, PriceAdjustmentKind.SplitMerge, []),
            new(FailedQuery, Day, Day.AddDays(-1), 20_000m, 10_000m, 0.5m, 1m, null, PriceAdjustmentKind.Rights, [])
        };
        Store().WriteAtomic(AdjustmentBuild.TablePath, PriceAdjustmentFile.ToBytes(tableRows));

        // 2. Write data.go.kr raw prices for 2024-04-25 (clpr - vs = official base price).
        WriteDataGo(Day,
            (ExactSplit, 104_000m, 600m),      // base = 103,400
            (AmbiguousSplit, 20_000m, 70m),    // base = 19,930
            (WrongEstimate, 51_000m, 1_000m),  // base = 50,000
            (FailedQuery, 10_200m, 200m),      // base = 10,000
            (FalseChanged, 71_000m, 1_000m),   // base = 70,000 (no corporate action)
            (NormalMatch, 80_500m, 500m));     // base = 80,000 (no corporate action)

        // 3. Write server's archived base-prices.csv in <data>/2024-04-25/base-prices.csv.
        var t = new DateTimeOffset(2024, 4, 25, 8, 35, 0, TimeSpan.FromHours(9));
        var (u1, l1) = KrxPriceLimits.ComputeLimits(103_400m);
        var (u2, l2) = KrxPriceLimits.ComputeLimits(19_930m); // ambiguous [19930, 19940] -> midpoint 19935
        var (u3, l3) = KrxPriceLimits.ComputeLimits(52_000m); // deliberately wrong vs 50,000
        var (u5, l5) = KrxPriceLimits.ComputeLimits(70_000m);
        var (u6, l6) = KrxPriceLimits.ComputeLimits(80_000m);

        var dayFolder = Path.Combine(Data, Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(dayFolder);
        BasePriceEstimateFile.Write(
            Path.Combine(dayFolder, BasePriceEstimateFile.DayFolderFileName),
            Day,
            BasePriceEstimateFile.SourceTossPriceLimits,
            [
                new BasePriceEstimate(ExactSplit, BasePriceEstimateStatus.Ok, u1, l1, 103_400m, 103_400m, 103_400m, 1, 517_000m, 0.2m, t, [BasePriceEstimateFlags.Changed]),
                new BasePriceEstimate(AmbiguousSplit, BasePriceEstimateStatus.Ok, u2, l2, 19_935m, 19_930m, 19_940m, 2, 39_860m, PriceAdjustmentFile.RoundFactor(19_935m / 39_860m), t, [BasePriceEstimateFlags.Changed, BasePriceEstimateFlags.Estimated]),
                new BasePriceEstimate(WrongEstimate, BasePriceEstimateStatus.Ok, u3, l3, 52_000m, 52_000m, 52_000m, 1, 100_000m, 0.52m, t, [BasePriceEstimateFlags.Changed]),
                new BasePriceEstimate(FailedQuery, BasePriceEstimateStatus.Failed, null, null, null, null, null, null, 20_000m, null, t, [BasePriceEstimateFlags.QueryFailed]),
                new BasePriceEstimate(FalseChanged, BasePriceEstimateStatus.Ok, u5, l5, 70_000m, 70_000m, 70_000m, 1, 69_000m, PriceAdjustmentFile.RoundFactor(70_000m / 69_000m), t, [BasePriceEstimateFlags.Changed]),
                new BasePriceEstimate(NormalMatch, BasePriceEstimateStatus.Ok, u6, l6, 80_000m, 80_000m, 80_000m, 1, 80_000m, 1m, t, [])
            ]);

        var (exit, output, error) = await Run("mf-history", "adjustments-compare");
        Assert.Equal(0, exit);
        Assert.Empty(error);
        Assert.Contains("정확 일치 1, 호가 경계 후보 안 1, 어긋남 1, 서버 미확인 1", output, StringComparison.Ordinal);
        Assert.Contains("오탐): 1", output, StringComparison.Ordinal);

        var reportPath = Store().PathOf(AdjustmentsCompare.ReportPath);
        Assert.True(File.Exists(reportPath));
        var report = File.ReadAllText(reportPath, Encoding.UTF8);
        Assert.Contains(WrongEstimate, report, StringComparison.Ordinal);
        Assert.Contains(FailedQuery, report, StringComparison.Ordinal);
        Assert.Contains(FalseChanged, report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AdjustmentsCompare_WithNoEstimateFiles_SaysSoAndSucceeds()
    {
        Directory.CreateDirectory(Data);
        var (exit, output, error) = await Run("mf-history", "adjustments-compare");
        Assert.Equal(0, exit);
        Assert.Empty(error);
        Assert.Contains("base-prices.csv", output, StringComparison.Ordinal);
        Assert.True(File.Exists(Store().PathOf(AdjustmentsCompare.ReportPath)));
    }

    private void WriteDataGo(DateOnly day, params (string Symbol, decimal Clpr, decimal Vs)[] rows)
    {
        static string N(decimal v) => v.ToString(CultureInfo.InvariantCulture);
        var items = rows.Select(r => new Dictionary<string, string>
        {
            ["basDt"] = day.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
            ["srtnCd"] = r.Symbol,
            ["isinCd"] = $"KR7{r.Symbol}003",
            ["itmsNm"] = "가상" + r.Symbol,
            ["mrktCtg"] = "KOSPI",
            ["clpr"] = N(r.Clpr),
            ["vs"] = N(r.Vs),
            ["fltRt"] = "0",
            ["mkp"] = N(r.Clpr),
            ["hipr"] = N(r.Clpr),
            ["lopr"] = N(r.Clpr),
            ["trqu"] = "1000",
            ["lstgStCnt"] = "1000000"
        }).ToList();

        Store().WriteGzipAtomic(DataGoApi.StockPrice.RawPath(day), JsonSerializer.SerializeToUtf8Bytes(new
        {
            response = new
            {
                header = new { resultCode = "00", resultMsg = "NORMAL SERVICE." },
                body = new { numOfRows = 10000, pageNo = 1, totalCount = items.Count, items = new { item = items } }
            }
        }));
    }
}
