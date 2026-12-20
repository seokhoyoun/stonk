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
    /// The check every order of the program takes (the live order road and the backtest): the checks above with today's
    /// profit and loss taken from <paramref name="balance"/> (<see cref="AccountBalance.PnLBeforeToday"/> left out), and,
    /// for a buy that opens a multi-day holding, the limits of docs/holding-period.md 6.3: symbols held
    /// (<see cref="RiskConfig.MaxHeldPositions"/>), one symbol's weight (<see cref="RiskConfig.MaxPositionWeightPercent"/>, or the recipe's
    /// <see cref="OrderRequest.PositionWeightPercent"/> when it gives one)
    /// and the multi-day holdings' total (<see cref="RiskConfig.MaxOvernightExposurePercent"/>). A sell is never refused by
    /// any of them, and a same-day buy is checked exactly as before.
    /// </summary>
    RiskCheckResult EvaluateOrder(OrderRequest request, decimal referencePrice, AccountBalance balance);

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
    /// Whether orders may be placed now: inside the session hours (to the day's
    /// close, <see cref="Models.MarketSessionConfig.HoursOn"/>) on a weekday and, when an
    /// exchange calendar is attached, on a date it confirms as a trading day and
    /// within the hours it gives (a late open).
    /// </summary>
    bool IsMarketOpen(DateTimeOffset? utcNow = null);

    /// <summary>
    /// Whether the clock alone says "session hours" (the configured open to the
    /// day's close from <see cref="Models.MarketSessionConfig.HoursOn"/>: 16:30 on a
    /// CSAT day of <see cref="MarketData.KrxSessionDays"/>; weekday),
    /// whatever the calendar knows. True on a holiday; use it where being wrong
    /// on the side of "maybe open" is the safe choice.
    /// </summary>
    bool IsWithinSessionHours(DateTimeOffset? utcNow = null);

    bool IsNewEntryAllowed(DateTimeOffset? utcNow = null);
}
