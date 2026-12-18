namespace Stonk.Screener.Sources;

/// <summary>
/// The three sources of issue #28. Lists that the whole run depends on (the market-cap
/// list, the industries) throw <see cref="SourceUnavailableException"/> when they cannot be
/// read; per-company calls return null instead, and the run counts them as missing.
/// </summary>
public interface IScreenerSources
{
    /// <summary>Every share (common and preferred) of one market, "KOSPI" or "KOSDAQ" (Naver).</summary>
    Task<IReadOnlyList<ListedStock>> GetListedStocksAsync(string market, CancellationToken ct);

    /// <summary>Share code → Naver's industry name, for every industry group.</summary>
    Task<IReadOnlyDictionary<string, string>> GetIndustriesAsync(CancellationToken ct);

    /// <summary>The quarterly income statement and balance sheet (WiseReport).</summary>
    Task<WiseReportFinancials?> GetWiseReportAsync(string code, CancellationToken ct);

    Task<DaumQuote?> GetDaumQuoteAsync(string code, CancellationToken ct);

    Task<IReadOnlyList<QuarterValue>?> GetDaumOperatingIncomeAsync(string code, CancellationToken ct);

    Task<YahooQuote?> GetYahooQuoteAsync(string code, string market, CancellationToken ct);

    Task<YahooFundamentals?> GetYahooFundamentalsAsync(string code, string market, CancellationToken ct);
}

/// <summary>A source the whole run depends on could not be read.</summary>
public sealed class SourceUnavailableException(string message, Exception? inner = null) : Exception(message, inner);
