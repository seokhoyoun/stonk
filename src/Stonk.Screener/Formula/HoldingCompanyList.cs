using System.Text;

namespace Stonk.Screener.Formula;

/// <summary>Why a listed company is in the holding-company table.</summary>
public enum HoldingCompanyBasis
{
    /// <summary>On the Fair Trade Commission's list of holding companies under the Fair Trade Act.</summary>
    FairTradeCommission,

    /// <summary>Not on that list, but a holding company in fact (docs/magic-formula.md says how one is chosen).</summary>
    DeFacto
}

public sealed record HoldingCompanyEntry(string Code, string Name, HoldingCompanyBasis Basis);

/// <summary>
/// The small table of listed holding companies by stock code (<c>holding-companies.csv</c>, built
/// into the assembly): the Fair Trade Commission's public list (<c>ftc</c>) and companies that are
/// holding companies in fact (<c>de-facto</c>). The screener and the research tool's
/// <c>mf-history build</c> both pass the stock code through <see cref="CompanyScreen"/>, so the two
/// give the same answer. docs/magic-formula.md describes how to refresh it.
/// </summary>
public static class HoldingCompanyList
{
    public const string ResourceName = "Stonk.Screener.Formula.holding-companies.csv";

    private static readonly Lazy<IReadOnlyDictionary<string, HoldingCompanyEntry>> BuiltIn = new(() =>
    {
        using var stream = typeof(HoldingCompanyList).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"The holding-company table '{ResourceName}' is not in the assembly.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return Parse(reader.ReadToEnd());
    });

    public static IReadOnlyDictionary<string, HoldingCompanyEntry> Entries => BuiltIn.Value;

    public static HoldingCompanyEntry? Find(string code)
        => BuiltIn.Value.TryGetValue(code, out var entry) ? entry : null;

    /// <summary>
    /// Reads <c>code,name,basis</c> lines; blank lines and lines starting with <c>#</c> are skipped,
    /// as is the header. A malformed line, an unknown basis or a repeated code throws.
    /// </summary>
    public static IReadOnlyDictionary<string, HoldingCompanyEntry> Parse(string text)
    {
        var entries = new Dictionary<string, HoldingCompanyEntry>(StringComparer.Ordinal);
        var lineNo = 0;
        foreach (var raw in text.Split('\n'))
        {
            lineNo++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("code,", StringComparison.Ordinal))
            {
                continue;
            }

            var parts = line.Split(',');
            if (parts.Length != 3 || parts[0].Trim().Length != 6)
            {
                throw new FormatException($"holding-companies.csv line {lineNo}: expected 'code,name,basis' with a 6-character code.");
            }

            var basis = parts[2].Trim() switch
            {
                "ftc" => HoldingCompanyBasis.FairTradeCommission,
                "de-facto" => HoldingCompanyBasis.DeFacto,
                var other => throw new FormatException($"holding-companies.csv line {lineNo}: unknown basis '{other}'.")
            };
            var code = parts[0].Trim();
            if (!entries.TryAdd(code, new HoldingCompanyEntry(code, parts[1].Trim(), basis)))
            {
                throw new FormatException($"holding-companies.csv line {lineNo}: code {code} appears twice.");
            }
        }

        return entries;
    }
}
