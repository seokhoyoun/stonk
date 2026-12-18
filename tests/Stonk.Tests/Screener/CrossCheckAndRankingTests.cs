using Stonk.Screener;
using Stonk.Screener.Formula;
using static Stonk.Tests.Screener.ScreenerFixtures;

namespace Stonk.Tests.Screener;

public sealed class CrossCheckAndRankingTests
{
    [Fact]
    public void Median_OfOneTwoAndThreeValues()
    {
        Assert.Equal(7m, CrossCheck.Median([7m]));
        Assert.Equal(15m, CrossCheck.Median([10m, 20m]));
        Assert.Equal(20m, CrossCheck.Median([30m, 10m, 20m]));
    }

    [Fact]
    public void Price_WithinTwoPercent_KeepsNaver()
    {
        Assert.Equal((100_000m, PriceResolution.Agreed), CrossCheck.ResolvePrice(100_000m, 101_500m, 90_000m));
        // Exactly 2% apart still agrees.
        Assert.Equal((100_000m, PriceResolution.Agreed), CrossCheck.ResolvePrice(100_000m, 98_000m, null));
    }

    [Fact]
    public void Price_MoreThanTwoPercentApart_TakesTheMedianWithYahoo()
    {
        Assert.Equal((103_000m, PriceResolution.TieBroken), CrossCheck.ResolvePrice(100_000m, 110_000m, 103_000m));
        Assert.Equal((100_000m, PriceResolution.TieBroken), CrossCheck.ResolvePrice(100_000m, 110_000m, 95_000m));
        Assert.Equal((110_000m, PriceResolution.TieBroken), CrossCheck.ResolvePrice(100_000m, 110_000m, 120_000m));
    }

    [Fact]
    public void Price_ApartWithoutYahoo_IsUnresolved()
        => Assert.Equal((null, PriceResolution.Unresolved), CrossCheck.ResolvePrice(100_000m, 103_000m, null));

    [Fact]
    public void Price_WithoutDaum_IsNaversAlone()
        => Assert.Equal((100_000m, PriceResolution.NaverOnly), CrossCheck.ResolvePrice(100_000m, null, 50_000m));

    private static List<QuarterValue> Series(params (int Y, int M, decimal V)[] points)
        => points.Select(p => new QuarterValue(new QuarterEnd(p.Y, p.M), p.V)).ToList();

    private static readonly List<QuarterValue> FourToSeptember = Series((2025, 12, 10), (2026, 3, 20), (2026, 6, 30), (2026, 9, 40));

    [Fact]
    public void TrailingFour_SumsFourConsecutiveQuartersEndingAtTheQuarter()
        => Assert.Equal(100m, CrossCheck.TrailingFour(FourToSeptember, Q3));

    [Fact]
    public void TrailingFour_IsNullWhenAQuarterIsMissing()
        => Assert.Null(CrossCheck.TrailingFour(Series((2025, 12, 10), (2026, 6, 30), (2026, 9, 40)), Q3));

    [Fact]
    public void TrailingFour_IsNullWhenTheSourcesLatestQuarterIsAnotherOne()
    {
        // Older: ends in June.
        Assert.Null(CrossCheck.TrailingFour(Series((2025, 9, 1), (2025, 12, 10), (2026, 3, 20), (2026, 6, 30)), Q3));
        // Newer: already has December; its four do not end in September, so it is not used.
        Assert.Null(CrossCheck.TrailingFour([.. FourToSeptember, new QuarterValue(new QuarterEnd(2026, 12), 50)], Q3));
    }

    [Fact]
    public void TrailingOperatingIncome_IsTheMedianOfTheSourcesEndingOnTheSameQuarter()
    {
        var three = CrossCheck.TrailingOperatingIncome(Q3,
        [
            ("WiseReport", FourToSeptember),
            ("Daum", Series((2025, 12, 10), (2026, 3, 20), (2026, 6, 30), (2026, 9, 60))),   // 120
            ("Yahoo", Series((2025, 12, 10), (2026, 3, 20), (2026, 6, 30), (2026, 9, 45)))   // 105
        ])!;
        Assert.Equal(105m, three.MedianKrw);
        Assert.Equal(3, three.Used.Count);

        var sameQuarterOnly = CrossCheck.TrailingOperatingIncome(Q3,
        [
            ("WiseReport", FourToSeptember),                                                  // 100
            ("Daum", Series((2025, 9, 99), (2025, 12, 99), (2026, 3, 99), (2026, 6, 99))),     // ends in June: not used
            ("Yahoo", Series((2025, 12, 10), (2026, 3, 20), (2026, 6, 30), (2026, 9, 60)))    // 120
        ])!;
        Assert.Equal(110m, sameQuarterOnly.MedianKrw);
        Assert.Equal(["WiseReport", "Yahoo"], sameQuarterOnly.Used.Select(u => u.Source));

        var none = CrossCheck.TrailingOperatingIncome(Q3, [("Daum", null), ("Yahoo", [])]);
        Assert.Null(none);
    }

    [Fact]
    public void Balance_SameQuarterAndClose_IsAveraged()
    {
        Assert.Equal((105m * 1e9m, BalanceResolution.Averaged), CrossCheck.ResolveBalance(100m * 1e9m, 110m * 1e9m, true));
    }

