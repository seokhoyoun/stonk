using System.Globalization;
using System.Text;
using System.Text.Json;
using Stonk.Screener;
using Stonk.Screener.Formula;
using Stonk.Screener.Parsing;
using Stonk.Screener.Sources;

namespace Stonk.Tests.Screener;

/// <summary>
/// Hand-written answers in the shape of the real pages (Naver, WiseReport, Daum, Yahoo),
/// with made-up companies and numbers. Nothing here was captured from a real site.
/// </summary>
internal static class ScreenerFixtures
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static readonly QuarterEnd Q3 = new(2026, 9);

    /// <summary>The five confirmed quarters and one estimate, as WiseReport labels them.</summary>
    public static readonly string[] WiseLabels =
    [
        "2025/09<br />(IFRS연결)", "2025/12<br />(IFRS연결)", "2026/03<br />(IFRS연결)", "2026/06<br />(IFRS연결)",
        "2026/09<br />(IFRS연결)", "2026/12(E)<br />(IFRS연결)", "전분기대비<br />(QoQ)", "전년동기대비<br />(YoY)"
    ];

    public sealed record NaverRow(
        string Code, string Name, long Cap, long Price, string EndType = "stock", string Ratio = "0.50",
        string TradedAt = "2026-12-18T16:00:05+09:00", string Exchange = "KOSPI");

    public static string NaverList(int totalCount, params NaverRow[] rows)
    {
        var stocks = rows.Select(r => new Dictionary<string, object?>
        {
            ["stockType"] = "domestic",
            ["stockEndType"] = r.EndType,
            ["itemCode"] = r.Code,
            ["reutersCode"] = r.Code,
            ["stockName"] = r.Name,
            ["sosok"] = r.Exchange == "KOSPI" ? "0" : "1",
            ["closePrice"] = r.Price.ToString("N0", Inv),
            ["fluctuationsRatio"] = r.Ratio,
            ["localTradedAt"] = r.TradedAt,
            ["marketValue"] = (r.Cap / 100_000_000).ToString("N0", Inv),
            ["marketStatus"] = "CLOSE",
            ["stockExchangeType"] = new Dictionary<string, object?> { ["code"] = r.Exchange == "KOSPI" ? "KS" : "KQ", ["name"] = r.Exchange },
            ["marketValueRaw"] = r.Cap.ToString(Inv),
            ["closePriceRaw"] = r.Price.ToString(Inv)
        });
        return Json(new Dictionary<string, object?>
        {
            ["stockListSortType"] = "MARKET_VALUE",
            ["stockListCategoryType"] = "KOSPI",
            ["stocks"] = stocks,
            ["totalCount"] = totalCount,
            ["page"] = 1,
            ["pageSize"] = 100,
            ["marketStatus"] = "CLOSE"
        });
    }

    public static string NaverIndustryGroups(params (int No, string Name, int Count)[] groups)
        => Json(new Dictionary<string, object?>
        {
            ["stockListSortType"] = "INDUSTRY",
            ["groups"] = groups.Select(g => new Dictionary<string, object?>
            {
                ["no"] = g.No, ["name"] = g.Name, ["totalCount"] = g.Count, ["changeRate"] = "1.20",
                ["riseCount"] = 1, ["fallCount"] = 0, ["steadyCount"] = 0
            }),
            ["totalCount"] = groups.Length,
            ["page"] = 1,
            ["pageSize"] = 100
        });

    public static string NaverIndustryPage(int no, string name, params string[] codes)
        => Json(new Dictionary<string, object?>
        {
            ["stockListSortType"] = "INDUSTRY",
            ["stocks"] = codes.Select(c => new Dictionary<string, object?>
            {
                ["stockType"] = "domestic", ["stockEndType"] = "stock", ["itemCode"] = c, ["stockName"] = "가상" + c
            }),
            ["groupInfo"] = new Dictionary<string, object?> { ["no"] = no, ["name"] = name, ["totalCount"] = codes.Length },
            ["totalCount"] = codes.Length,
            ["page"] = 1,
            ["pageSize"] = 100
        });

    /// <summary>One WiseReport row: account code, values in 억원 for the columns of <see cref="WiseLabels"/>.</summary>
    public sealed record WiseRow(string Code, string Name, params decimal?[] Values);

    public static string WiseReport(string[] labels, params WiseRow[] rows)
        => WiseReport(labels, WiseReportParser.HundredMillionUnit, rows);

    public static string WiseReport(string[] labels, int unit, params WiseRow[] rows)
    {
        var data = rows.Select(r =>
        {
            var row = new Dictionary<string, object?>
            {
                ["ACKIND"] = "A", ["ACCODE"] = r.Code, ["ACC_NM"] = r.Name, ["LVL"] = 1, ["GRP_TYP"] = 1,
                ["UNT_TYP"] = unit, ["P_ACCODE"] = null
            };
            for (var i = 0; i < labels.Length; i++)
            {
                row["DATA" + (i + 1)] = i < r.Values.Length ? r.Values[i] : null;
            }

            row["QOQ"] = 1.5;
            return row;
        });
        return Json(new Dictionary<string, object?>
        {
            ["YYMM"] = labels,
            ["DATA"] = data,
            ["FIN"] = "IFRS연결",
            ["FRQ"] = "분기"
        });
    }

    public static string DaumQuote(decimal price, decimal cap, long shares, string tradeDate = "20261218")
        => Json(new Dictionary<string, object?>
        {
            ["symbolCode"] = "A900000", ["name"] = "가상회사", ["market"] = "KOSPI",
            ["tradePrice"] = price, ["marketCap"] = cap, ["listedShareCount"] = shares,
            ["date"] = $"{tradeDate[..4]}-{tradeDate[4..6]}-{tradeDate[6..]}", ["tradeDate"] = tradeDate, ["tradeTime"] = "160000",
            ["currency"] = "KRW"
        });

    public static string DaumFinancials(params (string Date, decimal? OperatingProfit)[] quarters)
        => Json(new Dictionary<string, object?>
        {
            ["code"] = 200,
            ["message"] = "OK",
            ["data"] = new Dictionary<string, object?>
            {
                ["QUARTER"] = quarters.Select(q => new Dictionary<string, object?>
                {
                    ["date"] = q.Date, ["sales"] = 1_000_000_000m, ["operatingProfit"] = q.OperatingProfit, ["netIncome"] = 1m
                }),
                ["YEAR"] = Array.Empty<object>()
            }
        });

    public static string YahooTimeseries(Dictionary<string, (string Date, double Value)[]> series, string currency = "KRW")
        => Json(new Dictionary<string, object?>
        {
            ["timeseries"] = new Dictionary<string, object?>
            {
                ["result"] = series.Select(kv => new Dictionary<string, object?>
                {
                    ["meta"] = new Dictionary<string, object?> { ["symbol"] = new[] { "900000.KS" }, ["type"] = new[] { "quarterly" + kv.Key } },
                    ["timestamp"] = kv.Value.Select(_ => 1790726400L),
                    ["quarterly" + kv.Key] = kv.Value.Select(p => new Dictionary<string, object?>
                    {
                        ["dataId"] = 1, ["asOfDate"] = p.Date, ["periodType"] = "3M", ["currencyCode"] = currency,
                        ["reportedValue"] = new Dictionary<string, object?> { ["raw"] = p.Value, ["fmt"] = "x" }
                    })
                }),
                ["error"] = null
            }
        });

    public static string YahooChart(decimal price, DateTimeOffset tradedAt, string currency = "KRW")
        => Json(new Dictionary<string, object?>
        {
            ["chart"] = new Dictionary<string, object?>
            {
                ["result"] = new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["meta"] = new Dictionary<string, object?>
                        {
                            ["currency"] = currency, ["symbol"] = "900000.KS", ["regularMarketPrice"] = price,
                            ["regularMarketTime"] = tradedAt.ToUnixTimeSeconds(), ["gmtoffset"] = 32400, ["timezone"] = "KST"
                        }
                    }
                },
                ["error"] = null
            }
        });

    private static string Json(object value)
        => Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(value));

    // ---------------------------------------------------------------------------------
    // A made-up company, from which every source's answer is built through the parsers.
    // ---------------------------------------------------------------------------------

    /// <summary>
    /// A company in 억원: four quarters of operating income ending 2026-09, a simple
    /// balance sheet, a price and a share count. All sources agree unless told otherwise.
    /// </summary>
    public sealed record Company(
        string Code,
        string Name,
        decimal QuarterlyOperatingIncome = 100m,
        decimal CurrentAssets = 1_000m,
        decimal Cash = 300m,
        decimal CurrentLiabilities = 500m,
        decimal ShortTermBorrowings = 100m,
        decimal Ppe = 2_000m,
        decimal LongTermBorrowings = 400m,
        decimal Nci = 0m,
        long Price = 50_000,
        long Shares = 2_000_000,
        string Market = "KOSPI")
    {
        public long CapKrw => Price * Shares;

        public ListedStock Listed(DateOnly tradeDate)
            => new(Code, Name, Market, CapKrw, Price, 0.5m, tradeDate);

        public WiseReportFinancials WiseReport()
        {
            var op = QuarterlyOperatingIncome;
            var income = WiseReportParser.Parse(ScreenerFixtures.WiseReport(WiseLabels,
                new WiseRow(WiseReportAccounts.OperatingIncome, "영업이익", op, op, op, op, op, op * 2)));
            decimal?[] At(decimal v) => [v, v, v, v, v, null];
            var balance = WiseReportParser.Parse(ScreenerFixtures.WiseReport(WiseLabels,
                new WiseRow(WiseReportAccounts.CurrentAssets, "유동자산", At(CurrentAssets)),
                new WiseRow(WiseReportAccounts.CashAndEquivalents, "....현금및현금성자산", At(Cash)),
                new WiseRow(WiseReportAccounts.CurrentLiabilities, "유동부채", At(CurrentLiabilities)),
                new WiseRow(WiseReportAccounts.ShortTermBorrowings, "....단기차입금", At(ShortTermBorrowings)),
                new WiseRow(WiseReportAccounts.PropertyPlantAndEquipment, "....유형자산", At(Ppe)),
                new WiseRow(WiseReportAccounts.LongTermBorrowings, "....장기차입금", At(LongTermBorrowings)),
                new WiseRow(WiseReportAccounts.NonControllingInterest, "비지배주주지분", At(Nci))));
            return new WiseReportFinancials(income, balance);
        }

        public IReadOnlyList<QuarterValue> DaumIncome()
            => DaumParser.ParseQuarterlyOperatingIncome(DaumFinancials(
                ("2026-09-01", QuarterlyOperatingIncome * 1e8m), ("2026-06-01", QuarterlyOperatingIncome * 1e8m),
                ("2026-03-01", QuarterlyOperatingIncome * 1e8m), ("2025-12-01", QuarterlyOperatingIncome * 1e8m)));

        public DaumQuote Daum(string tradeDate = "20261218")
            => DaumParser.ParseQuote(DaumQuote(Price, CapKrw, Shares, tradeDate));

        public YahooFundamentals YahooFundamentals()
        {
            (string, double)[] At(decimal v) => [("2026-06-30", (double)(v * 1e8m)), ("2026-09-30", (double)(v * 1e8m))];
            var op = (double)(QuarterlyOperatingIncome * 1e8m);
            return YahooParser.ParseFundamentals(YahooTimeseries(new Dictionary<string, (string, double)[]>
            {
                ["OperatingIncome"] = [("2025-12-31", op), ("2026-03-31", op), ("2026-06-30", op), ("2026-09-30", op)],
                ["CurrentAssets"] = At(CurrentAssets),
                ["CurrentLiabilities"] = At(CurrentLiabilities),
                ["CurrentDebt"] = At(ShortTermBorrowings),
                ["CashCashEquivalentsAndShortTermInvestments"] = At(Cash),
                ["NetPPE"] = At(Ppe),
                ["TotalDebt"] = At(ShortTermBorrowings + LongTermBorrowings),
                ["MinorityInterest"] = At(Nci)
            }));
        }

        public YahooQuote Yahoo(DateOnly tradeDate)
            => YahooParser.ParseChart(YahooChart(Price, new DateTimeOffset(tradeDate.ToDateTime(new TimeOnly(15, 30)), TimeSpan.FromHours(9))));

        public CompanySources Sources(DateOnly tradeDate)
            => new(Listed(tradeDate), WiseReport(), Daum(), DaumIncome(), Yahoo(tradeDate), YahooFundamentals());
    }
}

