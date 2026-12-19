using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Stonk.Screener.Formula;
using Stonk.Screener.Publishing;
using Stonk.Screener.Sources;

namespace Stonk.Screener;

public enum ScreenerOutcome
{
    /// <summary>A new latest.json (and history/DATE.json) is in place.</summary>
    Published,

    /// <summary>Not a trading day, or the sources could not confirm that it is one: nothing changed.</summary>
    KeptNotTradingDay,

    /// <summary>Before the day's prices are final: nothing changed.</summary>
    KeptTooEarly,

    /// <summary>A source failed or the result looked wrong: the feed in place stays.</summary>
    KeptBadDay
}

/// <summary>For how many of the candidates each source answered.</summary>
public sealed record SourceCoverage(
    int Candidates,
    int WiseReport,
    int DaumQuote,
    int DaumFinancials,
    int YahooQuote,
    int YahooFundamentals,
    int YahooAny)
{
    public static double Share(int count, int of) => of == 0 ? 0 : (double)count / of;
}

public sealed record ScreenerResult(
    ScreenerOutcome Outcome,
    string Reason,
    DateOnly Date,
    DateTimeOffset GeneratedAt,
    int ListedShares,
    int CommonAboveMinimum,
    int Candidates,
    SourceCoverage? Coverage,
    IReadOnlyList<CompanyOutcome> Outcomes,
    IReadOnlyList<RankedCompany> Ranked,
    int? PreviousCount,
    string? FeedPath = null,
    string? ReportPath = null,
    bool Forced = false);

/// <summary>
/// One run: collect, rank, check, publish. It never calls the broker; the only network
/// calls are the three sources (<see cref="IScreenerSources"/>). Any doubt keeps the
/// feed in place: a weekend or holiday, a source that fails, too few companies, a ranked
/// list far smaller than the one in place.
/// </summary>
public sealed class ScreenerRun(ScreenerSettings settings, IScreenerSources sources, TimeProvider time, TextWriter log)
{
    public static readonly TimeSpan Kst = TimeSpan.FromHours(9);

    public async Task<ScreenerResult> RunAsync(CancellationToken ct = default)
    {
        var now = time.GetUtcNow().ToOffset(Kst);
        var generatedAt = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, Kst);
        var today = DateOnly.FromDateTime(now.DateTime);

        // The day the numbers are for. Normally today; on a forced run (weekend, holiday) it
        // becomes the last trading day the sources report, so a day without a market never
        // gets a ranking of its own.
        var asOf = today;

        ScreenerResult Kept(ScreenerOutcome outcome, string reason, int listed = 0, int above = 0, int candidates = 0,
            SourceCoverage? coverage = null, IReadOnlyList<CompanyOutcome>? outcomes = null,
            IReadOnlyList<RankedCompany>? ranked = null, int? previous = null)
            => new(outcome, reason, asOf, generatedAt, listed, above, candidates, coverage, outcomes ?? [], ranked ?? [], previous,
                Forced: settings.Force);

        if (!settings.Force && now.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            return Kept(ScreenerOutcome.KeptNotTradingDay, $"{today:yyyy-MM-dd} is a weekend (to run once by hand anyway: --force)");
        }

        if (!settings.Force && TimeOnly.FromDateTime(now.DateTime) < settings.EarliestRunKst)
        {
            return Kept(ScreenerOutcome.KeptTooEarly,
                $"it is {now:HH:mm} Korean time; the day's prices are final only after {settings.EarliestRunKst:HH:mm}");
        }

        // 1. Every listed share (Naver).
        List<ListedStock> listed = [];
        try
        {
            foreach (var market in new[] { "KOSPI", "KOSDAQ" })
            {
                listed.AddRange(await sources.GetListedStocksAsync(market, ct).ConfigureAwait(false));
            }
        }
        catch (SourceUnavailableException ex)
        {
            return Kept(ScreenerOutcome.KeptBadDay, ex.Message);
        }

        var commons = listed.Where(s => !s.IsPreferred).GroupBy(s => s.Code).Select(g => g.First()).ToList();
        var above = commons.Where(s => s.MarketCapKrw >= settings.MinMarketCapKrw)
            .OrderByDescending(s => s.MarketCapKrw).ThenBy(s => s.Code, StringComparer.Ordinal).ToList();
        if (above.Count == 0)
        {
            return Kept(ScreenerOutcome.KeptBadDay, "Naver's list has no common share above the minimum market cap", listed.Count);
        }

