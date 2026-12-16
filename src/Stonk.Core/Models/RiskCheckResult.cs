namespace Stonk.Core.Models;

public sealed record RiskCheckResult(bool IsAllowed, string? RejectionReason = null)
{
    public static RiskCheckResult Allow() => new(true);

    public static RiskCheckResult Reject(string reason) => new(false, reason);
}
