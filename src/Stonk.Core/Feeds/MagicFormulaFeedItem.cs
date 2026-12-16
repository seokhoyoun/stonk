using System.Text.Json.Serialization;

namespace Stonk.Core.Feeds;

public sealed record MagicFormulaFeedItem(
    [property: JsonPropertyName("rank")] int Rank,
    [property: JsonPropertyName("symbol")] string Symbol,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("market")] string Market,
    [property: JsonPropertyName("sector")] string? Sector,
    [property: JsonPropertyName("combinedScore")] int CombinedScore,
    [property: JsonPropertyName("rocRank")] int RocRank,
    [property: JsonPropertyName("eyRank")] int EyRank,
    [property: JsonPropertyName("rocPercent")] decimal RocPercent,
    [property: JsonPropertyName("eyPercent")] decimal EyPercent,
    [property: JsonPropertyName("adjustedEbitKrw")] long AdjustedEbitKrw,
    [property: JsonPropertyName("netWorkingCapitalKrw")] long? NetWorkingCapitalKrw,
    [property: JsonPropertyName("netFixedAssetsKrw")] long? NetFixedAssetsKrw,
    [property: JsonPropertyName("investedTangibleCapitalKrw")] long InvestedTangibleCapitalKrw,
    [property: JsonPropertyName("enterpriseValueKrw")] long EnterpriseValueKrw,
    [property: JsonPropertyName("currentPriceKrw")] long? CurrentPriceKrw,
    [property: JsonPropertyName("changePercent")] decimal? ChangePercent,
    [property: JsonPropertyName("marketCapKrw")] long MarketCapKrw);
