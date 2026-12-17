using System.Globalization;
using Stonk.Backtest;
using Stonk.Backtest.Data;
using Stonk.Core.Interfaces;
using Stonk.Core.Models;

namespace Stonk.Tests.Backtest;

/// <summary>Small helpers for hand-made bars and scripted rules.</summary>
internal static class BacktestTestKit
{
    public const string A = "005930";
    public const string B = "000660";
    public const string C = "035420";

    // 2026-12-16 is a Wednesday, 2026-12-17 a Thursday.
    public static readonly DateOnly Wednesday = new(2026, 12, 16);
    public static readonly DateOnly Thursday = new(2026, 12, 17);

    public static TimeOnly T(string hhmm) =>
        TimeOnly.ParseExact(hhmm, "HH\\:mm", CultureInfo.InvariantCulture);

    public static MinuteBar Bar(string symbol, DateOnly date, string time, decimal open, decimal high, decimal low, decimal close, long volume = 10_000) =>
        new(symbol, date, T(time), open, high, low, close, volume);

    /// <summary>A bar whose four prices are the same.</summary>
    public static MinuteBar Flat(string symbol, DateOnly date, string time, decimal price, long volume = 10_000) =>
        Bar(symbol, date, time, price, price, price, price, volume);

    /// <summary>Rates and ticks that make hand calculation easy: 0.05% commission, 0.20% tax, round up, one tick.</summary>
    public static BacktestSettings Settings(decimal cash = 1_000_000m, TimeOnly? flattenAt = null, bool flatten = false) => new()
    {
        InitialCash = cash,
        Costs = new CostSettings { CommissionRate = 0.0005m, SellTaxRate = 0.0020m, Rounding = CostRounding.Ceiling },
        Fills = new FillSettings { SpreadTicks = 1, SlippageTicks = 0 },
        FlattenAt = flatten ? flattenAt ?? new TimeOnly(15, 15) : null
    };

    public static Task<BacktestResult> RunAsync(
        InMemoryMinuteBarSource data,
        ITradingStrategy strategy,
        BacktestSettings settings,
        IWatchlistSource? watchlist = null) =>
        new BacktestEngine(data, watchlist ?? new AllDataSymbolsWatchlist(), settings)
            .RunAsync(strategy, TestContext.Current.CancellationToken);

    public static TradeSignal Buy(StrategyContext context, int quantity, decimal? limit = null) => new(
        context.Symbol, OrderSide.Buy, limit is null ? OrderType.Market : OrderType.Limit, quantity, limit, "test buy", context.AsOf);

    public static TradeSignal Sell(StrategyContext context, int quantity, decimal? limit = null) => new(
        context.Symbol, OrderSide.Sell, limit is null ? OrderType.Market : OrderType.Limit, quantity, limit, "test sell", context.AsOf);
}

/// <summary>A rule driven by a lambda. It records every context it was given.</summary>
internal sealed class ScriptedStrategy : ITradingStrategy
{
    private readonly Func<StrategyContext, TradeSignal?> _decide;

    public ScriptedStrategy(Func<StrategyContext, TradeSignal?> decide)
    {
        _decide = decide;
    }

    public List<StrategyContext> Contexts { get; } = [];

    /// <summary>What was visible at each call, copied at the time of the call.</summary>
    public List<(DateTimeOffset AsOf, string Symbol, MinuteBar[] Bars, SessionSummary Session)> Snapshots { get; } = [];

    public string Name => "scripted-test-strategy";

    public Task<TradeSignal?> EvaluateAsync(StrategyContext context, CancellationToken cancellationToken = default)
    {
        Contexts.Add(context);
        Snapshots.Add((context.AsOf, context.Symbol, context.Bars.ToArray(), context.Session));
        return Task.FromResult(_decide(context));
    }

    /// <summary>Signals by the market time of the bar that just closed, e.g. "09:00".</summary>
    public static ScriptedStrategy At(Dictionary<string, Func<StrategyContext, TradeSignal?>> byBarTime) => new(context =>
        byBarTime.TryGetValue(context.LastBar.Time.ToString("HH\\:mm", CultureInfo.InvariantCulture), out var decide)
            ? decide(context)
            : null);
}
