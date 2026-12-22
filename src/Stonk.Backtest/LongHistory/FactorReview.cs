using System.Globalization;
using System.Text;

namespace Stonk.Backtest.LongHistory;

/// <summary>
/// One row of the factor review table (docs/long-history.md 5.3, docs/daily-base-search.md D1): a factor only Toss's ratio
/// has, or a gap beyond the day's price limit. Ratios only, no prices.
/// </summary>
/// <param name="Table"><see cref="FactorReview.TossOnlyTable"/> or <see cref="FactorReview.GapTable"/>.</param>
/// <param name="Part"><c>A</c> or <c>B</c>.</param>
/// <param name="Ratio">Toss's estimated factor, or for a gap the day's open ÷ (previous close × the table's factor): the factor that would close it.</param>
/// <param name="NearestCommon">The common split or merge ratio nearest to <paramref name="Ratio"/>.</param>
/// <param name="Distance"><c>|ratio ÷ nearest − 1|</c>.</param>
/// <param name="Class">What it most likely is (<see cref="FactorReview"/>'s class constants).</param>
public sealed record FactorReviewRow(string Table, string Part, string Symbol, DateOnly Date, decimal Ratio, decimal NearestCommon, decimal Distance, string Class);

/// <summary>The factor review of a build: the "Toss only" factors and the gaps beyond the day's price limit, by class.</summary>
/// <param name="ManualRows">Rows the manual factor file put in the table.</param>
/// <param name="ManualReplaced">Automatic rows of the same symbol and day those replaced.</param>
public sealed record FactorReview(
    IReadOnlyList<FactorReviewRow> TossOnly,
    IReadOnlyList<FactorReviewRow> GapsA,
    IReadOnlyList<FactorReviewRow> GapsB,
    int ManualRows,
    int ManualReplaced)
{
    public const string TossOnlyTable = "toss-only";
    public const string GapTable = "gap";

    /// <summary>The review table's file in the folder: for the research PC only (codes and dates), never for an issue.</summary>
    public const string File = "reports/factor-review.csv";

    public const string Header = "table,part,symbol,date,ratio,nearest_common,distance,class";

    /// <summary>Part B has a factor of the same symbol and day with another ratio.</summary>
    public const string SameDayOtherRatio = "same-day-other-ratio";

    /// <summary>Part B has a factor of the same symbol within <see cref="NearDays"/> days with the same ratio (2%): a date shift.</summary>
    public const string NearDay = "near-day";

    /// <summary>A symbol not listed today whose bars end within <see cref="LastDays"/> days (정리매매 has no limit).</summary>
    public const string LastDaysOfDelisted = "last-days";

    /// <summary>Within 2% of a common split or merge ratio: most likely a missed split or merge.</summary>
    public const string SplitRatio = "split-ratio";

    /// <summary>Not near a common ratio, below 1: rights, stock dividend, or a dividend in Toss's adjustment.</summary>
    public const string Below1 = "below-1";

    /// <summary>Not near a common ratio, above 1.</summary>
    public const string Above1 = "above-1";

    public const int NearDays = 7;
    public const int LastDays = 14;

    public static IReadOnlyList<string> Classes { get; } = [SplitRatio, SameDayOtherRatio, NearDay, LastDaysOfDelisted, Below1, Above1];

    public static string ClassName(string key) => key switch
    {
        SplitRatio => "흔한 분할·병합 비율 2% 안",
        SameDayOtherRatio => "구간 B에 같은 날 다른 비의 계수",
        NearDay => $"구간 B에 {NearDays}일 안 같은 비의 계수 (날 어긋남)",
        LastDaysOfDelisted => $"지금 상장 목록에 없고 마지막 일봉 {LastDays}일 안 (정리매매일 수 있음)",
        Below1 => "그 밖, 1 아래 (권리락·주식배당·배당 반영일 수 있음)",
        Above1 => "그 밖, 1 위",
        _ => key
    };

    /// <summary>"split-ratio 3, below-1 2" (classes with none left out), or "없음".</summary>
    public static string CountsByClass(IEnumerable<FactorReviewRow> rows)
    {
        var counts = rows.GroupBy(r => r.Class).ToDictionary(g => g.Key, g => g.Count());
        var parts = Classes.Where(counts.ContainsKey).Select(c => $"{c} {counts[c]}").ToList();
        return parts.Count == 0 ? "없음" : string.Join(", ", parts);
    }

    /// <summary>The class of a ratio with no other clue.</summary>
    public static string ByRatio(decimal ratio) =>
        LongDailyBuild.NearestCommon(ratio).Distance <= LongDailyBuild.SnapTolerance ? SplitRatio : ratio < 1m ? Below1 : Above1;

    public static FactorReviewRow Row(string table, string part, string symbol, DateOnly date, decimal ratio, string? cls = null)
    {
        var (common, distance) = LongDailyBuild.NearestCommon(ratio);
        return new FactorReviewRow(table, part, symbol, date, ratio, common, distance, cls ?? ByRatio(ratio));
    }

    /// <summary>The CSV: Toss-only rows then gaps, each by date then code. Same rows, same bytes.</summary>
    public byte[] ToCsv()
    {
        var b = new StringBuilder(Header).Append('\n');
        foreach (var r in TossOnly.Concat(GapsA).Concat(GapsB)
                     .OrderBy(r => r.Table == TossOnlyTable ? 0 : 1).ThenBy(r => r.Date).ThenBy(r => r.Symbol, StringComparer.Ordinal))
        {
            b.Append(CultureInfo.InvariantCulture,
                $"{r.Table},{r.Part},{r.Symbol},{r.Date:yyyy-MM-dd},{Math.Round(r.Ratio, 6, MidpointRounding.ToEven)},{r.NearestCommon},{Math.Round(r.Distance, 6, MidpointRounding.ToEven)},{r.Class}\n");
        }

        return new UTF8Encoding(false).GetBytes(b.ToString());
    }
}