        // 2. Is today a trading day? Naver's and Daum's last trade dates must both be today.
        var naverDate = above.Take(10).Select(s => s.TradeDate).Max();
        if (settings.Force && naverDate is { } last && last <= today)
        {
            // Forced: the numbers belong to the last trading day, whatever today is.
            asOf = last;
            if (asOf == today && TimeOnly.FromDateTime(now.DateTime) < settings.EarliestRunKst)
            {
                return Kept(ScreenerOutcome.KeptTooEarly,
                    $"it is {now:HH:mm} Korean time; the day's prices are final only after {settings.EarliestRunKst:HH:mm}",
                    listed.Count, above.Count);
            }
        }

        if (naverDate != asOf)
        {
            return Kept(ScreenerOutcome.KeptNotTradingDay,
                $"Naver's last trade date is {Describe(naverDate)}, not {asOf:yyyy-MM-dd}: not a trading day (or in doubt)",
                listed.Count, above.Count);
        }

        var largest = above[0];
        var largestDaum = await Safe(() => sources.GetDaumQuoteAsync(largest.Code, ct)).ConfigureAwait(false);
        if (largestDaum is null)
        {
            return Kept(ScreenerOutcome.KeptBadDay, "Daum did not answer for the largest share; cannot confirm the trading day",
                listed.Count, above.Count);
        }

        if (largestDaum.TradeDate != asOf)
        {
            return Kept(ScreenerOutcome.KeptNotTradingDay,
                $"Daum's last trade date is {Describe(largestDaum.TradeDate)}, not {asOf:yyyy-MM-dd}: not a trading day (or in doubt)",
                listed.Count, above.Count);
        }

        // 3. Industries, to keep financial companies out. Without them, no ranking.
        IReadOnlyDictionary<string, string> industries;
        try
        {
            industries = await sources.GetIndustriesAsync(ct).ConfigureAwait(false);
        }
        catch (SourceUnavailableException ex)
        {
            return Kept(ScreenerOutcome.KeptBadDay, ex.Message, listed.Count, above.Count);
        }

        var preferredCaps = listed.Where(s => s.IsPreferred)
            .GroupBy(s => s.ParentCode)
            .ToDictionary(g => g.Key, g => g.GroupBy(s => s.Code).Sum(x => x.First().MarketCapKrw), StringComparer.Ordinal);

        List<CompanyOutcome> outcomes = [];
        List<ListedStock> candidates = [];
        foreach (var stock in above)
        {
            var sector = industries.GetValueOrDefault(stock.Code);
            if (Exclusions.ByIndustryOrName(sector, stock.Name) is { } reason)
            {
                outcomes.Add(new CompanyOutcome(stock, null, reason));
            }
            else
            {
                candidates.Add(stock);
            }
        }

        if (candidates.Count < settings.MinCandidates)
        {
            return Kept(ScreenerOutcome.KeptBadDay,
                $"only {candidates.Count} companies to screen (at least {settings.MinCandidates} expected)",
                listed.Count, above.Count, candidates.Count, outcomes: outcomes);
        }

        log.WriteLine($"stonk-magic-formula: {listed.Count} listed shares, {above.Count} common shares at or above "
            + $"{settings.MinMarketCapKrw / 100_000_000:N0}억 KRW, {candidates.Count} to screen; collecting from WiseReport, Daum and Yahoo.");

