namespace Stonk.Worker.MarketData;

/// <summary>Recording of minute bars on the server (docs/market-data.md).</summary>
public sealed class MarketDataOptions
{
    public const string SectionName = "MarketData";

    /// <summary>
    /// On by default. Without broker credentials nothing is recorded whatever this says,
    /// and a missing or read-only folder only logs one warning.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Where the data goes. Its parent folder must already exist (on the server systemd
    /// creates it as the unit's StateDirectory); the worker does not create that parent.
    /// </summary>
    public string DataDirectory { get; set; } = "/var/lib/stonk-worker/market-data";

    /// <summary>Trading days older than this many calendar days are deleted. 0 keeps everything.</summary>
    public int RetentionDays { get; set; } = 400;

    /// <summary>When the recorded bars take more room than this, the oldest days are deleted. 0 means no cap.</summary>
    public int MaxTotalMegabytes { get; set; } = 1024;

    /// <summary>Nothing is written while the disk has less free room than this.</summary>
    public int MinFreeMegabytes { get; set; } = 200;

    /// <summary>After the close, replace the day's poll-sampled bars with exact bars from the broker.</summary>
    public bool ExactBarsAfterClose { get; set; } = true;

    /// <summary>Minutes after the market close before the exact bars of the day are fetched.</summary>
    public int AfterCloseDelayMinutes { get; set; } = 10;

    /// <summary>Fetch minute bars of past days for the watched symbols, outside market hours, until done.</summary>
    public bool BackfillEnabled { get; set; } = true;

    /// <summary>How many calendar days back the backfill goes.</summary>
    public int BackfillDays { get; set; } = 365;

    /// <summary>Seconds between two checks for work while there is none.</summary>
    public int IdleSeconds { get; set; } = 5;
}
