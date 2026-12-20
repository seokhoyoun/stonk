using Stonk.Core.Interfaces;
using Stonk.Core.Models;

namespace Stonk.Core.Rules.Blocks;

/// <summary>
/// The reference interpreter of a block combination (docs/rule-blocks.md 1.2, 4.2; docs/holding-period.md 4):
/// long only, one holding per symbol.
///
/// <para>Without a holding (recipe format 2), and with a same-day holding (format 3):</para>
/// <list type="bullet">
/// <item>Holding: ask the exits in order (latest holding time, take profit, stop
/// loss, then the optional exits) and sell everything at market on the first that
/// answers.</item>
/// <item>Not holding, before the latest holding time: buy when every entry block
/// is true on the bar that just closed and they were not all true on the bar
/// before it (the combination turned true). The size comes from the server's
/// settings, never from the recipe.</item>
/// </list>
///
/// <para>With a multi-day holding (<c>days</c>, <c>rebalance</c>, <c>open</c>; docs/holding-period.md 4.3 to 4.5):</para>
/// <list type="bullet">
/// <item>Holding: from the trading day after the buy, only on the bar that starts <c>decisionMinute</c> after the open,
/// ask the multi-day exits in order (stop loss, trailing stop, exit rank, take profit, days held, rebalance day), all
/// measured on yesterday's finished daily close against the average purchase price adjusted to this morning.</item>
/// <item>Not holding: with a minute block, buy when the combination turns true (the daily blocks only filter); with only
/// daily blocks, buy on the bar two minutes after the decision bar when the combination is newly true (or, for a
/// rebalance holding, true on a rebalance day). Never while <c>targetPositions</c> are held, and one buy spends at
/// most the equity ÷ <c>targetPositions</c>.</item>
/// </list>
///
/// Like the other rules it keeps no memory between calls: it decides from the
/// <see cref="StrategyContext"/> alone, the same way in the backtest and the live
/// worker. It is written to be simple, not fast.
/// </summary>
public sealed class BlockRule : ITradingStrategy
{
    /// <summary>
    /// A buy leaves this share of the orderable cash for its commission; the same
    /// allowance as <see cref="IntradayRule"/>, so the same combination sizes the
    /// same way.
    /// </summary>
    private const decimal CostAllowance = 1.003m;

    private readonly IReadOnlyList<HoldingExit> _holdingExits = [];

