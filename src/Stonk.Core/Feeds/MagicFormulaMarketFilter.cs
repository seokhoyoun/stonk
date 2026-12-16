using System.Text.Json.Serialization;

namespace Stonk.Core.Feeds;

public sealed record MagicFormulaMarketFilter(
    [property: JsonPropertyName("markets")] IReadOnlyList<string> Markets,
    [property: JsonPropertyName("minMarketCapKrw")] long MinMarketCapKrw,
    [property: JsonPropertyName("excludePreferredStocks")] bool ExcludePreferredStocks,
    [property: JsonPropertyName("excludeFinancials")] bool ExcludeFinancials);
