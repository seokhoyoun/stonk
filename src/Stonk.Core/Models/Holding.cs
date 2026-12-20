namespace Stonk.Core.Models;

/// <summary>
/// When a holding is sold by time (docs/holding-period.md 4.1, <c>holding.kind</c>). Not a strategy of its own: a
/// recipe's field. Recipe formats 1 and 2 are always <see cref="SameDay"/>, and so is every holding recorded before
/// the field existed.
/// </summary>
public enum HoldingStyle
{
    /// <summary><c>same-day</c>: sold the day it was bought (the end-of-day flatten at the latest).</summary>
    SameDay = 0,

    /// <summary><c>days</c>: held for a number of trading days.</summary>
    Days = 1,

    /// <summary><c>rebalance</c>: held until a rebalance day.</summary>
    Rebalance = 2,

    /// <summary><c>open</c>: no time limit; sold only when an exit condition says so.</summary>
    Open = 3
}

/// <summary>When and how a holding was bought (docs/holding-period.md H5).</summary>
/// <param name="Symbol">6-character KRX stock code.</param>
/// <param name="BoughtOn">
/// The trading day the first shares of the holding filled, or <c>null</c> when it is not known (a holding recorded
/// before buy dates were kept). Buying more of a held symbol keeps the first day.
/// </param>
/// <param name="Style">The holding style of the buy that opened the holding.</param>
/// <param name="Recipe">
/// The SHA-256 of the recipe file whose rule opened the holding (docs/holding-period.md 6.1, 6.2), or <c>null</c> when it
/// is not known: a recipe of format 1 or 2, a holding recorded before H8, a buy no recipe made. Only a format 3 recipe
/// tags its buys, so the files written for formats 1 and 2 stay as they were.
/// </param>
public sealed record HoldingInfo(
    string Symbol,
    DateOnly? BoughtOn,
    HoldingStyle Style = HoldingStyle.SameDay,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Recipe = null);
