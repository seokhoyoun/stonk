using Stonk.Screener;
using Stonk.Screener.Formula;
using Stonk.Screener.Parsing;
using static Stonk.Tests.Screener.ScreenerFixtures;

namespace Stonk.Tests.Screener;

public sealed class MagicFormulaTests
{
    private const decimal Eok = 100_000_000m;

    [Theory]
    [InlineData(900, 400, 500)]
    [InlineData(400, 900, 0)]
    [InlineData(500, 500, 0)]
    public void NetWorkingCapital_IsOperatingAssetsLessOperatingLiabilities_NeverNegative(decimal assets, decimal liabilities, decimal expected)
        => Assert.Equal(expected, MagicFormula.NetWorkingCapital(assets, liabilities));

    [Fact]
    public void NetFixedAssets_AddsPpeLongTermReceivablesAndOtherNonCurrent_LessNonInterestBearingNonCurrentLiabilities()
        => Assert.Equal(2_000m + 150m + 50m - 300m, MagicFormula.NetFixedAssets(2_000m, 150m, 50m, 300m));

    [Fact]
    public void InvestedTangibleCapital_IsNwcPlusNetFixedAssets()
        => Assert.Equal(1_700m, MagicFormula.InvestedTangibleCapital(500m, 1_200m));

    [Fact]
    public void EnterpriseValue_AddsPreferredCapNonControllingInterestAndNetDebt()
    {
        Assert.Equal(10_000m + 800m + 200m + 1_500m, MagicFormula.EnterpriseValue(10_000m, 800m, 200m, 1_500m));
        // Net cash lowers EV.
        Assert.Equal(10_000m + 800m + 200m - 3_000m, MagicFormula.EnterpriseValue(10_000m, 800m, 200m, -3_000m));
    }

    [Fact]
    public void ReturnOnCapitalAndEarningsYield_ArePercentages()
    {
        Assert.Equal(25m, MagicFormula.ReturnOnCapitalPercent(400m, 1_600m));
        Assert.Equal(8m, MagicFormula.EarningsYieldPercent(400m, 5_000m));
    }

    [Fact]
    public void HoldingCompanyAdjustment_TakesOffEquityAndFinancialIncomeInRevenue_AndAddsBackEquityLossInCost()
    {
        Assert.Equal(-300m - 50m + 20m, MagicFormula.HoldingCompanyAdjustment(300m, 50m, 20m));
        // A negative equity-method "income" inside revenue (a loss booked there) is added back.
        Assert.Equal(120m, MagicFormula.HoldingCompanyAdjustment(-120m, 0m, 0m));
    }

