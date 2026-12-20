using Stonk.Core.Models;

namespace Stonk.Backtest;

/// <summary>
/// A rule that can tell, from a symbol's bars alone, that it makes no signal on a bar
/// while the symbol is not held. The search's fast rules have it
/// (<see cref="Search.FastBlockRule"/>, <see cref="Search.EntryScreen"/>).
///
/// The engine asks it before building the balance and the context: when nothing of the
/// symbol is held and <see cref="FlatScreen.CannotEnter"/> says so, the engine moves on
/// without calling the rule, because the rule would have answered "no signal" and done
/// nothing else. The answer must be the rule's own on the same bars, or results change
/// (tests compare runs with and without it).
/// </summary>
public interface IFlatScreen
{
    /// <summary>
    /// What decides <see cref="MayEnter"/>: two screens with the same key give the same answer
    /// on the same bars and previous close. The search shares the count of entry bars by it.
    /// </summary>
    string EntryKey { get; }

    /// <summary>The rule buys only on a bar that closes before this time; <c>null</c> when the screen does not know such a time.</summary>
    TimeOnly? LatestEntryClose { get; }

    /// <summary>
    /// Whether the rule may buy on the last of <paramref name="bars"/> when the symbol is not
    /// held, leaving <see cref="LatestEntryClose"/> aside. <c>false</c> means it surely does not.
    /// </summary>
    /// <param name="bars">The symbol's bars of the day so far (the ones a context would show), the last one just closed.</param>
    /// <param name="previousClose">The symbol's close on the day before, as the context's session would show it.</param>
    bool MayEnter(IReadOnlyList<MinuteBar> bars, decimal? previousClose);
}

/// <summary>
/// A rule that can tell, from a symbol's bars alone, that it makes no signal on a bar while the symbol is held: the
/// search's fast block interpreter with a multi-day holding, which sells only on its decision bar
/// (<see cref="Search.FastBlockRule"/>, issue #129). The engine then moves on without building the balance and the
/// context. As with <see cref="IFlatScreen"/>, the answer must be the rule's own, or results change (tests compare).
/// </summary>
public interface IHeldScreen
{
    /// <summary>
    /// <c>true</c> when the rule surely makes no signal on the last of <paramref name="bars"/> for a symbol it holds.
    /// </summary>
    /// <param name="bars">The symbol's bars of the day so far, the last one just closed.</param>
    bool KeepsWithoutSignal(IReadOnlyList<MinuteBar> bars);
}

public static class FlatScreen
{
    /// <summary>
    /// <c>true</c> when the rule surely makes no signal on the last of <paramref name="bars"/>
    /// for a symbol it does not hold: the bar closes at or after the latest entry time, or
    /// <see cref="IFlatScreen.MayEnter"/> says no.
    /// </summary>
    public static bool CannotEnter(this IFlatScreen screen, IReadOnlyList<MinuteBar> bars, decimal? previousClose)
    {
        ArgumentNullException.ThrowIfNull(screen);
        ArgumentNullException.ThrowIfNull(bars);

        // The screens catch up on skipped bars at their next call, so this need not read the bar.
        if (screen.LatestEntryClose is { } latest && bars[^1].CloseTime >= latest)
        {
            return true;
        }

        return !screen.MayEnter(bars, previousClose);
    }
}
