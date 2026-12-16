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
}
