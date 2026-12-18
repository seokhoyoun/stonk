namespace Stonk.Screener.Formula;

/// <summary>A screened company with its place.</summary>
public sealed record RankedCompany(int Rank, int RocRank, int EyRank, ScreenedCompany Company)
{
    public int CombinedScore => RocRank + EyRank;
}

/// <summary>
/// The ranking: ROC rank (highest first) + EY rank (highest first), lowest sum first; ties
/// by higher EY, then by larger market cap, then by code so that the order never depends
/// on the order the sources answered in. Equal ROC (or EY) values share a rank
/// (1, 2, 2, 4).
/// </summary>
public static class Ranking
{
    public static IReadOnlyList<RankedCompany> Rank(IReadOnlyList<ScreenedCompany> companies)
    {
        var rocRanks = CompetitionRanks(companies, c => c.RocPercent);
        var eyRanks = CompetitionRanks(companies, c => c.EyPercent);

        return companies
            .Select(c => (Company: c, Roc: rocRanks[c.Stock.Code], Ey: eyRanks[c.Stock.Code]))
            .OrderBy(x => x.Roc + x.Ey)
            .ThenByDescending(x => x.Company.EyPercent)
            .ThenByDescending(x => x.Company.MarketCapKrw)
            .ThenBy(x => x.Company.Stock.Code, StringComparer.Ordinal)
            .Select((x, i) => new RankedCompany(i + 1, x.Roc, x.Ey, x.Company))
            .ToList();
    }

    /// <summary>Rank by value, highest first; equal values share the better rank.</summary>
    internal static Dictionary<string, int> CompetitionRanks(IReadOnlyList<ScreenedCompany> companies, Func<ScreenedCompany, decimal> value)
    {
        var ordered = companies.OrderByDescending(value).ThenBy(c => c.Stock.Code, StringComparer.Ordinal).ToList();
        var ranks = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < ordered.Count; i++)
        {
            ranks[ordered[i].Stock.Code] = i > 0 && value(ordered[i]) == value(ordered[i - 1])
                ? ranks[ordered[i - 1].Stock.Code]
                : i + 1;
        }

        return ranks;
    }
}
