using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.Feeds;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests;

public sealed class MagicFormulaFeedProviderTests : IDisposable
{
    private readonly string _tempDirectory;

    public MagicFormulaFeedProviderTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), $"stonk-feed-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDirectory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task LoadLatestAsync_ValidV1Feed_ParsesAllFieldsAndExtractsTopNSortedByRank()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = WriteFeedFile("valid-v1.json", CreateValidV1FeedJson());
        var logger = new CapturingLogger<JsonMagicFormulaFeedProvider>();
        var time = FakeTimeProvider.FromKst(2026, 12, 16, 9, 0);
        var provider = CreateProvider(path, logger, time);

        var feed = await provider.LoadLatestAsync(ct);

        Assert.NotNull(feed);
        Assert.Equal("1.0", feed.SchemaVersion);
        Assert.Equal("malphite", feed.Producer);
        Assert.Equal("selffund-4196-classic-magic-formula", feed.Methodology);
        Assert.Equal(new DateOnly(2026, 12, 16), feed.AsOfDate);
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 8, 15, 0, TimeSpan.FromHours(9)), feed.GeneratedAt);
        Assert.Equal("selffund-4196-20261216", feed.SourceDocId);

        Assert.NotNull(feed.MarketFilter);
        Assert.Equal(["KOSPI", "KOSDAQ"], feed.MarketFilter.Markets);
        Assert.Equal(500_000_000_000L, feed.MarketFilter.MinMarketCapKrw);
        Assert.True(feed.MarketFilter.ExcludePreferredStocks);
        Assert.True(feed.MarketFilter.ExcludeFinancials);

        // Input JSON intentionally places rank 3 before rank 1 and rank 2 to verify sorting by rank ascending.
        Assert.Equal(3, feed.Items.Count);
        Assert.Equal([1, 2, 3], feed.Items.Select(i => i.Rank).ToArray());
        Assert.Equal(["005930", "000660", "035720"], feed.Items.Select(i => i.Symbol).ToArray());

        var topItem = feed.Items[0];
        Assert.Equal("삼성전자", topItem.Name);
        Assert.Equal("KOSPI", topItem.Market);
        Assert.Equal("반도체", topItem.Sector);
        Assert.Equal(14, topItem.CombinedScore);
        Assert.Equal(6, topItem.RocRank);
        Assert.Equal(8, topItem.EyRank);
        Assert.Equal(28.45m, topItem.RocPercent);
        Assert.Equal(14.12m, topItem.EyPercent);
        Assert.Equal(42_500_000_000_000L, topItem.AdjustedEbitKrw);
        Assert.Equal(68_000_000_000_000L, topItem.NetWorkingCapitalKrw);
        Assert.Equal(81_384_885_764_499L, topItem.NetFixedAssetsKrw);
        Assert.Equal(149_384_885_764_499L, topItem.InvestedTangibleCapitalKrw);
        Assert.Equal(300_991_501_416_431L, topItem.EnterpriseValueKrw);
        Assert.Equal(72_500L, topItem.CurrentPriceKrw);
        Assert.Equal(1.25m, topItem.ChangePercent);
        Assert.Equal(432_809_000_000_000L, topItem.MarketCapKrw);

        var top2 = await provider.GetTopSymbolsAsync(2, ct);
        Assert.Equal(["005930", "000660"], top2);

        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task LoadLatestAsync_MinorVersion1_2WithUnknownExtraProperties_SucceedsForwardCompatible()
    {
        var ct = TestContext.Current.CancellationToken;
        const string json = """
            {
              "schemaVersion": "1.2",
              "producer": "malphite",
              "methodology": "selffund-4196-classic-magic-formula",
              "asOfDate": "2026-12-16",
              "generatedAt": "2026-12-16T08:15:00+09:00",
              "futureTopLevelMetric": { "score": 99.5, "tags": ["v1.2"] },
              "extraBanner": "ignored safely",
              "items": [
                {
                  "rank": 1,
                  "symbol": "005930",
                  "name": "삼성전자",
                  "market": "KOSPI",
                  "combinedScore": 14,
                  "rocRank": 6,
                  "eyRank": 8,
                  "rocPercent": 28.45,
                  "eyPercent": 14.12,
                  "adjustedEbitKrw": 42500000000000,
                  "investedTangibleCapitalKrw": 149384885764499,
                  "enterpriseValueKrw": 300991501416431,
                  "marketCapKrw": 432809000000000,
                  "dividendYieldPercent": 2.15,
                  "futureNestedObject": { "alpha": true }
                }
              ]
            }
            """;

        var path = WriteFeedFile("v1.2-extra.json", json);
        var provider = CreateProvider(path, new CapturingLogger<JsonMagicFormulaFeedProvider>(), FakeTimeProvider.FromKst(2026, 12, 16, 9, 0));

        var feed = await provider.LoadLatestAsync(ct);

        Assert.NotNull(feed);
        Assert.Equal("1.2", feed.SchemaVersion);
        Assert.Single(feed.Items);
        Assert.Equal("005930", feed.Items[0].Symbol);
    }

    [Theory]
    [InlineData("2.0", "major version 2")]
    [InlineData("0.9", "major version 0")]
    [InlineData("v1.0", "malformed")]
    [InlineData("1", "malformed")]
    [InlineData("1.0.0", "malformed")]
    [InlineData("", "required")]
    public async Task LoadLatestAsync_IncompatibleOrMalformedSchemaVersion_ThrowsValidationException(
        string schemaVersion,
        string expectedErrorFragment)
    {
        var ct = TestContext.Current.CancellationToken;
        var json = CreateSingleItemJson(schemaVersion: schemaVersion);
        var path = WriteFeedFile($"bad-version-{Guid.NewGuid():N}.json", json);
        var provider = CreateProvider(path, new CapturingLogger<JsonMagicFormulaFeedProvider>(), FakeTimeProvider.FromKst(2026, 12, 16, 9, 0));

        var ex = await Assert.ThrowsAsync<MagicFormulaFeedValidationException>(() => provider.LoadLatestAsync(ct));

        Assert.Contains(expectedErrorFragment, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(path, ex.FeedFilePath);
    }

    [Fact]
    public async Task LoadLatestAsync_EmptyItems_ThrowsValidationException()
    {
        var ct = TestContext.Current.CancellationToken;
        const string json = """
            {
              "schemaVersion": "1.0",
              "producer": "malphite",
              "methodology": "selffund-4196-classic-magic-formula",
              "asOfDate": "2026-12-16",
              "generatedAt": "2026-12-16T08:15:00+09:00",
              "items": []
            }
            """;

        var path = WriteFeedFile("empty-items.json", json);
        var provider = CreateProvider(path, new CapturingLogger<JsonMagicFormulaFeedProvider>(), FakeTimeProvider.FromKst(2026, 12, 16, 9, 0));

        var ex = await Assert.ThrowsAsync<MagicFormulaFeedValidationException>(() => provider.LoadLatestAsync(ct));

        Assert.Contains("items", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("0009K0")]
    [InlineData("0126Z0")]
    public async Task LoadLatestAsync_KrxAlphanumericSymbol_Succeeds(string krxAlphanumericSymbol)
    {
        var ct = TestContext.Current.CancellationToken;
        var json = CreateSingleItemJson(symbol: krxAlphanumericSymbol, market: "KOSDAQ");
        var path = WriteFeedFile($"krx-alnum-{krxAlphanumericSymbol}.json", json);
        var provider = CreateProvider(path, new CapturingLogger<JsonMagicFormulaFeedProvider>(), FakeTimeProvider.FromKst(2026, 12, 16, 9, 0));

        var feed = await provider.LoadLatestAsync(ct);

        Assert.NotNull(feed);
        Assert.Single(feed.Items);
        Assert.Equal(krxAlphanumericSymbol, feed.Items[0].Symbol);
    }

    [Theory]
    [InlineData("00593")]
    [InlineData("0059301")]
    [InlineData("ABC123")]
    [InlineData("0009k0")]
    [InlineData("005-30")]
    [InlineData("")]
    public async Task LoadLatestAsync_InvalidSymbol_ThrowsValidationException(string invalidSymbol)
    {
        var ct = TestContext.Current.CancellationToken;
        var json = CreateSingleItemJson(symbol: invalidSymbol);
        var path = WriteFeedFile($"bad-symbol-{Guid.NewGuid():N}.json", json);
        var provider = CreateProvider(path, new CapturingLogger<JsonMagicFormulaFeedProvider>(), FakeTimeProvider.FromKst(2026, 12, 16, 9, 0));

        var ex = await Assert.ThrowsAsync<MagicFormulaFeedValidationException>(() => provider.LoadLatestAsync(ct));

        Assert.Contains("symbol", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("NYSE")]
    [InlineData("KONEX")]
    [InlineData("kospi")]
    [InlineData("")]
    public async Task LoadLatestAsync_InvalidMarket_ThrowsValidationException(string invalidMarket)
    {
        var ct = TestContext.Current.CancellationToken;
        var json = CreateSingleItemJson(market: invalidMarket);
        var path = WriteFeedFile($"bad-market-{Guid.NewGuid():N}.json", json);
        var provider = CreateProvider(path, new CapturingLogger<JsonMagicFormulaFeedProvider>(), FakeTimeProvider.FromKst(2026, 12, 16, 9, 0));

        var ex = await Assert.ThrowsAsync<MagicFormulaFeedValidationException>(() => provider.LoadLatestAsync(ct));

        Assert.Contains("market", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LoadLatestAsync_DuplicateSymbols_ThrowsValidationException()
    {
        var ct = TestContext.Current.CancellationToken;
        const string json = """
            {
              "schemaVersion": "1.0",
              "producer": "malphite",
              "methodology": "selffund-4196-classic-magic-formula",
              "asOfDate": "2026-12-16",
              "generatedAt": "2026-12-16T08:15:00+09:00",
              "items": [
                {
                  "rank": 1,
                  "symbol": "005930",
                  "name": "삼성전자",
                  "market": "KOSPI",
                  "combinedScore": 14,
                  "rocRank": 6,
                  "eyRank": 8,
                  "rocPercent": 28.45,
                  "eyPercent": 14.12,
                  "adjustedEbitKrw": 42500000000000,
                  "investedTangibleCapitalKrw": 149384885764499,
                  "enterpriseValueKrw": 300991501416431,
                  "marketCapKrw": 432809000000000
                },
                {
                  "rank": 2,
                  "symbol": "005930",
                  "name": "삼성전자 중복",
                  "market": "KOSPI",
                  "combinedScore": 20,
                  "rocRank": 10,
                  "eyRank": 10,
                  "rocPercent": 25.0,
                  "eyPercent": 12.0,
                  "adjustedEbitKrw": 40000000000000,
                  "investedTangibleCapitalKrw": 140000000000000,
                  "enterpriseValueKrw": 300000000000000,
                  "marketCapKrw": 430000000000000
                }
              ]
            }
            """;

        var path = WriteFeedFile("dup-symbol.json", json);
        var provider = CreateProvider(path, new CapturingLogger<JsonMagicFormulaFeedProvider>(), FakeTimeProvider.FromKst(2026, 12, 16, 9, 0));

        var ex = await Assert.ThrowsAsync<MagicFormulaFeedValidationException>(() => provider.LoadLatestAsync(ct));

        Assert.Contains("duplicated", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LoadLatestAsync_MalformedJson_ThrowsValidationException()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = WriteFeedFile("malformed.json", "{ \"schemaVersion\": \"1.0\", \"items\": [ ");
        var provider = CreateProvider(path, new CapturingLogger<JsonMagicFormulaFeedProvider>(), FakeTimeProvider.FromKst(2026, 12, 16, 9, 0));

        var ex = await Assert.ThrowsAsync<MagicFormulaFeedValidationException>(() => provider.LoadLatestAsync(ct));

        Assert.Contains("Malformed JSON", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(ex.InnerException);
    }

    [Fact]
    public async Task LoadLatestAsync_InvalidFinancialAndRankConstraints_ThrowsValidationExceptionListingAllViolations()
    {
        var ct = TestContext.Current.CancellationToken;
        var json = CreateSingleItemJson(
            rank: 0,
            name: "",
            investedTangibleCapitalKrw: 0,
            enterpriseValueKrw: -10,
            marketCapKrw: 0,
            asOfDate: "2026/12/16");

        var path = WriteFeedFile("bad-constraints.json", json);
        var provider = CreateProvider(path, new CapturingLogger<JsonMagicFormulaFeedProvider>(), FakeTimeProvider.FromKst(2026, 12, 16, 9, 0));

        var ex = await Assert.ThrowsAsync<MagicFormulaFeedValidationException>(() => provider.LoadLatestAsync(ct));

        Assert.Contains("asOfDate", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("rank", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("name", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("investedTangibleCapitalKrw", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("enterpriseValueKrw", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("marketCapKrw", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(ex.Errors.Count >= 6);
    }

    [Fact]
    public async Task LoadLatestAsync_StaleAsOfDate_LogsWarningUsingTimeProvider()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = WriteFeedFile("stale.json", CreateSingleItemJson(asOfDate: "2026-12-10"));
        var logger = new CapturingLogger<JsonMagicFormulaFeedProvider>();

        // 2026-12-16 is 6 calendar days after 2026-12-10 (> MaxStaleDays = 5)
        var staleTime = FakeTimeProvider.FromKst(2026, 12, 16, 9, 0);
        var provider = CreateProvider(path, logger, staleTime, maxStaleDays: 5);

        var feed = await provider.LoadLatestAsync(ct);

        Assert.NotNull(feed);
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning
            && e.Message.Contains("stale", StringComparison.OrdinalIgnoreCase)
            && e.Message.Contains("2026-12-10", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LoadLatestAsync_WithinMaxStaleDays_DoesNotLogWarning()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = WriteFeedFile("fresh-weekend.json", CreateSingleItemJson(asOfDate: "2026-12-11"));
        var logger = new CapturingLogger<JsonMagicFormulaFeedProvider>();

        // 2026-12-16 is exactly 5 calendar days after 2026-12-11 (<= MaxStaleDays = 5)
        var time = FakeTimeProvider.FromKst(2026, 12, 16, 9, 0);
        var provider = CreateProvider(path, logger, time, maxStaleDays: 5);

        var feed = await provider.LoadLatestAsync(ct);

        Assert.NotNull(feed);
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task LoadLatestAsync_MissingFile_ReturnsNullAndGetTopSymbolsReturnsEmpty()
    {
        var ct = TestContext.Current.CancellationToken;
        var missingPath = Path.Combine(_tempDirectory, "does-not-exist.json");
        var provider = CreateProvider(missingPath, new CapturingLogger<JsonMagicFormulaFeedProvider>(), FakeTimeProvider.FromKst(2026, 12, 16, 9, 0));

        var feed = await provider.LoadLatestAsync(ct);
        var symbols = await provider.GetTopSymbolsAsync(30, ct);

        Assert.Null(feed);
        Assert.Empty(symbols);
    }

    private static JsonMagicFormulaFeedProvider CreateProvider(
        string filePath,
        ILogger<JsonMagicFormulaFeedProvider> logger,
        TimeProvider timeProvider,
        int maxStaleDays = 5)
    {
        var options = Options.Create(new MagicFormulaFeedOptions
        {
            Enabled = true,
            FeedFilePath = filePath,
            TopN = 30,
            MaxStaleDays = maxStaleDays
        });

        return new JsonMagicFormulaFeedProvider(options, logger, timeProvider);
    }

    private string WriteFeedFile(string fileName, string json)
    {
        var path = Path.Combine(_tempDirectory, fileName);
        File.WriteAllText(path, json);
        return path;
    }

    private static string CreateValidV1FeedJson() => """
        {
          "schemaVersion": "1.0",
          "producer": "malphite",
          "methodology": "selffund-4196-classic-magic-formula",
          "asOfDate": "2026-12-16",
          "generatedAt": "2026-12-16T08:15:00+09:00",
          "sourceDocId": "selffund-4196-20261216",
          "marketFilter": {
            "markets": ["KOSPI", "KOSDAQ"],
            "minMarketCapKrw": 500000000000,
            "excludePreferredStocks": true,
            "excludeFinancials": true
          },
          "items": [
            {
              "rank": 3,
              "symbol": "035720",
              "name": "카카오",
              "market": "KOSPI",
              "sector": "서비스업",
              "combinedScore": 31,
              "rocRank": 18,
              "eyRank": 13,
              "rocPercent": 19.75,
              "eyPercent": 11.85,
              "adjustedEbitKrw": 680000000000,
              "netWorkingCapitalKrw": 1420000000000,
              "netFixedAssetsKrw": 2023037974684,
              "investedTangibleCapitalKrw": 3443037974684,
              "enterpriseValueKrw": 5738396624473,
              "currentPriceKrw": 42300,
              "changePercent": 0.71,
              "marketCapKrw": 18725000000000
            },
            {
              "rank": 1,
              "symbol": "005930",
              "name": "삼성전자",
              "market": "KOSPI",
              "sector": "반도체",
              "combinedScore": 14,
              "rocRank": 6,
              "eyRank": 8,
              "rocPercent": 28.45,
              "eyPercent": 14.12,
              "adjustedEbitKrw": 42500000000000,
              "netWorkingCapitalKrw": 68000000000000,
              "netFixedAssetsKrw": 81384885764499,
              "investedTangibleCapitalKrw": 149384885764499,
              "enterpriseValueKrw": 300991501416431,
              "currentPriceKrw": 72500,
              "changePercent": 1.25,
              "marketCapKrw": 432809000000000
            },
            {
              "rank": 2,
              "symbol": "000660",
              "name": "SK하이닉스",
              "market": "KOSPI",
              "sector": "반도체",
              "combinedScore": 19,
              "rocRank": 9,
              "eyRank": 10,
              "rocPercent": 24.10,
              "eyPercent": 13.40,
              "adjustedEbitKrw": 21800000000000,
              "netWorkingCapitalKrw": 22500000000000,
              "netFixedAssetsKrw": 67956431535270,
              "investedTangibleCapitalKrw": 90456431535270,
              "enterpriseValueKrw": 162686567164179,
              "currentPriceKrw": 198500,
              "changePercent": -0.50,
              "marketCapKrw": 144508000000000
            }
          ]
        }
        """;

    private static string CreateSingleItemJson(
        string schemaVersion = "1.0",
        string asOfDate = "2026-12-16",
        int rank = 1,
        string symbol = "005930",
        string name = "삼성전자",
        string market = "KOSPI",
        long investedTangibleCapitalKrw = 149_384_885_764_499L,
        long enterpriseValueKrw = 300_991_501_416_431L,
        long marketCapKrw = 432_809_000_000_000L) => $$"""
        {
          "schemaVersion": "{{schemaVersion}}",
          "producer": "malphite",
          "methodology": "selffund-4196-classic-magic-formula",
          "asOfDate": "{{asOfDate}}",
          "generatedAt": "2026-12-16T08:15:00+09:00",
          "items": [
            {
              "rank": {{rank}},
              "symbol": "{{symbol}}",
              "name": "{{name}}",
              "market": "{{market}}",
              "combinedScore": 14,
              "rocRank": 6,
              "eyRank": 8,
              "rocPercent": 28.45,
              "eyPercent": 14.12,
              "adjustedEbitKrw": 42500000000000,
              "investedTangibleCapitalKrw": {{investedTangibleCapitalKrw}},
              "enterpriseValueKrw": {{enterpriseValueKrw}},
              "marketCapKrw": {{marketCapKrw}}
            }
          ]
        }
        """;
}
