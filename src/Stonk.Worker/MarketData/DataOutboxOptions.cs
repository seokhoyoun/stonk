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
    /// When the archives in the outbox not yet confirmed uploaded take more room than this,
    /// no new archive is written until uploads are confirmed (said once). Archives confirmed
    /// uploaded are deleted from the outbox. 0 means no cap.
    /// </summary>
    public int MaxTotalMegabytes { get; set; } = 1024;

    /// <summary>
    /// The upload receipts the upload unit (stonk-data-sync) writes after it has checked that
    /// archives arrived intact (docs/data-sync.md). Read only. A day's recorded bars are freed
    /// from the server only once the archive of exactly those files is listed here.
    /// </summary>
    public string UploadReceiptsFile { get; set; } = "/var/lib/stonk/sync-receipts/uploaded.tsv";
}