    [Fact]
    public void WiseReportBalance_LeavesCashAndShortTermFinancialAssetsAndDebtOutOfOperatingCapital()
    {
        var bs = WiseReportParser.Parse(WiseReport(WiseLabels,
            new WiseRow(WiseReportAccounts.CurrentAssets, "유동자산", 0, 0, 0, 0, 1_000m),
            new WiseRow(WiseReportAccounts.CashAndEquivalents, "현금", 0, 0, 0, 0, 200m),
            new WiseRow(WiseReportAccounts.ShortTermFinancialAssets, "단기금융자산", 0, 0, 0, 0, 100m),
            new WiseRow(WiseReportAccounts.FvplAssetsCurrent, "FVPL", 0, 0, 0, 0, 10m),
            new WiseRow(WiseReportAccounts.HeldForSaleAssets, "매각예정", 0, 0, 0, 0, 40m),
            new WiseRow(WiseReportAccounts.CurrentLiabilities, "유동부채", 0, 0, 0, 0, 600m),
            new WiseRow(WiseReportAccounts.ShortTermBorrowings, "단기차입금", 0, 0, 0, 0, 150m),
            new WiseRow(WiseReportAccounts.CurrentPortionOfLongTermDebt, "유동성장기부채", 0, 0, 0, 0, 50m),
            new WiseRow(WiseReportAccounts.PropertyPlantAndEquipment, "유형자산", 0, 0, 0, 0, 2_000m),
            new WiseRow(WiseReportAccounts.LongTermReceivables, "장기매출채권", 0, 0, 0, 0, 70m),
            new WiseRow(WiseReportAccounts.OtherNonCurrentAssets, "기타비유동자산", 0, 0, 0, 0, 30m),
            new WiseRow("110610", "무형자산", 0, 0, 0, 0, 5_000m),
            new WiseRow("112340", "이연법인세자산", 0, 0, 0, 0, 900m),
            new WiseRow(WiseReportAccounts.Bonds, "사채", 0, 0, 0, 0, 300m),
            new WiseRow(WiseReportAccounts.LongTermBorrowings, "장기차입금", 0, 0, 0, 0, 200m),
            new WiseRow(WiseReportAccounts.LongTermProvisions, "장기충당부채", 0, 0, 0, 0, 80m),
            new WiseRow(WiseReportAccounts.OtherNonCurrentLiabilities, "기타비유동부채", 0, 0, 0, 0, 20m),
            new WiseRow("131090", "이연법인세부채", 0, 0, 0, 0, 999m),
            new WiseRow(WiseReportAccounts.NonControllingInterest, "비지배주주지분", 0, 0, 0, 0, 60m)));

        var b = WiseReportBalance.From(bs)!;

        Assert.Equal(Q3, b.Quarter);
        Assert.Equal((1_000m - 200m - 100m - 10m - 40m) * Eok, b.OperatingCurrentAssets);
        Assert.Equal((600m - 150m - 50m) * Eok, b.OperatingCurrentLiabilities);
        Assert.Equal((650m - 400m) * Eok, b.NetWorkingCapital);
        // Intangibles and deferred tax are not in net fixed assets; deferred tax liabilities are not deducted.
        Assert.Equal(100m * Eok, b.NonInterestBearingNonCurrentLiabilities);
        Assert.Equal((2_000m + 70m + 30m - 100m) * Eok,
            MagicFormula.NetFixedAssets(b.PropertyPlantAndEquipment, b.LongTermReceivables, b.OtherNonCurrentAssets, b.NonInterestBearingNonCurrentLiabilities));
        Assert.Equal((150m + 50m + 300m + 200m) * Eok, b.InterestBearingDebt);
        Assert.Equal((700m - 310m) * Eok, b.NetInterestBearingDebt);
        Assert.Equal(60m * Eok, b.NonControllingInterest);
    }

    [Fact]
    public void WiseReportBalance_IsNullWhenCurrentAndNonCurrentAreNotSplit()
    {
        var bs = WiseReportParser.Parse(WiseReport(WiseLabels,
            new WiseRow("110000", "자산총계", 1, 1, 1, 1, 9_000m),
            new WiseRow(WiseReportAccounts.CurrentAssets, "유동자산", null, null, null, null, null)));
        Assert.Null(WiseReportBalance.From(bs));
    }

    [Fact]
    public void YahooBalance_UsesTheSameDefinitions()
    {
        var c = new Company("900010", "가상전자", CurrentAssets: 1_000m, Cash: 300m, CurrentLiabilities: 500m,
            ShortTermBorrowings: 100m, Ppe: 2_000m, LongTermBorrowings: 400m, Nci: 50m);
        var y = YahooBalance.At(c.YahooFundamentals(), Q3);

        Assert.Equal((700m - 400m) * Eok, y.NetWorkingCapital);
        Assert.Equal(2_000m * Eok, y.PropertyPlantAndEquipment);
        Assert.Equal((500m - 300m) * Eok, y.NetInterestBearingDebt);
        Assert.Equal(50m * Eok, y.NonControllingInterest);
    }

