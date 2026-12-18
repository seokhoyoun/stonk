namespace Stonk.Screener.Formula;

/// <summary>Why a company is not in the ranking.</summary>
public enum ExclusionReason
{
    /// <summary>Bank, securities, insurance, card, venture capital, other finance, financial holding.</summary>
    FinancialIndustry,

    /// <summary>SPAC, REIT, infrastructure fund, trust company.</summary>
    SpecialVehicle,

    /// <summary>WiseReport gave no statements.</summary>
    NoStatements,

    /// <summary>The balance sheet does not split current from non-current.</summary>
    UnsplitBalanceSheet,

    /// <summary>Fewer than four confirmed quarters of operating income.</summary>
    MissingQuarters,

    /// <summary>Naver and Daum disagree on the price or market cap by more than 2% and Yahoo cannot break the tie.</summary>
    PriceUnresolved,

    /// <summary>Adjusted EBIT &lt;= 0.</summary>
    NonPositiveEbit,

    /// <summary>Invested tangible capital &lt;= 0.</summary>
    NonPositiveCapital,

    /// <summary>EV &lt;= 0.</summary>
    NonPositiveEnterpriseValue
}

/// <summary>The industry and name rules that keep financial and special companies out.</summary>
public static class Exclusions
{
    /// <summary>Naver's industry names for financial companies (issue #28's list).</summary>
    public static readonly IReadOnlySet<string> FinancialIndustries = new HashSet<string>(StringComparer.Ordinal)
    {
        "은행", "증권", "손해보험", "생명보험", "카드", "창업투자", "기타금융", "금융지주"
    };

    public static bool IsFinancialIndustry(string? industryName)
        => industryName is not null && FinancialIndustries.Contains(industryName.Trim());

    /// <summary>
    /// SPACs (스팩, 기업인수목적), REITs (…리츠), infrastructure funds (…인프라), trust companies
    /// (…신탁).
    /// Suffixes, not substrings, so that an industrial company with 인프라 inside its name stays.
    /// </summary>
    public static bool IsSpecialVehicle(string name)
    {
        var n = name.Replace(" ", "", StringComparison.Ordinal);
        return n.Contains("스팩", StringComparison.Ordinal)
            || n.Contains("기업인수목적", StringComparison.Ordinal)
            || n.EndsWith("리츠", StringComparison.Ordinal)
            || n.EndsWith("인프라", StringComparison.Ordinal)
            || n.EndsWith("신탁", StringComparison.Ordinal);
    }

    /// <summary>The reason, if any, from industry and name alone (before any statement is read).</summary>
    public static ExclusionReason? ByIndustryOrName(string? industryName, string name)
    {
        // A financial holding company is financial whatever industry the list puts it in.
        if (IsFinancialIndustry(industryName) || name.Contains("금융지주", StringComparison.Ordinal))
        {
            return ExclusionReason.FinancialIndustry;
        }

        return IsSpecialVehicle(name) ? ExclusionReason.SpecialVehicle : null;
    }
}
