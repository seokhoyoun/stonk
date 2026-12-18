namespace Stonk.Screener;

/// <summary>A quarter, named by the year and month its books close (e.g. 2026-09).</summary>
public readonly record struct QuarterEnd(int Year, int Month) : IComparable<QuarterEnd>
{
    public int CompareTo(QuarterEnd other) => (Year * 12 + Month).CompareTo(other.Year * 12 + other.Month);

    /// <summary>The quarter three months earlier.</summary>
    public QuarterEnd Previous()
    {
        var index = Year * 12 + (Month - 1) - 3;
        return new QuarterEnd(index / 12, index % 12 + 1);
    }

    public static bool operator <(QuarterEnd left, QuarterEnd right) => left.CompareTo(right) < 0;
    public static bool operator >(QuarterEnd left, QuarterEnd right) => left.CompareTo(right) > 0;
    public static bool operator <=(QuarterEnd left, QuarterEnd right) => left.CompareTo(right) <= 0;
    public static bool operator >=(QuarterEnd left, QuarterEnd right) => left.CompareTo(right) >= 0;

    public override string ToString() => $"{Year:D4}-{Month:D2}";
}

/// <summary>One quarter's figure from one source, in KRW.</summary>
public sealed record QuarterValue(QuarterEnd Quarter, decimal ValueKrw);

/// <summary>
/// One listed share from the market-cap list (Naver): common or preferred. Prices and
/// caps in KRW. <see cref="TradeDate"/> is the Korean date of its last trade.
/// </summary>
public sealed record ListedStock(
    string Code,
    string Name,
    string Market,
    long MarketCapKrw,
    long PriceKrw,
    decimal? ChangePercent,
    DateOnly? TradeDate)
{
    /// <summary>
    /// KRX short codes end in 0 for the common share; a preferred share of the same
    /// company shares the first five characters (005930 / 005935, 0126Z0 / 0126Z5).
    /// </summary>
    public bool IsPreferred => Code.Length == 6 && Code[5] != '0';

    /// <summary>The common share this share belongs to (itself for a common share).</summary>
    public string ParentCode => Code.Length == 6 ? string.Concat(Code.AsSpan(0, 5), "0") : Code;
}

/// <summary>The quote from Daum: price, common market cap, listed shares, trade date.</summary>
public sealed record DaumQuote(long PriceKrw, long MarketCapKrw, long ListedShares, DateOnly? TradeDate);

/// <summary>The last price Yahoo has and the Korean date it traded.</summary>
public sealed record YahooQuote(decimal PriceKrw, DateOnly? TradeDate);

/// <summary>
/// The figures of a K-IFRS statement from WiseReport. Quarters are the confirmed ones
/// only (estimates, marked "(E)", are left out), oldest first; values are KRW and line
/// up with <see cref="Quarters"/>, null where WiseReport shows nothing.
/// </summary>
public sealed record WiseReportStatement(
    IReadOnlyList<QuarterEnd> Quarters,
    IReadOnlyDictionary<string, decimal?[]> Accounts)
{
    public decimal? Get(string accountCode, int quarterIndex)
        => Accounts.TryGetValue(accountCode, out var values) && quarterIndex >= 0 && quarterIndex < values.Length
            ? values[quarterIndex]
            : null;

    public QuarterEnd? Latest => Quarters.Count == 0 ? null : Quarters[^1];
}

/// <summary>Everything WiseReport gave for one company.</summary>
public sealed record WiseReportFinancials(WiseReportStatement IncomeStatement, WiseReportStatement BalanceSheet);

/// <summary>
/// Yahoo's quarterly series, by its type name without the "quarterly" prefix
/// (OperatingIncome, CurrentAssets, ...), each oldest first, KRW.
/// </summary>
public sealed record YahooFundamentals(IReadOnlyDictionary<string, IReadOnlyList<QuarterValue>> Series)
{
    public decimal? At(string type, QuarterEnd quarter)
        => Series.TryGetValue(type, out var values)
            ? values.LastOrDefault(v => v.Quarter == quarter)?.ValueKrw
            : null;

    public IReadOnlyList<QuarterValue> Get(string type)
        => Series.TryGetValue(type, out var values) ? values : [];
}

/// <summary>What the three sources said about one company. A null part did not arrive.</summary>
public sealed record CompanySources(
    ListedStock Stock,
    WiseReportFinancials? WiseReport,
    DaumQuote? DaumQuote,
    IReadOnlyList<QuarterValue>? DaumOperatingIncome,
    YahooQuote? YahooQuote,
    YahooFundamentals? YahooFundamentals);
