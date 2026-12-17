using Stonk.Core.Models;

namespace Stonk.Core.Interfaces;

public interface IRiskGuard
{
    RiskCheckResult EvaluateOrder(
        OrderRequest request,
        decimal referencePrice,
        decimal dailyRealizedPnL,
        decimal dailyUnrealizedPnL);

    void RecordOrderSubmission(string symbol, OrderSide side);

    /// <summary>
    /// Whether orders may be placed now: inside the configured session hours on a
    /// weekday and, when an exchange calendar is attached, on a date it confirms
    /// as a trading day.
    /// </summary>
    bool IsMarketOpen(DateTimeOffset? utcNow = null);

    /// <summary>
    /// Whether the clock alone says "session hours" (configured hours, weekday),
    /// whatever the calendar knows. True on a holiday; use it where being wrong
    /// on the side of "maybe open" is the safe choice.
    /// </summary>
    bool IsWithinSessionHours(DateTimeOffset? utcNow = null);

    bool IsNewEntryAllowed(DateTimeOffset? utcNow = null);
}
