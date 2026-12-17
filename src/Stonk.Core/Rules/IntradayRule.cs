using System.Globalization;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;

namespace Stonk.Core.Rules;

/// <summary>
/// What the intraday rule types share: long only, one holding per symbol, the
/// exits (take profit, stop loss, latest holding time) and the size of a buy.
///
/// A rule keeps no memory between calls. Everything it decides on comes from the
/// <see cref="StrategyContext"/> it is handed (the day's finished bars and the
/// holding), so it decides the same way in the backtest and in the live worker,
/// and again after a restart.
/// </summary>
public abstract class IntradayRule : ITradingStrategy
{
    /// <summary>
    /// A buy leaves this share of the orderable cash for its commission, so a buy
    /// sized at the whole cash is not refused for a few won. 0.3% is more than any
    /// commission rate the backtest or the virtual fills use by default.
    /// </summary>
    private const decimal CostAllowance = 1.003m;

    protected IntradayRule(decimal takeProfitPercent, decimal stopLossPercent, int exitByMinute, RuleSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(takeProfitPercent);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stopLossPercent);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(exitByMinute);
        TakeProfitPercent = takeProfitPercent;
        StopLossPercent = stopLossPercent;
        ExitByMinute = exitByMinute;
        Settings = settings;
        ExitBy = settings.MarketOpen.AddMinutes(exitByMinute);
    }

    public decimal TakeProfitPercent { get; }

    public decimal StopLossPercent { get; }

    public int ExitByMinute { get; }

    public RuleSettings Settings { get; }

    /// <summary>Market time from which a holding is sold and nothing is bought.</summary>
    public TimeOnly ExitBy { get; }

    /// <summary>The rule type, and the recipe it came from (for the report and the signals' reasons).</summary>
    public string Name => Settings.NameFor(RuleType);

    /// <summary>The rule type's name in <see cref="RuleCatalog"/>.</summary>
    public abstract string RuleType { get; }

    public Task<TradeSignal?> EvaluateAsync(StrategyContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Task.FromResult(context.Position is { Quantity: > 0 } held ? Exit(context, held) : Enter(context));
    }

    /// <summary>
    /// Whether the rule buys on the bar that just closed. Called only when nothing
    /// is held and the bar closed before <see cref="ExitBy"/>. Must look only at
    /// <paramref name="bars"/> (the day's finished bars at or after the open).
    /// </summary>
    protected abstract string? EntryReason(IReadOnlyList<MinuteBar> bars);

    private TradeSignal? Exit(StrategyContext context, Position held)
    {
        var average = held.AveragePurchasePrice;
        var price = context.LastPrice;
        string? why = null;
        if (context.LastBar.CloseTime >= ExitBy)
        {
            why = $"latest holding time {ExitBy:HH\\:mm}";
        }
        else if (average > 0m && price >= average * (1m + TakeProfitPercent / 100m))
        {
            why = $"take profit {Format(TakeProfitPercent)}%";
        }
        else if (average > 0m && price <= average * (1m - StopLossPercent / 100m))
        {
            why = $"stop loss {Format(StopLossPercent)}%";
        }

        return why is null
            ? null
            : new TradeSignal(context.Symbol, OrderSide.Sell, OrderType.Market, held.Quantity, null, Reason(why), context.AsOf);
    }

    private TradeSignal? Enter(StrategyContext context)
    {
        if (context.LastBar.CloseTime >= ExitBy || context.LastBar.Time < Settings.MarketOpen || context.LastPrice <= 0m)
        {
            return null;
        }

        var bars = context.Bars.Where(b => b.Time >= Settings.MarketOpen).ToList();
        var why = EntryReason(bars);
        if (why is null)
        {
            return null;
        }

        // The size comes from the server's settings, never from a recipe: the
        // single-order cap, and no more than the cash that can be spent.
        var budget = Math.Min(Settings.BudgetPerBuy, context.Balance.OrderableCash / CostAllowance);
        var quantity = budget <= 0m ? 0 : (int)Math.Floor(budget / context.LastPrice);
        return quantity <= 0
            ? null
            : new TradeSignal(context.Symbol, OrderSide.Buy, OrderType.Market, quantity, null, Reason(why), context.AsOf);
    }

    private string Reason(string why) => $"{Name}: {why}";

    protected static string Format(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);
}

