using Stonk.Core.Models;

namespace Stonk.Core.Rules.Blocks;

/// <summary>When a <c>rebalance</c> holding is rebalanced (docs/holding-period.md 4.1, <c>holding.rebalance</c>).</summary>
public enum RebalanceCadence
{
    /// <summary><c>monthly</c>: the first trading day of each month.</summary>
    Monthly = 0,

    /// <summary><c>weekly</c>: the first trading day of each week (Monday to Sunday).</summary>
    Weekly = 1
}

/// <summary>
/// A block combination's holding (docs/holding-period.md 4.1, recipe format 3's <c>rule.holding</c>): how it is sold by
/// time, the minute it decides once a day, and how many holdings it aims for. A combination without one (format 2) is
/// same-day with the three exit numbers required.
/// </summary>
/// <param name="Kind">The holding style.</param>
/// <param name="Numbers"><c>maxHoldDays</c>, <c>decisionMinute</c> and <c>targetPositions</c>, as the style allows.</param>
/// <param name="Rebalance">The rebalance cadence; only for <see cref="HoldingStyle.Rebalance"/>.</param>
public sealed record HoldingSetting(
    HoldingStyle Kind,
    IReadOnlyDictionary<string, decimal> Numbers,
    RebalanceCadence? Rebalance = null)
{
    /// <summary><c>maxHoldDays</c>, or <c>null</c>.</summary>
    public int? MaxHoldDays => Number(HoldingCatalog.MaxHoldDays.Name);

    /// <summary><c>decisionMinute</c>, or <c>null</c>.</summary>
    public int? DecisionMinute => Number(HoldingCatalog.DecisionMinute.Name);

    /// <summary><c>targetPositions</c>, or <c>null</c>.</summary>
    public int? TargetPositions => Number(HoldingCatalog.TargetPositions.Name);

    /// <summary>
    /// <c>positionWeightPercent</c>, or <c>null</c>: the recipe's own limit of one symbol's weight after a multi-day buy, in
    /// percent of the evaluation amount. When given it takes the place of <c>Risk:MaxPositionWeightPercent</c> for this
    /// rule's buys (docs/holding-period.md 4.5, 6.3, decision 18).
    /// </summary>
    public decimal? PositionWeightPercent =>
        Numbers.TryGetValue(HoldingCatalog.PositionWeightPercent.Name, out var value) ? value : null;

    /// <summary>True for every style but same-day: the holding is carried over night.</summary>
    public bool IsMultiDay => Kind != HoldingStyle.SameDay;

    private int? Number(string name) => Numbers.TryGetValue(name, out var value) ? (int)value : null;
}

/// <summary>
/// The names and ranges of recipe format 3's holding and multi-day exit numbers (docs/holding-period.md 4.1, 4.3, all
/// ranges 초안).
/// </summary>
public static class HoldingCatalog
{
    public const string SameDayName = "same-day";
    public const string DaysName = "days";
    public const string RebalanceName = "rebalance";
    public const string OpenName = "open";

    public const string MonthlyName = "monthly";
    public const string WeeklyName = "weekly";

    public static readonly RuleNumber MaxHoldDays = new(
        "maxHoldDays", 1m, 250m, true, "sell when the holding has been held this many trading days (the buy day is day 0)");

    public static readonly RuleNumber DecisionMinute = new(
        "decisionMinute", 1m, 360m, true,
        "minutes after the market open of the bar on whose close daily blocks and multi-day exits decide, once a day; buys come two bars later");

    public static readonly RuleNumber TargetPositions = new(
        "targetPositions", 1m, 30m, true,
        "how many holdings the rule aims for: one buy spends at most the equity divided by this, and nothing is bought while this many are held");

    /// <summary>
    /// The recipe's limit of one symbol's weight (4.5, decision 18): a multi-day buy is refused when the symbol would be more
    /// than this percent of the evaluation amount after it. Instead of <c>Risk:MaxPositionWeightPercent</c> (10) for the
    /// rule's buys. Optional, multi-day styles only. Up to 100: a cash account, no debt.
    /// </summary>
    public static readonly RuleNumber PositionWeightPercent = new(
        "positionWeightPercent", 1m, 100m, false,
        "most percent of the evaluation amount one symbol may be after a multi-day buy; instead of the server's Risk:MaxPositionWeightPercent for this rule");

