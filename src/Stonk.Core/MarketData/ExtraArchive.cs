using System.Globalization;
using System.Text.RegularExpressions;

namespace Stonk.Core.MarketData;

/// <summary>
/// The name of an archive of extra minute bars: bars the server fetched for the research PC's list of
/// missing bars (docs/bar-request-format.md, docs/magic-formula-history.md section 7), never part of the
/// server's own recording. <c>stonk-extra-YYYY-MM-DD-NN.tar.gz</c>: one day, <c>NN</c> the day's
/// archive number from 01. A name is used once: bars that come later for the same day go into the next
/// number, so an archive on the remote is never replaced. The archive is a <see cref="MinuteBarBundle"/> of
/// version 2 without day records, its manifest marked <see cref="Kind"/>.
/// </summary>
public static partial class ExtraArchive
{
    public const string Prefix = "stonk-extra-";
    public const string Extension = ".tar.gz";

    /// <summary>The value of the manifest's <c>kind</c>.</summary>
    public const string Kind = "extra";

    /// <summary>The pattern rclone copies (temporary files start with a dot and never match).</summary>
    public const string FilePattern = Prefix + "*" + Extension;

    /// <summary>The server's results for the lists it was given, next to the archives.</summary>
    public const string StatusFileName = "stonk-extra-status.json";

    public const int MaxNumber = 99;

    public static string FileName(DateOnly date, int number)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(number, MaxNumber);
        return Prefix + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "-"
               + number.ToString("00", CultureInfo.InvariantCulture) + Extension;
    }

    public static bool TryParseFileName(string fileName, out DateOnly date, out int number)
    {
        date = default;
        number = 0;
        var match = NameRegex().Match(fileName ?? string.Empty);
        return match.Success
               && DateOnly.TryParseExact(match.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date)
               && int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out number)
               && number >= 1;
    }

    [GeneratedRegex(@"^stonk-extra-([0-9]{4}-[0-9]{2}-[0-9]{2})-([0-9]{2})\.tar\.gz$", RegexOptions.CultureInvariant)]
    private static partial Regex NameRegex();
}