    public BlockRule(
        IReadOnlyList<EntryBlock> entries,
        decimal takeProfitPercent,
        decimal stopLossPercent,
        int exitByMinute,
        IReadOnlyList<ExitBlock> optionalExits,
        RuleSettings settings)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(optionalExits);
        ArgumentNullException.ThrowIfNull(settings);
        if (entries.Count == 0)
        {
            throw new ArgumentException("a block rule needs at least one entry block", nameof(entries));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(takeProfitPercent);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stopLossPercent);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(exitByMinute);
        Entries = entries.ToArray();
        Settings = settings;
        ExitBy = settings.MarketOpen.AddMinutes(exitByMinute);
        Exits =
        [
            new LatestHoldingTimeExit(ExitBy),
            new TakeProfitExit(takeProfitPercent),
            new StopLossExit(stopLossPercent),
            .. optionalExits
        ];
        HasMinuteEntry = true;
    }

    /// <summary>
    /// A combination of recipe format 3 (docs/holding-period.md 4.1): its holding, and the exit numbers its style takes
    /// (all optional but <c>exitByMinute</c> for same-day). <see cref="BlockCatalog.Create"/> checks them first.
    /// </summary>
    /// <param name="optionalExits">The same-day optional exits (none for a multi-day holding).</param>
    public BlockRule(
        IReadOnlyList<EntryBlock> entries,
        HoldingSetting holding,
        IReadOnlyDictionary<string, decimal> exitNumbers,
        IReadOnlyList<ExitBlock> optionalExits,
        RuleSettings settings)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(holding);
        ArgumentNullException.ThrowIfNull(exitNumbers);
        ArgumentNullException.ThrowIfNull(optionalExits);
        ArgumentNullException.ThrowIfNull(settings);
        if (entries.Count == 0)
        {
            throw new ArgumentException("a block rule needs at least one entry block", nameof(entries));
        }

        Entries = entries.ToArray();
        Settings = settings;
        Holding = holding;
        HasMinuteEntry = Entries.Any(e => e is not DailyEntryBlock);
        if (holding.DecisionMinute is { } decision)
        {
            DecisionBar = settings.MarketOpen.AddMinutes(decision);
            BuyBar = settings.MarketOpen.AddMinutes(decision + 2);
        }

        if (holding.IsMultiDay)
        {
            ExitBy = TimeOnly.MaxValue;
            Exits = [];
            var exits = new List<HoldingExit>();
            if (exitNumbers.TryGetValue(HoldingCatalog.MultiDayStopLoss.Name, out var stop))
            {
                exits.Add(HoldingExit.StopLoss(stop));
            }

            if (exitNumbers.TryGetValue(HoldingCatalog.TrailingStop.Name, out var trailing))
            {
                exits.Add(HoldingExit.TrailingStop(trailing));
            }

            if (exitNumbers.TryGetValue(HoldingCatalog.ExitRank.Name, out var rank))
            {
                ExitRank = (int)rank;
                exits.Add(HoldingExit.RankOut((int)rank));
            }

            if (exitNumbers.TryGetValue(HoldingCatalog.MultiDayTakeProfit.Name, out var profit))
            {
                exits.Add(HoldingExit.TakeProfit(profit));
            }

            if (holding.MaxHoldDays is { } days)
            {
                exits.Add(HoldingExit.DaysHeld(days));
            }

            _holdingExits = exits;
            return;
        }

        if (!exitNumbers.TryGetValue(BlockCatalog.ExitBy.Name, out var exitBy))
        {
            throw new ArgumentException("a same-day holding needs exitByMinute", nameof(exitNumbers));
        }

        ExitBy = settings.MarketOpen.AddMinutes((int)exitBy);
        var sameDay = new List<ExitBlock> { new LatestHoldingTimeExit(ExitBy) };
        if (exitNumbers.TryGetValue(BlockCatalog.TakeProfit.Name, out var takeProfit))
        {
            sameDay.Add(new TakeProfitExit(takeProfit));
        }

        if (exitNumbers.TryGetValue(BlockCatalog.StopLoss.Name, out var stopLoss))
        {
            sameDay.Add(new StopLossExit(stopLoss));
        }

        sameDay.AddRange(optionalExits);
        Exits = sameDay;
    }

    /// <summary>The entry blocks, all of which must be true (AND).</summary>
    public IReadOnlyList<EntryBlock> Entries { get; }

    /// <summary>The same-day exits in the order they are asked (none for a multi-day holding).</summary>
    public IReadOnlyList<ExitBlock> Exits { get; }

    public RuleSettings Settings { get; }

    /// <summary>The holding of a format 3 combination, or <c>null</c> for format 2 (same-day).</summary>
    public HoldingSetting? Holding { get; }

    /// <summary>The holding style the rule's buys open.</summary>
    public HoldingStyle Style => Holding?.Kind ?? HoldingStyle.SameDay;

    /// <summary>True when a minute block is among the entries (then the combination's turning true on a bar buys).</summary>
    public bool HasMinuteEntry { get; }

    /// <summary>Market time from which a same-day holding is sold and nothing is bought (<see cref="TimeOnly.MaxValue"/> for a multi-day holding).</summary>
    public TimeOnly ExitBy { get; }

    /// <summary>Start of the bar on whose close daily judgments and multi-day exits are made, or <c>null</c>.</summary>
    public TimeOnly? DecisionBar { get; }

    /// <summary>Start of the bar on whose close a daily-only combination buys (two minutes after <see cref="DecisionBar"/>).</summary>
    public TimeOnly? BuyBar { get; }

    /// <summary>The rank exit, or <c>null</c>.</summary>
    public int? ExitRank { get; }

    /// <summary>
    /// True for an <c>open</c> holding with no multi-day exit at all: the rule never sells what it bought (docs/holding-period.md
    /// 4.3, 6.2). When such a rule retires, the server sells its holdings after <c>Risk:OrphanHoldingMaxDays</c> (H9).
    /// </summary>
    public bool NeverSells => Holding is { Kind: HoldingStyle.Open } && _holdingExits.Count == 0;

    public string Name => Settings.NameFor(BlockCatalog.RuleType);

    public Task<TradeSignal?> EvaluateAsync(StrategyContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Position is { Quantity: > 0 } held)
        {
            return Task.FromResult(Holding is { IsMultiDay: true } ? ExitMultiDay(context, held) : Exit(context, held));
        }

        return Task.FromResult(Enter(context));
    }

    private TradeSignal? Exit(StrategyContext context, Position held)
    {
        var input = new ExitInput(context, SessionBars(context), held.AveragePurchasePrice);
        foreach (var exit in Exits)
        {
            if (exit.Check(input) is { } why)
            {
                return new TradeSignal(context.Symbol, OrderSide.Sell, OrderType.Market, held.Quantity, null, Reason(why), context.AsOf);
            }
        }

        return null;
    }

    /// <summary>docs/holding-period.md 4.3: once a day on the decision bar, from the day after the buy.</summary>
    private TradeSignal? ExitMultiDay(StrategyContext context, Position held)
    {
        if (context.LastBar.Time != DecisionBar || context.DaysHeld == 0 || context.BoughtOn == context.LastBar.Date || IsWithheld(context))
        {
            return null;
        }

        var average = context.DividendAdjustedAveragePrice ?? held.AveragePurchasePrice;
        var input = new HoldingExitInput(context, average);
        foreach (var exit in _holdingExits)
        {
            if (exit.Check(input) is { } why)
            {
                return Sell(context, held, why);
            }
        }

        // A rebalance day sells what the entry no longer holds true for; with an exit rank, that rank alone decides.
        if (Holding!.Kind == HoldingStyle.Rebalance
            && ExitRank is null
            && IsRebalanceDay(context)
            && AllTrue(Day(context, SessionBars(context))) is null)
        {
            return Sell(context, held, $"rebalance day ({HoldingCatalog.NameOf(Holding.Rebalance!.Value)}): the entry is no longer true");
        }

        return null;
    }

    private TradeSignal? Enter(StrategyContext context)
    {
        if (context.LastBar.CloseTime >= ExitBy || context.LastBar.Time < Settings.MarketOpen || context.LastPrice <= 0m)
        {
            return null;
        }

        var bars = SessionBars(context);
        if (Holding is null)
        {
            return EnterOnTurn(context, bars, context.LastPrice);
        }

        // Daily judgments and multi-day buys wait out a day whose previous close was withheld (docs/holding-period.md 5.4).
        var daily = Entries.Any(e => e is DailyEntryBlock);
        if ((daily || Holding.IsMultiDay) && IsWithheld(context))
        {
            return null;
        }

        if (Holding.TargetPositions is { } target && context.Balance.Positions.Count(p => p.Quantity > 0) >= target)
        {
            return null;
        }

        if (Holding.Kind == HoldingStyle.Rebalance && !IsRebalanceDay(context))
        {
            return null;
        }

        if (HasMinuteEntry)
        {
            return EnterOnTurn(context, bars, context.LastPrice);
        }

        // Only daily blocks: once a day on the buy bar, by yesterday's daily bars.
        if (context.LastBar.Time != BuyBar)
        {
            return null;
        }

        var day = Day(context, bars);
        var why = AllTrue(day);
        if (why is null)
        {
            return null;
        }

        // Newly true (4.2): the blocks that can be judged on the day before yesterday were not all true then. A
        // rebalance holding buys whatever is true on its rebalance day; a combination of only mf-rank buys while true.
        var judged = Entries.OfType<DailyEntryBlock>().Where(b => b.HasYesterday).ToList();
        if (Holding.Kind != HoldingStyle.Rebalance && judged.Count > 0 && context.DailyBars.Count > 0)
        {
            var before = context.DailyBars.Take(context.DailyBars.Count - 1).ToList();
            if (judged.All(b => b.CheckDaily(before, context.Rank) is not null))
            {
                return null;
            }
        }

        // The price of the size: yesterday's close, known before the day, so the daily-only backtest sizes the same.
        var price = context.DailyBars.Count > 0 ? context.DailyBars[^1].Close : context.LastPrice;
        return Buy(context, price, why);
    }

    /// <summary>Buy on the bar on which the combination turns true (the daily blocks give the same answer on both).</summary>
    private TradeSignal? EnterOnTurn(StrategyContext context, List<MinuteBar> bars, decimal price)
    {
        var why = AllTrue(Day(context, bars));
        if (why is null)
        {
            return null;
        }

        // Only the bar on which the combination turns true buys.
        if (bars.Count > 1 && AllTrue(Day(context, bars.Take(bars.Count - 1).ToList())) is not null)
        {
            return null;
        }

        return Buy(context, price, why);
    }

    private TradeSignal? Buy(StrategyContext context, decimal price, string why)
    {
        var budget = Math.Min(Settings.BudgetPerBuy, context.Balance.OrderableCash / CostAllowance);
        if (Holding?.TargetPositions is { } target)
        {
            budget = Math.Min(budget, context.Balance.TotalEvaluationAmount / target);
        }

        var quantity = budget <= 0m || price <= 0m ? 0 : (int)Math.Floor(budget / price);

        // Sized at yesterday's close, but never more than the one-order limit or the cash pays for at today's price:
        // after a gap up the order would otherwise be refused whole.
        if (price != context.LastPrice && context.LastPrice > 0m)
        {
            var cap = Math.Min(Settings.BudgetPerBuy, context.Balance.OrderableCash / CostAllowance);
            quantity = Math.Min(quantity, (int)Math.Floor(cap / context.LastPrice));
        }

        return quantity <= 0
            ? null
            : new TradeSignal(context.Symbol, OrderSide.Buy, OrderType.Market, quantity, null, Reason(why), context.AsOf)
            {
                Holding = Style,
                PositionWeightPercent = Holding?.PositionWeightPercent
            };
    }

    private TradeSignal Sell(StrategyContext context, Position held, string why) =>
        new(context.Symbol, OrderSide.Sell, OrderType.Market, held.Quantity, null, Reason(why), context.AsOf);

    private bool IsRebalanceDay(StrategyContext context) =>
        Holding?.Rebalance is { } cadence && HoldingCatalog.IsRebalanceDay(cadence, context.LastBar.Date, context.PreviousTradingDay);

    private static bool IsWithheld(StrategyContext context) => context.Session.PreviousCloseBasis == PreviousCloseBasis.Withheld;

    private static BlockDay Day(StrategyContext context, IReadOnlyList<MinuteBar> bars) =>
        new(bars, context.Session.PreviousClose) { DailyBars = context.DailyBars, Rank = context.Rank };

    /// <summary>The reasons of the entry blocks joined by " &amp; " when every one is true, else <c>null</c>.</summary>
    private string? AllTrue(BlockDay day)
    {
        var reasons = new List<string>(Entries.Count);
        foreach (var block in Entries)
        {
            if (block.Check(day) is not { } why)
            {
                return null;
            }

            reasons.Add($"{block.Label}: {why}");
        }

        return string.Join(" & ", reasons);
    }

    private List<MinuteBar> SessionBars(StrategyContext context) =>
        context.Bars.Where(b => b.Time >= Settings.MarketOpen).ToList();

    private string Reason(string why) => $"{Name}: {why}";
}

