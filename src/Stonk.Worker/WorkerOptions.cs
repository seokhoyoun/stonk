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

    /// <summary>
    /// Where the program keeps its own order records (docs/architecture.md). Its
    /// parent folder must exist (on the server: the worker's state directory).
    /// Without it nothing is kept across a restart, and real orders are not sent.
    /// </summary>
    public string OrderRecordsDirectory { get; set; } = "/var/lib/stonk-worker/orders";

    /// <summary>
    /// The request file of <c>Stonk.Worker positions close-all</c> (docs/holding-period.md 6.2): while it exists and
    /// the market is open, the trading loop sells every holding of the program and does not ask the rule. The worker
    /// removes it once nothing is left. Empty: the command cannot be used.
    /// </summary>
    public string CloseAllRequestFile { get; set; } = "/var/lib/stonk-worker/commands/close-all.json";

    /// <summary>
    /// How long an order a trading rule asked for may stay unfilled before what is
    /// left of it is cancelled. The default is one minute: the backtest assumes
    /// an order that does not fill on the bar after its signal lapses. 0 never cancels.
    /// The end-of-day flatten's own sell orders are not cancelled by this.
    /// </summary>
    public int UnfilledOrderLifetimeSeconds { get; set; } = 60;
}
