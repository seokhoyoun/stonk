namespace Stonk.Core.Interfaces;

public enum TradingDayStatus
{
    /// <summary>Not known (never asked, or the lookup failed). Treated as "do not trade".</summary>
    Unknown = 0,

    /// <summary>The market has no regular session on this date (a holiday or a weekend).</summary>
    Closed = 1,

    /// <summary>The market has a regular session on this date.</summary>
    Open = 2
}

/// <summary>What is known about one market date.</summary>
/// <param name="RegularOpen">Start of the regular session in market time, when <see cref="TradingDayStatus.Open"/>.</param>
/// <param name="RegularClose">End of the regular session in market time, when <see cref="TradingDayStatus.Open"/>.</param>
/// <param name="PreviousBusinessDay">The business day before this date, when the source says so.</param>
public sealed record TradingDay(
    DateOnly Date,
    TradingDayStatus Status,
    TimeOnly? RegularOpen = null,
    TimeOnly? RegularClose = null,
    DateOnly? PreviousBusinessDay = null)
{
    public static TradingDay Unknown(DateOnly date) => new(date, TradingDayStatus.Unknown);
}

/// <summary>
/// The exchange's calendar as the broker reports it: whether a date is a trading
/// day and when its regular session runs. Lookups never block and never throw;
/// what has not been learned yet is <see cref="TradingDayStatus.Unknown"/>.
/// </summary>
public interface IMarketCalendar
{
    /// <summary>What is known right now about <paramref name="marketDate"/>.</summary>
    TradingDay GetDay(DateOnly marketDate);

    /// <summary>
    /// Asks the source about <paramref name="marketDate"/> when it is not known yet.
    /// A failed lookup leaves the date <see cref="TradingDayStatus.Unknown"/>; it does not throw.
    /// </summary>
    Task RefreshAsync(DateOnly marketDate, CancellationToken cancellationToken = default);
}