/// <summary>
/// Sources from a list of made-up companies. Each part can be switched off or replaced to
/// play a source that fails or disagrees.
/// </summary>
internal sealed class FakeSources : IScreenerSources
{
    public List<ScreenerFixtures.Company> Companies { get; } = [];
    public List<ListedStock> ExtraListed { get; } = [];
    public Dictionary<string, string> Industries { get; } = new(StringComparer.Ordinal);
    public DateOnly TradeDate { get; set; } = new(2026, 12, 18);
    public string DaumTradeDate { get; set; } = "20261218";
    public bool ListFails { get; set; }
    public bool IndustriesFail { get; set; }
    public Func<string, bool> WiseReportAnswers { get; set; } = _ => true;
    public Func<string, bool> DaumAnswers { get; set; } = _ => true;
    public Func<string, bool> YahooAnswers { get; set; } = _ => true;
    public int Calls;

    public Task<IReadOnlyList<ListedStock>> GetListedStocksAsync(string market, CancellationToken ct)
    {
        Interlocked.Increment(ref Calls);
        if (ListFails)
        {
            throw new SourceUnavailableException($"Naver's {market} market-cap list did not answer (page 1).");
        }

        IReadOnlyList<ListedStock> list = Companies.Where(c => c.Market == market).Select(c => c.Listed(TradeDate))
            .Concat(ExtraListed.Where(s => s.Market == market)).ToList();
        return Task.FromResult(list);
    }

