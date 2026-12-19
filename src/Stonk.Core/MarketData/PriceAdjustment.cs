namespace Stonk.Core.MarketData;

/// <summary>
/// One row of the price adjustment table (docs/price-adjustment-format.md, docs/holding-period.md 5.3): a trading day
/// on which the exchange's base price (기준가) was not the previous trading day's close, so prices from before that
/// day must be multiplied by <see cref="Factor"/> to be compared with prices from that day on.
/// </summary>
/// <param name="Symbol">6-character KRX stock code.</param>
/// <param name="Date">The trading day the base price changed (the ex-date, or the first trading day after a halt).</param>
/// <param name="PreviousDate">The last day before <paramref name="Date"/> the stock traded (halted days are skipped).</param>
/// <param name="PreviousClose">The close of <paramref name="PreviousDate"/>, as traded.</param>
/// <param name="BasePrice">The base price of <paramref name="Date"/> (<c>clpr − vs</c> of that day).</param>
/// <param name="Factor"><c>BasePrice / PreviousClose</c>: "previous price × factor = today's base price". Never 1.</param>
/// <param name="ShareRatio">Listed shares of <paramref name="Date"/> ÷ listed shares of <paramref name="PreviousDate"/>, or <c>null</c> when unknown.</param>
/// <param name="CashDividend">Per-share cash dividend. Always <c>null</c> in the first stage (docs/holding-period.md 5.6).</param>
/// <param name="Kind">What the table thinks happened.</param>
/// <param name="Flags">Marks for a person to look at (<see cref="PriceAdjustmentFlags"/>), in the order written.</param>
public sealed record PriceAdjustment(
    string Symbol,
    DateOnly Date,
    DateOnly PreviousDate,
    decimal PreviousClose,
    decimal BasePrice,
    decimal Factor,
    decimal? ShareRatio,
    decimal? CashDividend,
    PriceAdjustmentKind Kind,
    IReadOnlyList<string> Flags)
{
    /// <summary>
    /// How many shares one share held at the previous close becomes: <c>PreviousClose / BasePrice</c>, computed from
    /// the two prices rather than from the rounded <see cref="Factor"/>, so a 1:1.5 bonus gives exactly 1.5.
    /// </summary>
    public decimal SharesPerShare => PreviousClose / BasePrice;

    public bool HasFlag(string flag) => Flags.Contains(flag, StringComparer.Ordinal);
}

/// <summary>What happened on a day the base price changed (the <c>kind</c> column).</summary>
public enum PriceAdjustmentKind
{
    /// <summary><c>split-merge</c>: listed shares changed by about <c>1 / factor</c> the same day (액면분할·병합).</summary>
    SplitMerge,

    /// <summary><c>rights</c>: factor below 1 with listed shares unchanged that day (무상·유상증자 권리락, 주식배당락).</summary>
    Rights,

    /// <summary><c>relisting</c>: after a halt the base price was the day's open (재상장, 시가 기준가): 감자, 인적분할 등.</summary>
    Relisting,

    /// <summary><c>other</c>: none of the above. Always flagged for review.</summary>
    Other
}

/// <summary>The marks of the <c>flags</c> column. Rows may carry more than one; readers must accept marks they do not know.</summary>
public static class PriceAdjustmentFlags
{
    /// <summary>The stock was halted just before and the base price equals the day's open.</summary>
    public const string RelistOpen = "relist-open";

    /// <summary>A relisting with a factor below 1 that the share count does not explain: maybe a spin-off (인적분할).</summary>
    public const string SpinOffSuspect = "spinoff-suspect";

    /// <summary>The ISIN differs from the previous trading day's.</summary>
    public const string IsinChanged = "isin-changed";

    /// <summary>More than 30 trading days passed since the stock last traded.</summary>
    public const string LongGap = "long-gap";

    /// <summary>The published change rate <c>fltRt</c> does not match <c>vs / base × 100</c> within 0.05 percentage points.</summary>
    public const string ChangeRateMismatch = "fltrt-mismatch";

    /// <summary>The day's open is more than 30% away from the base price.</summary>
    public const string GapOver30 = "gap-over-30";

    /// <summary>A person should look at this row before it is trusted.</summary>
    public const string Review = "review";
}
