namespace Stonk.Core.Interfaces;

/// <summary>
/// Tells the trading loop whether new buy signals for a symbol must be blocked today because its
/// morning base-price query did not succeed (docs/holding-period.md 5.4, H3). Exits (sells) for
/// already-held positions are never blocked so stop-loss and target exits still run.
/// When morning base-price estimation is off (the default), <see cref="IsDecisionBlocked"/> always returns <c>false</c>.
/// </summary>
public interface IMorningBasePriceGate
{
    bool IsDecisionBlocked(string symbol, DateOnly marketDate);
}

/// <summary>Blocks nothing: used when morning base-price estimation is not wired or is off.</summary>
public sealed class NoMorningBasePriceGate : IMorningBasePriceGate
{
    public static NoMorningBasePriceGate Instance { get; } = new();

    private NoMorningBasePriceGate()
    {
    }

    public bool IsDecisionBlocked(string symbol, DateOnly marketDate) => false;
}
