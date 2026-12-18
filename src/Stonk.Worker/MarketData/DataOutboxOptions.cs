namespace Stonk.Worker.MarketData;

/// <summary>
/// The daily archives the worker leaves for the research machine (docs/data-sync.md).
/// The worker only writes files into a folder; uploading them is the job of a
/// separate systemd unit (stonk-data-sync) that the worker does not know about.
/// </summary>
public sealed class DataOutboxOptions
{
    public const string SectionName = "DataOutbox";

    /// <summary>Off by default. Nothing is written into the outbox until this is turned on.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Where the archives go. Its parent folder must already exist (on the server it is
    /// the unit's StateDirectory); the worker does not create that parent.
    /// </summary>
    public string Directory { get; set; } = "/var/lib/stonk-worker/outbox";

    /// <summary>
    /// When the archives in the outbox take more room than this, the oldest days are
    /// deleted from the outbox (never from the recorded bars). 0 means no cap.
    /// </summary>
    public int MaxTotalMegabytes { get; set; } = 1024;
}
