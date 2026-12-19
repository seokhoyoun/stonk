namespace Stonk.Core.Models;

/// <summary>
/// One trading day of one symbol, in the prices that really traded that day (not adjusted
/// for any later split or rights issue). docs/daily-bar-format.md.
/// </summary>
/// <param name="Symbol">6-character KRX stock code.</param>
/// <param name="Date">Trading date in market time (KST).</param>
/// <param name="Volume">Shares traded that day, as the source counts them (docs/daily-bar-format.md).</param>
public sealed record DailyBar(
    string Symbol,
    DateOnly Date,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    long Volume);