    /// <summary>Multi-day stop loss: measured on yesterday's daily close (4.3).</summary>
    public static readonly RuleNumber MultiDayStopLoss = new(
        "stopLossPercent", 1m, 50m, false,
        "sell when yesterday's close is this many percent below the average purchase price");

    /// <summary>Multi-day take profit: measured on yesterday's daily close (4.3).</summary>
    public static readonly RuleNumber MultiDayTakeProfit = new(
        "takeProfitPercent", 1m, 200m, false,
        "sell when yesterday's close is this many percent above the average purchase price");

    public static readonly RuleNumber TrailingStop = new(
        "trailingStopPercent", 2m, 50m, false,
        "sell when yesterday's close is this many percent below the highest close since the buy (the buy price counts)");

    public static readonly RuleNumber ExitRank = new(
        "exitRank", 10m, 100m, true,
        "sell when the symbol's rank in today's feed is worse than this, or it is not in the feed (nothing is sold without a feed)");

    /// <summary>Same-day stop loss and take profit in format 3: as in format 2, but optional.</summary>
    public static IReadOnlyList<RuleNumber> SameDayExitNumbers { get; } =
        [BlockCatalog.ExitBy, BlockCatalog.TakeProfit, BlockCatalog.StopLoss];

    /// <summary>The multi-day exit numbers, all optional, in the order they are asked (4.3).</summary>
    public static IReadOnlyList<RuleNumber> MultiDayExitNumbers { get; } =
        [MultiDayStopLoss, TrailingStop, ExitRank, MultiDayTakeProfit];

    /// <summary>The style's name in a recipe.</summary>
    public static string NameOf(HoldingStyle style) => style switch
    {
        HoldingStyle.SameDay => SameDayName,
        HoldingStyle.Days => DaysName,
        HoldingStyle.Rebalance => RebalanceName,
        HoldingStyle.Open => OpenName,
        _ => throw new ArgumentOutOfRangeException(nameof(style))
    };

    /// <summary>The style a recipe names, or <c>null</c> for a name that is not one.</summary>
    public static HoldingStyle? StyleOf(string? name) => name switch
    {
        SameDayName => HoldingStyle.SameDay,
        DaysName => HoldingStyle.Days,
        RebalanceName => HoldingStyle.Rebalance,
        OpenName => HoldingStyle.Open,
        _ => null
    };

    /// <summary>The cadence's name in a recipe.</summary>
    public static string NameOf(RebalanceCadence cadence) => cadence == RebalanceCadence.Weekly ? WeeklyName : MonthlyName;

    /// <summary>The cadence a recipe names, or <c>null</c>.</summary>
    public static RebalanceCadence? CadenceOf(string? name) => name switch
    {
        MonthlyName => RebalanceCadence.Monthly,
        WeeklyName => RebalanceCadence.Weekly,
        _ => null
    };

