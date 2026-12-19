using Stonk.Core.Interfaces;
using Stonk.Core.Models;

namespace Stonk.Core.Rules.Blocks;

/// <summary>
/// The reference interpreter of a block combination (docs/rule-blocks.md 1.2, 4.2):
/// long only, one holding per symbol.
///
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
    }

    /// <summary>The entry blocks, all of which must be true (AND).</summary>
    public IReadOnlyList<EntryBlock> Entries { get; }

    /// <summary>The exits in the order they are asked.</summary>
    public IReadOnlyList<ExitBlock> Exits { get; }

    public RuleSettings Settings { get; }

    /// <summary>Market time from which a holding is sold and nothing is bought.</summary>
    public TimeOnly ExitBy { get; }

    public string Name => Settings.NameFor(BlockCatalog.RuleType);

    public Task<TradeSignal?> EvaluateAsync(StrategyContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Task.FromResult(context.Position is { Quantity: > 0 } held ? Exit(context, held) : Enter(context));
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

    private TradeSignal? Enter(StrategyContext context)
    {
        if (context.LastBar.CloseTime >= ExitBy || context.LastBar.Time < Settings.MarketOpen || context.LastPrice <= 0m)
        {
            return null;
        }

        var bars = SessionBars(context);
        var previousClose = context.Session.PreviousClose;
        var why = AllTrue(new BlockDay(bars, previousClose));
        if (why is null)
        {
            return null;
        }

        // Only the bar on which the combination turns true buys.
        if (bars.Count > 1 && AllTrue(new BlockDay(bars.Take(bars.Count - 1).ToList(), previousClose)) is not null)
        {
            return null;
        }

        var budget = Math.Min(Settings.BudgetPerBuy, context.Balance.OrderableCash / CostAllowance);
        var quantity = budget <= 0m ? 0 : (int)Math.Floor(budget / context.LastPrice);
        return quantity <= 0
            ? null
            : new TradeSignal(context.Symbol, OrderSide.Buy, OrderType.Market, quantity, null, Reason(why), context.AsOf);
    }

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
