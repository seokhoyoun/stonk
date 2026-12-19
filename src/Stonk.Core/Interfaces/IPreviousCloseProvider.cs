using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Core.Interfaces;

/// <summary>
/// The previous trading day's closing price of a symbol, for the day summary a
/// rule receives. The live worker answers from the same recorded bar files the
/// backtest reads, so both give a rule the same value (or both none).
/// </summary>
public interface IPreviousCloseProvider
{
    /// <summary>The close of the last bar on the latest recorded date before <paramref name="today"/>, or <c>null</c>.</summary>
    decimal? GetPreviousClose(string symbol, DateOnly today);

    /// <summary>
    /// The previous close and what it is (docs/holding-period.md 5.5): the base price when it is known, the last close
    /// otherwise. A provider that does not look at base prices answers <see cref="PreviousCloseBasis.Unchecked"/>.
    /// </summary>
    PreviousCloseAnswer GetPreviousCloseAnswer(string symbol, DateOnly today) =>
        PreviousCloseAnswer.Unchecked(GetPreviousClose(symbol, today));
}

/// <summary>Knows no previous close.</summary>
public sealed class NoPreviousCloseProvider : IPreviousCloseProvider
{
    public static NoPreviousCloseProvider Instance { get; } = new();

    public decimal? GetPreviousClose(string symbol, DateOnly today) => null;
}
