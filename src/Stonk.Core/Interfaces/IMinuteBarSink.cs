using Stonk.Core.Models;

namespace Stonk.Core.Interfaces;

/// <summary>
/// Takes the minute bars the trading loop completes, for recording. An
/// implementation must return at once and must never throw: recording is not
/// allowed to slow down or stop the trading loop.
/// </summary>
public interface IMinuteBarSink
{
    void Offer(MinuteBar bar);
}

/// <summary>Drops every bar. Used when nothing records.</summary>
public sealed class NullMinuteBarSink : IMinuteBarSink
{
    public static NullMinuteBarSink Instance { get; } = new();

    public void Offer(MinuteBar bar)
    {
    }
}
