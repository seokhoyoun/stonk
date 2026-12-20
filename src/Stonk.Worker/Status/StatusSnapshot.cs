using System.Text.Json;
using System.Text.Json.Serialization;

namespace Stonk.Worker.Status;

// The status snapshot the dashboard shows (docs/dashboard.md). Fixed fields only:
// no log line, no setting value, no key, token, account number or server address.
// The test StatusSnapshotTests.EveryFieldName_IsOnTheAllowList keeps it that way;
// a new field has to be added there on purpose.

/// <summary>The whole snapshot, before it is encrypted.</summary>
/// <param name="Trigger"><c>start</c>, <c>interval</c>, <c>session</c> (the market opened or closed), <c>day-result</c> (a virtual day's result was written) or <c>stopping</c>.</param>
/// <param name="IntervalSeconds">How often a new snapshot is written at least; the page calls one stale after a few of these.</param>
public sealed record StatusSnapshot(
    string Kind,
    int SchemaVersion,
    DateTimeOffset GeneratedAt,
    string Trigger,
    int IntervalSeconds,
    StatusWorker Worker,
    StatusMode Mode,
    StatusSession Session,
    StatusRecipe Recipe,
    StatusAccount Account,
    IReadOnlyList<StatusOrder> Orders,
    IReadOnlyList<StatusFill> Fills,
    StatusDays Days)
{
    public const string KindName = "stonk-status";
    public const int CurrentSchemaVersion = 1;
}

/// <summary>The running program: release version and commit, and when this process started.</summary>
public sealed record StatusWorker(string Version, string Commit, DateTimeOffset StartedAt);

/// <summary>
/// <paramref name="DryRun"/>: true unless the setting is exactly <c>false</c> (then orders go to the
/// broker). <paramref name="TradingEnabled"/>: the kill switch <c>Risk:TradingEnabled</c>.
/// <paramref name="VirtualFills"/>: DryRun's orders are filled virtually.
/// </summary>
public sealed record StatusMode(bool DryRun, bool TradingEnabled, bool VirtualFills);

/// <summary>The market day as the worker sees it.</summary>
/// <param name="Calendar"><c>open</c>, <c>closed</c> or <c>unknown</c>: what the broker's market calendar said about the day.</param>
/// <param name="Phase"><c>before-open</c>, <c>open</c>, <c>after-close</c>, <c>closed-day</c> or <c>unknown</c>.</param>
public sealed record StatusSession(
    DateOnly Date,
    string MarketTime,
    string Calendar,
    string Phase,
    string? RegularOpen,
    string? RegularClose,
    string? FlattenAt,
    string NewEntryCutoff);

/// <summary>The recipe the worker trades by, or why none.</summary>
/// <param name="InUse">The worker trades by this recipe today (DryRun on, file usable, today within its dates).</param>
/// <param name="Reason">Why no recipe is in use (a fixed sentence or the recipe check's reason), or <c>null</c>.</param>
/// <param name="LoopRecipeId">The recipe the trading loop has taken over so far (it changes only when nothing it bought is held), or <c>null</c>.</param>
public sealed record StatusRecipe(
    bool InUse,
    string? Reason,
    string? Id,
    string? RuleType,
    IReadOnlyDictionary<string, decimal>? Numbers,
    DateOnly? ValidFrom,
    DateOnly? ValidTo,
    DateTimeOffset? CreatedAt,
    string? Sha256,
    JsonElement? Evidence,
    string? LoopRecipeId);

