using Stonk.Backtest.LongHistory;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Backtest;

/// <summary>
/// The previous-close guard with the day's price limit (docs/daily-base-search.md D3): ±15% before 2015-06-15, the
/// shared <see cref="PreviousCloseAnswer.GuardBand"/> (±30%) from then on. The research tools wrap
/// <see cref="PreviousCloseAnswer.ForOpen"/> here and leave <c>Stonk.Core</c> alone (8절), so a day from 2015-06-15 on
/// goes through exactly the shared code the live worker runs.
/// </summary>
public static class DatedGuardBand
{
    /// <summary>
    /// How far the open of <paramref name="day"/> may be from an unchecked last close before the day is taken for a
    /// corporate action day: the day's price limit (<see cref="LongHistoryRules.PriceLimitOn"/>).
    /// </summary>
    public static decimal On(DateOnly day) => day >= LongHistoryRules.ThirtyPercentLimitFrom ? PreviousCloseAnswer.GuardBand : LongHistoryRules.PriceLimitOn(day);

    /// <summary>
    /// <see cref="PreviousCloseAnswer.ForOpen"/> with the band of <paramref name="day"/>: from 2015-06-15 on it is that
    /// call unchanged; before it, a last close is also withheld when the open is more than ±15% away from it.
    /// </summary>
    public static (decimal? Value, PreviousCloseBasis Basis) ForOpen(PreviousCloseAnswer answer, DateOnly day, decimal open)
    {
        ArgumentNullException.ThrowIfNull(answer);
        if (day < LongHistoryRules.ThirtyPercentLimitFrom
            && answer.Basis == PreviousCloseBasis.LastClose
            && answer.Value is { } last
            && last > 0m
            && Math.Abs(open / last - 1m) > On(day))
        {
            return (null, PreviousCloseBasis.Withheld);
        }

        return answer.ForOpen(open);
    }

    /// <summary>
    /// What a search's saved state is tied to when its dates reach before 2015-06-15 (the resume check): only then does
    /// the band differ from the shared one, so a search over later days keeps its state.
    /// </summary>
    public const string Revision = "guard-band=dated 1";
}
