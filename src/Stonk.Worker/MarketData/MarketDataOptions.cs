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
    public int RetentionDays { get; set; } = 1500;

    /// <summary>When the recorded bars take more room than this, the oldest days are deleted. 0 means no cap.</summary>
    public int MaxTotalMegabytes { get; set; } = 2048;

    /// <summary>Nothing is written while the disk has less free room than this.</summary>
    public int MinFreeMegabytes { get; set; } = 200;

    /// <summary>
    /// After the close, fetch the whole day once more and replace the file collected
    /// during the session: minutes the program missed are filled in, and the closing
    /// bar gets its final values.
    /// </summary>
    public bool ExactBarsAfterClose { get; set; } = true;

    /// <summary>
    /// Minutes after the market close before the day is fetched again. The default
    /// waits until after 16:00: for a symbol that does not trade on NXT the closing
    /// bar can still change until then (after-hours closing-price trades are added to it).
    /// </summary>
    public int AfterCloseDelayMinutes { get; set; } = 40;

    /// <summary>Fetch minute bars of past days for the watched symbols, outside market hours, until done.</summary>
    public bool BackfillEnabled { get; set; } = true;

    /// <summary>
    /// How many calendar days back the backfill goes. It never goes back further than
    /// the broker has minute bars for, nor further than <see cref="RetentionDays"/>.
    /// </summary>
    public int BackfillDays { get; set; } = 1500;

    /// <summary>
    /// Pause between two symbol-days the backfill and the after-close fetch ask for,
    /// in milliseconds. These fetches are never urgent.
    /// </summary>
    public int FetchPauseMilliseconds { get; set; } = 300;

    /// <summary>Seconds between two checks for work while there is none.</summary>
    public int IdleSeconds { get; set; } = 5;
}
