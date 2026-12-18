using System.Globalization;
using System.Text.RegularExpressions;

namespace Stonk.Core.MarketData;

/// <summary>
/// The name of the one-day archive the server writes into its outbox and the research
/// machine fetches (docs/data-sync.md): <c>stonk-day-YYYY-MM-DD.tar.gz</c>. The archive
/// itself is a <see cref="MinuteBarBundle"/> of version 2 holding that one day.
/// </summary>
public static partial class DailyArchive
{
    public const string Prefix = "stonk-day-";
    public const string Extension = ".tar.gz";

    /// <summary>The pattern rclone copies (temporary files start with a dot and never match).</summary>
    public const string FilePattern = Prefix + "*" + Extension;

    public static string FileName(DateOnly date) =>
        Prefix + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + Extension;

    public static bool TryParseFileName(string fileName, out DateOnly date)
    {
        date = default;
        var match = NameRegex().Match(fileName ?? string.Empty);
        return match.Success
               && DateOnly.TryParseExact(match.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    [GeneratedRegex(@"^stonk-day-([0-9]{4}-[0-9]{2}-[0-9]{2})\.tar\.gz$", RegexOptions.CultureInvariant)]
    private static partial Regex NameRegex();
}
