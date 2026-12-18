using System.Globalization;
using Stonk.Screener.Parsing;

namespace Stonk.Screener.Sources;

/// <summary>
/// The real sources over <see cref="PoliteHttp"/>: Naver's mobile stock pages, WiseReport,
/// Daum Finance and Yahoo Finance. None of these is an official interface; they can change
/// or refuse this server without notice, and then a call returns null (or throws
/// <see cref="SourceUnavailableException"/> for the lists), and the run keeps the old feed.
/// </summary>
public sealed class HttpScreenerSources(PoliteHttp http, TimeProvider? time = null) : IScreenerSources
{
    private const int NaverPageSize = 100;
    private const int MaxListPages = 60;

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async Task<IReadOnlyList<ListedStock>> GetListedStocksAsync(string market, CancellationToken ct)
    {
        List<ListedStock> all = [];
        var seen = 0;
        for (var page = 1; page <= MaxListPages; page++)
        {
            var uri = new Uri($"https://m.stock.naver.com/api/stocks/marketValue/{market}?page={page}&pageSize={NaverPageSize}");
            var text = await http.GetAsync(uri, null, ct).ConfigureAwait(false)
                ?? throw new SourceUnavailableException($"Naver's {market} market-cap list did not answer (page {page}).");
            NaverParser.ListPage parsed;
            try
            {
                parsed = NaverParser.ParseMarketValuePage(text.Body, market);
            }
            catch (SourceFormatException ex)
            {
                throw new SourceUnavailableException($"Naver's {market} market-cap list changed shape: {ex.Message}", ex);
            }

            all.AddRange(parsed.Stocks);
            seen += parsed.RawCount;
            if (parsed.RawCount == 0 || seen >= parsed.TotalCount)
            {
                return all;
            }
        }

        throw new SourceUnavailableException($"Naver's {market} market-cap list did not end within {MaxListPages} pages.");
    }

    public async Task<IReadOnlyDictionary<string, string>> GetIndustriesAsync(CancellationToken ct)
    {
        var groupsText = await http.GetAsync(new Uri("https://m.stock.naver.com/api/stocks/industry?page=1&pageSize=100"), null, ct)
            .ConfigureAwait(false) ?? throw new SourceUnavailableException("Naver's industry groups did not answer.");
        IReadOnlyList<NaverParser.IndustryGroup> groups;
        try
        {
            groups = NaverParser.ParseIndustryGroups(groupsText.Body);
        }
        catch (SourceFormatException ex)
        {
            throw new SourceUnavailableException($"Naver's industry groups changed shape: {ex.Message}", ex);
        }

        if (groups.Count == 0)
        {
            throw new SourceUnavailableException("Naver listed no industry groups.");
        }

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            var seen = 0;
            for (var page = 1; page <= MaxListPages; page++)
            {
                var uri = new Uri($"https://m.stock.naver.com/api/stocks/industry/{group.Number}?page={page}&pageSize={NaverPageSize}");
                var text = await http.GetAsync(uri, null, ct).ConfigureAwait(false)
                    ?? throw new SourceUnavailableException($"Naver's industry '{group.Name}' did not answer.");
                NaverParser.IndustryPage parsed;
                try
                {
                    parsed = NaverParser.ParseIndustryPage(text.Body);
                }
                catch (SourceFormatException ex)
                {
                    throw new SourceUnavailableException($"Naver's industry '{group.Name}' changed shape: {ex.Message}", ex);
                }

                foreach (var code in parsed.Codes)
                {
                    result[code] = group.Name;
                }

                seen += parsed.RawCount;
                if (parsed.RawCount == 0 || seen >= parsed.TotalCount)
                {
                    break;
                }
            }
        }