/// <summary>
/// Opening-range breakout ("장 초반 고가 돌파"): the opening range is the bars that
/// started in the first <see cref="RangeMinutes"/> minutes after the open. The rule
/// buys on the close of the first later bar that closes above the range's high,
/// once a day per symbol (a later close above it, after an exit, is not a new break).
/// </summary>
public sealed class OpeningRangeBreakoutRule : IntradayRule
{
    public OpeningRangeBreakoutRule(
        int rangeMinutes, decimal takeProfitPercent, decimal stopLossPercent, int exitByMinute, RuleSettings settings)
        : base(takeProfitPercent, stopLossPercent, exitByMinute, settings)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rangeMinutes);
        RangeMinutes = rangeMinutes;
        RangeEnd = settings.MarketOpen.AddMinutes(rangeMinutes);
    }

    public int RangeMinutes { get; }

    /// <summary>Market time the opening range ends; a bar starting here is the first that can break it.</summary>
    public TimeOnly RangeEnd { get; }

    public override string RuleType => RuleCatalog.OpeningRangeBreakout;

    protected override string? EntryReason(IReadOnlyList<MinuteBar> bars)
    {
        var last = bars[^1];
        if (last.Time < RangeEnd)
        {
            return null; // the range is still forming
        }

        var range = bars.Where(b => b.Time < RangeEnd).ToList();
        if (range.Count == 0)
        {
            return null; // no bar in the range (a late open): no range, no trade
        }

        var high = range.Max(b => b.High);
        if (last.Close <= high)
        {
            return null;
        }

        // Only the first close above the range high is a break.
        for (var i = range.Count; i < bars.Count - 1; i++)
        {
            if (bars[i].Close > high)
            {
                return null;
            }
        }

        return $"close {Format(last.Close)} broke the {RangeMinutes}-minute opening high {Format(high)}";
    }
}

/// <summary>
/// Oversold rebound ("과하게 빠진 뒤의 반등"): the day's high so far, the lowest low
/// after it, and the last close. The rule buys on the close of the first bar on
/// which the low is at least <see cref="DropPercent"/> under the high and the close
/// is at least <see cref="ReboundPercent"/> above the low. It buys again only after
/// the condition has gone away and come back (a new fall and a new turn).
/// </summary>
public sealed class OversoldReboundRule : IntradayRule
{
    public OversoldReboundRule(
        decimal dropPercent, decimal reboundPercent, decimal takeProfitPercent, decimal stopLossPercent, int exitByMinute, RuleSettings settings)
        : base(takeProfitPercent, stopLossPercent, exitByMinute, settings)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dropPercent);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(reboundPercent);
        DropPercent = dropPercent;
        ReboundPercent = reboundPercent;
    }

    public decimal DropPercent { get; }

    public decimal ReboundPercent { get; }

    public override string RuleType => RuleCatalog.OversoldRebound;

    protected override string? EntryReason(IReadOnlyList<MinuteBar> bars)
    {
        var now = Turn(bars, bars.Count);
        if (now is null || Turn(bars, bars.Count - 1) is not null)
        {
            return null; // no turn, or the turn was already there on the bar before
        }

        var (high, low) = now.Value;
        return $"fell from {Format(high)} to {Format(low)} and closed {Format(bars[^1].Close)}";
    }

    /// <summary>The high and the low after it when the first <paramref name="count"/> bars show the fall and the turn.</summary>
    private (decimal High, decimal Low)? Turn(IReadOnlyList<MinuteBar> bars, int count)
    {
        if (count < 2)
        {
            return null;
        }

        var highIndex = 0;
        for (var i = 1; i < count; i++)
        {
            if (bars[i].High > bars[highIndex].High)
            {
                highIndex = i;
            }
        }

        if (highIndex >= count - 1)
        {
            return null; // the high is the last bar: nothing has fallen yet
        }

        var high = bars[highIndex].High;
        var low = decimal.MaxValue;
        for (var i = highIndex + 1; i < count; i++)
        {
            low = Math.Min(low, bars[i].Low);
        }

        var fell = low <= high * (1m - DropPercent / 100m);
        var turned = bars[count - 1].Close >= low * (1m + ReboundPercent / 100m);
        return fell && turned ? (high, low) : null;
    }
}

/// <summary>"Do not trade": the recipe the search hands over when nothing beat doing nothing.</summary>
public sealed class NoTradeRule(RuleSettings settings) : ITradingStrategy
{
    public RuleSettings Settings { get; } = settings ?? throw new ArgumentNullException(nameof(settings));

    public string Name => Settings.NameFor(RuleCatalog.NoTrade);

    public Task<TradeSignal?> EvaluateAsync(StrategyContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult<TradeSignal?>(null);
}
