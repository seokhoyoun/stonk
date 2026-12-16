using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Stonk.Core.Feeds;

public sealed partial class JsonMagicFormulaFeedProvider : IMagicFormulaFeedProvider
{
    private const int SupportedMajorVersion = 1;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false
    };

    private static readonly TimeZoneInfo KstTimeZone = ResolveKstTimeZone();

    private readonly MagicFormulaFeedOptions _options;
    private readonly ILogger<JsonMagicFormulaFeedProvider> _logger;
    private readonly TimeProvider _timeProvider;

    public JsonMagicFormulaFeedProvider(
        IOptions<MagicFormulaFeedOptions> options,
        ILogger<JsonMagicFormulaFeedProvider> logger,
        TimeProvider? timeProvider = null)
    {
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<MagicFormulaFeed?> LoadLatestAsync(CancellationToken ct = default)
    {
        var path = _options.FeedFilePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new MagicFormulaFeedValidationException("MalphiteFeed:FeedFilePath must not be empty.");
        }

        if (!File.Exists(path))
        {
            return null;
        }

        RawFeedDto? raw;
        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                useAsync: true);

            raw = await JsonSerializer
                .DeserializeAsync<RawFeedDto>(stream, SerializerOptions, ct)
                .ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (JsonException ex)
        {
            throw new MagicFormulaFeedValidationException(
                $"Malformed JSON in Magic Formula feed '{path}': {ex.Message}",
                path,
                ex);
        }

        if (raw is null)
        {
            throw new MagicFormulaFeedValidationException(
                "Feed JSON root must be a non-null JSON object.",
                path);
        }

        var feed = ValidateAndMap(raw, path);
        WarnIfStale(feed, path);

        return feed;
    }

    public async Task<IReadOnlyList<string>> GetTopSymbolsAsync(int topN, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(topN);

        if (topN == 0)
        {
            return [];
        }

        var feed = await LoadLatestAsync(ct).ConfigureAwait(false);
        if (feed is null)
        {
            return [];
        }

        return feed.Items
            .Take(topN)
            .Select(item => item.Symbol)
            .ToList()
            .AsReadOnly();
    }

    private static MagicFormulaFeed ValidateAndMap(RawFeedDto raw, string path)
    {
        List<string> errors = [];

        // 1. schemaVersion (MAJOR.MINOR, major == 1)
        var schemaVersion = raw.SchemaVersion?.Trim();
        if (string.IsNullOrWhiteSpace(schemaVersion))
        {
            errors.Add("schemaVersion is required and must be in MAJOR.MINOR format (e.g. '1.0').");
        }
        else
        {
            var match = SchemaVersionRegex().Match(schemaVersion);
            if (!match.Success
                || !int.TryParse(match.Groups["major"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var major)
                || !int.TryParse(match.Groups["minor"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                errors.Add($"schemaVersion '{raw.SchemaVersion}' is malformed; expected MAJOR.MINOR (e.g. '1.0').");
            }
            else if (major != SupportedMajorVersion)
            {
                errors.Add(
                    $"Unsupported schemaVersion '{schemaVersion}': major version {major} is incompatible with supported major version {SupportedMajorVersion}.");
            }
        }

        // 2. producer & methodology
        if (string.IsNullOrWhiteSpace(raw.Producer))
        {
            errors.Add("producer is required and must not be empty.");
        }

        if (string.IsNullOrWhiteSpace(raw.Methodology))
        {
            errors.Add("methodology is required and must not be empty.");
        }

        // 3. asOfDate (YYYY-MM-DD)
        DateOnly asOfDate = default;
        if (string.IsNullOrWhiteSpace(raw.AsOfDate)
            || !DateOnly.TryParseExact(
                raw.AsOfDate.Trim(),
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out asOfDate))
        {
            errors.Add($"asOfDate '{raw.AsOfDate}' is required and must be a valid ISO date (YYYY-MM-DD).");
        }

        // 4. generatedAt (ISO-8601 with explicit offset)
        DateTimeOffset generatedAt = default;
        var generatedAtRaw = raw.GeneratedAt?.Trim();
        if (string.IsNullOrWhiteSpace(generatedAtRaw)
            || !IsoOffsetRegex().IsMatch(generatedAtRaw)
            || !DateTimeOffset.TryParse(
                generatedAtRaw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out generatedAt))
        {
            errors.Add(
                $"generatedAt '{raw.GeneratedAt}' is required and must be a valid ISO-8601 timestamp with timezone offset.");
        }

        // 5. Optional marketFilter
        MagicFormulaMarketFilter? marketFilter = null;
        if (raw.MarketFilter is not null)
        {
            var mf = raw.MarketFilter;
            if (mf.Markets is null || mf.Markets.Count == 0 || mf.Markets.Any(string.IsNullOrWhiteSpace))
            {
                errors.Add("marketFilter.markets must be a non-empty array of market names when marketFilter is specified.");
            }

            if (mf.MinMarketCapKrw is null || mf.MinMarketCapKrw < 0)
            {
                errors.Add("marketFilter.minMarketCapKrw must be a non-negative integer when marketFilter is specified.");
            }

            if (mf.ExcludePreferredStocks is null)
            {
                errors.Add("marketFilter.excludePreferredStocks is required when marketFilter is specified.");
            }

            if (mf.ExcludeFinancials is null)
            {
                errors.Add("marketFilter.excludeFinancials is required when marketFilter is specified.");
            }

            if (errors.Count == 0)
            {
                marketFilter = new MagicFormulaMarketFilter(
                    Markets: mf.Markets!.ToList().AsReadOnly(),
                    MinMarketCapKrw: mf.MinMarketCapKrw!.Value,
                    ExcludePreferredStocks: mf.ExcludePreferredStocks!.Value,
                    ExcludeFinancials: mf.ExcludeFinancials!.Value);
            }
        }

        // 6. items
        List<MagicFormulaFeedItem> mappedItems = [];
        if (raw.Items is null || raw.Items.Count == 0)
        {
            errors.Add("items is required and must contain at least one element.");
        }
        else
        {
            HashSet<string> seenSymbols = new(StringComparer.Ordinal);
            for (var i = 0; i < raw.Items.Count; i++)
            {
                var item = raw.Items[i];
                var prefix = $"items[{i}]";

                if (item is null)
                {
                    errors.Add($"{prefix} must not be null.");
                    continue;
                }

                var itemErrorCountBefore = errors.Count;

                if (item.Rank is null || item.Rank < 1)
                {
                    errors.Add($"{prefix}.rank must be an integer >= 1 (received {item.Rank?.ToString(CultureInfo.InvariantCulture) ?? "null"}).");
                }

                if (string.IsNullOrEmpty(item.Symbol) || !SymbolRegex().IsMatch(item.Symbol))
                {
                    errors.Add($"{prefix}.symbol '{item.Symbol}' must be a 6-character KRX stock code (e.g. '005930' or '0126Z0').");
                }
                else if (!seenSymbols.Add(item.Symbol))
                {
                    errors.Add($"{prefix}.symbol '{item.Symbol}' is duplicated; symbols must be unique.");
                }

                if (string.IsNullOrWhiteSpace(item.Name))
                {
                    errors.Add($"{prefix}.name is required and must not be empty.");
                }

                if (item.Market is not ("KOSPI" or "KOSDAQ"))
                {
                    errors.Add($"{prefix}.market '{item.Market}' is invalid; expected 'KOSPI' or 'KOSDAQ'.");
                }

                if (item.CombinedScore is null)
                {
                    errors.Add($"{prefix}.combinedScore is required.");
                }

                if (item.RocRank is null || item.RocRank < 1)
                {
                    errors.Add($"{prefix}.rocRank must be an integer >= 1.");
                }

                if (item.EyRank is null || item.EyRank < 1)
                {
                    errors.Add($"{prefix}.eyRank must be an integer >= 1.");
                }

                if (item.RocPercent is null)
                {
                    errors.Add($"{prefix}.rocPercent is required.");
                }

                if (item.EyPercent is null)
                {
                    errors.Add($"{prefix}.eyPercent is required.");
                }

                if (item.AdjustedEbitKrw is null)
                {
                    errors.Add($"{prefix}.adjustedEbitKrw is required.");
                }

                if (item.InvestedTangibleCapitalKrw is null || item.InvestedTangibleCapitalKrw <= 0)
                {
                    errors.Add($"{prefix}.investedTangibleCapitalKrw must be > 0.");
                }

                if (item.EnterpriseValueKrw is null || item.EnterpriseValueKrw <= 0)
                {
                    errors.Add($"{prefix}.enterpriseValueKrw must be > 0.");
                }

                if (item.MarketCapKrw is null || item.MarketCapKrw <= 0)
                {
                    errors.Add($"{prefix}.marketCapKrw must be > 0.");
                }

                if (errors.Count == itemErrorCountBefore)
                {
                    mappedItems.Add(new MagicFormulaFeedItem(
                        Rank: item.Rank!.Value,
                        Symbol: item.Symbol!,
                        Name: item.Name!.Trim(),
                        Market: item.Market!,
                        Sector: string.IsNullOrWhiteSpace(item.Sector) ? null : item.Sector.Trim(),
                        CombinedScore: item.CombinedScore!.Value,
                        RocRank: item.RocRank!.Value,
                        EyRank: item.EyRank!.Value,
                        RocPercent: item.RocPercent!.Value,
                        EyPercent: item.EyPercent!.Value,
                        AdjustedEbitKrw: item.AdjustedEbitKrw!.Value,
                        NetWorkingCapitalKrw: item.NetWorkingCapitalKrw,
                        NetFixedAssetsKrw: item.NetFixedAssetsKrw,
                        InvestedTangibleCapitalKrw: item.InvestedTangibleCapitalKrw!.Value,
                        EnterpriseValueKrw: item.EnterpriseValueKrw!.Value,
                        CurrentPriceKrw: item.CurrentPriceKrw,
                        ChangePercent: item.ChangePercent,
                        MarketCapKrw: item.MarketCapKrw!.Value));
                }
            }
        }

        if (errors.Count > 0)
        {
            throw new MagicFormulaFeedValidationException(errors, path);
        }

        var sortedItems = mappedItems
            .OrderBy(i => i.Rank)
            .ThenBy(i => i.Symbol, StringComparer.Ordinal)
            .ToList()
            .AsReadOnly();

        return new MagicFormulaFeed(
            SchemaVersion: schemaVersion!,
            Producer: raw.Producer!.Trim(),
            Methodology: raw.Methodology!.Trim(),
            AsOfDate: asOfDate,
            GeneratedAt: generatedAt,
            SourceDocId: string.IsNullOrWhiteSpace(raw.SourceDocId) ? null : raw.SourceDocId.Trim(),
            MarketFilter: marketFilter,
            Items: sortedItems);
    }

    private void WarnIfStale(MagicFormulaFeed feed, string path)
    {
        if (_options.MaxStaleDays < 0)
        {
            return;
        }

        var kstNow = TimeZoneInfo.ConvertTime(_timeProvider.GetUtcNow(), KstTimeZone);
        var todayKst = DateOnly.FromDateTime(kstNow.DateTime);
        var ageDays = todayKst.DayNumber - feed.AsOfDate.DayNumber;

        if (ageDays > _options.MaxStaleDays)
        {
            _logger.LogWarning(
                "Malphite Magic Formula feed '{FeedFilePath}' is stale: asOfDate={AsOfDate} is {AgeDays} calendar days behind current KST date {TodayKst} (MaxStaleDays={MaxStaleDays}).",
                path,
                feed.AsOfDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ageDays,
                todayKst.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                _options.MaxStaleDays);
        }
    }

    private static TimeZoneInfo ResolveKstTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Asia/Seoul");
        }
        catch (TimeZoneNotFoundException)
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById("Korea Standard Time");
            }
            catch (TimeZoneNotFoundException)
            {
                return TimeZoneInfo.CreateCustomTimeZone("KST", TimeSpan.FromHours(9), "Korea Standard Time", "KST");
            }
        }
    }

    [GeneratedRegex(@"^(?<major>\d+)\.(?<minor>\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex SchemaVersionRegex();

    [GeneratedRegex(@"^[0-9][0-9A-Z]{5}$", RegexOptions.CultureInvariant)]
    private static partial Regex SymbolRegex();

    [GeneratedRegex(@"([Zz]|[+-]\d{2}:?\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex IsoOffsetRegex();

    private sealed class RawFeedDto
    {
        public string? SchemaVersion { get; set; }
        public string? Producer { get; set; }
        public string? Methodology { get; set; }
        public string? AsOfDate { get; set; }
        public string? GeneratedAt { get; set; }
        public string? SourceDocId { get; set; }
        public RawMarketFilterDto? MarketFilter { get; set; }
        public List<RawFeedItemDto?>? Items { get; set; }
    }

    private sealed class RawMarketFilterDto
    {
        public List<string>? Markets { get; set; }
        public long? MinMarketCapKrw { get; set; }
        public bool? ExcludePreferredStocks { get; set; }
        public bool? ExcludeFinancials { get; set; }
    }

    private sealed class RawFeedItemDto
    {
        public int? Rank { get; set; }
        public string? Symbol { get; set; }
        public string? Name { get; set; }
        public string? Market { get; set; }
        public string? Sector { get; set; }
        public int? CombinedScore { get; set; }
        public int? RocRank { get; set; }
        public int? EyRank { get; set; }
        public decimal? RocPercent { get; set; }
        public decimal? EyPercent { get; set; }
        public long? AdjustedEbitKrw { get; set; }
        public long? NetWorkingCapitalKrw { get; set; }
        public long? NetFixedAssetsKrw { get; set; }
        public long? InvestedTangibleCapitalKrw { get; set; }
        public long? EnterpriseValueKrw { get; set; }
        public long? CurrentPriceKrw { get; set; }
        public decimal? ChangePercent { get; set; }
        public long? MarketCapKrw { get; set; }
    }
}
