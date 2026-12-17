using System.Collections;
using Stonk.Core.Models;

namespace Stonk.Backtest;

/// <summary>
/// The first <c>count</c> bars of a day's growing list, frozen: bars added to the
/// list later do not appear in a view made earlier. The list itself only ever
/// holds bars that have already closed in the simulation.
/// </summary>
internal sealed class BarPrefixView : IReadOnlyList<MinuteBar>
{
    private readonly List<MinuteBar> _bars;

    public BarPrefixView(List<MinuteBar> bars, int count)
    {
        _bars = bars;
        Count = count;
    }

    public int Count { get; }

    public MinuteBar this[int index] => (uint)index < (uint)Count
        ? _bars[index]
        : throw new ArgumentOutOfRangeException(nameof(index));

    public IEnumerator<MinuteBar> GetEnumerator()
    {
        for (var i = 0; i < Count; i++)
        {
            yield return _bars[i];
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
