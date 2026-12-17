namespace Stonk.Core.Models;

/// <summary>
/// One completed one-minute bar of the KRX regular session.
/// </summary>
/// <param name="Symbol">6-character KRX stock code.</param>
/// <param name="Date">Trading date in market time (KST).</param>
/// <param name="Time">
/// Start of the minute in market time (KST). The bar covers
/// [Time, Time + 1 minute) and is complete at Time + 1 minute.
/// </param>
/// <param name="Volume">Shares traded inside this minute (not the day's running total).</param>
public sealed record MinuteBar(
    string Symbol,
    DateOnly Date,
    TimeOnly Time,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    long Volume)
{
    /// <summary>The market-time minute at which this bar is complete.</summary>
    public TimeOnly CloseTime => Time.AddMinutes(1);
}
