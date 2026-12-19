namespace Stonk.Core.Interfaces;

/// <summary>
/// Tells the trading loop whether a symbol's trading decisions must be skipped today because its
/// morning base-price query did not succeed (docs/holding-period.md 5.4, H3: "조회가 실패한 종목은
/// 기준가를 모르는 것으로 보고 ... 판단하지 않는다"). When morning base-price estimation is off
/// (the default), <see cref="IsDecisionBlocked"/> always returns <c>false</c>.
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
