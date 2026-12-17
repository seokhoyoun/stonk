namespace Stonk.Core.Models;

/// <summary>Where an order stands at the broker.</summary>
public enum BrokerOrderStatus
{
    /// <summary>Accepted and waiting; nothing or only part of it has filled. It can still fill or be cancelled.</summary>
    Working = 0,

    /// <summary>All of it filled.</summary>
    Filled = 1,

    /// <summary>Cancelled (or replaced, or expired). Part of it may have filled before.</summary>
    Canceled = 2,

    /// <summary>The broker rejected it after accepting the request. Part of it may have filled before.</summary>
    Rejected = 3
}

/// <summary>
/// One order as the broker reports it, with what has filled so far. The figures
/// are totals for the order, not single executions.
/// </summary>
/// <param name="RawStatus">The broker's own status word, for logs.</param>
/// <param name="Price">The order's limit price; 0 for a market order.</param>
/// <param name="FilledAmount">Sum of the fill amounts so far (price times quantity, before costs).</param>
/// <param name="FilledAt">Time of the last fill, when there is one.</param>
public sealed record OrderStatusReport(
    string OrderId,
    string Symbol,
    OrderSide Side,
    OrderType Type,
    BrokerOrderStatus Status,
    string RawStatus,
    int Quantity,
    decimal Price,
    int FilledQuantity,
    decimal FilledAmount,
    decimal Commission,
    decimal Tax,
    DateTimeOffset OrderedAt,
    DateTimeOffset? FilledAt);

/// <summary>What a cancel request came to.</summary>
/// <param name="Accepted">The broker took the request. The order is cancelled only once its status says so.</param>
/// <param name="Code">The broker's code when it did not take it (already filled, already cancelled, ...).</param>
public sealed record OrderCancelResult(bool Accepted, string? Code = null, string? Message = null);