    [Fact]
    public void Balance_SameQuarterButFarApart_IsWiseReports()
        => Assert.Equal((100m * 1e9m, BalanceResolution.WiseReportOnlyDiverged), CrossCheck.ResolveBalance(100m * 1e9m, 150m * 1e9m, true));

    [Fact]
    public void Balance_SmallFiguresWithinOneBillion_AreAveraged()
        => Assert.Equal((0.5m * 1e9m, BalanceResolution.Averaged), CrossCheck.ResolveBalance(0m, 1e9m, true));

    [Fact]
    public void Balance_YahooAtAnotherQuarter_IsNeverMixedIn()
        => Assert.Equal((100m, BalanceResolution.WiseReportOnlyOtherQuarter), CrossCheck.ResolveBalance(100m, 100m, false));

    [Fact]
    public void Balance_WithoutYahoo_IsWiseReports()
        => Assert.Equal((100m, BalanceResolution.WiseReportOnlyNoYahoo), CrossCheck.ResolveBalance(100m, null, true));

    [Fact]
    public void CompanyScreen_BalanceFromYahooAtAnOlderLatestQuarter_IsNotAveraged()
    {
        var c = new Company("900010", "가상전자", Ppe: 2_000m);
        var sources = c.Sources(new DateOnly(2026, 12, 18));
        // Yahoo's latest balance sheet is June, with very different numbers for June.
        var yahoo = Stonk.Screener.Parsing.YahooParser.ParseFundamentals(YahooTimeseries(new()
        {
            ["CurrentAssets"] = [("2026-06-30", 9e12)],
            ["NetPPE"] = [("2026-06-30", 9e12)]
        }));
        sources = sources with { YahooFundamentals = yahoo };

        var s = CompanyScreen.Evaluate(sources, null, 0).Screened!;
        Assert.Equal(BalanceResolution.WiseReportOnlyOtherQuarter, s.PropertyPlantAndEquipmentResolution);
        Assert.Equal(2_000m * 1e8m, s.PropertyPlantAndEquipmentKrw);
        // Without Yahoo's operating income, two sources remain for the trailing figure.
        Assert.Equal(2, s.OperatingIncome.Used.Count);
    }

    private static ScreenedCompany Screened(string code, decimal roc, decimal ey, long cap)
        => new(new ListedStock(code, "가상" + code, "KOSPI", cap, 10_000, 0m, null), null, 10_000, PriceResolution.Agreed,
            cap, PriceResolution.Agreed, 0, new TtmResult(Q3, 1, [new TtmCandidate("WiseReport", 1)]), 0, 1, 1,
            BalanceResolution.Averaged, 1, BalanceResolution.Averaged, 1, 0, BalanceResolution.Averaged, 0,
            BalanceResolution.Averaged, 1, 1, roc, ey);

    [Fact]
    public void Ranking_IsRocRankPlusEyRank_LowestFirst()
    {
        var ranked = Ranking.Rank(
        [
            Screened("900010", roc: 50, ey: 5, cap: 1),   // roc 1, ey 3 → 4
            Screened("900020", roc: 30, ey: 20, cap: 1),  // roc 2, ey 1 → 3
            Screened("900030", roc: 10, ey: 10, cap: 1)   // roc 3, ey 2 → 5
        ]);

        Assert.Equal(["900020", "900010", "900030"], ranked.Select(r => r.Company.Stock.Code));
        Assert.Equal([1, 2, 3], ranked.Select(r => r.Rank));
        Assert.Equal((2, 1, 3), (ranked[0].RocRank, ranked[0].EyRank, ranked[0].CombinedScore));
    }

    [Fact]
    public void Ranking_TieOnTheSum_GoesToHigherEyThenLargerCapThenCode()
    {
        var ranked = Ranking.Rank(
        [
            Screened("900010", roc: 40, ey: 10, cap: 5),  // roc 1, ey 2 → 3
            Screened("900020", roc: 30, ey: 20, cap: 1),  // roc 2, ey 1 → 3, higher EY → first
            Screened("900030", roc: 5, ey: 1, cap: 1)
        ]);
        Assert.Equal(["900020", "900010", "900030"], ranked.Select(r => r.Company.Stock.Code));

        // Same sum and the same EY: larger market cap first, then the code.
        var tied = Ranking.Rank(
        [
            Screened("900010", roc: 10, ey: 10, cap: 5),
            Screened("900030", roc: 10, ey: 10, cap: 9),
            Screened("900020", roc: 10, ey: 10, cap: 9)
        ]);
        Assert.Equal(["900020", "900030", "900010"], tied.Select(r => r.Company.Stock.Code));
        Assert.All(tied, r => Assert.Equal((1, 1), (r.RocRank, r.EyRank)));
        Assert.Equal([1, 2, 3], tied.Select(r => r.Rank));
    }

    [Fact]
    public void Ranking_EqualValuesShareARank()
    {
        var ranks = Ranking.CompetitionRanks(
        [
            Screened("900010", roc: 30, ey: 1, cap: 1),
            Screened("900020", roc: 20, ey: 1, cap: 1),
            Screened("900030", roc: 20, ey: 1, cap: 1),
            Screened("900040", roc: 10, ey: 1, cap: 1)
        ], c => c.RocPercent);

        Assert.Equal(1, ranks["900010"]);
        Assert.Equal(2, ranks["900020"]);
        Assert.Equal(2, ranks["900030"]);
        Assert.Equal(4, ranks["900040"]);
    }
}