    /// <summary>
    /// True when <paramref name="today"/> is a rebalance day: the first trading day of its month (or week) after
    /// <paramref name="previousTradingDay"/>. <c>false</c> when the day before is not known.
    /// </summary>
    public static bool IsRebalanceDay(RebalanceCadence cadence, DateOnly today, DateOnly? previousTradingDay)
    {
        if (previousTradingDay is not { } previous || previous >= today)
        {
            return false;
        }

        if (cadence == RebalanceCadence.Monthly)
        {
            return previous.Year != today.Year || previous.Month != today.Month;
        }

        // Weeks start on Monday: the Monday on or before each day.
        static DateOnly WeekStart(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
        return WeekStart(previous) != WeekStart(today);
    }

    /// <summary>
    /// Why the holding is not valid with these entry blocks and exit numbers, or <c>null</c> (docs/holding-period.md 4.1:
    /// which fields each style takes, and the numbers that cannot go together).
    /// </summary>
    internal static string? Check(
        HoldingSetting holding,
        IReadOnlyList<EntryBlockType> entries,
        IReadOnlyList<EntryBlockSetting> entrySettings,
        IReadOnlyDictionary<string, decimal> exitNumbers,
        IReadOnlyList<string> optionalExits)
    {
        if (!Enum.IsDefined(holding.Kind))
        {
            return "holding kind must be one of same-day, days, rebalance, open";
        }

        var hasDaily = entries.Any(e => e.IsDaily);
        var multiDay = holding.IsMultiDay;

        // The holding numbers each style takes.
        var allowed = new List<RuleNumber>();
        var required = new List<RuleNumber>();
        if (holding.Kind == HoldingStyle.Days)
        {
            allowed.Add(MaxHoldDays);
            required.Add(MaxHoldDays);
        }

        allowed.Add(DecisionMinute);
        if (hasDaily || multiDay)
        {
            required.Add(DecisionMinute);
        }

        allowed.Add(TargetPositions);
        if (multiDay)
        {
            required.Add(TargetPositions);
            allowed.Add(PositionWeightPercent); // optional; a same-day buy meets no weight limit
        }

        var unknown = holding.Numbers.Keys.Where(k => allowed.All(n => n.Name != k)).Order(StringComparer.Ordinal).ToList();
        if (unknown.Count > 0)
        {
            return $"holding {NameOf(holding.Kind)} takes no number(s) {string.Join(", ", unknown)}";
        }

        var missing = required.Where(n => !holding.Numbers.ContainsKey(n.Name)).Select(n => n.Name).ToList();
        if (missing.Count > 0)
        {
            return $"holding {NameOf(holding.Kind)} needs the number(s) {string.Join(", ", missing)}" +
                   (hasDaily && !multiDay ? " (a daily entry block decides at decisionMinute)" : string.Empty);
        }

        foreach (var number in allowed.Where(n => holding.Numbers.ContainsKey(n.Name)))
        {
            if (number.Check(holding.Numbers[number.Name]) is { } problem)
            {
                return problem;
            }
        }

        if ((holding.Kind == HoldingStyle.Rebalance) != (holding.Rebalance is not null))
        {
            return holding.Kind == HoldingStyle.Rebalance
                ? "holding rebalance needs rebalance \"monthly\" or \"weekly\""
                : $"holding {NameOf(holding.Kind)} takes no rebalance";
        }

        if (holding.Rebalance is { } cadence && !Enum.IsDefined(cadence))
        {
            return "holding rebalance must be \"monthly\" or \"weekly\"";
        }

        // The exit numbers each style takes.
        var exitAllowed = multiDay ? MultiDayExitNumbers : SameDayExitNumbers;
        var unknownExit = exitNumbers.Keys.Where(k => exitAllowed.All(n => n.Name != k)).Order(StringComparer.Ordinal).ToList();
        if (unknownExit.Count > 0)
        {
            return $"the exit of holding {NameOf(holding.Kind)} has no number(s) {string.Join(", ", unknownExit)}";
        }

        foreach (var number in exitAllowed.Where(n => exitNumbers.ContainsKey(n.Name)))
        {
            if (number.Check(exitNumbers[number.Name]) is { } problem)
            {
                return problem;
            }
        }

        if (multiDay)
        {
            if (optionalExits.Count > 0)
            {
                return $"exit block(s) {string.Join(", ", optionalExits)} are same-day exits; holding {NameOf(holding.Kind)} cannot use them";
            }
        }
        else
        {
            if (!exitNumbers.TryGetValue(BlockCatalog.ExitBy.Name, out var exitBy))
            {
                return "holding same-day needs the exit number exitByMinute";
            }

            for (var i = 0; i < entries.Count; i++)
            {
                if (!entries[i].IsDaily && entries[i].CheckWithExit(entrySettings[i].Numbers, (int)exitBy) is { } problem)
                {
                    return problem;
                }
            }

            // A daily-only combination buys on the bar two after the decision bar; it must close before exitByMinute.
            if (entries.All(e => e.IsDaily) && holding.DecisionMinute is { } decision && decision + 3 > exitBy)
            {
                return "exitByMinute must be at least decisionMinute + 3 (the buy bar starts two minutes after the decision bar and must close before it)";
            }
        }

        // exitRank below the entry's topN would sell on the day it buys (the buffer rule of 4.3).
        if (exitNumbers.TryGetValue(ExitRank.Name, out var exitRank))
        {
            for (var i = 0; i < entries.Count; i++)
            {
                if (entries[i].Name == BlockCatalog.MfRank && entrySettings[i].Numbers.TryGetValue("topN", out var topN) && exitRank < topN)
                {
                    return $"exitRank ({exitRank:0}) must not be below the topN of mf-rank ({topN:0})";
                }
            }
        }

        return null;
    }
}
