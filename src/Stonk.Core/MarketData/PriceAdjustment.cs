namespace Stonk.Core.MarketData;

/// <summary>
/// One row of the price adjustment table (docs/price-adjustment-format.md, docs/holding-period.md 5.3, 5.6): a trading
/// day on which the exchange's base price (기준가) changed (<see cref="Factor"/> != 1), a cash dividend went ex-dividend
/// (<see cref="CashDividend"/> &gt; 0), or both. Prices from before that day are multiplied by <see cref="Factor"/> for
/// exchange base prices (previous close / gap blocks), and additionally by <see cref="EffectiveDividendFactor"/> for
/// daily bars and multi-day exits.
/// </summary>
/// <param name="Symbol">6-character KRX stock code.</param>
/// <param name="Date">The trading day the base price changed (ex-date or first trading day after a halt) or the cash ex-dividend date.</param>
/// <param name="PreviousDate">The last day before <paramref name="Date"/> the stock traded (halted days are skipped).</param>
/// <param name="PreviousClose">The close of <paramref name="PreviousDate"/>, as traded.</param>
/// <param name="BasePrice">The base price of <paramref name="Date"/> (<c>clpr − vs</c> of that day; equals <paramref name="PreviousClose"/> on cash-dividend-only days).</param>
/// <param name="Factor"><c>BasePrice / PreviousClose</c>: "previous price × factor = today's base price". Equals 1 on cash-dividend-only days.</param>
/// <param name="ShareRatio">Listed shares of <paramref name="Date"/> ÷ listed shares of <paramref name="PreviousDate"/>, or <c>null</c> when unknown.</param>
/// <param name="CashDividend">Per-share cash dividend in won (H6, docs/holding-period.md 5.6), or <c>null</c> when none.</param>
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
    /// <summary>Fallback calendar-day offset from ex-dividend date when the payment date is unknown (docs/holding-period.md 5.6).</summary>
    public const int DefaultPayDateOffsetDays = 30;

    /// <summary>
    /// Cash-dividend adjustment factor (<c>1 − CashDividend / PreviousClose</c>) for daily bars and multi-day exits
    /// (docs/holding-period.md 5.6). Never applied to <c>SessionSummary.PreviousClose</c> (gap blocks). Equals 1 when there is no cash dividend.
    /// </summary>
    public decimal DividendFactor { get; init; } = 1m;

    /// <summary>Dividend record date (배당기준일) from the disclosure, or <c>null</c> when there is no cash dividend.</summary>
    public DateOnly? RecordDate { get; init; }

    /// <summary>Expected cash dividend payment date (지급일), or <c>null</c> when unknown (engine uses <see cref="EffectivePayDate"/>).</summary>
    public DateOnly? PayDate { get; init; }

    /// <summary>First disclosure date (OpenDART <c>rcept_dt</c>, 공시일) for look-ahead protection, or <c>null</c> when unknown.</summary>
    public DateOnly? DisclosedDate { get; init; }

    /// <summary>True when the exchange base price changed on this day (<c>Factor != 1</c>).</summary>
    public bool HasPriceFactor => Factor != 1m;

    /// <summary>True when a positive per-share cash dividend goes ex-dividend on this day.</summary>
    public bool HasCashDividend => CashDividend is > 0m;

    /// <summary>
    /// The cash-dividend factor used for total-return daily bars and multi-day exits: <see cref="DividendFactor"/> when set,
    /// otherwise <c>1 − CashDividend / PreviousClose</c> when a positive cash dividend is present, else 1.
    /// </summary>
    public decimal EffectiveDividendFactor =>
        DividendFactor != 1m
            ? DividendFactor
            : CashDividend is > 0m && PreviousClose > 0m && CashDividend.Value < PreviousClose
                ? PriceAdjustmentFile.RoundFactor(1m - CashDividend.Value / PreviousClose)
                : 1m;

    /// <summary>The payment date used for cash settlement: <see cref="PayDate"/> when known, else <see cref="Date"/> + 30 days.</summary>
    public DateOnly EffectivePayDate => PayDate ?? Date.AddDays(DefaultPayDateOffsetDays);

    /// <summary>True when the dividend was first disclosed after the ex-dividend date (깜깜이 배당).</summary>
    public bool IsDisclosedAfterExDate => DisclosedDate is { } disclosed && disclosed > Date;

    /// <summary>
    /// The first morning on which this cash dividend is known without looking ahead: <see cref="Date"/> when disclosed
    /// on or before the ex-dividend date (or undated), and <c>DisclosedDate + 1 day</c> when disclosed after the ex-date.
    /// </summary>
    public DateOnly RecognizedOn => DisclosedDate is { } disclosed && disclosed > Date ? disclosed.AddDays(1) : Date;

    /// <summary>True when this row has a cash dividend that is already known on the morning of <paramref name="day"/>.</summary>
    public bool IsDividendKnownAsOf(DateOnly day) => HasCashDividend && Date <= day && RecognizedOn <= day;

    /// <summary>
    /// How many shares one share held at the previous close becomes: <c>PreviousClose / BasePrice</c>, computed from
    /// the two prices rather than from the rounded <see cref="Factor"/>, so a 1:1.5 bonus gives exactly 1.5.
    /// </summary>
    public decimal SharesPerShare => PreviousClose / BasePrice;

    public bool HasFlag(string flag) => Flags.Contains(flag, StringComparer.Ordinal);
}

/// <summary>What happened on an adjustment day (the <c>kind</c> column).</summary>
public enum PriceAdjustmentKind
{
    /// <summary><c>split-merge</c>: listed shares changed by about <c>1 / factor</c> the same day (액면분할·병합).</summary>
    SplitMerge,

    /// <summary><c>rights</c>: factor below 1 with listed shares unchanged that day (무상·유상증자 권리락, 주식배당락).</summary>
    Rights,

    /// <summary><c>relisting</c>: after a halt the base price was the day's open (재상장, 시가 기준가): 감자, 인적분할 등.</summary>
    Relisting,

    /// <summary><c>other</c>: none of the above. Always flagged for review.</summary>
    Other,

    /// <summary><c>cash-dividend</c>: cash ex-dividend day only (<c>factor = 1</c>, <c>cash_dividend &gt; 0</c>, docs/holding-period.md 5.6).</summary>
    CashDividend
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

    /// <summary>Cash dividend was first disclosed after its ex-dividend date (깜깜이 배당).</summary>
    public const string DisclosedAfterExDate = "disclosed-after-ex-date";

    /// <summary>Cash dividend payment date was not stated in the disclosure (engine uses ex-date + 30 days).</summary>
    public const string PayDateMissing = "pay-date-missing";

    /// <summary>A [기재정정] disclosure changed the cash dividend amount or record date.</summary>
    public const string RevisedAmount = "revised-amount";

    /// <summary>Differential cash dividend (차등배당); general-shareholder amount used when found.</summary>
    public const string DifferentialDividend = "differential-dividend";

    /// <summary>Ex-dividend date was estimated from weekday rules because the record date lies past the fetched trading calendar.</summary>
    public const string ExDateEstimated = "ex-date-estimated";

    /// <summary>A person should look at this row before it is trusted.</summary>
    public const string Review = "review";
}
