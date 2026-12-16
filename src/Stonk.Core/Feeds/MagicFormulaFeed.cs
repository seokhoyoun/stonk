using System.Text.Json.Serialization;

namespace Stonk.Core.Feeds;

public sealed record MagicFormulaFeed(
    [property: JsonPropertyName("schemaVersion")] string SchemaVersion,
    [property: JsonPropertyName("producer")] string Producer,
    [property: JsonPropertyName("methodology")] string Methodology,
    [property: JsonPropertyName("asOfDate")] DateOnly AsOfDate,
    [property: JsonPropertyName("generatedAt")] DateTimeOffset GeneratedAt,
    [property: JsonPropertyName("sourceDocId")] string? SourceDocId,
    [property: JsonPropertyName("marketFilter")] MagicFormulaMarketFilter? MarketFilter,
    [property: JsonPropertyName("items")] IReadOnlyList<MagicFormulaFeedItem> Items);
