namespace Stonk.Backtest;

/// <summary>The clock the backtest hands to RiskGuard: it shows the simulated market time.</summary>
public sealed class SimulatedClock : TimeProvider
{
    private DateTimeOffset _utcNow = DateTimeOffset.UnixEpoch;

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void Set(DateTimeOffset instant) => _utcNow = instant.ToUniversalTime();
}