    public Task<IReadOnlyDictionary<string, string>> GetIndustriesAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref Calls);
        if (IndustriesFail)
        {
            throw new SourceUnavailableException("Naver's industry groups did not answer.");
        }

        return Task.FromResult<IReadOnlyDictionary<string, string>>(Industries);
    }

    public Task<WiseReportFinancials?> GetWiseReportAsync(string code, CancellationToken ct)
        => Task.FromResult(WiseReportAnswers(code) ? Find(code)?.WiseReport() : null);

    public Task<DaumQuote?> GetDaumQuoteAsync(string code, CancellationToken ct)
        => Task.FromResult(DaumAnswers(code) ? Find(code)?.Daum(DaumTradeDate) : null);

    public Task<IReadOnlyList<QuarterValue>?> GetDaumOperatingIncomeAsync(string code, CancellationToken ct)
        => Task.FromResult(DaumAnswers(code) ? Find(code)?.DaumIncome() : null);

    public Task<YahooQuote?> GetYahooQuoteAsync(string code, string market, CancellationToken ct)
        => Task.FromResult(YahooAnswers(code) ? Find(code)?.Yahoo(TradeDate) : null);

    public Task<YahooFundamentals?> GetYahooFundamentalsAsync(string code, string market, CancellationToken ct)
        => Task.FromResult(YahooAnswers(code) ? Find(code)?.YahooFundamentals() : null);

    private ScreenerFixtures.Company? Find(string code) => Companies.FirstOrDefault(c => c.Code == code);

    /// <summary><paramref name="count"/> made-up companies, each above the minimum market cap, with varied figures.</summary>
    public static FakeSources WithCompanies(int count)
    {
        var fake = new FakeSources();
        for (var i = 0; i < count; i++)
        {
            fake.Companies.Add(new ScreenerFixtures.Company(
                Code: (910000 + i * 10).ToString(CultureInfo.InvariantCulture),
                Name: $"가상기업{i:D3}",
                QuarterlyOperatingIncome: 50m + i * 3,
                Ppe: 1_500m + (i * 37 % 900),
                Price: 30_000 + i * 250,
                Shares: 20_000_000 + i * 10_000,
                Market: i % 3 == 0 ? "KOSDAQ" : "KOSPI"));
        }

        return fake;
    }
}
