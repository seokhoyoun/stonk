using System.Globalization;
using System.Text;
using Stonk.Screener.Formula;

namespace Stonk.Screener.Publishing;

/// <summary>
/// The day's report (Markdown): the outcome, how many companies each step kept, how much
/// each source answered, how the cross-checks settled, why companies were left out, the top
/// 30 and the full ranking. Written as <c>magic-formula-YYYY-MM-DD.md</c> into the report
/// folder (0750 / 0640), from where a separate unit uploads it.
/// </summary>
public static class ReportWriter
{
    public const int TopCount = 30;

    public const UnixFileMode ReportFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;

    public const UnixFileMode ReportFolderMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;

    public static string FileName(DateOnly date) => $"magic-formula-{date:yyyy-MM-dd}.md";

    public static async Task<string> WriteAsync(ScreenerResult result, string reportDirectory, CancellationToken ct)
    {
        if (!Directory.Exists(reportDirectory))
        {
            Directory.CreateDirectory(reportDirectory);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(reportDirectory, ReportFolderMode);
            }
        }

        var path = Path.Combine(reportDirectory, FileName(result.Date));
        var temp = $"{path}.tmp.{Environment.ProcessId}";
        try
        {
            await File.WriteAllTextAsync(temp, Render(result), new UTF8Encoding(false), ct).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temp, ReportFileMode);
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }

        return path;
    }

    public static string Render(ScreenerResult r)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine(inv, $"# 마법공식 성적표 {r.Date:yyyy-MM-dd}");
        sb.AppendLine();
        sb.AppendLine(inv, $"- 기준일: {r.Date:yyyy-MM-dd}");
        if (r.Forced)
        {
            sb.AppendLine("- 수동 강제 실행 (--force): 기준일은 가장 최근 거래일입니다");
        }

        sb.AppendLine(inv, $"- 만든 시각: {r.GeneratedAt:yyyy-MM-dd HH:mm} (한국 시간)");
        sb.AppendLine(inv, $"- 결과: {Outcome(r.Outcome)}");
        sb.AppendLine(inv, $"- 까닭: {r.Reason}");
        if (r.PreviousCount is { } prev)
        {
            sb.AppendLine(inv, $"- 그 전 피드의 종목 수: {prev}");
        }

        sb.AppendLine();
        sb.AppendLine("## 단계별 수");
        sb.AppendLine();
        sb.AppendLine("| 단계 | 수 |");
        sb.AppendLine("| --- | ---: |");
        sb.AppendLine(inv, $"| 목록의 주식 (보통주와 우선주) | {r.ListedShares} |");
        sb.AppendLine(inv, $"| 시가총액 기준 이상의 보통주 | {r.CommonAboveMinimum} |");
        sb.AppendLine(inv, $"| 금융·특수 업종을 뺀 계산 대상 | {r.Candidates} |");
        sb.AppendLine(inv, $"| 순위에 든 회사 | {r.Ranked.Count} |");
        sb.AppendLine();

        if (r.Coverage is { } c)
        {
            sb.AppendLine("## 소스별 응답");
            sb.AppendLine();
            sb.AppendLine("| 소스 | 응답한 회사 | 비율 |");
            sb.AppendLine("| --- | ---: | ---: |");
            Row(sb, "WiseReport (손익계산서·재무상태표)", c.WiseReport, c.Candidates);
            Row(sb, "다음 금융 (시세)", c.DaumQuote, c.Candidates);
            Row(sb, "다음 금융 (분기 영업이익)", c.DaumFinancials, c.Candidates);
            Row(sb, "Yahoo Finance (시세)", c.YahooQuote, c.Candidates);
            Row(sb, "Yahoo Finance (분기 재무)", c.YahooFundamentals, c.Candidates);
            sb.AppendLine();
        }

        var screened = r.Outcomes.Where(o => o.Screened is not null).Select(o => o.Screened!).ToList();
        if (screened.Count > 0)
        {
            sb.AppendLine("## 교차검증 (순위에 든 회사)");
            sb.AppendLine();
            sb.AppendLine("| 항목 | 결과 |");
            sb.AppendLine("| --- | --- |");
            sb.AppendLine(inv, $"| 주가 | {Count(screened, s => s.PriceResolution)} |");
            sb.AppendLine(inv, $"| 시가총액 | {Count(screened, s => s.MarketCapResolution)} |");
            sb.AppendLine(inv, $"| 영업이익 TTM, 같은 분기의 소스 수 | {string.Join(", ", screened.GroupBy(s => s.OperatingIncome.Used.Count).OrderByDescending(g => g.Key).Select(g => $"{g.Key}개 {g.Count()}"))} |");
            sb.AppendLine(inv, $"| 영업이익 TTM, 소스 간 차이 10% 넘음 | {screened.Count(s => s.OperatingIncome.Spread > 0.10m)} |");
            sb.AppendLine(inv, $"| 지주사 조정이 들어간 회사 | {screened.Count(s => s.HoldingAdjustmentKrw != 0)} |");
            sb.AppendLine(inv, $"| 매출액 안의 금융수익을 지주사가 아니라 빼지 않은 회사 | {screened.Count(s => s.IgnoredFinancialIncomeKrw != 0)} |");
            sb.AppendLine(inv, $"| 순운전자본 | {Count(screened, s => s.NetWorkingCapitalResolution)} |");
            sb.AppendLine(inv, $"| 유형자산 | {Count(screened, s => s.PropertyPlantAndEquipmentResolution)} |");
            sb.AppendLine(inv, $"| 순이자부담부채 | {Count(screened, s => s.NetDebtResolution)} |");
            sb.AppendLine(inv, $"| 비지배주주지분 | {Count(screened, s => s.NonControllingInterestResolution)} |");
            sb.AppendLine();
        }

        var excluded = r.Outcomes.Where(o => o.Excluded is not null).GroupBy(o => o.Excluded!.Value).OrderBy(g => g.Key).ToList();
        if (excluded.Count > 0)
        {
            sb.AppendLine("## 뺀 까닭");
            sb.AppendLine();
            sb.AppendLine("| 까닭 | 수 |");
            sb.AppendLine("| --- | ---: |");
            foreach (var g in excluded)
            {
                sb.AppendLine(inv, $"| {Reason(g.Key)} | {g.Count()} |");
            }

            sb.AppendLine();
        }

        if (r.Ranked.Count > 0)
        {
            sb.AppendLine(inv, $"## 상위 {Math.Min(TopCount, r.Ranked.Count)}");
            sb.AppendLine();
            Table(sb, r.Ranked.Take(TopCount));
            sb.AppendLine();
            sb.AppendLine("## 전체 순위");
            sb.AppendLine();
            Table(sb, r.Ranked);
        }

        return sb.ToString();
    }

    private static void Table(StringBuilder sb, IEnumerable<RankedCompany> rows)
    {
        var inv = CultureInfo.InvariantCulture;
        sb.AppendLine("| 순위 | 코드 | 이름 | 시장 | 업종 | ROC % | EY % | ROC 순위 | EY 순위 | 합 | 시가총액 (억 원) |");
        sb.AppendLine("| ---: | --- | --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |");
        foreach (var r in rows)
        {
            var c = r.Company;
            sb.AppendLine(inv,
                $"| {r.Rank} | {c.Stock.Code} | {Cell(c.Stock.Name)} | {c.Stock.Market} | {Cell(c.Sector ?? "")} | {c.RocPercent:0.00} | {c.EyPercent:0.00} | {r.RocRank} | {r.EyRank} | {r.CombinedScore} | {c.MarketCapKrw / 100_000_000:N0} |");
        }
    }

    private static string Cell(string text) => text.Replace("|", "/", StringComparison.Ordinal);

    private static void Row(StringBuilder sb, string name, int count, int of)
        => sb.AppendLine(CultureInfo.InvariantCulture, $"| {name} | {count} / {of} | {SourceCoverage.Share(count, of):P0} |");

    private static string Count<T>(IEnumerable<ScreenedCompany> companies, Func<ScreenedCompany, T> key) where T : Enum
        => string.Join(", ", companies.GroupBy(key).OrderBy(g => g.Key).Select(g => $"{Resolution(g.Key)} {g.Count()}"));

    private static string Resolution(Enum value) => value switch
    {
        PriceResolution.Agreed => "네이버·다음 일치",
        PriceResolution.NaverOnly => "네이버만",
        PriceResolution.TieBroken => "2% 넘게 어긋나 야후와의 중앙값",
        PriceResolution.Unresolved => "결정 못함",
        BalanceResolution.Averaged => "WiseReport·야후 평균",
        BalanceResolution.WiseReportOnlyNoYahoo => "야후 없음",
        BalanceResolution.WiseReportOnlyOtherQuarter => "야후가 다른 분기",
        BalanceResolution.WiseReportOnlyDiverged => "차이가 커서 WiseReport",
        _ => value.ToString()
    };

    private static string Outcome(ScreenerOutcome outcome) => outcome switch
    {
        ScreenerOutcome.Published => "피드를 새로 씀 (latest.json, history)",
        ScreenerOutcome.KeptNotTradingDay => "거래일이 아니거나 확인할 수 없어 피드를 그대로 둠",
        ScreenerOutcome.KeptTooEarly => "아직 장 마감 전이라 피드를 그대로 둠",
        ScreenerOutcome.KeptBadDay => "나쁜 날: 피드를 그대로 둠",
        _ => outcome.ToString()
    };

    private static string Reason(ExclusionReason reason) => reason switch
    {
        ExclusionReason.FinancialIndustry => "금융 업종 (은행·증권·보험·카드·창업투자·기타금융·금융지주)",
        ExclusionReason.SpecialVehicle => "스팩·리츠·인프라·신탁",
        ExclusionReason.NoStatements => "WiseReport 재무제표 없음",
        ExclusionReason.UnsplitBalanceSheet => "유동/비유동 미구분 재무상태표",
        ExclusionReason.MissingQuarters => "최근 4개 확정 분기 실적 누락",
        ExclusionReason.PriceUnresolved => "주가·시가총액 2% 넘게 어긋나고 야후로 결정 못함",
        ExclusionReason.NonPositiveEbit => "조정 EBIT <= 0",
        ExclusionReason.NonPositiveCapital => "투입유형자본 <= 0",
        ExclusionReason.NonPositiveEnterpriseValue => "EV <= 0",
        _ => reason.ToString()
    };
}