/// <summary>What a multi-day exit may read: the context and the average purchase price adjusted to this morning.</summary>
public sealed record HoldingExitInput(StrategyContext Context, decimal AveragePurchasePrice)
{
    /// <summary>Yesterday's finished daily close adjusted to this morning, or <c>null</c> when no daily bar is known.</summary>
    public decimal? LastClose => Context.DailyBars.Count > 0 ? Context.DailyBars[^1].Close : null;
}

/// <summary>
/// A multi-day exit (docs/holding-period.md 4.3), all optional. Each answers "sell the holding today" from yesterday's
/// finished daily bars, today's feed rank and the holding's buy date; never from today's minute bars.
/// </summary>
public sealed class HoldingExit
{
    private readonly Func<HoldingExitInput, string?> _check;

    private HoldingExit(string name, Func<HoldingExitInput, string?> check)
    {
        Name = name;
        _check = check;
    }

    /// <summary>The exit's number name.</summary>
    public string Name { get; }

    /// <summary>Why to sell today, or <c>null</c>.</summary>
    public string? Check(HoldingExitInput input) => _check(input);

    /// <summary>1: yesterday's close is this many percent under the average purchase price.</summary>
    public static HoldingExit StopLoss(decimal percent) => new(HoldingCatalog.MultiDayStopLoss.Name, input =>
        input.LastClose is { } close && input.AveragePurchasePrice > 0m && close <= input.AveragePurchasePrice * (1m - percent / 100m)
            ? $"stop loss {Format(percent)}% (yesterday's close {Format(close)})"
            : null);

