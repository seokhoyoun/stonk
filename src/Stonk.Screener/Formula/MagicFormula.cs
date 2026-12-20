namespace Stonk.Screener.Formula;

/// <summary>
/// The pieces of the classic magic formula (Selffund BoardID=4196, issue #28), all in KRW.
/// </summary>
public static class MagicFormula
{
    /// <summary>NWC = max(0, operating current assets − operating current liabilities).</summary>
    public static decimal NetWorkingCapital(decimal operatingCurrentAssets, decimal operatingCurrentLiabilities)
        => Math.Max(0m, operatingCurrentAssets - operatingCurrentLiabilities);

    /// <summary>
    /// Net fixed assets = (PP&amp;E + long-term receivables + other non-current assets)
    /// − non-interest-bearing non-current liabilities. Intangibles, investments and deferred
    /// tax are not in it.
    /// </summary>
    public static decimal NetFixedAssets(
        decimal propertyPlantAndEquipment,
        decimal longTermReceivables,
        decimal otherNonCurrentAssets,
        decimal nonInterestBearingNonCurrentLiabilities)
        => propertyPlantAndEquipment + longTermReceivables + otherNonCurrentAssets - nonInterestBearingNonCurrentLiabilities;

    /// <summary>Invested tangible capital = NWC + net fixed assets.</summary>
    public static decimal InvestedTangibleCapital(decimal netWorkingCapital, decimal netFixedAssets)
        => netWorkingCapital + netFixedAssets;

    /// <summary>
    /// EV = market cap (common + preferred) + non-controlling interest + net interest-bearing
    /// debt (debt − cash and short-term financial assets; negative when cash is larger).
    /// </summary>
    public static decimal EnterpriseValue(
        decimal commonMarketCap,
        decimal preferredMarketCap,
        decimal nonControllingInterest,
        decimal netInterestBearingDebt)
        => commonMarketCap + preferredMarketCap + nonControllingInterest + netInterestBearingDebt;

    /// <summary>ROC (%) = EBIT / invested tangible capital × 100.</summary>
    public static decimal ReturnOnCapitalPercent(decimal ebit, decimal investedTangibleCapital)
        => investedTangibleCapital == 0 ? 0 : ebit / investedTangibleCapital * 100m;

    /// <summary>EY (%) = EBIT / EV × 100.</summary>
    public static decimal EarningsYieldPercent(decimal ebit, decimal enterpriseValue)
        => enterpriseValue == 0 ? 0 : ebit / enterpriseValue * 100m;

    /// <summary>
    /// The holding-company adjustment over the same four quarters: equity-method income
    /// and financial income booked inside revenue come off, an equity-method loss booked
    /// inside cost of sales goes back on. The caller passes zero financial income for a
    /// company that is not a holding company (<see cref="IsHoldingCompany"/>).
    /// </summary>
    public static decimal HoldingCompanyAdjustment(
        decimal equityMethodIncomeInRevenue,
        decimal financialIncomeInRevenue,
        decimal equityMethodLossInCost)
        => -equityMethodIncomeInRevenue - financialIncomeInRevenue + equityMethodLossInCost;

    /// <summary>
    /// Whether the company is a holding company for the adjustment: it is in the holding-company
    /// table by stock code (<see cref="HoldingCompanyList"/>: the Fair Trade Commission's list and
    /// holding companies in fact, such as a group's parent that is just under the legal bar), or
    /// WiseReport books an equity-method line inside revenue or cost of sales in the four quarters,
    /// or the name says so (<c>홀딩스</c>, <c>지주</c>). Financial income inside revenue comes off only
    /// for a holding company. WiseReport sometimes files a non-holding company's financial income
    /// (non-operating in its statements) under revenue for a few quarters; taking that off shrank
    /// the EBIT of an operating company (a shipbuilder, stonk#56).
    /// </summary>
    public static bool IsHoldingCompany(string code, string name, bool booksEquityMethodInRevenueOrCost)
        => HoldingCompanyList.Find(code) is not null
           || booksEquityMethodInRevenueOrCost
           || name.Contains("홀딩스", StringComparison.Ordinal)
           || name.Contains("지주", StringComparison.Ordinal);
}

