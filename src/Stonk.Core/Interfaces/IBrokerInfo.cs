namespace Stonk.Core.Interfaces;

/// <summary>What the worker needs to know about the broker behind the contracts, without knowing which one it is.</summary>
public interface IBrokerInfo
{
    /// <summary>Short name for logs, e.g. <c>Toss</c>.</summary>
    string Name { get; }

    /// <summary>
    /// <c>LIVE</c> when the adapter talks to a real account's API, <c>PAPER</c> when it
    /// talks to a paper-trading server. Shown in the start log line the server's
    /// update script reads.
    /// </summary>
    string Mode { get; }

    /// <summary>False when no credentials are configured: the worker then makes no broker call at all.</summary>
    bool HasCredentials { get; }
}
