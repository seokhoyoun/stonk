namespace Stonk.Screener.Formula;

/// <summary>
/// The WiseReport account codes (<c>ACCODE</c>) the formula reads. Names are WiseReport's.
/// </summary>
public static class WiseReportAccounts
{
    // Income statement (rpt=0)
    public const string OperatingIncome = "201370";              // 영업이익
    public const string EquityMethodIncomeInRevenue = "200220";  // 매출액 > 지분법이익 (지주사)
    public const string FinancialIncomeInRevenue = "200230";     // 매출액 > 금융수익 (지주사)
    public const string EquityMethodLossInCost = "200700";       // 매출원가 > 지분법손실 (지주사)

    // Balance sheet (rpt=1): current assets
    public const string CurrentAssets = "112830";                // 유동자산
    public const string CashAndEquivalents = "190650";           // 현금및현금성자산
    public const string ShortTermFinancialAssets = "113090";     // 단기금융자산
    public const string FvplAssetsCurrent = "114490";            // 당기손익-공정가치측정금융자산
    public const string FvociAssetsCurrent = "114520";           // 기타포괄손익-공정가치측정금융자산
    public const string AmortizedSecuritiesCurrent = "114530";   // 상각후원가측정유가증권
    public const string AmortizedFinancialAssetsCurrent = "114540"; // 상각후원가측정금융자산
    public const string HeldForSaleAssets = "113920";            // 매각예정비유동자산및처분자산

    // Current liabilities
    public const string CurrentLiabilities = "131580";           // 유동부채
    public const string ShortTermBonds = "190930";               // 단기사채
    public const string ShortTermBorrowings = "131650";          // 단기차입금
    public const string CurrentPortionOfLongTermDebt = "190940"; // 유동성장기부채
    public const string FvplLiabilitiesCurrent = "115180";       // 당기손익-공정가치측정금융부채
    public const string AmortizedLiabilitiesCurrent = "115190";  // 상각후원가측정금융부채
    public const string CurrentFinancialLiabilities = "190960";  // 유동금융부채
    public const string HeldForSaleLiabilities = "132600";       // 매각예정으로분류된처분자산에포함된부채

    // Non-current assets
    public const string PropertyPlantAndEquipment = "110020";    // 유형자산
    public const string LongTermReceivables = "111930";          // 장기매출채권및기타채권
    public const string OtherNonCurrentAssets = "112360";        // 기타비유동자산

    // Non-current liabilities: interest-bearing
    public const string Bonds = "190710";                        // 사채
    public const string LongTermBorrowings = "190760";           // 장기차입금
    public const string FvplLiabilitiesNonCurrent = "115330";    // 당기손익-공정가치측정금융부채
    public const string AmortizedLiabilitiesNonCurrent = "115340"; // 상각후원가측정금융부채
    public const string NonCurrentFinancialLiabilities = "190770"; // 비유동금융부채

    // Non-current liabilities: not interest-bearing (deferred tax left out, like on the asset side)
    public const string LongTermPayables = "130600";             // 장기매입채무및기타채무
    public const string EmployeeBenefitProvisionsNonCurrent = "130880"; // 비유동종업원급여충당부채
    public const string LongTermProvisions = "131000";           // 장기충당부채
    public const string LongTermIncomeTaxPayable = "190840";     // 장기당기법인세부채
    public const string ContractLiabilitiesNonCurrent = "115460"; // 계약부채
    public const string RefundLiabilitiesNonCurrent = "115470";  // 반품(환불)부채
    public const string EmissionLiabilitiesNonCurrent = "115480"; // 배출부채
    public const string OtherNonCurrentLiabilities = "131120";   // 기타비유동부채

    // Equity
    public const string NonControllingInterest = "120620";       // 비지배주주지분

    /// <summary>Cash and short-term financial assets: idle money, not operating capital.</summary>
    public static readonly string[] CashLike =
    [
        CashAndEquivalents, ShortTermFinancialAssets, FvplAssetsCurrent, FvociAssetsCurrent,
        AmortizedSecuritiesCurrent, AmortizedFinancialAssetsCurrent
    ];

    /// <summary>Interest-bearing liabilities due within a year.</summary>
    public static readonly string[] CurrentInterestBearing =
    [
        ShortTermBonds, ShortTermBorrowings, CurrentPortionOfLongTermDebt, FvplLiabilitiesCurrent,
        AmortizedLiabilitiesCurrent, CurrentFinancialLiabilities
    ];

    /// <summary>Interest-bearing liabilities due later.</summary>
    public static readonly string[] NonCurrentInterestBearing =
    [
        Bonds, LongTermBorrowings, FvplLiabilitiesNonCurrent, AmortizedLiabilitiesNonCurrent,
        NonCurrentFinancialLiabilities
    ];

    /// <summary>Non-current liabilities that carry no interest.</summary>
    public static readonly string[] NonCurrentNonInterestBearing =
    [
        LongTermPayables, EmployeeBenefitProvisionsNonCurrent, LongTermProvisions, LongTermIncomeTaxPayable,
        ContractLiabilitiesNonCurrent, RefundLiabilitiesNonCurrent, EmissionLiabilitiesNonCurrent,
        OtherNonCurrentLiabilities
    ];
}