    [Fact]
    public void CompanyScreen_ComputesEveryFigure_ForAnOrdinaryCompany()
    {
        var c = new Company("900010", "가상전자", QuarterlyOperatingIncome: 100m, CurrentAssets: 1_000m, Cash: 300m,
            CurrentLiabilities: 500m, ShortTermBorrowings: 100m, Ppe: 2_000m, LongTermBorrowings: 400m, Nci: 50m,
            Price: 50_000, Shares: 2_000_000);

        var outcome = CompanyScreen.Evaluate(c.Sources(new DateOnly(2026, 12, 18)), "반도체와반도체장비", preferredMarketCapKrw: 10_000_000_000);
        var s = outcome.Screened!;

        Assert.Null(outcome.Excluded);
        Assert.Equal(400m * Eok, s.AdjustedEbitKrw);
        Assert.Equal(3, s.OperatingIncome.Used.Count);
        Assert.Equal(300m * Eok, s.NetWorkingCapitalKrw);
        Assert.Equal(2_000m * Eok, s.NetFixedAssetsKrw);
        Assert.Equal(2_300m * Eok, s.InvestedTangibleCapitalKrw);
        // EV = 1,000억 common + 100억 preferred + 50억 NCI + (500억 debt − 300억 cash)
        Assert.Equal(100_000_000_000m + 10_000_000_000m + 50m * Eok + 200m * Eok, s.EnterpriseValueKrw);
        Assert.Equal(400m / 2_300m * 100m, s.RocPercent);
        Assert.Equal(400m * Eok / s.EnterpriseValueKrw * 100m, s.EyPercent);
        Assert.Equal(BalanceResolution.Averaged, s.NetWorkingCapitalResolution);
        Assert.Equal(PriceResolution.Agreed, s.PriceResolution);
    }

    [Fact]
    public void CompanyScreen_AppliesTheHoldingCompanyAdjustment_OverTheSameFourQuarters()
    {
        var c = new Company("900020", "가상홀딩스", QuarterlyOperatingIncome: 100m);
        var sources = c.Sources(new DateOnly(2026, 12, 18));
        var income = WiseReportParser.Parse(WiseReport(WiseLabels,
            new WiseRow(WiseReportAccounts.OperatingIncome, "영업이익", 100, 100, 100, 100, 100, 500),
            // The oldest confirmed quarter (2025/09) is outside the four and must not count.
            new WiseRow(WiseReportAccounts.EquityMethodIncomeInRevenue, "....지분법이익", 999, 20, 20, 20, 20, null),
            new WiseRow(WiseReportAccounts.FinancialIncomeInRevenue, "....금융수익", 0, 5, 5, 5, 5, null),
            new WiseRow(WiseReportAccounts.EquityMethodLossInCost, "....지분법손실", 0, 0, 10, 0, 0, null)));
        sources = sources with { WiseReport = sources.WiseReport! with { IncomeStatement = income } };

        var s = CompanyScreen.Evaluate(sources, "복합기업", 0).Screened!;

        Assert.Equal((-80m - 20m + 10m) * Eok, s.HoldingAdjustmentKrw);
        Assert.Equal((400m - 90m) * Eok, s.AdjustedEbitKrw);
    }

    [Theory]
    [InlineData("900021", "가상중공업", false, false)]
    [InlineData("900021", "가상중공업", true, true)]
    [InlineData("900021", "가상홀딩스", false, true)]
    [InlineData("900021", "가상지주", false, true)]
    // In the table: on the Fair Trade Commission's list, and a holding company in fact.
    [InlineData("003550", "가상회사", false, true)]
    [InlineData("000880", "가상회사", false, true)]
    public void IsHoldingCompany_ByTableEquityMethodLinesOrName(string code, string name, bool booksEquityMethod, bool expected)
        => Assert.Equal(expected, MagicFormula.IsHoldingCompany(code, name, booksEquityMethod));

