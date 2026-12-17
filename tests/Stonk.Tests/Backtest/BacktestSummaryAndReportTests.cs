using System.Text.Json;
using Stonk.Backtest;
using Stonk.Backtest.Baselines;
using Stonk.Backtest.Data;
using Stonk.Backtest.Reporting;
using Stonk.Core.Models;
using static Stonk.Tests.Backtest.BacktestTestKit;

namespace Stonk.Tests.Backtest;

public sealed class BacktestSummaryAndReportTests : IDisposable
{
    private readonly string _directory;

    public BacktestSummaryAndReportTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"stonk-backtest-report-tests-{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static DayResult Day(int dayOfMonth, decimal start, decimal end) => new(
        new DateOnly(2026, 12, dayOfMonth), start, end, end - start, (end - start) / start, end / 1_000_000m - 1m,
        0, 0, 0m, 0m, 0m, 0m, end, 0, 1, 1, "fixed");

    private static ClosedTrade Trade(decimal net) => new(
        Wednesday, T("10:00"), A, 1, 10_000m, 10_000m + net, net, 0m, 0m, 0m, net);

    private static BacktestResult ResultOf(IReadOnlyList<DayResult> days, IReadOnlyList<ClosedTrade> trades, string source = "test") => new(
        "summary-test", Settings(), "fixed", [source], days, [], [], trades, [], [], 1_000_000m);

    [Fact]
    public void Summary_ComputesReturnsTargetShareDrawdownAndExtremes()
    {
        // Equity by day: 1,000,000 -> 1,020,000 -> 989,400 -> 1,009,188 -> 1,009,188 -> 1,019,279.88
        var days = new[]
        {
            Day(14, 1_000_000m, 1_020_000m),     // +2.00%
            Day(15, 1_020_000m, 989_400m),       // -3.00%
            Day(16, 989_400m, 1_009_188m),       // +2.00%
            Day(17, 1_009_188m, 1_009_188m),     //  0.00%
            Day(18, 1_009_188m, 1_019_279.88m)   // +1.00% exactly: counts as meeting the 1% target
        };

        var summary = BacktestSummary.From(ResultOf(days, []));

        Assert.Equal(5, summary.TradingDays);
        Assert.Equal(1_019_279.88m, summary.FinalEquity);
        Assert.Equal(19_279.88m, summary.NetPnL);
        Assert.Equal(0.01927988m, summary.TotalReturnRate);
        Assert.Equal((0.02m - 0.03m + 0.02m + 0m + 0.01m) / 5m, summary.AverageDailyReturnRate); // 0.4%
        Assert.Equal(0.01m, summary.MedianDailyReturnRate);
        Assert.Equal(3, summary.DaysAtOrAboveTarget);
        Assert.Equal(0.6m, summary.ShareOfDaysAtOrAboveTarget);
        Assert.Equal(0.004m - 0.01m, summary.AverageDailyReturnMinusTarget);
        Assert.Equal(3, summary.PositiveDays);
        Assert.Equal(1, summary.NegativeDays);
        Assert.Equal(1, summary.FlatDays);
        Assert.Equal(new DateOnly(2026, 12, 15), summary.WorstDay!.Date);
        Assert.Equal(-0.03m, summary.WorstDay.ReturnRate);
        Assert.Equal(-30_600m, summary.WorstDay.NetPnL);
        Assert.Equal(new DateOnly(2026, 12, 14), summary.BestDay!.Date);

        // Peak 1,020,000 (12-14), trough 989,400 (12-15): 30,600 = 3% of the peak.
        Assert.Equal(0.03m, summary.MaxDrawdownRate);
        Assert.Equal(30_600m, summary.MaxDrawdownAmount);
        Assert.Equal(new DateOnly(2026, 12, 14), summary.MaxDrawdownPeakDate);
        Assert.Equal(new DateOnly(2026, 12, 15), summary.MaxDrawdownTroughDate);
    }

    [Fact]
    public void Summary_DrawdownFromTheStartingCash_HasNoPeakDate()
    {
        var summary = BacktestSummary.From(ResultOf([Day(14, 1_000_000m, 950_000m), Day(15, 950_000m, 960_000m)], []));

        Assert.Equal(0.05m, summary.MaxDrawdownRate);
        Assert.Null(summary.MaxDrawdownPeakDate);
        Assert.Equal(new DateOnly(2026, 12, 14), summary.MaxDrawdownTroughDate);
    }

    [Fact]
    public void Summary_ComputesWinRateAndAverageWinAndLoss()
    {
        var trades = new[] { Trade(3_000m), Trade(1_000m), Trade(-500m), Trade(-1_500m), Trade(0m) };

        var summary = BacktestSummary.From(ResultOf([], trades));

        Assert.Equal(5, summary.ClosedTradeCount);
        Assert.Equal(2, summary.WinningTradeCount);
        Assert.Equal(2, summary.LosingTradeCount);
        Assert.Equal(0.4m, summary.WinRate);
        Assert.Equal(2_000m, summary.AverageWin);
        Assert.Equal(-1_000m, summary.AverageLoss);
    }

    [Fact]
    public void Summary_OfAnEmptyRun_IsAllZeros()
    {
        var summary = BacktestSummary.From(ResultOf([], []));

        Assert.Equal(0, summary.TradingDays);
        Assert.Equal(1_000_000m, summary.FinalEquity);
        Assert.Equal(0m, summary.TotalReturnRate);
        Assert.Equal(0m, summary.WinRate);
        Assert.Null(summary.WorstDay);
        Assert.Equal(0m, summary.MaxDrawdownRate);
    }

    [Fact]
    public async Task Summary_SplitsCostsByKind_AndFlagsFillsThatAreLargeForTheirBar()
    {
        var data = new InMemoryMinuteBarSource().Add(A, Wednesday,
        [
            Bar(A, Wednesday, "09:00", 9_950, 10_000, 9_950, 10_000, volume: 1_000),
            Bar(A, Wednesday, "09:01", 10_000, 10_100, 10_000, 10_050, volume: 400),  // the buy of 50 is 12.5% of this bar
            Bar(A, Wednesday, "09:02", 10_050, 10_200, 10_050, 10_200, volume: 500),
            Bar(A, Wednesday, "09:03", 10_200, 10_300, 10_150, 10_300, volume: 5_000) // the sell of 50 is 1% of this bar
        ]);

        var result = await RunAsync(data, new FrameworkCheckOpenToCloseStrategy(500_000m, T("09:02")), Settings());
        var summary = BacktestSummary.From(result);

        // Same trades as the hand-calculated test: commission 506, tax 1,019, spread 1,000.
        Assert.Equal(506m, summary.Commission);
        Assert.Equal(1_019m, summary.Tax);
        Assert.Equal(1_000m, summary.SpreadSlippageCost);
        Assert.Equal(2_525m, summary.TotalCost);
        Assert.Equal(506m / 2_525m, summary.CommissionShareOfCost);
        Assert.Equal(1_019m / 2_525m, summary.TaxShareOfCost);
        Assert.Equal(1_000m / 2_525m, summary.SpreadSlippageShareOfCost);
        Assert.Equal(2_525m / 1_010_000m, summary.CostRateOfTradedAmount);
        Assert.Equal(1, summary.FillsAboveTenthOfBarVolume);
        Assert.Equal(0.125m, summary.MaxFillShareOfBarVolume);
    }

    [Fact]
    public async Task WriteAll_WritesEveryReportFile_WithTheSameNumbersInTextJsonAndCsv()
    {
        var data = new InMemoryMinuteBarSource().Add(A, Wednesday,
        [
            Bar(A, Wednesday, "09:00", 9_950, 10_000, 9_950, 10_000),
            Bar(A, Wednesday, "09:01", 10_000, 10_100, 10_000, 10_050),
            Bar(A, Wednesday, "09:02", 10_050, 10_200, 10_050, 10_200),
            Bar(A, Wednesday, "09:03", 10_200, 10_300, 10_150, 10_300)
        ]);
        var result = await RunAsync(data, new FrameworkCheckOpenToCloseStrategy(500_000m, T("09:02")), Settings());

        var text = ReportWriter.WriteAll(_directory, result, isFrameworkCheck: true);

        foreach (var file in new[]
                 {
                     ReportWriter.SummaryTextFile, ReportWriter.SummaryJsonFile, ReportWriter.DailyFile,
                     ReportWriter.SignalsFile, ReportWriter.FillsFile, ReportWriter.TradesFile, ReportWriter.RejectedOrdersFile
                 })
        {
            Assert.True(File.Exists(Path.Combine(_directory, file)), file);
        }

        // People: the net result, the target comparison, the costs, the assumptions.
        Assert.Equal(text, File.ReadAllText(Path.Combine(_directory, ReportWriter.SummaryTextFile)));
        Assert.Contains("순손익: +7,475원 (누적 0.75%)", text, StringComparison.Ordinal);
        Assert.Contains("잣대 이상인 날: 0일 / 1일 (0.00%)", text, StringComparison.Ordinal);
        Assert.Contains("하루 평균 수익률 - 잣대: -0.25%p", text, StringComparison.Ordinal);
        Assert.Contains("수수료 506원", text, StringComparison.Ordinal);
        Assert.Contains("거래세 1,019원", text, StringComparison.Ordinal);
        Assert.Contains("다음 봉 시가", text, StringComparison.Ordinal);
        Assert.Contains(ReportWriter.FrameworkCheckWarning, text, StringComparison.Ordinal);
        Assert.DoesNotContain(ReportWriter.SyntheticWarning, text, StringComparison.Ordinal);

        // Programs: summary.json.
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(_directory, ReportWriter.SummaryJsonFile)));
        var root = json.RootElement;
        Assert.False(root.GetProperty("syntheticData").GetBoolean());
        Assert.True(root.GetProperty("isFrameworkCheck").GetBoolean());
        Assert.Equal("framework-check-open-to-close", root.GetProperty("strategy").GetString());
        Assert.Equal(7_475m, root.GetProperty("summary").GetProperty("netPnL").GetDecimal());
        Assert.Equal(0.007475m, root.GetProperty("summary").GetProperty("totalReturnRate").GetDecimal());
        Assert.Equal(1, root.GetProperty("assumptions").GetProperty("adverseTicks").GetInt32());
        Assert.Equal("ceiling", root.GetProperty("assumptions").GetProperty("costRounding").GetString());
        Assert.Equal("sameDay", root.GetProperty("assumptions").GetProperty("saleProceedsUse").GetString());
        Assert.Equal("2026-12-16", root.GetProperty("firstDate").GetString());

        // CSV: one header and one row per record.
        var daily = File.ReadAllLines(Path.Combine(_directory, ReportWriter.DailyFile));
        Assert.Equal(2, daily.Length);
        Assert.StartsWith("date,start_equity,end_equity,net_pnl,return_rate,", daily[0], StringComparison.Ordinal);
        Assert.StartsWith("2026-12-16,1000000,1007475,7475,0.007475,0.007475,false,2,1,1010000,506,1019,1000,", daily[1], StringComparison.Ordinal);

        var fills = File.ReadAllLines(Path.Combine(_directory, ReportWriter.FillsFile));
        Assert.Equal(3, fills.Length);
        Assert.StartsWith("2026-12-16,09:01,09:01,005930,Buy,Market,Signal,50,50,10000,10010,500500,251,0,500,499249,", fills[1], StringComparison.Ordinal);
        Assert.StartsWith("2026-12-16,09:03,09:03,005930,Sell,Market,Signal,50,50,10200,10190,509500,255,1019,500,1007475,", fills[2], StringComparison.Ordinal);

        var trades = File.ReadAllLines(Path.Combine(_directory, ReportWriter.TradesFile));
        Assert.Equal("2026-12-16,09:03,005930,50,10010,10190,9000,251,255,1019,7475", trades[1]);

        Assert.Equal(3, File.ReadAllLines(Path.Combine(_directory, ReportWriter.SignalsFile)).Length);
        Assert.Single(File.ReadAllLines(Path.Combine(_directory, ReportWriter.RejectedOrdersFile)));
    }

    [Fact]
    public void Report_OnSyntheticData_SaysTheReturnMeansNothing_AtTheTopAndTheBottom()
    {
        var result = ResultOf([Day(16, 1_000_000m, 1_050_000m)], [], source: "synthetic");
        var summary = BacktestSummary.From(result);

        var text = ReportWriter.FormatSummary(result, summary, isFrameworkCheck: false);
        var json = ReportWriter.FormatJson(result, summary, isFrameworkCheck: false);

        Assert.True(result.UsesSyntheticData);
        Assert.StartsWith(ReportWriter.SyntheticWarning, text, StringComparison.Ordinal);
        Assert.EndsWith(ReportWriter.SyntheticWarning + Environment.NewLine, text, StringComparison.Ordinal);
        Assert.Contains("\"syntheticData\": true", json, StringComparison.Ordinal);
        Assert.Contains("아무 뜻이 없습니다", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Csv_QuotesFieldsThatHoldCommasOrQuotes()
    {
        var rejected = new RejectedOrder(
            Wednesday, T("09:01"), A, OrderSide.Buy, OrderType.Market, 1, 0m, RejectionStage.RiskGuard,
            "Daily loss limit breached (Realized: -1,000, said \"no\")");
        var result = new BacktestResult("csv-test", Settings(), "fixed", ["test"], [], [], [], [], [rejected], [], 1_000_000m);

        var lines = ReportWriter.FormatRejectedOrders(result).Split('\n');

        Assert.Equal(
            "2026-12-16,09:01,005930,Buy,Market,1,0,RiskGuard,\"Daily loss limit breached (Realized: -1,000, said \"\"no\"\")\"",
            lines[1]);
    }
}
