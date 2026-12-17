using Microsoft.Extensions.Options;
using Stonk.Core.Interfaces;

namespace Stonk.Broker.Toss;

/// <summary>
/// Toss Securities has no paper-trading server: the API is the real account's
/// API, so the mode is always LIVE. What keeps orders from being sent is DryRun.
/// </summary>
public sealed class TossBrokerInfo : IBrokerInfo
{
    private readonly TossOptions _options;

    public TossBrokerInfo(IOptions<TossOptions> options)
    {
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
    }

    public string Name => "Toss";

    public string Mode => "LIVE";

    public bool HasCredentials => _options.HasCredentials;
}
