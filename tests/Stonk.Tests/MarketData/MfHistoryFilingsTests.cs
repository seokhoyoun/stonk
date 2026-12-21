using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Stonk.Backtest.Cli;
using Stonk.Backtest.Cli.MfHistory;
using Stonk.Screener.Formula;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.MarketData;

/// <summary>
/// Step 5 of docs/magic-formula-history.md, 9: the filing-date rule (a day later than the day after), the
/// correction rule P3, the account table and <c>stonk-research mf-history filings</c> over made-up statements.
/// All companies, numbers and receipt numbers are made up.
/// </summary>
public sealed class MfHistoryFilingsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-mf-filings-{Guid.NewGuid():N}");
    private FakeTimeProvider _time = FakeTimeProvider.FromKst(2026, 3, 20, 14, 0);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static DateOnly D(int y, int m, int d) => new(y, m, d);

    private static DartCompanies.Filing F(string rcept, string name, DateOnly filed) => new(rcept, name, filed);

    // ---- the filing-date rule ----

    [Fact]
    public void AReportFiledOnWednesday_IsInThursdaysFeed_NotWednesdays()
    {
        var wednesday = D(2025, 11, 12);
        Assert.Equal(DayOfWeek.Wednesday, wednesday.DayOfWeek);
        Assert.False(PointInTime.InFeedOf(wednesday, wednesday));
        Assert.True(PointInTime.InFeedOf(wednesday, wednesday.AddDays(1)));
        Assert.Equal(wednesday.AddDays(1), PointInTime.FirstFeedDay(wednesday));
        Assert.Equal(1, PointInTime.DefaultFilingLagDays);
    }

    [Fact]
    public void FridayAndSaturdayFilings_FirstReachMondaysFeed()
    {
        var friday = D(2025, 11, 14);
        var saturday = D(2025, 11, 15);
        var monday = D(2025, 11, 17);
        Assert.Equal(DayOfWeek.Friday, friday.DayOfWeek);
        Assert.False(PointInTime.InFeedOf(friday, friday));
        Assert.True(PointInTime.InFeedOf(friday, monday));
        Assert.False(PointInTime.InFeedOf(saturday, saturday));
        Assert.True(PointInTime.InFeedOf(saturday, monday)); // Saturday ≤ Monday − 1 (Sunday)
    }

    [Fact]
    public void LagZero_TakesTheSameDay_ForComparingOnly_AndALagBelowZeroIsRefused()
    {
        var day = D(2025, 11, 12);
        Assert.True(PointInTime.InFeedOf(day, day, filingLagDays: 0));
        Assert.False(PointInTime.InFeedOf(day, day.AddDays(1), filingLagDays: 2));
        Assert.True(PointInTime.InFeedOf(day, day.AddDays(2), filingLagDays: 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => PointInTime.InFeedOf(day, day, filingLagDays: -1));
    }

    // ---- P3 ----

    private static readonly DartCompanies.Filing Original = F("20251114000001", "분기보고서 (2025.09)", D(2025, 11, 14));
    private static readonly DartCompanies.Filing Correction = F("20251201000002", "[기재정정]분기보고서 (2025.09)", D(2025, 12, 1));

    [Fact]
    public void P3_ValuesFromTheCorrection_CountFromTheCorrectionsDate()
    {
        Assert.Equal((D(2025, 12, 1), true), PointInTime.ValuesFiled([Original, Correction], Correction.RceptNo));
    }

    [Fact]
    public void P3_ValuesFromTheOriginal_CountFromItsDate_EvenWithALaterCorrection()
    {
        Assert.Equal((D(2025, 11, 14), false), PointInTime.ValuesFiled([Original, Correction], Original.RceptNo));
    }

    [Fact]
    public void P3_ValuesFromNoReportOfThePeriod_AreNotTaken()
    {
        Assert.Null(PointInTime.ValuesFiled([Original, Correction], "19990101000000"));
        Assert.Null(PointInTime.ValuesFiled([Original], null));
    }

    private sealed record Q(DateOnly End, DateOnly? KnownFrom);

    [Fact]
    public void P3_UntilTheCorrectionPassesTheRule_TheQuarterBeforeIsTheLatest()
    {
        var q2 = new Q(D(2025, 6, 30), D(2025, 8, 14));
        var q3 = new Q(D(2025, 9, 30), PointInTime.ValuesFiled([Original, Correction], Correction.RceptNo)!.Value.Filed);
        Q[] quarters = [q3, q2];

        Assert.Equal(q2, PointInTime.LatestOn(quarters, q => q.KnownFrom, q => q.End, D(2025, 11, 17))); // the original is out, its values are not
        Assert.Equal(q2, PointInTime.LatestOn(quarters, q => q.KnownFrom, q => q.End, D(2025, 12, 1)));  // the correction's own day
        Assert.Equal(q3, PointInTime.LatestOn(quarters, q => q.KnownFrom, q => q.End, D(2025, 12, 2)));
        Assert.Equal([q2, q3], PointInTime.KnownOn(quarters, q => q.KnownFrom, q => q.End, D(2025, 12, 2)));
        Assert.Null(PointInTime.LatestOn(quarters, q => q.KnownFrom, q => q.End, D(2025, 8, 14)));
        Assert.Null(PointInTime.LatestOn([new Q(D(2025, 9, 30), null)], q => q.KnownFrom, q => q.End, D(2026, 1, 1)));
    }

    [Fact]
    public void P3_WhenTheValuesAreTheOriginals_TheQuarterCountsFromTheOriginal()
    {
        var q2 = new Q(D(2025, 6, 30), D(2025, 8, 14));
        var q3 = new Q(D(2025, 9, 30), PointInTime.ValuesFiled([Original, Correction], Original.RceptNo)!.Value.Filed);
        Assert.Equal(q3, PointInTime.LatestOn([q2, q3], q => q.KnownFrom, q => q.End, D(2025, 11, 17)));
    }

    // ---- the fourth quarter ----

    private static DartFilings.FilingPeriod Period(string reprt, DateOnly end, DateOnly filed, string fs = "CFS", decimal? income = null, decimal? cumulative = null) =>
        new(end, reprt, DartFinancialStatements.ReprtName(reprt), "2025-12", [], DartFilings.Status.Ok,
            FsDiv: fs,
            ValuesFiled: filed,
            Income: income is null ? new SortedDictionary<string, decimal>() : new SortedDictionary<string, decimal> { ["OperatingIncome"] = income.Value },
            Cumulative: cumulative is null ? new SortedDictionary<string, decimal>() : new SortedDictionary<string, decimal> { ["OperatingIncome"] = cumulative.Value });

    [Fact]
    public void TheFourthQuarter_IsTheYearLessTheThirdQuartersNineMonths_KnownFromTheLaterReport()
    {
        var third = Period("11014", D(2025, 9, 30), D(2025, 11, 14), income: 300, cumulative: 700);
        var annual = Period("11011", D(2025, 12, 31), D(2026, 3, 16), income: 1_000);
        var q4 = DartFilings.FourthQuarter(annual, third);
        Assert.Null(q4.QuarterProblem);
        Assert.Equal(300m, q4.Quarter!["OperatingIncome"]);
        Assert.Equal(D(2026, 3, 16), q4.QuarterKnownFrom);

        // A third quarter corrected after the annual report: the fourth quarter waits for the correction too.
        var late = DartFilings.FourthQuarter(annual, third with { ValuesFiled = D(2026, 4, 2) });
        Assert.Equal(D(2026, 4, 2), late.QuarterKnownFrom);
    }

    [Fact]
    public void TheFourthQuarter_IsNotMade_AcrossConsolidatedAndSeparate_OrWithoutTheNineMonths()
    {
        var annual = Period("11011", D(2025, 12, 31), D(2026, 3, 16), income: 1_000);
        Assert.Contains("연결·별도", DartFilings.FourthQuarter(annual, Period("11014", D(2025, 9, 30), D(2025, 11, 14), fs: "OFS", income: 300, cumulative: 700)).QuarterProblem);
        Assert.Contains("누적", DartFilings.FourthQuarter(annual, Period("11014", D(2025, 9, 30), D(2025, 11, 14), income: 300)).QuarterProblem);
        Assert.Contains("3분기보고서가 없음", DartFilings.FourthQuarter(annual, null).QuarterProblem);
        Assert.Null(DartFilings.FourthQuarter(annual, null).Quarter);
    }

    // ---- the account table ----

    [Fact]
    public void TheBuiltInTable_HasEveryWiseReportAccount_AndNothingElse()
    {
        var table = AccountTable.BuiltIn();
        var wise = typeof(WiseReportAccounts).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral)
            .ToDictionary(f => f.Name, f => (string)f.GetRawConstantValue()!);
        Assert.Equal(wise.Keys.Order(), table.Accounts.Select(a => a.Key).Order());
        Assert.All(table.Accounts, a => Assert.Equal(wise[a.Key], a.Wise));
        Assert.Equal(["CurrentAssets", "CurrentLiabilities", "OperatingIncome"], table.Accounts.Where(a => a.Required).Select(a => a.Key).Order());
        Assert.StartsWith("dart-accounts-", table.Version);
    }

    [Theory]
    [InlineData("Ⅰ. 유동자산", "유동자산")]
    [InlineData("1. 현금및현금성자산 (주5)", "현금및현금성자산")]
    [InlineData("(가) 단기금융상품", "단기금융상품")]
    [InlineData("당기손익-공정가치 측정 금융자산", "당기손익공정가치측정금융자산")]
    [InlineData("영업이익(손실)", "영업이익(손실)")]
    [InlineData("Ⅰ．유동자산", "유동자산")]
    [InlineData("유동부채(주석 3.4)", "유동부채")]
    [InlineData("유동자산(주석5및6)", "유동자산")]
    [InlineData("단기차입금(*1)", "단기차입금")]
    public void Names_AreComparedWithoutSpacesNumberingAndNoteMarks(string name, string normalized) =>
        Assert.Equal(normalized, AccountTable.Normalize(name));

    private static DartLine L(string sj, string id, string name, decimal? amount, decimal? cumulative = null) =>
        new(sj, id, name, amount, cumulative, "r", "KRW");

    private const string Custom = DartLine.NoStandardId;

    [Fact]
    public void Lines_AreTakenByIdThenName_InsideTheirPartOfTheBalanceSheet()
    {
        var table = AccountTable.BuiltIn();
        var reading = table.Read(
        [
            L("BS", "ifrs-full_CurrentAssets", "유동자산", 1_000),
            L("BS", "ifrs-full_CashAndCashEquivalents", "현금및현금성자산", 100),
            L("BS", Custom, "단기금융상품", 50),
            L("BS", Custom, "선급금", 7), // not in the table: reported
            L("BS", "ifrs-full_NoncurrentAssets", "비유동자산", 2_000),
            L("BS", "ifrs-full_PropertyPlantAndEquipment", "유형자산", 1_500),
            L("BS", "ifrs-full_Assets", "자산총계", 3_000),
            L("BS", "ifrs-full_CurrentLiabilities", "유동부채", 600),
            L("BS", Custom, "상각후원가측정금융부채", 30),
            L("BS", "ifrs-full_NoncurrentLiabilities", "비유동부채", 400),
            L("BS", Custom, "상각후원가측정금융부채", 40),
            L("BS", "dart_BondsIssued", "사채", 200),
            L("BS", "ifrs-full_Liabilities", "부채총계", 1_000),
            L("BS", "ifrs-full_NoncontrollingInterests", "비지배지분", 12),
            L("IS", "ifrs-full_Revenue", "매출액", 5_000, 15_000),
            L("IS", "dart_OperatingIncomeLoss", "영업이익", 250, 800)
        ]);

        Assert.Equal(1_000m, reading.Amounts["CurrentAssets"]);
        Assert.Equal(100m, reading.Amounts["CashAndEquivalents"]);
        Assert.Equal(50m, reading.Amounts["ShortTermFinancialAssets"]);
        Assert.Equal(1_500m, reading.Amounts["PropertyPlantAndEquipment"]);
        Assert.Equal(30m, reading.Amounts["AmortizedLiabilitiesCurrent"]);
        Assert.Equal(40m, reading.Amounts["AmortizedLiabilitiesNonCurrent"]);
        Assert.Equal(200m, reading.Amounts["Bonds"]);
        Assert.Equal(12m, reading.Amounts["NonControllingInterest"]);
        Assert.Equal(250m, reading.Amounts["OperatingIncome"]);
        Assert.Equal(800m, reading.Cumulative["OperatingIncome"]);
        Assert.True(reading.BalanceSheetSplit);
        Assert.Equal("IS", reading.IncomeStatement);
        Assert.Equal([("CA", Custom, "선급금")], reading.Unmatched);
    }

    [Fact]
    public void HoldingAdjustmentLines_AreTakenOnlyUnderRevenueAndCostOfSales()
    {
        var reading = AccountTable.BuiltIn().Read(
        [
            L("CIS", "ifrs-full_Revenue", "영업수익", 900),
            L("CIS", Custom, "지분법이익", 300),
            L("CIS", Custom, "금융수익", 40),
            L("CIS", "ifrs-full_CostOfSales", "매출원가", 500),
            L("CIS", Custom, "지분법손실", 20),
            L("CIS", "ifrs-full_GrossProfit", "매출총이익", 400),
            L("CIS", "dart_OperatingIncomeLoss", "영업이익", 100),
            L("CIS", "ifrs-full_ShareOfProfitLossOfAssociatesAndJointVenturesAccountedForUsingEquityMethod", "지분법이익", 999),
            L("CIS", Custom, "금융수익", 888)
        ]);

        Assert.Equal("CIS", reading.IncomeStatement); // no IS: the single statement of comprehensive income
        Assert.Equal(300m, reading.Amounts["EquityMethodIncomeInRevenue"]);
        Assert.Equal(40m, reading.Amounts["FinancialIncomeInRevenue"]);
        Assert.Equal(20m, reading.Amounts["EquityMethodLossInCost"]);
        Assert.Equal(100m, reading.Amounts["OperatingIncome"]);
        Assert.False(reading.BalanceSheetSplit);
    }

    [Fact]
    public void IncomeLinesOutOfStatementOrder_YieldNoHoldingAdjustment()
    {
        // stonk#56 (케이씨): OpenDART's ord grouped the standard ids, operating income first and 수익 just before the
        // equity-method line below operating income. Read by place, that line stood under revenue.
        var reading = AccountTable.BuiltIn().Read(
        [
            L("CIS", "dart_OperatingIncomeLoss", "영업이익(손실)", 100),
            L("CIS", "dart_OtherGains", "기타이익", 5),
            L("CIS", "dart_TotalSellingGeneralAdministrativeExpenses", "판매비와관리비", 60),
            L("CIS", "ifrs-full_CostOfSales", "매출원가", 640),
            L("CIS", "ifrs-full_FinanceIncome", "금융수익", 7),
            L("CIS", "ifrs-full_GrossProfit", "매출총이익", 160),
            L("CIS", "ifrs-full_Revenue", "수익", 800),
            L("CIS", "ifrs-full_ShareOfProfitLossOfAssociatesAndJointVenturesAccountedForUsingEquityMethod", "지분법 적용대상인 관계기업과 공동기업의 당기순손익에 대한 지분", 50)
        ]);

        Assert.True(reading.IncomeOutOfOrder);
        Assert.Equal(100m, reading.Amounts["OperatingIncome"]);
        Assert.False(reading.Amounts.ContainsKey("EquityMethodIncomeInRevenue"));
        Assert.False(reading.Amounts.ContainsKey("FinancialIncomeInRevenue"));
        Assert.False(reading.Amounts.ContainsKey("EquityMethodLossInCost"));

        // The same lines in the statement's order: the equity-method line is below operating income, not taken.
        var ordered = AccountTable.BuiltIn().Read(
        [
            L("CIS", "ifrs-full_Revenue", "수익", 800),
            L("CIS", "ifrs-full_CostOfSales", "매출원가", 640),
            L("CIS", "ifrs-full_GrossProfit", "매출총이익", 160),
            L("CIS", "dart_TotalSellingGeneralAdministrativeExpenses", "판매비와관리비", 60),
            L("CIS", "dart_OperatingIncomeLoss", "영업이익(손실)", 100),
            L("CIS", "dart_OtherGains", "기타이익", 5),
            L("CIS", "ifrs-full_FinanceIncome", "금융수익", 7),
            L("CIS", "ifrs-full_ShareOfProfitLossOfAssociatesAndJointVenturesAccountedForUsingEquityMethod", "지분법 적용대상인 관계기업과 공동기업의 당기순손익에 대한 지분", 50)
        ]);
        Assert.False(ordered.IncomeOutOfOrder);
        Assert.Equal(100m, ordered.Amounts["OperatingIncome"]);
        Assert.False(ordered.Amounts.ContainsKey("EquityMethodIncomeInRevenue"));
    }

    [Fact]
    public void HoldingCompanyInStatementOrder_StillHasItsAdjustment()
    {
        var reading = AccountTable.BuiltIn().Read(
        [
            L("IS", "ifrs-full_Revenue", "영업수익", 900),
            L("IS", Custom, "지분법이익", 300),
            L("IS", "dart_OperatingExpenses", "영업비용", 500),
            L("IS", "dart_OperatingIncomeLoss", "영업이익", 400),
            L("IS", Custom, "금융수익", 11)
        ]);

        Assert.False(reading.IncomeOutOfOrder);
        Assert.Equal(300m, reading.Amounts["EquityMethodIncomeInRevenue"]);
    }

    [Fact]
    public void LeasesDerivativesAndOtherFinancialLines_GoWhereWiseReportPutsThem()
    {
        // WiseReport's tree (cF3002, P_ACCODE): 유동금융부채 holds 파생상품부채, (금융)리스부채, 기타유동금융부채;
        // 비유동금융부채 the same; 단기금융자산 holds 단기대여금 and 기타단기금융자산; 기타비유동자산 holds 사용권자산
        // and 퇴직연금 등; 유동성장기부채 the current convertible bonds; 사채 the convertible bonds.
        var reading = AccountTable.BuiltIn().Read(
        [
            L("BS", "ifrs-full_CurrentAssets", "유동자산", 1_000),
            L("BS", "ifrs-full_OtherCurrentFinancialAssets", "기타유동금융자산", 11),
            L("BS", Custom, "단기대여금", 12),
            L("BS", "ifrs-full_NoncurrentAssets", "비유동자산", 2_000),
            L("BS", "ifrs-full_RightofuseAssets", "사용권자산", 21),
            L("BS", Custom, "순확정급여자산", 22),
            L("BS", "ifrs-full_Assets", "자산총계", 3_000),
            L("BS", "ifrs-full_CurrentLiabilities", "유동부채", 600),
            L("BS", "ifrs-full_CurrentLeaseLiabilities", "유동리스부채", 31),
            L("BS", "dart_CurrentDerivativeLiabilities", "파생상품부채", 32),
            L("BS", Custom, "기타금융부채", 33),
            L("BS", "dart_CurrentPortionOfConvertibleBonds", "유동성전환사채", 34),
            L("BS", "ifrs-full_NoncurrentLiabilities", "비유동부채", 400),
            L("BS", Custom, "리스부채", 41),
            L("BS", "ifrs-full_OtherNoncurrentFinancialLiabilities", "기타비유동금융부채", 42),
            L("BS", "dart_ConvertibleBonds", "전환사채", 43),
            L("BS", Custom, "장기미지급금", 44),
            L("BS", "ifrs-full_Liabilities", "부채총계", 1_000)
        ]);

        Assert.Equal(23m, reading.Amounts["ShortTermFinancialAssets"]);
        Assert.Equal(43m, reading.Amounts["OtherNonCurrentAssets"]);
        Assert.Equal(96m, reading.Amounts["CurrentFinancialLiabilities"]);
        Assert.Equal(34m, reading.Amounts["CurrentPortionOfLongTermDebt"]);
        Assert.Equal(83m, reading.Amounts["NonCurrentFinancialLiabilities"]);
        Assert.Equal(43m, reading.Amounts["Bonds"]);
        Assert.Equal(44m, reading.Amounts["LongTermPayables"]);
        Assert.Empty(reading.Unmatched);
    }

    [Fact]
    public void EquityMethodIncomeInRevenue_IsTakenByItsStandardIdOrAnAssociateName_StillOnlyUnderRevenue()
    {
        var reading = AccountTable.BuiltIn().Read(
        [
            L("IS", "ifrs-full_Revenue", "영업수익", 900),
            L("IS", "ifrs-full_ShareOfProfitLossOfAssociatesAndJointVenturesAccountedForUsingEquityMethod", "관계기업투자손익", 300),
            L("IS", Custom, "금융업수익", 40),
            L("IS", "dart_OperatingExpenses", "영업비용", 500),
            L("IS", Custom, "관계기업투자손실", 20),
            L("IS", "dart_OperatingIncomeLoss", "영업이익", 400),
            L("IS", Custom, "관계기업및공동기업투자이익", 999),
            L("IS", "ifrs-full_FinanceIncome", "금융수익", 888)
        ]);

        Assert.Equal(300m, reading.Amounts["EquityMethodIncomeInRevenue"]);
        Assert.Equal(40m, reading.Amounts["FinancialIncomeInRevenue"]);
        Assert.Equal(20m, reading.Amounts["EquityMethodLossInCost"]);
        Assert.Equal(400m, reading.Amounts["OperatingIncome"]);
    }

    [Fact]
    public void EquityMethodResultInsideOperatingExpenses_IsTakenOffLikeRevenue_TheNetSubtotalNotTwice()
    {
        // A holding company that books the equity-method result under 영업비용, as 지분법손익 with its two lines
        // (the loss shown negative): WiseReport takes the income as 매출액 > 지분법이익 and the loss as 지분법손실.
        var reading = AccountTable.BuiltIn().Read(
        [
            L("IS", "ifrs-full_Revenue", "영업수익", 300),
            L("IS", Custom, "매출액", 300),
            L("IS", "dart_OperatingExpenses", "영업비용", 320),
            L("IS", Custom, "종업원급여", 60),
            L("IS", Custom, "지분법손익", 7_950),
            L("IS", Custom, "지분법이익", 8_000),
            L("IS", Custom, "지분법손실", -50),
            L("IS", "dart_OperatingIncomeLoss", "영업이익(손실)", 7_930),
            L("IS", Custom, "관계기업 및 공동기업투자 관련 이익(손실)", 6_500)
        ]);

        Assert.Equal(8_000m, reading.Amounts["EquityMethodIncomeInRevenue"]);
        Assert.Equal(50m, reading.Amounts["EquityMethodLossInCost"]);
        Assert.Equal(7_930m, reading.Amounts["OperatingIncome"]);

        // Without the two lines, the net line under 영업비용 is the income itself.
        var net = AccountTable.BuiltIn().Read(
        [
            L("IS", "dart_OperatingExpenses", "영업비용", 320),
            L("IS", Custom, "지분법이익(손실)", 7_950),
            L("IS", "dart_OperatingIncomeLoss", "영업이익", 7_630)
        ]);
        Assert.Equal(7_950m, net.Amounts["EquityMethodIncomeInRevenue"]);
        Assert.False(net.Amounts.ContainsKey("EquityMethodLossInCost"));
    }

    [Fact]
    public void DartStandardLabels_ForPpeWithRightOfUseAndBorrowings_AreTaken()
    {
        var reading = AccountTable.BuiltIn().Read(
        [
            L("BS", "ifrs-full_CurrentAssets", "유동 자산", 1_000),
            L("BS", Custom, "금융기관예치금", 11),
            L("BS", "ifrs-full_NoncurrentAssets", "비유동 자산", 2_000),
            L("BS", "ifrs-full_PropertyPlantAndEquipmentIncludingRightofuseAssets", "사용권자산을 포함하는 유형자산", 21),
            L("BS", Custom, "기타비유동수취채권 (주3,4)", 22),
            L("BS", "ifrs-full_Assets", "자산총계", 3_000),
            L("BS", "ifrs-full_CurrentLiabilities", "유동 부채", 600),
            L("BS", Custom, "유동성 금융기관 차입금(사채 제외)", 31),
            L("BS", Custom, "비유동차입금의 유동성 대체 부분", 32),
            L("BS", "ifrs-full_NoncurrentLiabilities", "비유동 부채", 400),
            L("BS", Custom, "장기차입금(사채 포함), 총액", 41),
            L("BS", "ifrs-full_Liabilities", "부채총계", 1_000)
        ]);

        Assert.Equal(11m, reading.Amounts["ShortTermFinancialAssets"]);
        Assert.Equal(21m, reading.Amounts["PropertyPlantAndEquipment"]);
        Assert.Equal(22m, reading.Amounts["LongTermReceivables"]);
        Assert.Equal(31m, reading.Amounts["ShortTermBorrowings"]);
        Assert.Equal(32m, reading.Amounts["CurrentPortionOfLongTermDebt"]);
        Assert.Equal(41m, reading.Amounts["LongTermBorrowings"]);
        Assert.Empty(reading.Unmatched);

        // The same names by name alone (no standard id).
        var byName = AccountTable.BuiltIn().Read(
        [
            L("BS", "ifrs-full_NoncurrentAssets", "비유동자산", 2_000),
            L("BS", Custom, "사용권자산을 포함하는 유형자산", 21),
            L("BS", "ifrs-full_Assets", "자산총계", 3_000)
        ]);
        Assert.Equal(21m, byName.Amounts["PropertyPlantAndEquipment"]);
    }

    // ---- operating income by the definition (stonk#120) ----

    private static readonly DartLine[] Fiscal2011 =
    [
        L("IS", "ifrs-full_Revenue", "매출액", 5_000),
        L("IS", "ifrs-full_CostOfSales", "CostOfSales", 4_000),
        L("IS", "dart_TotalSellingGeneralAdministrativeExpenses", "TotalSellingGeneralAdministrativeExpenses", 750),
        L("IS", "dart_TotalSellingGeneralAdministrativeExpenses", "TotalSellingGeneralAdministrativeExpenses", 750),
        L("IS", "ifrs-full_OtherIncome", "기타영업수익", 30),
        L("IS", "ifrs-full_OtherExpenseByFunction", "기타영업비용", 10),
        L("IS", "ifrs-full_FinanceIncome", "FinanceIncome", 5),
        L("IS", "ifrs-full_ProfitLossBeforeTax", "법인세비용차감전순이익", 275)
    ];

    [Fact]
    public void NoOperatingIncomeLine_IsWorkedOutOnlyWhenAsked_RevenueLessCostLessSga_OtherOperatingLinesLeftOut()
    {
        var table = AccountTable.BuiltIn();
        Assert.True(table.CanDeriveOperatingIncome);

        var plain = table.Read(Fiscal2011);
        Assert.False(plain.Amounts.ContainsKey("OperatingIncome")); // the 2015-on API periods: as before
        Assert.Null(plain.OperatingIncomeBy);
        Assert.Null(plain.OperatingIncomeNotDerived);

        var derived = table.Read(Fiscal2011, deriveOperatingIncome: true);
        Assert.Equal(250m, derived.Amounts["OperatingIncome"]);
        Assert.Equal(AccountTable.FromRevenue, derived.OperatingIncomeBy);
        Assert.False(derived.Cumulative.ContainsKey("OperatingIncome"));
        Assert.Equal(3, derived.Lines["OperatingIncome"].Count);
        Assert.All(derived.Lines["OperatingIncome"], l => Assert.StartsWith("(계산: ", l, StringComparison.Ordinal));

        // A line of its own is read as before, never worked out over it.
        var withLine = table.Read([.. Fiscal2011, L("IS", "dart_OperatingIncomeLoss", "영업이익", 270)], deriveOperatingIncome: true);
        Assert.Equal(270m, withLine.Amounts["OperatingIncome"]);
        Assert.Null(withLine.OperatingIncomeBy);
    }

    [Fact]
    public void ByTheDefinition_GrossProfitWithoutRevenue_CostsBySize_NamesWithoutStandardIds()
    {
        var table = AccountTable.BuiltIn();
        var gross = table.Read(
        [
            L("IS", "ifrs-full_GrossProfit", "매출총이익", 1_000),
            L("IS", Custom, "판매비와관리비", -750) // a document showing the cost in parentheses
        ], deriveOperatingIncome: true);
        Assert.Equal(250m, gross.Amounts["OperatingIncome"]);
        Assert.Equal(AccountTable.FromGrossProfit, gross.OperatingIncomeBy);

        var byName = table.Read(
        [
            L("CIS", Custom, "Ⅰ. 매출액", 5_000),
            L("CIS", Custom, "Ⅱ. 매출원가", 4_100),
            L("CIS", Custom, "Ⅲ. 매출총이익", 900),
            L("CIS", Custom, "Ⅳ. 판매비와관리비", 700),
            L("CIS", Custom, "Ⅴ. 기타영업수익", 99)
        ], deriveOperatingIncome: true);
        Assert.Equal(200m, byName.Amounts["OperatingIncome"]);
        Assert.Equal("CIS", byName.IncomeStatement);
    }

    [Fact]
    public void ByTheDefinition_NotWithoutSga_NotWithoutRevenueAndGrossProfit_NotForTheOperatingExpensesForm()
    {
        var table = AccountTable.BuiltIn();
        var noSga = table.Read(Fiscal2011.Where(l => !l.AccountId.Contains("SellingGeneral", StringComparison.Ordinal)).ToList(), deriveOperatingIncome: true);
        Assert.False(noSga.Amounts.ContainsKey("OperatingIncome"));
        Assert.Equal(AccountTable.NoSellingAndAdministrative, noSga.OperatingIncomeNotDerived);

        var noRevenue = table.Read(
        [
            L("IS", "ifrs-full_Revenue", "매출액", 5_000),
            L("IS", "dart_TotalSellingGeneralAdministrativeExpenses", "판매비와관리비", 750)
        ], deriveOperatingIncome: true);
        Assert.False(noRevenue.Amounts.ContainsKey("OperatingIncome"));
        Assert.Equal(AccountTable.NoRevenueOrGrossProfit, noRevenue.OperatingIncomeNotDerived);

        // A securities company or holding company: 영업수익 − 영업비용, its 판매비와관리비 inside 영업비용.
        var financial = table.Read(
        [
            L("IS", Custom, "영업수익", 900),
            L("IS", Custom, "수수료수익", 600),
            L("IS", "dart_OperatingExpenses", "영업비용", 700),
            L("IS", Custom, "매출원가", 1),
            L("IS", Custom, "판매비와관리비", 300)
        ], deriveOperatingIncome: true);
        Assert.False(financial.Amounts.ContainsKey("OperatingIncome"));
        Assert.Equal(AccountTable.OperatingExpensesForm, financial.OperatingIncomeNotDerived);
    }

    [Fact]
    public void ByTheDefinition_TwoStatements_TheIncomeStatementIsRead_NotTheCisThatStartsFromTheProfit()
    {
        var table = AccountTable.BuiltIn();
        List<DartLine> lines =
        [
            L("IS", "ifrs-full_Revenue", "영업수익", 900),
            L("IS", Custom, "지분법이익", 100),
            L("IS", "ifrs-full_CostOfSales", "매출원가", 500),
            L("IS", "dart_TotalSellingGeneralAdministrativeExpenses", "판매비와관리비", 150),
            L("CIS", "ifrs-full_ProfitLoss", "당기순이익", 180),
            L("CIS", Custom, "해외사업환산손익", 3)
        ];

        Assert.Equal("CIS", table.Read(lines).IncomeStatement); // as before when not asked
        var derived = table.Read(lines, deriveOperatingIncome: true);
        Assert.Equal("IS", derived.IncomeStatement);
        Assert.Equal(250m, derived.Amounts["OperatingIncome"]);
        Assert.Equal(100m, derived.Amounts["EquityMethodIncomeInRevenue"]); // the holding lines from the same statement

        // Neither statement gives it: the reason is IS's, not that of the CIS's few lines.
        var neither = table.Read(lines.Where(l => l.AccountId != "ifrs-full_CostOfSales").ToList(), deriveOperatingIncome: true);
        Assert.Equal("CIS", neither.IncomeStatement);
        Assert.Equal(AccountTable.NoRevenueOrGrossProfit, neither.OperatingIncomeNotDerived);
    }

    [Fact]
    public void ATableWithoutTheDefinitionSection_NeverWorksItOut()
    {
        // An edited copy from before 판 5 (mf-history filings --accounts): read as it was.
        using var stream = typeof(AccountTable).Assembly.GetManifestResourceStream(AccountTable.ResourceName)!;
        var node = System.Text.Json.Nodes.JsonNode.Parse(stream, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip })!.AsObject();
        Assert.True(node.Remove("operatingIncomeByDefinition"));
        var table = AccountTable.Parse(Encoding.UTF8.GetBytes(node.ToJsonString()), "test");

        Assert.False(table.CanDeriveOperatingIncome);
        var reading = table.Read(Fiscal2011, deriveOperatingIncome: true);
        Assert.False(reading.Amounts.ContainsKey("OperatingIncome"));
        Assert.Null(reading.OperatingIncomeNotDerived);
    }

    [Fact]
    public void AnEditedTableFile_IsCheckedWhenRead()
    {
        var bad = """{"version":"x","heads":{},"accounts":[]}""";
        Assert.Throws<InvalidOperationException>(() => AccountTable.Parse(Encoding.UTF8.GetBytes(bad), "test"));
        Assert.Equal(0.0m, DartLine.ParseAmount("0"));
        Assert.Equal(-1_234_567m, DartLine.ParseAmount("-1,234,567"));
        Assert.Null(DartLine.ParseAmount("-"));
        Assert.Null(DartLine.ParseAmount(""));
    }

    // ---- the command over made-up files ----

    private string Folder => Path.Combine(_root, "mf-history");

    private string ConfigPath => Path.Combine(_root, "config", "config.json");

    private ResearchEnvironment Environment() => new()
    {
        DefaultConfigPath = ConfigPath,
        Time = _time,
        CurrentVersion = "1.0.0",
        UpdateCheckDisabledByEnvironment = true,
        GetEnvironmentVariable = _ => null,
        Delay = (_, _) => Task.CompletedTask
    };

    private async Task<(int ExitCode, string Output, string Error)> Run(params string[] args)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        File.WriteAllText(ConfigPath, $$"""{"mfHistory": {{JsonSerializer.Serialize(Folder)}}}""");
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await ResearchCommandLine.RunAsync(["mf-history", .. args], output, error, Environment(), Ct);
        return (code, output.ToString(), error.ToString());
    }

    private const string Corp = "00000010";

    /// <summary>
    /// 가상전자: 2025 Q3 (original 2025-11-14, correction 2025-12-01 whose values DART gives), 2025 annual
    /// (2026-03-16). Its Q3 statements hold a custom line the table does not know.
    /// </summary>
    private void PlaceFiles()
    {
        WriteFile(Path.Combine(Folder, "state", "symbol-map.json"), JsonSerializer.Serialize(new
        {
            version = 1,
            entries = new object[]
            {
                new { code = "000010", firstDay = "2025-01-06", lastDay = "2026-03-19", name = "가상전자", corpCode = Corp, linkedBy = "stock_code" }
            }
        }));
        WriteGzip(Path.Combine(Folder, "raw", "dart", "company", Corp + ".json.gz"), """{"status":"000","acc_mt":"12"}""");
        WriteGzip(Path.Combine(Folder, "raw", "dart", "list-2015", Corp + ".json.gz"), """{"status":"013","message":"조회된 데이타가 없습니다."}""");
        WriteGzip(Path.Combine(Folder, "raw", "dart", "list", Corp + ".json.gz"), JsonSerializer.Serialize(new
        {
            status = "000",
            total_page = 1,
            list = new[]
            {
                new { rcept_no = "20251114000001", report_nm = "분기보고서 (2025.09)", rcept_dt = "20251114" },
                new { rcept_no = "20251201000002", report_nm = "[기재정정]분기보고서 (2025.09)", rcept_dt = "20251201" },
                new { rcept_no = "20260316000003", report_nm = "사업보고서 (2025.12)", rcept_dt = "20260316" }
            }
        }));

        object Row(string rcept, string sj, string id, string name, string amount, string add = "") =>
            new { rcept_no = rcept, sj_div = sj, account_id = id, account_nm = name, thstrm_amount = amount, thstrm_add_amount = add, currency = "KRW" };

        WriteGzip(Path.Combine(Folder, "raw", "dart", "fs", Corp, "2025-11014-CFS.json.gz"), JsonSerializer.Serialize(new
        {
            status = "000",
            list = new[]
            {
                Row("20251201000002", "BS", "ifrs-full_CurrentAssets", "유동자산", "1,000,000"),
                Row("20251201000002", "BS", "-표준계정코드 미사용-", "특정금전신탁", "5,000"),
                Row("20251201000002", "BS", "ifrs-full_CurrentLiabilities", "유동부채", "400,000"),
                Row("20251201000002", "IS", "dart_OperatingIncomeLoss", "영업이익", "30,000", "70,000")
            }
        }));
        WriteGzip(Path.Combine(Folder, "raw", "dart", "fs", Corp, "2025-11011-CFS.json.gz"), JsonSerializer.Serialize(new
        {
            status = "000",
            list = new[]
            {
                Row("20260316000003", "BS", "ifrs-full_CurrentAssets", "유동자산", "1,100,000"),
                Row("20260316000003", "IS", "ifrs-full_Revenue", "영업수익", "900,000"),
                Row("20260316000003", "IS", "-표준계정코드 미사용-", "지분법이익", "20,000"),
                Row("20260316000003", "IS", "dart_OperatingIncomeLoss", "영업이익", "100,000")
            }
        }));
    }

    [Fact]
    public async Task Filings_WritesTheDerivedFile_AndTheReportHasMissingLinesAndTheBlankShare()
    {
        PlaceFiles();
        var (code, output, error) = await Run("filings");
        Assert.True(code == 0, output + error);
        Assert.Contains("계정 표 빈칸 비율", output);

        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(Folder, "derived", "filings", Corp + ".json")));
        var root = json.RootElement;
        Assert.StartsWith("dart-accounts-", root.GetProperty("accountTable").GetString());
        var periods = root.GetProperty("periods").EnumerateArray().ToList();
        Assert.Equal(2, periods.Count);

        var q3 = periods[0];
        Assert.Equal("2025-09-30", q3.GetProperty("end").GetString());
        Assert.Equal("ok", q3.GetProperty("status").GetString());
        Assert.Equal("2025-12-01", q3.GetProperty("valuesFiled").GetString()); // P3: the correction's date
        Assert.True(q3.GetProperty("valuesFromCorrection").GetBoolean());
        Assert.Equal(2, q3.GetProperty("reports").GetArrayLength());
        Assert.Equal(1_000_000m, q3.GetProperty("balance").GetProperty("CurrentAssets").GetDecimal());
        Assert.Equal(30_000m, q3.GetProperty("quarter").GetProperty("OperatingIncome").GetDecimal());

        var annual = periods[1];
        Assert.Equal("2025-12-31", annual.GetProperty("end").GetString());
        Assert.Equal(30_000m, annual.GetProperty("quarter").GetProperty("OperatingIncome").GetDecimal()); // 100,000 − 70,000
        Assert.Equal("2026-03-16", annual.GetProperty("quarterKnownFrom").GetString());
        Assert.Contains("CurrentLiabilities", annual.GetProperty("blank").EnumerateArray().Select(e => e.GetString()));

        var report = File.ReadAllText(Path.Combine(Folder, "reports", "filings.md"));
        Assert.Contains("계정 표 빈칸 비율", report);
        Assert.Contains("| 000010 | 가상전자 | 2 | 2 | 1 | 1 |", report); // one required line missing (the annual's 유동부채), one line no account took
        Assert.Contains("특정금전신탁", report);
        Assert.Contains("| 매출액 > 지분법이익 (지주사) | (표준계정 없음) 지분법이익 | 1 | 가상전자 |", report);
        Assert.Contains("2025.12 사업", report); // the latest period for today's feed (filed 2026-03-16, today 2026-03-20)
        Assert.Contains("--filing-lag-days 1", report);
    }

    [Fact]
    public async Task AnEditedTable_IsUsed_WithAnotherVersion()
    {
        PlaceFiles();
        var tablePath = Path.Combine(_root, "my-accounts.json");
        var builtIn = ReadBuiltIn();
        var edited = builtIn
            .Replace("\"version\": \"dart-accounts-5\"", "\"version\": \"dart-accounts-5-test\"", StringComparison.Ordinal)
            .Replace("\"단기투자증권\"", "\"단기투자증권\", \"특정금전신탁\"", StringComparison.Ordinal);
        File.WriteAllText(tablePath, edited);

        var (code, output, error) = await Run("filings", "--accounts", tablePath);
        Assert.True(code == 0, output + error);
        var derived = File.ReadAllText(Path.Combine(Folder, "derived", "filings", Corp + ".json"));
        Assert.Contains("dart-accounts-5-test", derived);
        Assert.Contains("\"ShortTermFinancialAssets\": 5000", derived);
        Assert.Contains("| 000010 | 가상전자 | 2 | 2 | 1 | 0 |", File.ReadAllText(Path.Combine(Folder, "reports", "filings.md")));
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("x")]
    [InlineData("31")]
    public async Task ABadFilingLag_IsAUsageError(string lag)
    {
        var (code, _, error) = await Run("filings", "--filing-lag-days", lag);
        Assert.Equal(BacktestCommandLine.ExitUsage, code);
        Assert.Contains("--filing-lag-days", error);
    }

    [Fact]
    public async Task LagZero_ChangesOnlyTheReportsLatestPeriod()
    {
        PlaceFiles();
        _time = FakeTimeProvider.FromKst(2026, 3, 16, 14, 0); // the annual report's own day
        var (code, _, _) = await Run("filings", "--filing-lag-days", "0");
        Assert.Equal(0, code);
        Assert.Contains("2025.12 사업", File.ReadAllText(Path.Combine(Folder, "reports", "filings.md")));

        (code, _, _) = await Run("filings");
        Assert.Equal(0, code);
        Assert.Contains("2025.09 3분기", File.ReadAllText(Path.Combine(Folder, "reports", "filings.md")));
    }

    [Fact]
    public async Task WithoutTheCompanySide_ItSaysToFetchItFirst()
    {
        var (code, _, error) = await Run("filings");
        Assert.NotEqual(0, code);
        Assert.Contains("--dart-companies", error);
    }

    private static string ReadBuiltIn()
    {
        using var stream = typeof(AccountTable).Assembly.GetManifestResourceStream(AccountTable.ResourceName)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static void WriteFile(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static void WriteGzip(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        gzip.Write(Encoding.UTF8.GetBytes(text));
    }
}
