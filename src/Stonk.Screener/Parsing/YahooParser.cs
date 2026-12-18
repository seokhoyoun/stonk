using System.Globalization;
using System.Text.Json;

namespace Stonk.Screener.Parsing;

/// <summary>
/// Reads Yahoo Finance: the quarterly fundamentals
/// (<c>/ws/fundamentals-timeseries/v1/finance/timeseries/{symbol}</c>) and the last price
/// (<c>/v8/finance/chart/{symbol}</c>). Korean shares are <c>{code}.KS</c> (KOSPI) and
/// <c>{code}.KQ</c> (KOSDAQ). Only KRW figures are taken.
/// </summary>
public static class YahooParser
{
    /// <summary>The quarterly types asked for, without the "quarterly" prefix.</summary>
    public static readonly IReadOnlyList<string> FundamentalTypes =
    [
        "OperatingIncome",
        "CurrentAssets",
        "CurrentLiabilities",
        "CurrentDebt",
        "CashCashEquivalentsAndShortTermInvestments",
        "NetPPE",
        "TotalDebt",
        "MinorityInterest"
    ];

    public static string Symbol(string code, string market) => code + (market == "KOSDAQ" ? ".KQ" : ".KS");

    public static YahooFundamentals ParseFundamentals(string json)
    {
        using var doc = NaverParser.Parse(json, "Yahoo fundamentals");
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("timeseries", out var ts) || ts.ValueKind != JsonValueKind.Object
            || !ts.TryGetProperty("result", out var results) || results.ValueKind != JsonValueKind.Array)
        {
            throw new SourceFormatException("Yahoo fundamentals have no 'timeseries.result' array.");
        }

        var series = new Dictionary<string, IReadOnlyList<QuarterValue>>(StringComparer.Ordinal);
        foreach (var r in results.EnumerateArray())
        {
            if (!r.TryGetProperty("meta", out var meta) || !meta.TryGetProperty("type", out var typeArr)
                || typeArr.ValueKind != JsonValueKind.Array || typeArr.GetArrayLength() == 0
                || typeArr[0].GetString() is not { } fullType
                || !fullType.StartsWith("quarterly", StringComparison.Ordinal)
                || !r.TryGetProperty(fullType, out var points) || points.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            List<QuarterValue> values = [];
            foreach (var p in points.EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.Object
                    || NaverParser.Str(p, "currencyCode") != "KRW"
                    || NaverParser.Str(p, "periodType") != "3M"
                    || NaverParser.Str(p, "asOfDate") is not { } dateText
                    || !DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    || !p.TryGetProperty("reportedValue", out var rv)
                    || !rv.TryGetProperty("raw", out var raw) || raw.ValueKind != JsonValueKind.Number
                    || !raw.TryGetDouble(out var amount) || double.IsNaN(amount) || double.IsInfinity(amount))
                {
                    continue;
                }

                values.Add(new QuarterValue(new QuarterEnd(date.Year, date.Month), decimal.Round((decimal)amount, 0)));
            }

            values.Sort((a, b) => a.Quarter.CompareTo(b.Quarter));
            series[fullType["quarterly".Length..]] = values;
        }

        return new YahooFundamentals(series);
    }

    public static YahooQuote ParseChart(string json)
    {
        using var doc = NaverParser.Parse(json, "Yahoo chart");
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("chart", out var chart)
            || !chart.TryGetProperty("result", out var results) || results.ValueKind != JsonValueKind.Array
            || results.GetArrayLength() == 0
            || !results[0].TryGetProperty("meta", out var meta))
        {
            throw new SourceFormatException("Yahoo chart has no 'chart.result[0].meta'.");
        }

        if (NaverParser.Str(meta, "currency") != "KRW"
            || !meta.TryGetProperty("regularMarketPrice", out var priceEl) || !priceEl.TryGetDecimal(out var price)
            || price <= 0)
        {
            throw new SourceFormatException("Yahoo chart has no positive KRW 'regularMarketPrice'.");
        }

        DateOnly? tradeDate = null;
        if (meta.TryGetProperty("regularMarketTime", out var t) && t.TryGetInt64(out var unix))
        {
            tradeDate = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(unix).ToOffset(TimeSpan.FromHours(9)).DateTime);
        }

        return new YahooQuote(price, tradeDate);
    }
}
