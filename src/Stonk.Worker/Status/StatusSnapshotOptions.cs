namespace Stonk.Worker.Status;

/// <summary>
/// The encrypted status file for the dashboard (docs/dashboard.md). The worker only
/// writes a file into its state folder; putting it on GitHub is the job of a separate
/// systemd unit (stonk-status-publish) that has its own account and token and that the
/// worker does not know about.
/// </summary>
public sealed class StatusSnapshotOptions
{
    public const string SectionName = "StatusSnapshot";

    /// <summary>The shortest passphrase the worker accepts. The encrypted file is public, so the passphrase is all that protects it.</summary>
    public const int MinimumPassphraseLength = 20;

    /// <summary>Off by default. Nothing is written until this is turned on.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Where the encrypted file goes. Its folder is created (0750) when missing; the
    /// folder above it must already exist (on the server it is the unit's StateDirectory).
    /// </summary>
    public string FilePath { get; set; } = "/var/lib/stonk-worker/status/status.enc.json";

    /// <summary>A new snapshot at least this often (minutes, 1 to 60). More on the day's open and close.</summary>
    public int IntervalMinutes { get; set; } = 5;

    /// <summary>How many of the last virtual days the snapshot lists (0 to 60). The page draws its two charts from this list.</summary>
    public int RecentDays { get; set; } = 60;

    /// <summary>
    /// The passphrase the file is encrypted with (<c>StatusSnapshot__Passphrase</c> in
    /// /etc/stonk/stonk.env). Never written anywhere, never logged.
    /// </summary>
    public string Passphrase { get; set; } = string.Empty;

    public TimeSpan Interval => TimeSpan.FromMinutes(Math.Clamp(IntervalMinutes, 1, 60));

    /// <summary>Why nothing can be written with these settings, or <c>null</c> when it can.</summary>
    public string? Problem()
    {
        if (string.IsNullOrWhiteSpace(FilePath))
        {
            return "StatusSnapshot:FilePath is empty";
        }

        if (string.IsNullOrEmpty(Passphrase))
        {
            return "StatusSnapshot:Passphrase is not set";
        }

        if (Passphrase.Trim().Length < MinimumPassphraseLength)
        {
            return $"StatusSnapshot:Passphrase is shorter than {MinimumPassphraseLength} characters (the encrypted file is public; docs/dashboard.md)";
        }

        return null;
    }
}
