namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>How a DART industry code (<c>induty_code</c>, 한국표준산업분류) is taken for the financial exclusion.</summary>
public enum IndustryClass
{
    /// <summary>Not in section K (금융 및 보험업).</summary>
    NonFinancial,

    /// <summary>In section K and not a holding company: left out of the ranking, like Naver's financial industries.</summary>
    Financial,

    /// <summary>A holding company code inside section K: kept (a non-financial holding is screened, with the holding adjustment).</summary>
    Holding,

    /// <summary>A code too short to tell a holding company from other finance (e.g. <c>649</c>). Settled by looking.</summary>
    Ambiguous,

    /// <summary>No code, or not digits.</summary>
    Unknown
}

/// <summary>
/// The financial industry table (docs/magic-formula-history.md, 3 point 7): section K of the Korean Standard
/// Industrial Classification is divisions 64 (금융업), 65 (보험 및 연금업) and 66 (금융 및 보험 관련 서비스업). A
/// holding company is classed inside 64 (<c>64992</c> 지주회사), and a non-financial holding stays in the ranking
/// as it does in today's screener; a financial holding goes out by its name (<c>금융지주</c>) and its unsplit
/// balance sheet. This table is a first cut: <c>mf-history fetch --dart-companies</c> lists every section-K code
/// next to Naver's industry and every company the two disagree on, and the table is settled from that report.
/// </summary>
public static class IndustryCodes
{
    public static readonly IReadOnlyList<string> FinancialDivisions = ["64", "65", "66"];

    /// <summary>Holding companies inside section K (KSIC: 64992 지주회사).</summary>
    public static readonly IReadOnlySet<string> HoldingCodes = new HashSet<string>(StringComparer.Ordinal) { "64992" };

    public static IndustryClass Classify(string? code)
    {
        code = code?.Trim();
        if (string.IsNullOrEmpty(code) || !code.All(char.IsAsciiDigit))
        {
            return IndustryClass.Unknown;
        }

        if (!FinancialDivisions.Any(d => code.StartsWith(d, StringComparison.Ordinal)))
        {
            return IndustryClass.NonFinancial;
        }

        if (HoldingCodes.Contains(code))
        {
            return IndustryClass.Holding;
        }

        // "649" or "6499" may be a holding company or other finance: cannot tell.
        return HoldingCodes.Any(h => h.Length > code.Length && h.StartsWith(code, StringComparison.Ordinal))
            ? IndustryClass.Ambiguous
            : IndustryClass.Financial;
    }

    /// <summary>
    /// Whether the rebuilt ranking would leave the company out as financial: the code says finance, or the name says
    /// financial holding (the same name rule as today's screener).
    /// </summary>
    public static bool ExcludedAsFinancial(string? code, string name) =>
        Classify(code) == IndustryClass.Financial || name.Contains("금융지주", StringComparison.Ordinal);
}
