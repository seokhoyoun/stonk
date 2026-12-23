using System.Text.RegularExpressions;

namespace Stonk.Backtest.LongHistory;

/// <summary>What a KIND delisting reason means for the synthetic daily bars.</summary>
public enum DelistingOutcome
{
    /// <summary>The company failed: its shares went towards 0. A synthetic symbol is made.</summary>
    Failed,

    /// <summary>The holder kept some value (a merger, a move, a tender) or it was no common share: only counted.</summary>
    NotFailed,

    /// <summary>The words do not tell, or no rule matches: only counted, apart.</summary>
    Unknown
}

/// <summary>One line of the reason table.</summary>
/// <param name="Name">How the report names it.</param>
/// <param name="Pattern">A regular expression on the reason with every white space taken out.</param>
public sealed record DelistingReasonRule(DelistingOutcome Outcome, string Name, string Pattern);

/// <summary>
/// The one place that sorts KIND's 폐지사유 (docs/long-history.md 2.6). The first rule that matches wins. A row may name
/// several reasons ("자본전액잠식(2년) , 기타 등록취소"): one sign of failure makes it a failure, so those rules come before
/// the others; only 스팩, whose reasons use the same words (미제출), comes before them. To change the sorting, change
/// <see cref="Rules"/> and the document's table.
/// </summary>
public static partial class DelistingReasons
{
    public const string SpacName = "스팩";
    public const string PreferredName = "우선주 (종목코드 끝자리가 0이 아님)";
    public const string UnknownName = "목록에 없던 사유";

    public static readonly IReadOnlyList<DelistingReasonRule> Rules =
    [
        new(DelistingOutcome.NotFailed, SpacName, "스팩|기업인수목적|예비심사"),
        new(DelistingOutcome.Failed, "부도·파산", "부도|은행거래정지|당좌거래정지|파산"),
        new(DelistingOutcome.Failed, "감사의견 (거절·부적정·한정)", "의견거절|감사의견|부적정|범위제한|한정의견"),
        new(DelistingOutcome.Failed, "자본잠식·자기자본 미달", "잠식|자기자본"),
        new(DelistingOutcome.Failed, "회사정리·화의·회생 절차", "회사정리|화의|회생|법정관리"),
        new(DelistingOutcome.Failed, "영업 정지", "영업활동정지|영업의?정지"),
        new(DelistingOutcome.Failed, "매출·손실 기준", "매출액|사업손실|경상손실"),
        new(DelistingOutcome.Failed, "주가·시가총액 미달", "주가수준|액면가|시가총액"),
        new(DelistingOutcome.Failed, "거래량 미달", "거래량|거래실적"),
        new(DelistingOutcome.Failed, "보고서 미제출·공시 위반", "미제출|제출하지아니|불성실공시|공시의무"),
        new(DelistingOutcome.Failed, "상장폐지 기준 해당 (계속성·투명성 등)", "계속성|투명성|상장적격성|상장폐지기준"),
        new(DelistingOutcome.NotFailed, "합병", "합병"),
        new(DelistingOutcome.NotFailed, "완전자회사가 됨 (지주회사)", "완전자회사|지주회사"),
        new(DelistingOutcome.NotFailed, "시장 이전", "이전상장|^(한국)?(증권거래소|거래소|유가증권시장|유가증권|코스닥시장|코스닥|코스피)상장(\\(.*)?$"),
        new(DelistingOutcome.NotFailed, "자진 상장폐지", "신청에의한|상장폐지신청|자진"),
        new(DelistingOutcome.NotFailed, "펀드 해산·존속기간 만료", "해산|존속기간|존립기간|투자회사법|펀드"),
        new(DelistingOutcome.Unknown, "주식 분산 미달만", "주식분포|주식분산"),
        new(DelistingOutcome.Unknown, "기타 등록취소만", "기타등록취소"),
        new(DelistingOutcome.Unknown, "상장폐지 유예기간 종료", "유예기간"),
        new(DelistingOutcome.Unknown, "주된 영업의 양도", "영업의?양도")
    ];

    private static readonly IReadOnlyList<(DelistingReasonRule Rule, Regex Regex)> Compiled =
        [.. Rules.Select(r => (r, new Regex(r.Pattern, RegexOptions.CultureInvariant)))];

    /// <summary>
    /// The outcome of one row of KIND's list and the name it is counted under. The company name is only looked at for 스팩
    /// and is never written; a code not ending in 0 is a preferred share.
    /// </summary>
    public static (DelistingOutcome Outcome, string Name) Classify(string symbol, string companyName, string reason)
    {
        ArgumentException.ThrowIfNullOrEmpty(symbol);
        ArgumentNullException.ThrowIfNull(companyName);
        ArgumentNullException.ThrowIfNull(reason);
        if (companyName.Contains("스팩", StringComparison.Ordinal) || companyName.Contains("기업인수목적", StringComparison.Ordinal))
        {
            return (DelistingOutcome.NotFailed, SpacName);
        }

        if (symbol[^1] != '0')
        {
            return (DelistingOutcome.NotFailed, PreferredName);
        }

        var text = WhiteSpace().Replace(reason, string.Empty);
        foreach (var (rule, regex) in Compiled)
        {
            if (regex.IsMatch(text))
            {
                return (rule.Outcome, rule.Name);
            }
        }

        return (DelistingOutcome.Unknown, UnknownName);
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();
}