    [Fact]
    public void HoldingCompanyList_BuiltIn_HasTheFtcListAndTheDeFactoHoldingCompanies()
    {
        var entries = HoldingCompanyList.Entries;
        Assert.Equal(HoldingCompanyBasis.FairTradeCommission, entries["003550"].Basis);
        Assert.Equal(HoldingCompanyBasis.DeFacto, entries["000880"].Basis);
        Assert.All(entries, kv => Assert.Equal(kv.Key, kv.Value.Code));
        // Financial holding companies are left out as financial anyway and are not in the table.
        Assert.DoesNotContain(entries.Values, e => e.Name.Contains("금융지주", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("code,name,basis\n123456,가상,unknown")]
    [InlineData("12345,가상,ftc")]
    [InlineData("123456,가상")]
    [InlineData("123456,가상,ftc\n123456,가상2,de-facto")]
    public void HoldingCompanyList_Parse_RefusesABadTable(string text)
        => Assert.Throws<FormatException>(() => HoldingCompanyList.Parse(text));

    [Fact]
    public void HoldingCompanyList_Parse_SkipsCommentsBlankLinesAndTheHeader()
    {
        var entries = HoldingCompanyList.Parse("# note\r\ncode,name,basis\r\n\r\n123456,가상,ftc\r\n654321,가상2,de-facto\r\n");
        Assert.Equal(2, entries.Count);
        Assert.Equal(HoldingCompanyBasis.DeFacto, entries["654321"].Basis);
    }

    [Fact]
    public void CompanyScreen_TakesOffFinancialIncomeInRevenue_OfAHoldingCompanyInFactFromTheTable()
    {
        // No equity-method line and no holding word in the name: only the table says so.
        var sources = WithIncome(new Company("000880", "가상회사"),
            new WiseRow(WiseReportAccounts.FinancialIncomeInRevenue, "....금융수익", 0, 10, 10, 10, 10, null));
        var s = CompanyScreen.Evaluate(sources, "복합기업", 0).Screened!;
        Assert.Equal(-40m * Eok, s.HoldingAdjustmentKrw);
        Assert.Equal(0m, s.IgnoredFinancialIncomeKrw);
    }

    private static CompanySources WithIncome(Company c, params WiseRow[] rows)
    {
        var sources = c.Sources(new DateOnly(2026, 12, 18));
        var income = WiseReportParser.Parse(WiseReport(WiseLabels,
            [new WiseRow(WiseReportAccounts.OperatingIncome, "영업이익", 100, 100, 100, 100, 100, 500), .. rows]));
        return sources with { WiseReport = sources.WiseReport! with { IncomeStatement = income } };
    }

    [Fact]
    public void CompanyScreen_LeavesFinancialIncomeInRevenue_OfACompanyThatIsNotAHoldingCompany()
    {
        // A shipbuilder-like operating company (stonk#56): WiseReport files financial income
        // under revenue for a few quarters, with no equity-method line anywhere. It stays in EBIT.
        var sources = WithIncome(new Company("900021", "가상중공업"),
            new WiseRow(WiseReportAccounts.FinancialIncomeInRevenue, "....금융수익", -30, 70, null, null, 9, null));

        var s = CompanyScreen.Evaluate(sources, "조선", 0).Screened!;

        Assert.Equal(0m, s.HoldingAdjustmentKrw);
        Assert.Equal(400m * Eok, s.AdjustedEbitKrw);
        Assert.Equal((70m + 9m) * Eok, s.IgnoredFinancialIncomeKrw);
    }

    [Fact]
    public void CompanyScreen_AnEquityMethodLineOutsideTheFourQuarters_DoesNotMakeAHoldingCompany()
    {
        var sources = WithIncome(new Company("900022", "가상중공업"),
            new WiseRow(WiseReportAccounts.EquityMethodIncomeInRevenue, "....지분법이익", 50, null, 0, null, null, null),
            new WiseRow(WiseReportAccounts.FinancialIncomeInRevenue, "....금융수익", 0, 70, 0, 0, 9, null));

        var s = CompanyScreen.Evaluate(sources, "조선", 0).Screened!;

        Assert.Equal(0m, s.HoldingAdjustmentKrw);
        Assert.Equal((70m + 9m) * Eok, s.IgnoredFinancialIncomeKrw);
    }

    [Fact]
    public void CompanyScreen_TakesOffFinancialIncomeInRevenue_OfAHoldingCompany()
    {
        // By an equity-method loss inside cost of sales alone.
        var byLoss = WithIncome(new Company("900023", "가상산업"),
            new WiseRow(WiseReportAccounts.FinancialIncomeInRevenue, "....금융수익", 0, 10, 10, 10, 10, null),
            new WiseRow(WiseReportAccounts.EquityMethodLossInCost, "....지분법손실", 0, 0, 0, 5, 0, null));
        var s = CompanyScreen.Evaluate(byLoss, "복합기업", 0).Screened!;
        Assert.Equal((-40m + 5m) * Eok, s.HoldingAdjustmentKrw);
        Assert.Equal(0m, s.IgnoredFinancialIncomeKrw);

        // By name, with no equity-method line.
        var byName = WithIncome(new Company("900024", "가상홀딩스"),
            new WiseRow(WiseReportAccounts.FinancialIncomeInRevenue, "....금융수익", 0, 10, 10, 10, 10, null));
        s = CompanyScreen.Evaluate(byName, "복합기업", 0).Screened!;
        Assert.Equal(-40m * Eok, s.HoldingAdjustmentKrw);
        Assert.Equal(360m * Eok, s.AdjustedEbitKrw);
        Assert.Equal(0m, s.IgnoredFinancialIncomeKrw);
    }

    [Theory]
    [InlineData("은행")]
    [InlineData("증권")]
    [InlineData("손해보험")]
    [InlineData("생명보험")]
    [InlineData("카드")]
    [InlineData("창업투자")]
    [InlineData("기타금융")]
    public void Exclusions_FinancialIndustries(string industry)
    {
        var c = new Company("900030", "가상회사");
        var outcome = CompanyScreen.Evaluate(c.Sources(new DateOnly(2026, 12, 18)), industry, 0);
        Assert.Equal(ExclusionReason.FinancialIndustry, outcome.Excluded);
    }

    [Theory]
    [InlineData("가상금융지주", ExclusionReason.FinancialIndustry)]
    [InlineData("가상스팩1호", ExclusionReason.SpecialVehicle)]
    [InlineData("가상기업인수목적2호", ExclusionReason.SpecialVehicle)]
    [InlineData("가상리츠", ExclusionReason.SpecialVehicle)]
    [InlineData("가상인프라", ExclusionReason.SpecialVehicle)]
    [InlineData("가상토지신탁", ExclusionReason.SpecialVehicle)]
    public void Exclusions_ByName(string name, ExclusionReason expected)
    {
        var c = new Company("900040", name);
        Assert.Equal(expected, CompanyScreen.Evaluate(c.Sources(new DateOnly(2026, 12, 18)), "기타", 0).Excluded);
    }

    [Fact]
    public void Exclusions_AnIndustrialCompanyWithInfraInsideItsName_Stays()
    {
        var c = new Company("900050", "가상인프라코어");
        Assert.Null(CompanyScreen.Evaluate(c.Sources(new DateOnly(2026, 12, 18)), "기계", 0).Excluded);
    }

    [Fact]
    public void Exclusions_NoStatements()
    {
        var sources = new Company("900060", "가상회사").Sources(new DateOnly(2026, 12, 18)) with { WiseReport = null };
        Assert.Equal(ExclusionReason.NoStatements, CompanyScreen.Evaluate(sources, null, 0).Excluded);
    }

    [Fact]
    public void Exclusions_UnsplitBalanceSheet()
    {
        var sources = new Company("900070", "가상회사").Sources(new DateOnly(2026, 12, 18));
        var bs = WiseReportParser.Parse(WiseReport(WiseLabels, new WiseRow("110000", "자산총계", 1, 1, 1, 1, 1)));
        sources = sources with { WiseReport = sources.WiseReport! with { BalanceSheet = bs } };
        Assert.Equal(ExclusionReason.UnsplitBalanceSheet, CompanyScreen.Evaluate(sources, null, 0).Excluded);
    }

    [Fact]
    public void Exclusions_MissingQuarter()
    {
        var sources = new Company("900080", "가상회사").Sources(new DateOnly(2026, 12, 18));
        var income = WiseReportParser.Parse(WiseReport(WiseLabels,
            new WiseRow(WiseReportAccounts.OperatingIncome, "영업이익", 100, 100, null, 100, 100, 100)));
        sources = sources with { WiseReport = sources.WiseReport! with { IncomeStatement = income } };
        Assert.Equal(ExclusionReason.MissingQuarters, CompanyScreen.Evaluate(sources, null, 0).Excluded);
    }

    [Fact]
    public void Exclusions_LatestQuarterMissing_IsNotFilledFromAnOlderOne()
    {
        var sources = new Company("900090", "가상회사").Sources(new DateOnly(2026, 12, 18));
        var income = WiseReportParser.Parse(WiseReport(WiseLabels,
            new WiseRow(WiseReportAccounts.OperatingIncome, "영업이익", 100, 100, 100, 100, null, 100)));
        sources = sources with { WiseReport = sources.WiseReport! with { IncomeStatement = income } };
        Assert.Equal(ExclusionReason.MissingQuarters, CompanyScreen.Evaluate(sources, null, 0).Excluded);
    }

    [Fact]
    public void Exclusions_NonPositiveEbit()
    {
        var c = new Company("900100", "가상회사", QuarterlyOperatingIncome: -5m);
        Assert.Equal(ExclusionReason.NonPositiveEbit, CompanyScreen.Evaluate(c.Sources(new DateOnly(2026, 12, 18)), null, 0).Excluded);
    }

    [Fact]
    public void Exclusions_NonPositiveEbit_AfterTheHoldingAdjustment()
    {
        var sources = new Company("900110", "가상지주", QuarterlyOperatingIncome: 10m).Sources(new DateOnly(2026, 12, 18));
        var income = WiseReportParser.Parse(WiseReport(WiseLabels,
            new WiseRow(WiseReportAccounts.OperatingIncome, "영업이익", 10, 10, 10, 10, 10, 10),
            new WiseRow(WiseReportAccounts.EquityMethodIncomeInRevenue, "....지분법이익", 10, 10, 10, 10, 10, null)));
        sources = sources with { WiseReport = sources.WiseReport! with { IncomeStatement = income } };
        Assert.Equal(ExclusionReason.NonPositiveEbit, CompanyScreen.Evaluate(sources, null, 0).Excluded);
    }

    [Fact]
    public void Exclusions_NonPositiveInvestedCapital()
    {
        // No working capital and no fixed assets.
        var c = new Company("900120", "가상회사", CurrentAssets: 300m, Cash: 300m, Ppe: 0m);
        Assert.Equal(ExclusionReason.NonPositiveCapital, CompanyScreen.Evaluate(c.Sources(new DateOnly(2026, 12, 18)), null, 0).Excluded);
    }

    [Fact]
    public void Exclusions_NonPositiveEnterpriseValue()
    {
        // 1,000억 market cap, 5,000억 cash and no debt.
        var c = new Company("900130", "가상회사", CurrentAssets: 6_000m, Cash: 5_000m, ShortTermBorrowings: 0m, LongTermBorrowings: 0m);
        Assert.Equal(ExclusionReason.NonPositiveEnterpriseValue,
            CompanyScreen.Evaluate(c.Sources(new DateOnly(2026, 12, 18)), null, 0).Excluded);
    }

    [Fact]
    public void Exclusions_PriceThatCannotBeSettled()
    {
        var c = new Company("900140", "가상회사", Price: 50_000);
        var sources = c.Sources(new DateOnly(2026, 12, 18)) with
        {
            DaumQuote = new DaumQuote(60_000, c.CapKrw * 6 / 5, c.Shares, new DateOnly(2026, 12, 18)),
            YahooQuote = null
        };
        Assert.Equal(ExclusionReason.PriceUnresolved, CompanyScreen.Evaluate(sources, null, 0).Excluded);
    }

    [Fact]
    public void PreferredShares_AreNotRankedButTheirCapGoesIntoTheParentsEv()
    {
        var preferred = new ListedStock("900015", "가상전자우", "KOSPI", 30_000_000_000, 40_000, 0m, new DateOnly(2026, 12, 18));
        Assert.True(preferred.IsPreferred);
        Assert.Equal("900010", preferred.ParentCode);
        Assert.False(new ListedStock("0126Z0", "가상신규", "KOSDAQ", 1, 1, 0m, null).IsPreferred);
        Assert.Equal("0126Z0", new ListedStock("0126Z5", "가상신규우", "KOSDAQ", 1, 1, 0m, null).ParentCode);

        var c = new Company("900010", "가상전자");
        var without = CompanyScreen.Evaluate(c.Sources(new DateOnly(2026, 12, 18)), null, 0).Screened!;
        var with = CompanyScreen.Evaluate(c.Sources(new DateOnly(2026, 12, 18)), null, preferred.MarketCapKrw).Screened!;
        Assert.Equal(without.EnterpriseValueKrw + 30_000_000_000m, with.EnterpriseValueKrw);
        Assert.Equal(without.MarketCapKrw, with.MarketCapKrw);
    }
}
