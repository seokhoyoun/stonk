using System.Text.RegularExpressions;
using Stonk.Core.MarketData;

namespace Stonk.Worker.MarketData;

/// <summary>
/// The upload receipts stonk-data-sync writes (docs/data-sync.md): one line per archive it has
/// checked on the remote after copying, <c>&lt;file name&gt;\t&lt;bytes&gt;\t&lt;sha256&gt;\t&lt;UTC time&gt;</c>.
/// Only lines naming a daily archive with a well-formed size and hash count; anything else is
/// skipped. Nothing read here is ever used as a path.
/// </summary>
public static partial class UploadReceipts
{
    /// <summary>File name → (bytes, sha256) of the archives the receipts confirm.</summary>
    public static IReadOnlyDictionary<string, (long Bytes, string Sha256)> Parse(string text)
    {
        var receipts = new Dictionary<string, (long, string)>(StringComparer.Ordinal);
        foreach (var raw in (text ?? string.Empty).Split('\n'))
        {
            var fields = raw.TrimEnd('\r').Split('\t');
            if (fields.Length < 3
                || !DailyArchive.TryParseFileName(fields[0], out _)
                || !long.TryParse(fields[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var bytes)
                || !Sha256Regex().IsMatch(fields[2]))
            {
                continue;
            }

            receipts[fields[0]] = (bytes, fields[2].ToLowerInvariant()); // the last line for a name wins
        }

        return receipts;
    }

    [GeneratedRegex("^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Regex();
}