/// <summary>The balance-sheet figures from WiseReport at one quarter, in KRW.</summary>
public sealed record WiseReportBalance(
    QuarterEnd Quarter,
    decimal OperatingCurrentAssets,
    decimal OperatingCurrentLiabilities,
    decimal PropertyPlantAndEquipment,
    decimal LongTermReceivables,
    decimal OtherNonCurrentAssets,
    decimal NonInterestBearingNonCurrentLiabilities,
    decimal InterestBearingDebt,
    decimal CashLike,
    decimal NonControllingInterest)
{
    public decimal NetWorkingCapital => MagicFormula.NetWorkingCapital(OperatingCurrentAssets, OperatingCurrentLiabilities);

    public decimal NetInterestBearingDebt => InterestBearingDebt - CashLike;

    /// <summary>
    /// The figures at the latest confirmed quarter, or null when the balance sheet does not
    /// split current from non-current (financial-company statements): then the formula
    /// cannot be applied.
    /// </summary>
    public static WiseReportBalance? From(WiseReportStatement balanceSheet)
    {
        if (balanceSheet.Latest is not { } quarter)
        {
            return null;
        }

        var i = balanceSheet.Quarters.Count - 1;
        var currentAssets = balanceSheet.Get(WiseReportAccounts.CurrentAssets, i);
        var currentLiabilities = balanceSheet.Get(WiseReportAccounts.CurrentLiabilities, i);
        if (currentAssets is null || currentLiabilities is null)
        {
            return null;
        }

        decimal Sum(IEnumerable<string> codes) => codes.Sum(c => balanceSheet.Get(c, i) ?? 0m);
        decimal One(string code) => balanceSheet.Get(code, i) ?? 0m;

        var cashLike = Sum(WiseReportAccounts.CashLike);
        var currentDebt = Sum(WiseReportAccounts.CurrentInterestBearing);
        return new WiseReportBalance(
            quarter,
            OperatingCurrentAssets: currentAssets.Value - cashLike - One(WiseReportAccounts.HeldForSaleAssets),
            OperatingCurrentLiabilities: currentLiabilities.Value - currentDebt - One(WiseReportAccounts.HeldForSaleLiabilities),
            PropertyPlantAndEquipment: One(WiseReportAccounts.PropertyPlantAndEquipment),
            LongTermReceivables: One(WiseReportAccounts.LongTermReceivables),
            OtherNonCurrentAssets: One(WiseReportAccounts.OtherNonCurrentAssets),
            NonInterestBearingNonCurrentLiabilities: Sum(WiseReportAccounts.NonCurrentNonInterestBearing),
            InterestBearingDebt: currentDebt + Sum(WiseReportAccounts.NonCurrentInterestBearing),
            CashLike: cashLike,
            NonControllingInterest: One(WiseReportAccounts.NonControllingInterest));
    }
}

/// <summary>
/// The same four figures from Yahoo at one quarter, each null when Yahoo lacks a piece:
/// NWC = max(0, (CurrentAssets − CashCashEquivalentsAndShortTermInvestments) −
/// (CurrentLiabilities − CurrentDebt)); PP&amp;E = NetPPE; net debt = TotalDebt −
/// CashCashEquivalentsAndShortTermInvestments; NCI = MinorityInterest.
/// </summary>
public sealed record YahooBalance(
    decimal? NetWorkingCapital,
    decimal? PropertyPlantAndEquipment,
    decimal? NetInterestBearingDebt,
    decimal? NonControllingInterest)
{
    public static YahooBalance At(YahooFundamentals fundamentals, QuarterEnd quarter)
    {
        var ca = fundamentals.At("CurrentAssets", quarter);
        var cl = fundamentals.At("CurrentLiabilities", quarter);
        var cd = fundamentals.At("CurrentDebt", quarter);
        var cash = fundamentals.At("CashCashEquivalentsAndShortTermInvestments", quarter);
        var debt = fundamentals.At("TotalDebt", quarter);

        decimal? nwc = ca is not null && cl is not null && cash is not null
            ? MagicFormula.NetWorkingCapital(ca.Value - cash.Value, cl.Value - (cd ?? 0m))
            : null;
        decimal? netDebt = debt is not null && cash is not null ? debt.Value - cash.Value : null;
        return new YahooBalance(nwc, fundamentals.At("NetPPE", quarter), netDebt, fundamentals.At("MinorityInterest", quarter));
    }
}