/// <summary>Cash, holdings and today's realized result. <paramref name="Virtual"/>: the virtual account (DryRun), not the real one.</summary>
/// <param name="Source"><c>virtual-account</c>, <c>order-records</c> (the program's own real orders) or <c>none</c>.</param>
/// <param name="Cash">Virtual cash; <c>null</c> for the real account (the worker does not keep the broker's balance).</param>
/// <param name="RealizedToday">Net of costs; <c>null</c> when it cannot be told.</param>
/// <param name="LastBarTime">Start of the newest minute bar the virtual account saw today: the loop is getting prices.</param>
/// <param name="Problem">Why the account could not be read (a fixed sentence), or <c>null</c>.</param>
public sealed record StatusAccount(
    bool Virtual,
    string Source,
    DateOnly? Day,
    bool? DayClosed,
    decimal? InitialCash,
    decimal? Cash,
    decimal? RealizedToday,
    string? LastBarTime,
    IReadOnlyList<StatusPosition> Positions,
    string? Problem)
{
    /// <summary>
    /// The virtual account's multi-day holdings together (docs/holding-period.md 6.3, H9), or <c>null</c> (left out)
    /// when there are none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StatusOvernight? Overnight { get; init; }
}

/// <summary>
/// The multi-day holdings together, against the account's evaluation amount (평가금액), with the server's limits
/// (<c>Risk:MaxOvernightExposurePercent</c>, <c>MaxHeldPositions</c>, <c>MaxPositionWeightPercent</c>; 0 = no limit).
/// </summary>
public sealed record StatusOvernight(
    int Positions,
    decimal Amount,
    decimal? PercentOfEquity,
    decimal LimitPercent,
    int HeldPositions,
    int HeldPositionsLimit,
    decimal PositionWeightLimitPercent);

/// <summary>A holding. <paramref name="Name"/>: the stock's name from the watchlist feed, or <c>null</c> when none is known (the page shows the code alone).</summary>
public sealed record StatusPosition(string Symbol, string? Name, int Quantity, decimal AveragePrice, decimal? LastPrice)
{
    // The fields below are set for a multi-day holding of the virtual account only (docs/holding-period.md 6.5, H9).

    /// <summary>The trading day it was bought.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? BoughtOn { get; init; }

    /// <summary>Trading days held (the buy day is 0), counted in the days the virtual account was opened.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DaysHeld { get; init; }

    /// <summary>The holding style's name in a recipe: <c>days</c>, <c>rebalance</c> or <c>open</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Holding { get; init; }

    /// <summary>The first 12 characters of the SHA-256 of the recipe whose rule bought it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RecipeSha { get; init; }

    /// <summary>Yesterday's close (adjusted), from which the day's profit and loss counts it; <c>null</c> on the buy day.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? PreviousClose { get; init; }

    /// <summary>Trading days in a row up to yesterday with no minute bar (a halt: it cannot be sold); left out when 0.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DaysWithoutBar { get; init; }
}

/// <summary>One of today's orders. <paramref name="Outcome"/>: the virtual outcome (<c>waiting</c>, <c>filled</c>, <c>lapsed</c>, <c>refused</c>) or the real order's state.</summary>
public sealed record StatusOrder(
    bool Virtual,
    DateTimeOffset DecidedAt,
    string Symbol,
    string? Name,
    string Side,
    string Type,
    int Quantity,
    decimal Price,
    string Purpose,
    string Outcome,
    int? FilledQuantity,
    decimal? FilledAmount,
    string? Reason);

/// <summary>One of today's fills (virtual: the backtest's meaning of each column).</summary>
public sealed record StatusFill(
    bool Virtual,
    string Time,
    string Symbol,
    string? Name,
    string Side,
    int Quantity,
    decimal Price,
    decimal Amount,
    decimal Commission,
    decimal Tax,
    decimal? NetPnL);

/// <summary>The last days' results. <paramref name="Virtual"/>: they are virtual days (DryRun); with DryRun off the list is empty and <paramref name="Note"/> says why.</summary>
public sealed record StatusDays(bool Virtual, string? Note, IReadOnlyList<StatusDay> List);

public sealed record StatusDay(
    DateOnly Date,
    decimal RealizedPnL,
    decimal Commission,
    decimal Tax,
    decimal StartEquity,
    decimal EndEquity,
    decimal EndCash,
    int OrdersSubmitted,
    int OrdersFilled,
    int OrdersLapsed,
    int OrdersRefused,
    int PositionsLeft,
    IReadOnlyList<string> RecipeIds);
