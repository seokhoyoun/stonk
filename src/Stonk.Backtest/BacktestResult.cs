using Stonk.Core.Models;

namespace Stonk.Backtest;

public enum FillKind
{
    /// <summary>An order from the rule, filled on the bar after its signal.</summary>
    Signal = 0,

    /// <summary>The engine's end-of-day sell, filled on the bar after the flatten time.</summary>
    Flatten = 1,

    /// <summary>
    /// The engine's end-of-day sell when the symbol had no later bar: filled at the
    /// day's last close, moved against the order by the configured ticks.
    /// </summary>
    FlattenAtLastClose = 2
}

/// <summary>A signal the rule returned, before any check.</summary>
public sealed record SignalRecord(
    DateOnly Date,
    TimeOnly Time,
    string EvaluatedSymbol,
    string Symbol,
    OrderSide Side,
    OrderType Type,
    int Quantity,
    decimal? LimitPrice,
    string Reason);

/// <summary>One execution.</summary>
/// <param name="Time">Start of the bar the order filled on.</param>
/// <param name="SignalTime">Close of the bar the order was decided on.</param>
/// <param name="ReferencePrice">The open of the fill bar (or the last close for <see cref="FillKind.FlattenAtLastClose"/>).</param>
/// <param name="SpreadSlippageCost">|Price - ReferencePrice| x Quantity for market orders; zero for limit orders.</param>
/// <param name="BarVolume">Volume of the fill bar, to judge whether the fill is believable.</param>
public sealed record FillRecord(
    DateOnly Date,
    TimeOnly Time,
    TimeOnly SignalTime,
    string Symbol,
    OrderSide Side,
    OrderType Type,
    FillKind Kind,
    int RequestedQuantity,
    int Quantity,
    decimal ReferencePrice,
    decimal Price,
    decimal Amount,
    decimal Commission,
    decimal Tax,
    decimal SpreadSlippageCost,
    decimal CashAfter,
    long BarVolume,
    string Reason);

/// <summary>Shares sold, matched against their average purchase cost.</summary>
/// <param name="NetPnL">GrossPnL minus the buy commission of the sold shares, the sell commission and the tax.</param>
public sealed record ClosedTrade(
    DateOnly Date,
    TimeOnly Time,
    string Symbol,
    int Quantity,
    decimal AverageBuyPrice,
    decimal SellPrice,
    decimal GrossPnL,
    decimal BuyCommission,
    decimal SellCommission,
    decimal Tax,
    decimal NetPnL);

public enum RejectionStage
{
    /// <summary>Refused by RiskGuard, the same class the live worker uses.</summary>
    RiskGuard = 0,

    /// <summary>Refused when placed: a cash-account rule (cash, holdings, tick grid).</summary>
    Submission = 1,

    /// <summary>Could not fill: no cash left at the fill price.</summary>
    Fill = 2,

    /// <summary>Never filled: limit not reached, no later bar, or cancelled by the end-of-day flatten.</summary>
    Expired = 3
}

public sealed record RejectedOrder(
    DateOnly Date,
    TimeOnly Time,
    string Symbol,
    OrderSide Side,
    OrderType Type,
    int Quantity,
    decimal Price,
    RejectionStage Stage,
    string Reason);

public sealed record DayResult(
    DateOnly Date,
    decimal StartEquity,
    decimal EndEquity,
    decimal NetPnL,
    decimal ReturnRate,
    decimal CumulativeReturnRate,
    int FillCount,
    int ClosedTradeCount,
    decimal TradedAmount,
    decimal Commission,
    decimal Tax,
    decimal SpreadSlippageCost,
    decimal EndCash,
    int OpenPositions,
    int WatchedSymbols,
    int WatchedSymbolsWithData,
    string WatchlistOrigin)
{
    /// <summary>
    /// What everything would bring if sold at the day's end (docs/holding-period.md 8.2, 청산 가치): cash and recognized
    /// dividends plus each holding at its last price moved the valuation ticks down, less sell commission and tax.
    /// <c>null</c> on a day made outside the engine; then the end equity stands in.
    /// </summary>
    public decimal? LiquidationValue { get; init; }

    /// <summary>
    /// The over-night part of the day's result (7.2): for each holding carried into the day, its shares times the day's
    /// first open less the last price it was carried with (after any factor-day adjustment).
    /// </summary>
    public decimal GapPnL { get; init; }

    /// <summary>After-tax cash dividends recognized into equity this day (5.6).</summary>
    public decimal DividendNet { get; init; }
}

/// <summary>
/// One holding from the fill that opened it to the fill that closed it, or to the end of the run (docs/holding-period.md
/// 8.2, 보유 구간). A same-day trade is one interval.
/// </summary>
/// <param name="SoldOn">The trading day the last share was sold, or <c>null</c> when it was still held at the end.</param>
/// <param name="TradingDaysHeld">Trading days of the run from the buy day to the sell day (or the last day): 0 for a same-day trade.</param>
/// <param name="RealizedPnL">Net realized result of its sales (after costs); for one still held, of its sales so far.</param>
public sealed record HoldingInterval(
    string Symbol,
    HoldingStyle Style,
    DateOnly BoughtOn,
    DateOnly? SoldOn,
    int TradingDaysHeld,
    decimal RealizedPnL);