    /// <summary>2: yesterday's close is this many percent under the highest close since the buy; the buy price counts as the first high.</summary>
    public static HoldingExit TrailingStop(decimal percent) => new(HoldingCatalog.TrailingStop.Name, input =>
    {
        if (input.LastClose is not { } close || input.AveragePurchasePrice <= 0m)
        {
            return null;
        }

        var high = input.AveragePurchasePrice;
        if (input.Context.BoughtOn is { } bought)
        {
            foreach (var bar in input.Context.DailyBars)
            {
                if (bar.Date >= bought)
                {
                    high = Math.Max(high, bar.Close);
                }
            }
        }

        return close <= high * (1m - percent / 100m)
            ? $"trailing stop {Format(percent)}% (yesterday's close {Format(close)}, high {Format(high)})"
            : null;
    });

    /// <summary>3: today's feed ranks it worse than this, or not at all. Without a feed today nothing is sold.</summary>
    public static HoldingExit RankOut(int exitRank) => new(HoldingCatalog.ExitRank.Name, input =>
        !input.Context.RanksKnown
            ? null
            : input.Context.Rank is not { } rank
                ? $"not in today's feed (exitRank {exitRank})"
                : rank > exitRank ? $"rank {rank} is past exitRank {exitRank}" : null);

    /// <summary>4: yesterday's close is this many percent above the average purchase price.</summary>
    public static HoldingExit TakeProfit(decimal percent) => new(HoldingCatalog.MultiDayTakeProfit.Name, input =>
        input.LastClose is { } close && input.AveragePurchasePrice > 0m && close >= input.AveragePurchasePrice * (1m + percent / 100m)
            ? $"take profit {Format(percent)}% (yesterday's close {Format(close)})"
            : null);

    /// <summary>5: held this many trading days (the buy day is day 0).</summary>
    public static HoldingExit DaysHeld(int maxHoldDays) => new(HoldingCatalog.MaxHoldDays.Name, input =>
        input.Context.DaysHeld is { } days && days >= maxHoldDays ? $"held {days} trading days (maxHoldDays {maxHoldDays})" : null);

    private static string Format(decimal value) => Math.Round(value, 2).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
}
