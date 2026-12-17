using System.Globalization;
using Stonk.Core.Models;

namespace Stonk.Worker.MarketData;

/// <summary>
/// Puts the bars collected minute by minute during the session next to the day's
/// final bars fetched after the close, and says where they differ: minutes the
/// program missed, and bars whose values changed afterwards (the closing bar).
/// </summary>
public static class MinuteBarComparison
{
    public static string Describe(IReadOnlyList<MinuteBar> live, IReadOnlyList<MinuteBar> final)
    {
        ArgumentNullException.ThrowIfNull(live);
        ArgumentNullException.ThrowIfNull(final);

        var liveByTime = live.ToDictionary(b => b.Time);
        var missedLive = final.Where(f => !liveByTime.ContainsKey(f.Time)).ToList();
        var changed = final.Where(f => liveByTime.TryGetValue(f.Time, out var l) && l != f).ToList();
        var notInFinal = live.Count(l => final.All(f => f.Time != l.Time));

        var summary = string.Create(CultureInfo.InvariantCulture,
            $"live={live.Count} final={final.Count} missedLive={missedLive.Count} changedAfterwards={changed.Count} onlyInLive={notInFinal}");
        return changed.Count == 0
            ? summary
            : summary + $" changedBars=[{string.Join(",", changed.Take(5).Select(b => b.Time.ToString("HH\\:mm", CultureInfo.InvariantCulture)))}]";
    }
}
