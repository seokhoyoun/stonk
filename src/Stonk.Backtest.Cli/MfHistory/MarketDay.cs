using System.Globalization;
using System.Text.Json.Serialization;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// What one fetched day comes to, read from its two raw answers: closed or not, rows per market, and the
/// common shares at or above the market-cap line that day. Kept in <c>derived/market-days.json</c> so a
/// later run need not read every raw file again; it can always be rebuilt from <c>raw/</c>.
/// </summary>
/// <remarks>
/// The price answer has no share kind. The listed-items answer leaves preferred shares out (user guide),
/// so a KOSPI/KOSDAQ price row whose code is in that day's listed items, with a Korean ISIN (<c>KR7…</c>),
/// counts as a common share. A non-Korean ISIN is a foreign company, kept apart. A row at or above the line
/// that is not in the listed items is a preferred share when its code does not end in 0, else unknown.
/// </remarks>
public sealed class MarketDay
{
    /// <summary>Raise when the reading below changes: older summaries are then rebuilt from raw.</summary>
    public const int CurrentVersion = 1;

    /// <summary>The screener's line: common shares of 500 billion won or more (ScreenerSettings.MinMarketCapKrw).</summary>
    public const long MinMarketCapKrw = 500_000_000_000;

    /// <summary><see cref="Source"/> of a day read from the KRX daily trading files (<c>fetch --krx</c>).</summary>
    public const string SourceKrx = "krx";

    /// <summary>
    /// A converted KRX price row's mark of a Korean company (<c>Y</c>/<c>N</c>) where KRX gave no ISIN to tell it by
    /// (<see cref="KrxDailyFile.ToDataGo"/>). data.go.kr's rows never have it.
    /// </summary>
    public const string KrxKoreanField = "krxKorean";

    public int Version { get; init; } = CurrentVersion;

    /// <summary>Where the day's answers are: null for data.go.kr (<c>raw/datago/</c>), <see cref="SourceKrx"/> for <c>derived/krx/</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Source { get; init; }

    /// <summary>The price answer had no rows on a day old enough: the market was closed.</summary>
    public bool Closed { get; init; }

    public int KospiRows { get; init; }
    public int KosdaqRows { get; init; }

    /// <summary>KONEX rows: in the answer, left out of everything here (the screener reads KOSPI and KOSDAQ).</summary>
    public int KonexRows { get; init; }

    public int ListedRows { get; init; }

    /// <summary>KOSPI/KOSDAQ price rows whose code is not in the day's listed items (preferred shares, mostly).</summary>
    public int NotListed { get; init; }

    /// <summary>Korean common shares at or above the line: the companies counted in U.</summary>
    public string[] BigCommons { get; init; } = [];

    /// <summary>Foreign companies at or above the line; whether they belong is settled against Naver's list later.</summary>
    public string[] BigForeign { get; init; } = [];

    /// <summary>Codes at or above the line that are not in the listed items and end in 0 (kind unknown).</summary>
    public string[] BigUnknown { get; init; } = [];

    /// <summary>The two answers' size, uncompressed.</summary>
    public long RawBytes { get; init; }

    public int Rows => KospiRows + KosdaqRows;

    public static MarketDay ClosedDay(long rawBytes) => new() { Closed = true, RawBytes = rawBytes };

    /// <summary>Reads a trading day from its two answers.</summary>
    public static MarketDay Read(byte[] prices, byte[] listed)
    {
        var priceRows = DataGoRows.Read(prices);
        var listedRows = DataGoRows.Read(listed);

        // Listed items by short code (the guide shows "A000040") and by ISIN.
        var listedByCode = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var row in listedRows)
        {
            foreach (var field in new[] { "srtnCd", "isinCd" })
            {
                if (Normalize(row.GetValueOrDefault(field)) is { Length: > 0 } code)
                {
                    listedByCode.TryAdd(code, row);
                }
            }
        }

        int kospi = 0, kosdaq = 0, konex = 0, notListed = 0;
        var commons = new SortedSet<string>(StringComparer.Ordinal);
        var foreign = new SortedSet<string>(StringComparer.Ordinal);
        var unknown = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var row in priceRows)
        {
            switch (row.GetValueOrDefault("mrktCtg")?.Trim())
            {
                case "KOSPI":
                    kospi++;
                    break;
                case "KOSDAQ":
                    kosdaq++;
                    break;
                default:
                    konex++;
                    continue;
            }

            var code = Normalize(row.GetValueOrDefault("srtnCd"));
            var isin = row.GetValueOrDefault("isinCd")?.Trim() ?? string.Empty;
            var isListed = listedByCode.ContainsKey(code) || (isin.Length > 0 && listedByCode.ContainsKey(isin));
            if (!isListed)
            {
                notListed++;
            }

            if (Number(row.GetValueOrDefault("mrktTotAmt")) is not { } cap || cap < MinMarketCapKrw)
            {
                continue;
            }

            if (!isListed)
            {
                if (code.EndsWith('0'))
                {
                    unknown.Add(code);
                }
            }
            else if (isin.StartsWith("KR", StringComparison.Ordinal) || (isin.Length == 0 && row.GetValueOrDefault(KrxKoreanField) == "Y"))
            {
                commons.Add(code);
            }
            else
            {
                foreign.Add(code);
            }
        }

        return new MarketDay
        {
            KospiRows = kospi,
            KosdaqRows = kosdaq,
            KonexRows = konex,
            ListedRows = listedRows.Count,
            NotListed = notListed,
            BigCommons = [.. commons],
            BigForeign = [.. foreign],
            BigUnknown = [.. unknown],
            RawBytes = (long)prices.Length + listed.Length
        };
    }

    /// <summary>The KOSPI/KOSDAQ codes with a price in one price answer.</summary>
    public static HashSet<string> PricedCodes(byte[] prices) =>
        DataGoRows.Read(prices)
            .Where(r => r.GetValueOrDefault("mrktCtg")?.Trim() is "KOSPI" or "KOSDAQ")
            .Select(r => Normalize(r.GetValueOrDefault("srtnCd")))
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>A short code as the rest of the system writes it: <c>A005930</c> → <c>005930</c>.</summary>
    public static string Normalize(string? code)
    {
        code = code?.Trim() ?? string.Empty;
        return code.Length == 7 && code[0] == 'A' ? code[1..] : code;
    }

    /// <summary>Numbers may come as text or as JSON numbers, maybe with commas; empty or <c>-</c> means none.</summary>
    private static long? Number(string? text)
    {
        text = text?.Replace(",", string.Empty, StringComparison.Ordinal).Trim();
        return decimal.TryParse(text, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var value)
            ? (long)Math.Round(value)
            : null;
    }
}