/// <summary>A holding still held at the end of the run, valued without selling it (docs/holding-period.md 8.2, 4).</summary>
/// <param name="LiquidationValue">Its shares at the last price moved the valuation ticks down, less sell commission and tax.</param>
/// <param name="UnrealizedPnL"><see cref="LiquidationValue"/> less what is left of its cost (buy commission included).</param>
public sealed record EndingHolding(
    string Symbol,
    HoldingStyle Style,
    DateOnly? BoughtOn,
    int Quantity,
    decimal AveragePrice,
    decimal LastPrice,
    decimal LiquidationValue,
    decimal UnrealizedPnL);

/// <summary>One cash dividend recognized or paid during a backtest run (docs/holding-period.md 5.6).</summary>
/// <param name="EventKind"><c>"accrued"</c>, <c>"recognized"</c>, or <c>"paid"</c>.</param>
public sealed record CashDividendEvent(
    DateOnly Date,
    string EventKind,
    string Symbol,
    DateOnly ExDate,
    DateOnly PayDate,
    DateOnly RecognizedOn,
    int Quantity,
    decimal DividendPerShare,
    decimal GrossAmount,
    decimal Tax,
    decimal NetAmount,
    bool DisclosedAfterExDate);

public sealed record BacktestResult(
    string StrategyName,
    BacktestSettings Settings,
    string WatchlistDescription,
    IReadOnlyList<string> DataSources,
    IReadOnlyList<DayResult> Days,
    IReadOnlyList<SignalRecord> Signals,
    IReadOnlyList<FillRecord> Fills,
    IReadOnlyList<ClosedTrade> Trades,
    IReadOnlyList<RejectedOrder> RejectedOrders,
    IReadOnlyList<string> Notes,
    decimal MinimumCash)
{
    /// <summary>What the previous close of each symbol-day the run read was (docs/holding-period.md 5.5).</summary>
    public PreviousCloseCounts PreviousCloses { get; init; } = PreviousCloseCounts.Zero;

    /// <summary>True when any bar that was read came from the synthetic generator.</summary>
    public bool UsesSyntheticData => DataSources.Contains(Stonk.Core.MarketData.MinuteBarFile.SourceSynthetic);

    /// <summary>Cash dividend events (recognized and paid) recorded during the run (H6).</summary>
    public IReadOnlyList<CashDividendEvent> Dividends { get; init; } = [];

    /// <summary>Recognized net cash dividends still awaiting their payment date at the end of the run (included in final equity).</summary>
    public decimal EndingReceivableDividends { get; init; }

    /// <summary>Every holding interval of the run, in the order they were opened (docs/holding-period.md 8.2).</summary>
    public IReadOnlyList<HoldingInterval> HoldingIntervals { get; init; } = [];

    /// <summary>The holdings left at the end, valued at their liquidation value (8.2, 4).</summary>
    public IReadOnlyList<EndingHolding> EndingHoldings { get; init; } = [];

    /// <summary>
    /// With the search's delisting rule (<see cref="LongHistory.SearchDelistings"/>): the holdings left at the end whose
    /// symbol had no bar on the last day, the delisted ones valued at 0. <c>null</c> without the rule.
    /// </summary>
    public IReadOnlyList<LongHistory.StuckHolding>? StuckHoldings { get; init; }

    /// <summary>Which engine made the result: <c>minute</c> or <c>daily</c> (the daily-only fast engine, 7.3).</summary>
    public string Engine { get; init; } = "minute";
}

/// <summary>
/// Symbol-days by what their previous close was (docs/holding-period.md 5.5): the base price, a last close because the
/// base price was not known, withheld because the base price was not known and the day opened more than 30% away, or
/// none at all (no bars on the day before).
/// </summary>
public sealed record PreviousCloseCounts(int BasePrice, int LastClose, int Withheld, int None)
{
    public static PreviousCloseCounts Zero { get; } = new(0, 0, 0, 0);

    /// <summary>Symbol-days whose base price was not known (a last close, or withheld).</summary>
    public int BasePriceUnknown => LastClose + Withheld;
}

/// <summary>Counts <see cref="PreviousCloseCounts"/> as a run goes.</summary>
internal sealed class PreviousCloseTally
{
    private int _basePrice;
    private int _lastClose;
    private int _withheld;
    private int _none;

    public void Add(PreviousCloseBasis basis)
    {
        switch (basis)
        {
            case PreviousCloseBasis.BasePrice:
                _basePrice++;
                break;
            case PreviousCloseBasis.LastClose:
            case PreviousCloseBasis.Unchecked:
                _lastClose++;
                break;
            case PreviousCloseBasis.Withheld:
                _withheld++;
                break;
            default:
                _none++;
                break;
        }
    }

    public PreviousCloseCounts ToCounts() => new(_basePrice, _lastClose, _withheld, _none);
}
