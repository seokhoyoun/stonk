using System.Globalization;
using Stonk.Core.Models;

namespace Stonk.Worker.MarketData;

/// <summary>
/// Puts a day's poll-sampled bars next to the broker's exact bars and says how far
/// apart they are. It also tries the exact bars one minute earlier and later:
/// if one of those fits clearly better, the broker stamps its bars differently
/// from what this code assumes (start of the minute).
/// </summary>
public static class MinuteBarComparison
{
    public static string Describe(IReadOnlyList<MinuteBar> polled, IReadOnlyList<MinuteBar> exact)
    {
        ArgumentNullException.ThrowIfNull(polled);
        ArgumentNullException.ThrowIfNull(exact);

        var exactByTime = exact.ToDictionary(b => b.Time);
        var common = polled.Where(p => exactByTime.ContainsKey(p.Time)).ToList();
        var sameClose = common.Count(p => exactByTime[p.Time].Close == p.Close);
        var sameRange = common.Count(p => exactByTime[p.Time].High == p.High && exactByTime[p.Time].Low == p.Low);
        var largestCloseGap = common.Count == 0 ? 0m : common.Max(p => Math.Abs(exactByTime[p.Time].Close - p.Close));

        return string.Create(CultureInfo.InvariantCulture,
            $"polled={polled.Count} exact={exact.Count} common={common.Count} sameClose={sameClose} sameHighLow={sameRange} " +
            $"largestCloseGap={largestCloseGap} polledVolume={polled.Sum(b => b.Volume)} exactVolume={exact.Sum(b => b.Volume)} " +
            $"sameCloseIfExactOneMinuteEarlier={CountSameClose(polled, exact, -1)} sameCloseIfExactOneMinuteLater={CountSameClose(polled, exact, 1)}");
    }

    private static int CountSameClose(IReadOnlyList<MinuteBar> polled, IReadOnlyList<MinuteBar> exact, int shiftMinutes)
    {
        var shifted = new Dictionary<TimeOnly, decimal>();
        foreach (var bar in exact)
        {
            shifted[bar.Time.AddMinutes(shiftMinutes)] = bar.Close;
        }

        return polled.Count(p => shifted.TryGetValue(p.Time, out var close) && close == p.Close);
    }
}
