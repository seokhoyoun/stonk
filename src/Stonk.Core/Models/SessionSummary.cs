namespace Stonk.Core.Models;

/// <summary>
/// The trading day so far, as of the close of the last completed minute bar.
/// </summary>
/// <param name="Open">The day's opening price.</param>
/// <param name="High">Highest price of the day so far.</param>
/// <param name="Low">Lowest price of the day so far.</param>
/// <param name="Volume">Shares traded today so far.</param>
/// <param name="PreviousClose">
/// The day's base price (기준가: the previous trading day's close, adjusted by the exchange on a split or rights day),
/// the previous trading day's close when the base price is not known, or <c>null</c> when neither is
/// (docs/holding-period.md 5.5). <see cref="PreviousCloseBasis"/> says which.
/// </param>
public sealed record SessionSummary(
    decimal Open,
    decimal High,
    decimal Low,
    long Volume,
    decimal? PreviousClose)
{
    private readonly PreviousCloseBasis? _previousCloseBasis;

    /// <summary>
    /// What <see cref="PreviousClose"/> is. When not set: <see cref="Models.PreviousCloseBasis.None"/> without a
    /// previous close, <see cref="Models.PreviousCloseBasis.Unchecked"/> with one.
    /// </summary>
    public PreviousCloseBasis PreviousCloseBasis
    {
        get => _previousCloseBasis ?? DefaultBasis;

        // The default is not stored, so a summary that says it equals one that leaves it out.
        init => _previousCloseBasis = value == DefaultBasis ? null : value;
    }

    private PreviousCloseBasis DefaultBasis => PreviousClose is null ? PreviousCloseBasis.None : PreviousCloseBasis.Unchecked;
}

/// <summary>What the previous close in a <see cref="SessionSummary"/> is (docs/holding-period.md 5.4, 5.5).</summary>
public enum PreviousCloseBasis
{
    /// <summary>No previous close: the symbol has no bars on the previous recorded day.</summary>
    None,

    /// <summary>The day's base price, from the factor table or the server's morning estimate.</summary>
    BasePrice,

    /// <summary>
    /// The previous recorded day's last close, because the day's base price is not known; the day's open was within
    /// ±30% of it. Reports count these days.
    /// </summary>
    LastClose,

    /// <summary>
    /// The base price is not known and the day's open was more than 30% away from the last close, so the day is taken
    /// for a corporate action day: no previous close is given (gap and previous-close judgments are false that day).
    /// </summary>
    Withheld,

    /// <summary>The previous close as before H4: whether it is the base price was not looked at.</summary>
    Unchecked
}