        // 4. The three sources, company by company.
        var collected = new ConcurrentDictionary<string, CompanySources>(StringComparer.Ordinal);
        await Parallel.ForEachAsync(
            candidates,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, settings.CompanyConcurrency), CancellationToken = ct },
            async (stock, token) =>
            {
                var wise = Safe(() => sources.GetWiseReportAsync(stock.Code, token));
                var daumQuote = stock.Code == largest.Code
                    ? Task.FromResult<DaumQuote?>(largestDaum)
                    : Safe(() => sources.GetDaumQuoteAsync(stock.Code, token));
                var daumIncome = Safe(() => sources.GetDaumOperatingIncomeAsync(stock.Code, token));
                var yahooQuote = Safe(() => sources.GetYahooQuoteAsync(stock.Code, stock.Market, token));
                var yahooFundamentals = Safe(() => sources.GetYahooFundamentalsAsync(stock.Code, stock.Market, token));
                await Task.WhenAll(wise, daumQuote, daumIncome, yahooQuote, yahooFundamentals).ConfigureAwait(false);
                collected[stock.Code] = new CompanySources(stock, wise.Result, daumQuote.Result, daumIncome.Result,
                    yahooQuote.Result, yahooFundamentals.Result);
            }).ConfigureAwait(false);

        var all = candidates.Select(c => collected[c.Code]).ToList();
        var coverage = new SourceCoverage(
            candidates.Count,
            all.Count(c => c.WiseReport is not null),
            all.Count(c => c.DaumQuote is not null),
            all.Count(c => c.DaumOperatingIncome is not null),
            all.Count(c => c.YahooQuote is not null),
            all.Count(c => c.YahooFundamentals is not null),
            all.Count(c => c.YahooQuote is not null || c.YahooFundamentals is not null));

        // 5. The formula and the ranking.
        foreach (var company in all)
        {
            outcomes.Add(CompanyScreen.Evaluate(company, industries.GetValueOrDefault(company.Stock.Code),
                preferredCaps.GetValueOrDefault(company.Stock.Code)));
        }

        var ranked = Ranking.Rank(outcomes.Where(o => o.Screened is not null).Select(o => o.Screened!).ToList());
        var previous = PreviousCount(Path.Combine(settings.FeedDirectory, FeedPublisher.LatestFileName));

        // 6. A bad day must not become the watchlist.
        var problems = new List<string>();
        CheckCoverage(problems, "WiseReport", coverage.WiseReport, coverage.Candidates, settings.MinWiseReportCoverage);
        CheckCoverage(problems, "Daum", coverage.DaumQuote, coverage.Candidates, settings.MinDaumCoverage);
        CheckCoverage(problems, "Yahoo", coverage.YahooAny, coverage.Candidates, settings.MinYahooCoverage);
        var unresolved = outcomes.Count(o => o.Excluded == ExclusionReason.PriceUnresolved);
        if (SourceCoverage.Share(unresolved, candidates.Count) > settings.MaxPriceUnresolvedShare)
        {
            problems.Add($"{unresolved} of {candidates.Count} companies have prices Naver and Daum disagree on that Yahoo could not settle "
                + $"(at most {settings.MaxPriceUnresolvedShare:P0})");
        }

        if (ranked.Count < settings.MinRanked)
        {
            problems.Add($"only {ranked.Count} companies ranked (at least {settings.MinRanked})");
        }

        if (previous is { } prev && ranked.Count < prev * settings.MinShareOfPrevious)
        {
            problems.Add($"{ranked.Count} companies ranked, far fewer than the {prev} in the feed in place "
                + $"(at least {settings.MinShareOfPrevious:P0} of it)");
        }

        if (problems.Count > 0)
        {
            return Kept(ScreenerOutcome.KeptBadDay, string.Join("; ", problems), listed.Count, above.Count, candidates.Count,
                coverage, outcomes, ranked, previous);
        }

        // 7. Publish: checked with the worker's own reader, then renamed into place.
        var feed = FeedBuilder.Build(ranked, asOf, generatedAt, settings.MinMarketCapKrw);
        try
        {
            var path = await FeedPublisher.PublishAsync(feed, settings.FeedDirectory, ct).ConfigureAwait(false);
            return new ScreenerResult(ScreenerOutcome.Published,
                $"{ranked.Count} companies ranked", asOf, generatedAt, listed.Count, above.Count, candidates.Count,
                coverage, outcomes, ranked, previous, path, Forced: settings.Force);
        }
        catch (FeedPublishException ex)
        {
            return Kept(ScreenerOutcome.KeptBadDay, ex.Message, listed.Count, above.Count, candidates.Count,
                coverage, outcomes, ranked, previous);
        }
    }

    /// <summary>How many items the feed in place has, or null when there is none or it cannot be read.</summary>
    internal static int? PreviousCount(string latestPath)
    {
        try
        {
            if (!File.Exists(latestPath))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllBytes(latestPath));
            return doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
                ? items.GetArrayLength()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static void CheckCoverage(List<string> problems, string source, int answered, int of, double minimum)
    {
        if (SourceCoverage.Share(answered, of) < minimum)
        {
            problems.Add($"{source} answered for {answered} of {of} companies (at least {minimum:P0} needed)");
        }
    }

    private static string Describe(DateOnly? date)
        => date is { } d ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "unknown";

    /// <summary>A per-company call that fails in an unexpected way counts as "no answer".</summary>
    private static async Task<T?> Safe<T>(Func<Task<T?>> call) where T : class
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not InvalidOperationException)
        {
            return null;
        }
    }
}
