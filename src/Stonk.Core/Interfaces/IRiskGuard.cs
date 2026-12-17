using Stonk.Core.Models;

namespace Stonk.Core.Interfaces;

public interface IRiskGuard
{
    RiskCheckResult EvaluateOrder(
        OrderRequest request,
        decimal referencePrice,
        decimal dailyRealizedPnL,
        decimal dailyUnrealizedPnL);

    /// <summary>
    /// Notes that an order was submitted: it starts the duplicate-order cooldown for
    /// the symbol and side, and counts toward the per-day and per-minute order limits.
    /// </summary>
    /// <param name="submittedAt">
    /// When it was submitted. Leave it out for "now"; give it when orders recorded
    /// before a restart are put back.
    /// </param>
    void RecordOrderSubmission(string symbol, OrderSide side, DateTimeOffset? submittedAt = null);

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
