using Stonk.Screener;
using Stonk.Screener.Formula;
using Stonk.Screener.Parsing;
using static Stonk.Tests.Screener.ScreenerFixtures;

namespace Stonk.Tests.Screener;

public sealed class SourceParserTests
{
    [Fact]
    public void Naver_MarketValuePage_KeepsSharesOnly()
    {
        var page = NaverParser.ParseMarketValuePage(NaverList(250,
            new NaverRow("900010", "가상전자", 1_200_000_000_000, 60_000, Ratio: "-1.25", TradedAt: "2026-12-18T15:30:00+09:00"),
            new NaverRow("900015", "가상전자우", 90_000_000_000, 45_000),
            new NaverRow("900990", "가상 200 ETF", 900_000_000_000, 30_000, EndType: "etf"),
            new NaverRow("90&x=1", "가상이상코드", 900_000_000_000, 30_000)), "KOSPI");

        Assert.Equal(250, page.TotalCount);
        Assert.Equal(4, page.RawCount);
        Assert.Equal(2, page.Stocks.Count);
        var first = page.Stocks[0];
        Assert.Equal(("900010", "가상전자", "KOSPI", 1_200_000_000_000L, 60_000L, -1.25m), (first.Code, first.Name, first.Market, first.MarketCapKrw, first.PriceKrw, first.ChangePercent));
        Assert.Equal(new DateOnly(2026, 12, 18), first.TradeDate);
        Assert.True(page.Stocks[1].IsPreferred);
    }

    [Fact]
    public void Naver_MarketValuePage_WithoutTheExpectedFields_IsAFormatError()
    {
        Assert.Throws<SourceFormatException>(() => NaverParser.ParseMarketValuePage("{\"stocks\":[]}", "KOSPI"));
        Assert.Throws<SourceFormatException>(() => NaverParser.ParseMarketValuePage("<html>blocked</html>", "KOSPI"));
    }

    [Fact]
    public void Naver_Industries()
    {
        var groups = NaverParser.ParseIndustryGroups(NaverIndustryGroups((301, "은행", 2), (278, "반도체와반도체장비", 1)));
        Assert.Equal([(301, "은행"), (278, "반도체와반도체장비")], groups.Select(g => (g.Number, g.Name)));

        var page = NaverParser.ParseIndustryPage(NaverIndustryPage(301, "은행", "900200", "900210"));
        Assert.Equal(["900200", "900210"], page.Codes);
        Assert.Equal(2, page.TotalCount);
    }

    [Fact]
    public void WiseReport_ConfirmedIfrsQuartersOnly_InKrw()
    {
        var labels = new[]
        {
            "2025/09<br />(IFRS연결)", "2025/12<br />(GAAP개별)", "2026/03<br />(IFRS연결)", "2026/06<br />(IFRS연결)",
            "2026/09<br />(IFRS연결)", "2026/12(E)<br />(IFRS연결)", "전분기대비<br />(QoQ)"
        };
        var s = WiseReportParser.Parse(WiseReport(labels,
            new WiseRow(WiseReportAccounts.OperatingIncome, "영업이익", 1.5m, 2m, 3m, 4m, 5.25m, 99m, 3m)));

        Assert.Equal([new QuarterEnd(2025, 9), new QuarterEnd(2026, 3), new QuarterEnd(2026, 6), new QuarterEnd(2026, 9)], s.Quarters);
        Assert.Equal(150_000_000m, s.Get(WiseReportAccounts.OperatingIncome, 0));
        Assert.Equal(525_000_000m, s.Get(WiseReportAccounts.OperatingIncome, 3));
        Assert.Equal(new QuarterEnd(2026, 9), s.Latest);
    }

    [Fact]
    public void WiseReport_RowsInAnotherUnit_AreIgnored()
    {
        var s = WiseReportParser.Parse(WiseReport(WiseLabels, 12, new WiseRow("120670", "발행주식수", 1, 1, 1, 1, 1)));
        Assert.Null(s.Get("120670", 0));
    }

    [Fact]
    public void WiseReport_EmptyAnswer_IsAFormatError()
    {
        Assert.Throws<SourceFormatException>(() => WiseReportParser.Parse(""));
        Assert.Throws<SourceFormatException>(() => WiseReportParser.Parse("{\"YYMM\":[]}"));
    }

    [Fact]
    public void WiseReport_PageKey()
    {
        const string html = "<script>\nvar param = {\n cmp_cd: '900010',\n encparam: 'QUJDREVGR0hJSktMTU5PUA=='\n};</script>";
        Assert.Equal("QUJDREVGR0hJSktMTU5PUA==", WiseReportParser.FindPageKey(html));
        Assert.Null(WiseReportParser.FindPageKey("<html></html>"));
    }

    [Fact]
    public void Daum_Quote()
    {
        var q = DaumParser.ParseQuote(DaumQuote(61_000m, 122_000_000_000_000m, 2_000_000_000, "20261218"));
        Assert.Equal((61_000L, 122_000_000_000_000L, 2_000_000_000L, new DateOnly(2026, 12, 18)),
            (q.PriceKrw, q.MarketCapKrw, q.ListedShares, q.TradeDate!.Value));
        Assert.Throws<SourceFormatException>(() => DaumParser.ParseQuote("{\"code\":404,\"message\":\"Not Found\"}"));
    }

    [Fact]
    public void Daum_QuarterlyOperatingIncome_ByTheQuartersLastMonth()
    {
        var q = DaumParser.ParseQuarterlyOperatingIncome(DaumFinancials(
            ("2026-09-01", 4e9m), ("2026-06-01", 3e9m), ("2026-03-01", null), ("2025-12-01", 1e9m)));
        Assert.Equal([new QuarterEnd(2025, 12), new QuarterEnd(2026, 6), new QuarterEnd(2026, 9)], q.Select(v => v.Quarter));
        Assert.Equal(4e9m, q[^1].ValueKrw);
    }

    [Fact]
    public void Yahoo_Fundamentals_KrwQuartersOnly()
    {
        var f = YahooParser.ParseFundamentals(YahooTimeseries(new()
        {
            ["OperatingIncome"] = [("2026-06-30", 3e9), ("2026-09-30", 4e9)],
            ["NetPPE"] = [("2026-09-30", 7e10)]
        }));
        Assert.Equal(4e9m, f.At("OperatingIncome", Q3));
        Assert.Equal(7e10m, f.At("NetPPE", Q3));
        Assert.Null(f.At("TotalDebt", Q3));

        var usd = YahooParser.ParseFundamentals(YahooTimeseries(new() { ["NetPPE"] = [("2026-09-30", 7e10)] }, currency: "USD"));
        Assert.Null(usd.At("NetPPE", Q3));
    }

    [Fact]
    public void Yahoo_Chart_PriceAndKoreanTradeDate()
    {
        var q = YahooParser.ParseChart(YahooChart(61_100m, new DateTimeOffset(2026, 12, 18, 6, 30, 0, TimeSpan.Zero)));
        Assert.Equal(61_100m, q.PriceKrw);
        Assert.Equal(new DateOnly(2026, 12, 18), q.TradeDate);
        Assert.Throws<SourceFormatException>(() => YahooParser.ParseChart(YahooChart(10m, DateTimeOffset.UnixEpoch, currency: "USD")));
        Assert.Equal("900010.KS", YahooParser.Symbol("900010", "KOSPI"));
        Assert.Equal("0126Z0.KQ", YahooParser.Symbol("0126Z0", "KOSDAQ"));
    }
}
