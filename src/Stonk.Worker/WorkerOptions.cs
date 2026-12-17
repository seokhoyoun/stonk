namespace Stonk.Worker;

public sealed class WorkerOptions
{
    public const string SectionName = "Worker";

    /// <summary>Domestic stock symbols to monitor during market hours (6-digit KRX codes).</summary>
    public List<string> WatchSymbols { get; set; } = [];

    /// <summary>Polling interval in seconds while the KRX market is open.</summary>
    public int PollIntervalSeconds { get; set; } = 5;

    /// <summary>Polling interval in seconds while the KRX market is closed.</summary>
    public int ClosedMarketPollIntervalSeconds { get; set; } = 60;

    /// <summary>
    /// How long after its close a minute bar may still be handed to the trading rule.
    /// A bar that shows up later than this (a slow or failed query) is recorded and
    /// joins the day's history, but the rule is not asked about it: deciding on it
    /// would be deciding on a stale price.
    /// </summary>
    public int MaxBarEvaluationDelaySeconds { get; set; } = 30;

    /// <summary>
    /// Seconds to wait after a minute ends before asking the broker for its bar
    /// (the broker needs a moment to finish it; asking sooner only costs calls).
    /// </summary>
    public int BarSettleSeconds { get; set; } = 3;
}