        return result;
    }

    public async Task<WiseReportFinancials?> GetWiseReportAsync(string code, CancellationToken ct)
    {
        // The company page hands out a key and a session cookie; its data requests need both.
        var pageUri = $"https://navercomp.wisereport.co.kr/v2/company/c1030001.aspx?cmp_cd={code}&cn=";
        var page = await http.GetAsync(new Uri(pageUri), null, ct).ConfigureAwait(false);
        if (page is null || WiseReportParser.FindPageKey(page.Body) is not { } key)
        {
            return null;
        }

        var headers = new Dictionary<string, string>
        {
            ["Referer"] = pageUri,
            ["X-Requested-With"] = "XMLHttpRequest"
        };
        if (page.Cookies.Count > 0)
        {
            headers["Cookie"] = string.Join("; ", page.Cookies);
        }

        WiseReportStatement? income = null;
        WiseReportStatement? balance = null;
        foreach (var rpt in new[] { 0, 1 })
        {
            var uri = new Uri("https://navercomp.wisereport.co.kr/v2/company/cF3002.aspx"
                + $"?cmp_cd={code}&frq=1&rpt={rpt}&finGubun=MAIN&frqTyp=1&cn=&encparam={Uri.EscapeDataString(key)}");
            var text = await http.GetAsync(uri, headers, ct).ConfigureAwait(false);
            if (text is null)
            {
                return null;
            }

            try
            {
                var statement = WiseReportParser.Parse(text.Body);
                if (rpt == 0)
                {
                    income = statement;
                }
                else
                {
                    balance = statement;
                }
            }
            catch (SourceFormatException)
            {
                return null;
            }
        }

        return new WiseReportFinancials(income!, balance!);
    }

    public async Task<DaumQuote?> GetDaumQuoteAsync(string code, CancellationToken ct)
    {
        var text = await http.GetAsync(
            new Uri($"https://finance.daum.net/api/quotes/A{code}?summary=false&changeStatistics=false"),
            DaumHeaders(code), ct).ConfigureAwait(false);
        return text is null ? null : Try(() => DaumParser.ParseQuote(text.Body));
    }

    public async Task<IReadOnlyList<QuarterValue>?> GetDaumOperatingIncomeAsync(string code, CancellationToken ct)
    {
        var text = await http.GetAsync(new Uri($"https://finance.daum.net/api/quote/A{code}/financials"), DaumHeaders(code), ct)
            .ConfigureAwait(false);
        return text is null ? null : Try(() => DaumParser.ParseQuarterlyOperatingIncome(text.Body));
    }

    public async Task<YahooQuote?> GetYahooQuoteAsync(string code, string market, CancellationToken ct)
    {
        var symbol = YahooParser.Symbol(code, market);
        var text = await http.GetAsync(new Uri($"https://query1.finance.yahoo.com/v8/finance/chart/{symbol}?range=5d&interval=1d"), null, ct)
            .ConfigureAwait(false);
        return text is null ? null : Try(() => YahooParser.ParseChart(text.Body));
    }

    public async Task<YahooFundamentals?> GetYahooFundamentalsAsync(string code, string market, CancellationToken ct)
    {
        var symbol = YahooParser.Symbol(code, market);
        var now = _time.GetUtcNow().ToUnixTimeSeconds();
        var from = now - (long)TimeSpan.FromDays(800).TotalSeconds;
        var types = string.Join(",", YahooParser.FundamentalTypes.Select(t => "quarterly" + t));
        var uri = new Uri("https://query1.finance.yahoo.com/ws/fundamentals-timeseries/v1/finance/timeseries/"
            + $"{symbol}?symbol={symbol}&type={types}"
            + $"&period1={from.ToString(CultureInfo.InvariantCulture)}&period2={now.ToString(CultureInfo.InvariantCulture)}");
        var text = await http.GetAsync(uri, null, ct).ConfigureAwait(false);
        return text is null ? null : Try(() => YahooParser.ParseFundamentals(text.Body));
    }

    private static Dictionary<string, string> DaumHeaders(string code) => new()
    {
        ["Referer"] = $"https://finance.daum.net/quotes/A{code}"
    };

    private static T? Try<T>(Func<T> parse) where T : class
    {
        try
        {
            return parse();
        }
        catch (SourceFormatException)
        {
            return null;
        }
    }
}
