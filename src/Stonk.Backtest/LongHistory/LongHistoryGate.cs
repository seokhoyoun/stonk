using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Stonk.Backtest.Search;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;
using Stonk.Core.Strategies;

namespace Stonk.Backtest.LongHistory;

/// <summary>A recipe the gate is asked to measure.</summary>
/// <param name="Label">How the report names it (the pick, or a baseline's name).</param>
/// <param name="Sha256">SHA-256 of its file: the candidate in the ledger.</param>
public sealed record GateCandidate(string Label, Recipe Recipe, string Sha256);

/// <summary>The numbers of one stretch of one run (the whole gate, a regime, or a part of one).</summary>
public sealed record GateNumbers(
    DateOnly From,
    DateOnly To,
    int TradingDays,
    decimal TotalReturn,
    decimal AnnualizedReturn,
    decimal MaxDrawdown,
    DateOnly? DrawdownPeak,
    DateOnly? DrawdownTrough,
    int HoldingIntervals,
    int DaysWithFills,
    string Source);

/// <summary>One of the four criteria (docs/long-history.md 4.3).</summary>
public sealed record GateCriterion(string Key, string What, string Threshold, string Value, bool Passed);

/// <summary>One regime of one candidate: its rows (two when the regime crosses parts A and B), or why there are none.</summary>
public sealed record GateRegimeResult(string Key, string Name, DateOnly From, DateOnly To, IReadOnlyList<GateNumbers> Rows, string? NotAvailable);

/// <summary>A baseline next to the pick: shown only, it need not pass (4.1).</summary>
public sealed record GateBaselineResult(string Label, GateNumbers? Whole, IReadOnlyList<GateRegimeResult> Regimes, string? NotAvailable);

/// <summary>The survivor bias measured on part B (docs/long-history.md 2.3 point 3).</summary>
public sealed record GateSurvivorEstimate(
    DateOnly From,
    DateOnly To,
    GateNumbers AllSymbols,
    GateNumbers SurvivorsOnly,
    decimal AnnualizedDifference,
    decimal DrawdownDifference,
    int MissingSymbolDays,
    long SymbolDays);

/// <summary>How the gate treated delisted symbols (docs/long-history.md 2.5).</summary>
/// <param name="List">Where "delisted" came from: KIND's list in the folder, or today's listed list (Toss) without one.</param>
/// <param name="Events">The rows of KIND's list, or <c>null</c> without one.</param>
/// <param name="Rule">The valuation rule (<see cref="DelistedHoldings"/>).</param>
/// <param name="Holdings">The pick's holdings still held at the end without a bar on the last day.</param>
public sealed record GateDelisting(string List, int? Events, string Rule, IReadOnlyList<StuckHolding> Holdings);

/// <summary>
/// The second measurement of part A (docs/long-history.md 2.6): the same candidate with the synthetic delisted symbols
/// added. <b>Made-up bars, not prices anybody traded at.</b> The gate passes only when both measurements do.
/// </summary>
/// <param name="Notice"><see cref="SyntheticDelisted.Notice"/>.</param>
/// <param name="Made">What the synthetic folder holds (counts only).</param>
/// <param name="ListedOnlyPassed">Whether the first measurement (without them) passed the four criteria.</param>
/// <param name="Passed">Whether this one did.</param>
/// <param name="TotalDifference">This one minus the first, as the others.</param>
/// <param name="IntervalsOfSynthetic">Holding intervals in synthetic symbols: 0 means the candidate never bought one.</param>
/// <param name="StuckSynthetic">Synthetic holdings never sold, worth 0 from the trading day after their last bar.</param>
public sealed record GateSynthetic(
    string Notice,
    SyntheticMeta Made,
    bool ListedOnlyPassed,
    bool Passed,
    GateNumbers Whole,
    GateNumbers WholeAtLastClose,
    IReadOnlyList<GateCriterion> Criteria,
    IReadOnlyList<GateRegimeResult> Regimes,
    decimal TotalDifference,
    decimal AnnualizedDifference,
    decimal DrawdownDifference,
    int IntervalsDifference,
    int IntervalsOfSynthetic,
    int StuckSynthetic);

/// <summary>What the gate wrote into <c>gate.json</c>.</summary>
/// <param name="Synthetic">The measurement with the synthetic delisted symbols, or <c>null</c> (not written) when none were given.</param>
/// <param name="Coverage">The folder's stretches by source: dates, days, and whether delisted symbols are in them.</param>
/// <param name="Whole">The whole gate with delisted holdings at 0 (<see cref="DelistedHoldings"/>): what the criteria judge.</param>
/// <param name="WholeAtLastClose">The same run with delisted holdings kept at their last close (shown only).</param>
public sealed record GateReport(
    string Format,
    int Version,
    string Verdict,
    bool Passed,
    bool Applicable,
    string? NotApplicableReason,
    bool AlreadyRead,
    string Candidate,
    string CandidateSha256,
    string LedgerKey,
    int GateReads,
    DateOnly GateFrom,
    DateOnly GateTo,
    DateOnly? ReadFrom,
    DateOnly? ReadTo,
    DateOnly? Boundary,
    string DataVersion,
    string CriteriaVersion,
    GateNumbers? Whole,
    IReadOnlyList<GateCriterion> Criteria,
    IReadOnlyList<GateRegimeResult> Regimes,
    IReadOnlyList<GateBaselineResult> Baselines,
    GateSurvivorEstimate? SurvivorEstimate,
    string Watchlist,
    IReadOnlyList<string> Notes,
    IReadOnlyList<LongDailySegment> Coverage,
    GateDelisting? Delisting,
    GateNumbers? WholeAtLastClose,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GateSynthetic? Synthetic = null);

/// <summary>
/// The long-history gate (docs/long-history.md 4, L6): the pick of one search (or one hand-written recipe) is measured
/// once more on the days before the common period, with the fast daily engine, against four fixed criteria. It can only
/// drop the pick (<c>no-trade</c>), never rank. It writes the ledger before it reads a bar, reads at most once per
/// search, never past <see cref="LongHistoryRules.GateTo"/>, and writes <c>gate-report.md</c> and <c>gate.json</c>
/// (same inputs, same bytes).
/// </summary>
public static class LongHistoryGate
{
    public const string FormatName = "stonk-long-history-gate";
    /// <summary>Version 2 adds the coverage, the delisting rule and the whole gate at the last close.</summary>
    public const int FormatVersion = 2;

    /// <summary>Version 3 adds <see cref="GateReport.Synthetic"/>; a gate without synthetic bars still writes version 2.</summary>
    public const int SyntheticFormatVersion = 3;

    /// <summary>The source mark of part A with the synthetic symbols.</summary>
    public const string SyntheticLabel = "지금 상장 종목 + 가상 상장폐지 종목 (가상 자료이며 실제 가격이 아님)";

    public const string ReportFile = "gate-report.md";
    public const string JsonFile = "gate.json";

    public const string VerdictPass = "합격";
    public const string VerdictPassWithBias = "합격(생존 편향 있는 구간 포함)";
    public const string VerdictFail = "불합격";
    public const string VerdictNotApplicable = "해당 없음";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <param name="searchKey">The search the pick came from (its fingerprint), or <c>null</c> for a hand-written recipe (then the recipe's SHA-256).</param>
    /// <param name="settings">Cash, costs, fills and risk; <see cref="BacktestSettings.From"/> and <see cref="BacktestSettings.To"/> are set here.</param>
    /// <param name="syntheticFolder">A folder of <c>long-daily synthetic</c> made for this long daily folder, or <c>null</c>: then the result is byte for byte what it was before.</param>
    public static async Task<GateReport> RunAsync(
        GateCandidate pick,
        IReadOnlyList<GateCandidate> baselines,
        string longDailyFolder,
        TrialLedger ledger,
        string? searchKey,
        BacktestSettings settings,
        IWatchlistSource watchlist,
        string outFolder,
        Func<DateOnly, IReadOnlyDictionary<string, DailyBar>?, IReadOnlyDictionary<string, DailyBar>?>? onRead = null,
        CancellationToken cancellationToken = default,
        string? syntheticFolder = null)
    {
        ArgumentNullException.ThrowIfNull(pick);
        ArgumentNullException.ThrowIfNull(baselines);
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(watchlist);
        var meta = LongDailyBuild.ReadMeta(longDailyFolder);

        // Read and checked before the ledger is written: a wrong folder must not cost a gate read.
        var synthetic = syntheticFolder is null ? null : SyntheticDelisted.Load(syntheticFolder, meta);
        var search = searchKey ?? "recipe:" + pick.Sha256;
        var dataVersion = synthetic is null ? meta.DataVersion : $"{meta.DataVersion}{SyntheticKeyMark}{synthetic.Meta.DataVersion}";
        var key = $"{search}|{dataVersion}|{LongHistoryRules.CriteriaVersion}";
        var ruleSettings = RuleSettings.FromRisk(settings.Risk);

        var store = new DailyBarStore(Path.Combine(longDailyFolder, LongDailyBuild.DailyFolder), DailyBarFile.SourceTossDaily);
        var gateDates = store.ListDates().Where(d => d >= LongHistoryRules.GateFrom && d <= LongHistoryRules.GateTo).ToList();
        var (hasFeedRanksInGate, hasNoFeedDaysInGate) = InspectWatchlistInGate(watchlist, gateDates);

        GateReport report;
        if (DailyBacktest.WhyNot(pick.Recipe.CreateRule(ruleSettings)) is { } why)
        {
            // Not a candidate of the fast engine: no ledger line, nothing read (4.1).
            report = Empty(pick, key, meta, VerdictNotApplicable, applicable: false, $"일봉만으로 돌 수 없는 후보 ({why})", ledger, watchlist);
        }
        else if (gateDates.Count > 0 && UsesFeedRanks(pick.Recipe) && !hasFeedRanksInGate)
        {
            // No magic-formula feed ranks in 2000–2009: mf-rank / exitRank cannot be tested (docs/long-history.md 3.2, 4.1).
            report = Empty(
                pick,
                key,
                meta,
                VerdictNotApplicable,
                applicable: false,
                $"관문 기간({LongHistoryRules.GateFrom:yyyy-MM-dd}~{LongHistoryRules.GateTo:yyyy-MM-dd})에 마법공식 피드 순위가 없어 mf-rank/exitRank 후보는 시험할 수 없음 (docs/long-history.md 3.2)",
                ledger,
                watchlist);
        }
        else if ((FailedWithSynthetic() ?? ledger.FinishedGateRead(key)) is { } earlier)
        {
            // The same search's pick is never read again: the ledger's verdict stands (4.2 point 1).
            report = Empty(pick, key, meta, earlier.Verdict!, applicable: true, null, ledger, watchlist) with
            {
                AlreadyRead = true,
                Passed = earlier.Verdict is VerdictPass or VerdictPassWithBias
            };
        }
        else
        {
            // Pure daily-block rules (no mf-rank/exitRank): days in 2000–2009 without a feed fall back to all symbols
            // with a daily bar that day (docs/long-history.md 3.2, 4.1). Explicit --symbols fallbacks ("no-feed/fixed")
            // and actual feed days pass through untouched.
            var useNoFeedFallback = !UsesFeedRanks(pick.Recipe) && hasNoFeedDaysInGate;
            var effectiveWatchlist = useNoFeedFallback
                ? new NoFeedFallbackWatchlist(watchlist, new AllDataSymbolsWatchlist())
                : watchlist;

            var reads = ledger.RecordGateRead(key, pick.Sha256, LongHistoryRules.GateFrom, LongHistoryRules.GateTo, dataVersion, LongHistoryRules.CriteriaVersion);
            ledger.Save(); // before the first bar is read: a read cut short still counts (4.2 point 2)
            report = await MeasureAsync(pick, baselines, longDailyFolder, meta, key, reads, settings, effectiveWatchlist, onRead, hasFeedRanksInGate, useNoFeedFallback, cancellationToken).ConfigureAwait(false);
            if (synthetic is not null)
            {
                // After the first measurement has let go of its bars: a whole gate's bars are large.
                report = await AddSyntheticAsync(report, pick, longDailyFolder, meta, synthetic, settings, effectiveWatchlist, onRead, cancellationToken).ConfigureAwait(false);
            }

            ledger.RecordGateVerdict(key, report.Verdict);
            ledger.Save();
        }

        Write(report, outFolder);
        return report;

        // Leaving the synthetic folder out must not undo a verdict it gave on the same search and data.
        TrialLedger.GateRead? FailedWithSynthetic() => synthetic is not null
            ? null
            : ledger.FinishedGateRead(g => g.Verdict == VerdictFail
                && g.Key.StartsWith($"{search}|{meta.DataVersion}{SyntheticKeyMark}", StringComparison.Ordinal)
                && g.Key.EndsWith($"|{LongHistoryRules.CriteriaVersion}", StringComparison.Ordinal));
    }

    /// <summary>
    /// Whether <paramref name="recipe"/> depends on daily magic-formula feed ranks
    /// (<see cref="BlockCatalog.MfRank"/> entry block or <see cref="HoldingCatalog.ExitRank"/> exit; docs/long-history.md 3.2).
    /// </summary>
    public static bool UsesFeedRanks(Recipe recipe)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        if (recipe.Blocks is not { } blocks)
        {
            return false;
        }

        return blocks.Entry.Any(e => string.Equals(e.Block, BlockCatalog.MfRank, StringComparison.Ordinal))
            || blocks.ExitNumbers.ContainsKey(HoldingCatalog.ExitRank.Name);
    }

    private static (bool HasFeedRanks, bool HasNoFeedDays) InspectWatchlistInGate(
        IWatchlistSource watchlist,
        IReadOnlyList<DateOnly> gateDates)
    {
        var hasFeedRanks = false;
        var hasNoFeedDays = false;
        foreach (var date in gateDates)
        {
            var selection = watchlist.GetWatchlist(date, []);
            if (selection.RanksOn(date) is { Count: > 0 })
            {
                hasFeedRanks = true;
            }
            else if (selection.Symbols.Count == 0 && string.Equals(selection.Origin, "no-feed", StringComparison.Ordinal))
            {
                hasNoFeedDays = true;
            }

            if (hasFeedRanks && hasNoFeedDays)
            {
                break;
            }
        }

        return (hasFeedRanks, hasNoFeedDays);
    }

    private sealed class NoFeedFallbackWatchlist(IWatchlistSource inner, IWatchlistSource fallback) : IWatchlistSource
    {
        public WatchlistSelection GetWatchlist(DateOnly tradingDate, IReadOnlyList<string> symbolsWithData)
        {
            var selection = inner.GetWatchlist(tradingDate, symbolsWithData);
            if (selection.Symbols.Count == 0 && string.Equals(selection.Origin, "no-feed", StringComparison.Ordinal))
            {
                var fb = fallback.GetWatchlist(tradingDate, symbolsWithData);
                return fb with { Origin = $"no-feed/{fb.Origin}" };
            }

            return selection;
        }

        public string Describe() =>
            $"관문 기간에 피드가 없는 날은 그날 일봉이 있는 모든 종목으로 대체 ({inner.Describe()})";
    }

    private const string SyntheticKeyMark = "+synthetic.";

    /// <summary>A real day file of the long daily folder: never a synthetic one, and in part A only symbols listed today.</summary>
    private static DailyBarFileContent? ReadReal(DailyBarStore store, DateOnly date, LongDailyMeta meta, IReadOnlySet<string> survivors)
    {
        var path = store.GetPath(date); // parts A and B differ in source: the file's own is kept
        var content = DailyBarFile.TryRead(path);
        if (content is not null)
        {
            SyntheticDelisted.Refuse(content.Source, path);
            if ((meta.Boundary is null || date < meta.Boundary) && content.Bars.Any(b => !survivors.Contains(b.Symbol)))
            {
                throw new InvalidDataException($"{path}: 구간 A에 지금 상장 목록에 없는 종목이 있습니다. 가상 일봉이나 다른 자료가 섞였습니다. long-daily build를 다시 돌리십시오.");
            }
        }

        return content;
    }

    /// <summary>
    /// Measures the pick once more with the synthetic delisted symbols in part A, and lets the gate pass only when both
    /// measurements pass: made-up bars can fail a candidate, never pass one.
    /// </summary>
    private static async Task<GateReport> AddSyntheticAsync(
        GateReport first,
        GateCandidate pick,
        string folder,
        LongDailyMeta meta,
        SyntheticData synthetic,
        BacktestSettings settings,
        IWatchlistSource watchlist,
        Func<DateOnly, IReadOnlyDictionary<string, DailyBar>?, IReadOnlyDictionary<string, DailyBar>?>? onRead,
        CancellationToken cancellationToken)
    {
        var store = new DailyBarStore(Path.Combine(folder, LongDailyBuild.DailyFolder), DailyBarFile.SourceTossDaily);
        var dates = store.ListDates().Where(d => d >= LongHistoryRules.GateFrom && d <= LongHistoryRules.GateTo).ToList();
        var known = dates.ToHashSet();
        if (synthetic.Bars.Keys.Any(d => !known.Contains(d)))
        {
            throw new InvalidDataException("가상 일봉이 긴 일봉 폴더에 없는 날에 있습니다. long-daily synthetic을 다시 돌리십시오.");
        }

        var factorsPath = Path.Combine(folder, LongDailyBuild.FactorsFile);
        var adjustments = File.Exists(factorsPath) ? PriceAdjustments.Load(factorsPath) : PriceAdjustments.Empty;
        var survivors = meta.Survivors.ToHashSet(StringComparer.Ordinal);
        var segments = GateSegments(meta, dates).Select(s => s.Part == "A" ? s with { Label = SyntheticLabel } : s).ToList();
        var list = DelistingList.Load(folder) is { } kind ? new DelistingList(kind.Events.Concat(synthetic.Delistings)) : null;

        IReadOnlyDictionary<string, DailyBar>? Read(DateOnly date)
        {
            var day = ReadReal(store, date, meta, survivors)?.Bars.ToDictionary(b => b.Symbol, StringComparer.Ordinal);
            if (day is not null && synthetic.LastBars.Keys.Any(day.ContainsKey))
            {
                throw new InvalidDataException($"{date:yyyy-MM-dd}: 가상 종목과 같은 종목코드의 진짜 일봉이 있습니다. long-daily synthetic을 다시 돌리십시오.");
            }

            if (synthetic.Bars.TryGetValue(date, out var made))
            {
                day ??= new Dictionary<string, DailyBar>(StringComparer.Ordinal);
                foreach (var bar in made)
                {
                    day.Add(bar.Symbol, bar);
                }
            }

            return onRead is null ? day : onRead(date, day);
        }

        var (from, to) = (dates[0], dates[^1]);
        var result = await DailyBacktest.RunAsync(
                new DailyBarHistory(dates, Read, adjustments), watchlist, settings with { From = from, To = to },
                pick.Recipe.CreateRule(RuleSettings.FromRisk(settings.Risk)), adjustments, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var stuck = DelistedHoldings.Find(result, symbols =>
        {
            var last = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
            foreach (var symbol in symbols.Where(synthetic.LastBars.ContainsKey))
            {
                last[symbol] = synthetic.LastBars[symbol];
            }

            foreach (var (symbol, date) in DelistedHoldings.LastBarsBackward(store, dates, symbols.Where(s => !last.ContainsKey(s)).ToList()))
            {
                last[symbol] = date;
            }

            return last;
        }, list, survivors);

        var whole = Numbers(result, from, to, segments, settings.InitialCash, stuck);
        var (criteria, passed, _) = Judge(whole, partAIncluded: true);
        var both = first.Passed && passed;
        var before = first.Whole!;
        return first with
        {
            Version = SyntheticFormatVersion,
            Passed = both,
            Verdict = both ? first.Verdict : VerdictFail,
            Notes =
            [
                .. first.Notes,
                $"가상 상장폐지 종목({SyntheticDelisted.Notice}): 구간 A를 두 번 재어 둘 다 네 기준을 넘어야 합격이다. 가상 자료는 후보를 떨어뜨릴 수만 있다 (2.6).",
                "가상 종목은 2020년 뒤 망한 종목의 마지막 기간을 폐지일에 맞춰 옮긴 것이다. 2010년 뒤에 폐지된 종목은 구간 A에 여전히 없다: 생존 편향이 다 없어진 것이 아니다 (2.6)."
            ],
            Synthetic = new GateSynthetic(
                SyntheticDelisted.Notice, synthetic.Meta, first.Passed, passed, whole,
                Numbers(result, from, to, segments, settings.InitialCash, []), criteria,
                Regimes(result, segments, settings.InitialCash, stuck),
                whole.TotalReturn - before.TotalReturn,
                whole.AnnualizedReturn - before.AnnualizedReturn,
                whole.MaxDrawdown - before.MaxDrawdown,
                whole.HoldingIntervals - before.HoldingIntervals,
                result.HoldingIntervals.Count(i => synthetic.LastBars.ContainsKey(i.Symbol)),
                stuck.Count(s => synthetic.LastBars.ContainsKey(s.Symbol)))
        };
    }

    private static async Task<GateReport> MeasureAsync(
        GateCandidate pick,
        IReadOnlyList<GateCandidate> baselines,
        string folder,
        LongDailyMeta meta,
        string key,
        int reads,
        BacktestSettings settings,
        IWatchlistSource watchlist,
        Func<DateOnly, IReadOnlyDictionary<string, DailyBar>?, IReadOnlyDictionary<string, DailyBar>?>? onRead,
        bool hasFeedRanksInGate,
        bool useNoFeedFallback,
        CancellationToken cancellationToken)
    {
        var store = new DailyBarStore(Path.Combine(folder, LongDailyBuild.DailyFolder), DailyBarFile.SourceTossDaily);
        var dates = store.ListDates().Where(d => d >= LongHistoryRules.GateFrom && d <= LongHistoryRules.GateTo).ToList();
        if (dates.Count == 0)
        {
            throw new InvalidOperationException($"'{folder}' has no daily bar between {LongHistoryRules.GateFrom:yyyy-MM-dd} and {LongHistoryRules.GateTo:yyyy-MM-dd}.");
        }

        var factorsPath = Path.Combine(folder, LongDailyBuild.FactorsFile);
        var adjustments = File.Exists(factorsPath) ? PriceAdjustments.Load(factorsPath) : PriceAdjustments.Empty;
        var survivors = meta.Survivors.ToHashSet(StringComparer.Ordinal);
        var segments = GateSegments(meta, dates);
        var delistingList = DelistingList.Load(folder);
        long bSymbolDays = 0;
        var bMissing = 0;

        IReadOnlyDictionary<string, DailyBar>? Read(DateOnly date, bool survivorsOnly)
        {
            if (date > LongHistoryRules.GateTo)
            {
                throw new InvalidOperationException($"The gate asked for {date:yyyy-MM-dd}, after its last day {LongHistoryRules.GateTo:yyyy-MM-dd}.");
            }

            var content = ReadReal(store, date, meta, survivors);
            IReadOnlyDictionary<string, DailyBar>? day = content?.Bars
                .Where(b => !survivorsOnly || survivors.Contains(b.Symbol))
                .ToDictionary(b => b.Symbol, StringComparer.Ordinal);
            return onRead is null ? day : onRead(date, day);
        }

        var first = dates[0];
        var last = dates[^1];
        var history = new DailyBarHistory(dates, d => Read(d, survivorsOnly: false), adjustments);
        var run = settings with { From = first, To = last };
        var result = await DailyBacktest.RunAsync(history, watchlist, run, pick.Recipe.CreateRule(RuleSettings.FromRisk(settings.Risk)), adjustments, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (result.Days.Count > 0 && result.Days[^1].Date > LongHistoryRules.GateTo)
        {
            throw new InvalidOperationException("The gate run went past its last day.");
        }

        // Every run ends on the same last day, so a symbol's last bar is found once and kept.
        var lastBars = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
        IReadOnlyList<StuckHolding> Stuck(BacktestResult run, IReadOnlyList<DateOnly> runDates) =>
            DelistedHoldings.Find(run, symbols =>
            {
                foreach (var (symbol, date) in DelistedHoldings.LastBarsBackward(store, runDates, symbols.Where(x => !lastBars.ContainsKey(x)).ToList()))
                {
                    lastBars[symbol] = date;
                }

                return lastBars;
            }, delistingList, survivors);

        var stuck = Stuck(result, dates);
        var whole = Numbers(result, first, last, segments, settings.InitialCash, stuck);
        var wholeAtLastClose = Numbers(result, first, last, segments, settings.InitialCash, []);
        var partAIncluded = meta.Boundary is null || first < meta.Boundary.Value;
        var (criteria, passed, verdict) = Judge(whole, partAIncluded);

        var baselineResults = new List<GateBaselineResult>();
        foreach (var baseline in baselines)
        {
            var rule = baseline.Recipe.CreateRule(RuleSettings.FromRisk(settings.Risk));
            if (DailyBacktest.WhyNot(rule) is { } whyNot)
            {
                baselineResults.Add(new GateBaselineResult(baseline.Label, null, [], $"일봉만으로 돌 수 없음 ({whyNot})"));
                continue;
            }

            if (!hasFeedRanksInGate && UsesFeedRanks(baseline.Recipe))
            {
                baselineResults.Add(new GateBaselineResult(baseline.Label, null, [], "해당 없음 (관문 기간에 마법공식 피드 없음)"));
                continue;
            }

            var baseResult = await DailyBacktest.RunAsync(history, watchlist, run, rule, adjustments, cancellationToken: cancellationToken).ConfigureAwait(false);
            var baseStuck = Stuck(baseResult, dates);
            baselineResults.Add(new GateBaselineResult(
                baseline.Label,
                Numbers(baseResult, first, last, segments, settings.InitialCash, baseStuck),
                Regimes(baseResult, segments, settings.InitialCash, baseStuck),
                null));
        }

        GateSurvivorEstimate? estimate = null;
        if (meta.Boundary is { } boundary && boundary <= last)
        {
            var bDates = dates.Where(d => d >= boundary).ToList();
            foreach (var date in bDates)
            {
                var content = DailyBarFile.TryRead(store.GetPath(date));
                if (content is not null)
                {
                    bSymbolDays += content.Bars.Count;
                    bMissing += content.Bars.Count(b => !survivors.Contains(b.Symbol));
                }
            }

            var bRun = settings with { From = boundary, To = last };
            var all = await DailyBacktest.RunAsync(
                    new DailyBarHistory(bDates, d => Read(d, survivorsOnly: false), adjustments), watchlist, bRun,
                    pick.Recipe.CreateRule(RuleSettings.FromRisk(settings.Risk)), adjustments, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var only = await DailyBacktest.RunAsync(
                    new DailyBarHistory(bDates, d => Read(d, survivorsOnly: true), adjustments), new SurvivorsOnlyWatchlist(watchlist, survivors), bRun,
                    pick.Recipe.CreateRule(RuleSettings.FromRisk(settings.Risk)), adjustments, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var allNumbers = Numbers(all, boundary, last, segments, settings.InitialCash, Stuck(all, bDates)) with { Source = "전 종목 (상장폐지 포함, 못 판 폐지 보유는 0원)" };
            var onlyNumbers = Numbers(only, boundary, last, segments, settings.InitialCash, []) with { Source = "지금 상장 종목만 (같은 구간 B 일봉)" };
            estimate = new GateSurvivorEstimate(
                boundary, last, allNumbers, onlyNumbers,
                onlyNumbers.AnnualizedReturn - allNumbers.AnnualizedReturn,
                onlyNumbers.MaxDrawdown - allNumbers.MaxDrawdown,
                bMissing, bSymbolDays);
        }

        var notes = new List<string>
        {
            "비용은 지금의 비용 모형(수수료·거래세·불리한 틱)을 2000년에도 그대로 쓴다: \"지금 이 레시피를 그때 돌렸다면\"이다 (4.1).",
            "관문은 순위를 바꾸지 않는다. 불합격이면 2등을 걸지 않고 no-trade다 (4.2).",
            $"기준 숫자는 코드의 상수다 (판 {LongHistoryRules.CriteriaVersion}). 국면 구간의 날짜는 초안이다 (8절의 결정 5).",
            "과거의 좋은 성적은 앞으로의 성적을 약속하지 않는다."
        };
        notes.Add(delistingList is null
            ? $"상장폐지: {DelistedHoldings.RuleWithoutList}. 판정은 이 셈으로 하고, 마지막 종가로 둔 셈은 보이기만 한다 (2.5)."
            : $"상장폐지: {DelistedHoldings.RuleWithList}. 판정은 이 셈으로 하고, 마지막 종가로 둔 셈은 보이기만 한다 (2.5).");
        if (useNoFeedFallback)
        {
            notes.Add("관문 기간에 마법공식 피드가 없는 날은 그날 일봉이 있는 모든 종목을 감시 종목으로 썼다 (docs/long-history.md 3.2).");
        }

        if (partAIncluded)
        {
            notes.Add($"구간 A({(meta.Boundary is null ? "관문 전체" : $"~ {meta.Boundary.Value.AddDays(-1):yyyy-MM-dd}")})는 지금 상장 종목만 있다: 수익은 높게, 낙폭은 얕게 나온다. 합격은 필요조건일 뿐이고 불합격은 믿을 만하다 (2.3).");
            notes.Add("구간 A의 감시 종목은 지금 상장 종목 가운데서만 골랐다 (2.3의 5). 구간 A의 분할·병합 계수는 토스 비로 추정했다 (estimated, 5.1).");
        }

        var dataGoFrom = segments.FirstOrDefault(x => x.Source == DailyBarFile.SourceDataGoKr)?.From;
        if (dataGoFrom is null || first < dataGoFrom.Value)
        {
            notes.Add($"공공데이터포털 날({(dataGoFrom is null ? "없음" : $"{dataGoFrom.Value:yyyy-MM-dd}부터")}) 앞의 현금 배당은 빠졌다 (토스·KRX 날, 배당 빠짐, 5.2): 그 구간의 수익은 낮게 나온다.");
        }

        return new GateReport(
            FormatName, FormatVersion, verdict, passed, Applicable: true, NotApplicableReason: null, AlreadyRead: false,
            pick.Label, pick.Sha256, key, reads, LongHistoryRules.GateFrom, LongHistoryRules.GateTo,
            result.Days.Count == 0 ? null : result.Days[0].Date, result.Days.Count == 0 ? null : result.Days[^1].Date,
            meta.Boundary, meta.DataVersion, LongHistoryRules.CriteriaVersion, whole, criteria,
            Regimes(result, segments, settings.InitialCash, stuck), baselineResults, estimate, watchlist.Describe(), notes,
            segments, Delisting(meta, delistingList, stuck), wholeAtLastClose);
    }

    /// <summary>
    /// The four criteria of 4.3 on the whole gate's numbers, and the verdict: all four pass, or it fails (<c>no-trade</c>).
    /// A pass with part A in the period keeps its survivor mark (2.3 point 4).
    /// </summary>
    public static (IReadOnlyList<GateCriterion> Criteria, bool Passed, string Verdict) Judge(GateNumbers whole, bool partAIncluded)
    {
        ArgumentNullException.ThrowIfNull(whole);
        var criteria = new List<GateCriterion>
        {
            new("G1", "세후 수익 (관문 전체, 청산 가치)", "> 0", Percent(whole.TotalReturn), whole.TotalReturn > LongHistoryRules.MinReturn),
            new("G2", "최대 낙폭 (관문 전체, 청산 가치)", $"≤ {Percent(LongHistoryRules.MaxDrawdown)}", Percent(whole.MaxDrawdown), whole.MaxDrawdown <= LongHistoryRules.MaxDrawdown),
            new("G3", "보유 구간 수", $"≥ {LongHistoryRules.MinIntervals}", whole.HoldingIntervals.ToString(CultureInfo.InvariantCulture), whole.HoldingIntervals >= LongHistoryRules.MinIntervals),
            new("G4", "세후 연 환산 수익 (관문 전체)", $"≥ {Percent(LongHistoryRules.MinAnnualReturn)}", Percent(whole.AnnualizedReturn), whole.AnnualizedReturn >= LongHistoryRules.MinAnnualReturn)
        };
        var passed = criteria.All(c => c.Passed);
        return (criteria, passed, !passed ? VerdictFail : partAIncluded ? VerdictPassWithBias : VerdictPass);
    }

    private static IReadOnlyList<LongDailySegment> GateSegments(LongDailyMeta meta, IReadOnlyList<DateOnly>? readDates)
    {
        var list = new List<LongDailySegment>();
        foreach (var segment in meta.SegmentsOrDerived())
        {
            if (segment.To < LongHistoryRules.GateFrom || segment.From > LongHistoryRules.GateTo)
            {
                continue;
            }

            var from = segment.From < LongHistoryRules.GateFrom ? LongHistoryRules.GateFrom : segment.From;
            var to = segment.To > LongHistoryRules.GateTo ? LongHistoryRules.GateTo : segment.To;
            if (readDates is not null)
            {
                var days = readDates.Where(d => d >= from && d <= to).ToList();
                if (days.Count == 0)
                {
                    continue;
                }

                list.Add(segment with { From = days[0], To = days[^1], Days = days.Count });
            }
            else
            {
                list.Add(segment with { From = from, To = to });
            }
        }

        return list;
    }

    private static GateReport Empty(GateCandidate pick, string key, LongDailyMeta meta, string verdict, bool applicable, string? reason, TrialLedger ledger, IWatchlistSource watchlist) =>
        new(FormatName, FormatVersion, verdict, Passed: false, applicable, reason, AlreadyRead: false, pick.Label, pick.Sha256, key,
            ledger.GateReadCount(LongHistoryRules.GateFrom, LongHistoryRules.GateTo, LongHistoryRules.CriteriaVersion), LongHistoryRules.GateFrom, LongHistoryRules.GateTo,
            null, null, meta.Boundary, meta.DataVersion, LongHistoryRules.CriteriaVersion, null, [], [], [], null, watchlist.Describe(), [],
            GateSegments(meta, readDates: null), null, null);

    private static GateDelisting Delisting(LongDailyMeta meta, DelistingList? list, IReadOnlyList<StuckHolding> stuck) =>
        list is null
            ? new GateDelisting("없음 (지금 상장 목록으로 가름)", null, DelistedHoldings.RuleWithoutList, stuck)
            : new GateDelisting($"KIND 상장폐지 목록 ({DelistingList.FileName})", meta.DelistingEvents ?? list.Events.Count, DelistedHoldings.RuleWithList, stuck);

    private static IReadOnlyList<GateRegimeResult> Regimes(BacktestResult result, IReadOnlyList<LongDailySegment> segments, decimal cash, IReadOnlyList<StuckHolding> stuck)
    {
        var list = new List<GateRegimeResult>();
        foreach (var regime in LongHistoryRules.Regimes)
        {
            // A regime crossing a change of source is cut there: one row per source (2.3 point 1).
            var cuts = segments.Skip(1).Select(x => x.From).Where(d => d > regime.From && d <= regime.To).Order().ToList();
            var parts = new List<(DateOnly From, DateOnly To)>();
            var start = regime.From;
            foreach (var cut in cuts)
            {
                parts.Add((start, cut.AddDays(-1)));
                start = cut;
            }

            parts.Add((start, regime.To));
            var rows = parts
                .Where(p => result.Days.Any(d => d.Date >= p.From && d.Date <= p.To))
                .Select(p => Numbers(result, p.From, p.To, segments, cash, stuck))
                .ToList();
            list.Add(new GateRegimeResult(regime.Key, regime.Name, regime.From, regime.To, rows, rows.Count == 0 ? "자료 없음 (관문 폴더에 그 날들이 없음)" : null));
        }

        return list;
    }

    /// <summary>
    /// The numbers of [<paramref name="from"/>, <paramref name="to"/>] cut from one run's liquidation values (4.4: no new
    /// start, the stretch's first value is the value of the day before it, or the cash when the run starts in it).
    /// </summary>
    private static GateNumbers Numbers(BacktestResult result, DateOnly from, DateOnly to, IReadOnlyList<LongDailySegment> segments, decimal cash, IReadOnlyList<StuckHolding> stuck)
    {
        decimal Value(DayResult day) => (day.LiquidationValue ?? day.EndEquity) - DelistedHoldings.Deduction(stuck, day.Date);
        var days = result.Days.Where(d => d.Date >= from && d.Date <= to).ToList();
        var before = result.Days.LastOrDefault(d => d.Date < from);
        var start = before is null ? cash : Value(before);
        var peak = start;
        DateOnly? peakDate = before?.Date;
        var drawdown = 0m;
        DateOnly? ddPeak = null;
        DateOnly? ddTrough = null;
        foreach (var day in days)
        {
            var value = Value(day);
            if (value > peak)
            {
                peak = value;
                peakDate = day.Date;
                continue;
            }

            var rate = peak == 0m ? 0m : (peak - value) / peak;
            if (rate > drawdown)
            {
                drawdown = rate;
                ddPeak = peakDate;
                ddTrough = day.Date;
            }
        }

        var end = days.Count == 0 ? start : Value(days[^1]);
        var total = start == 0m ? 0m : end / start - 1m;
        var annualized = days.Count == 0 ? 0m
            : total <= -1m ? -1m
            : (decimal)(Math.Pow((double)(1m + total), (double)HoldingPeriodSummary.TradingDaysPerYear / days.Count) - 1.0);
        var lastDay = result.Days.Count == 0 ? to : result.Days[^1].Date;
        var intervals = result.HoldingIntervals.Count(i => i.BoughtOn <= to && (i.SoldOn ?? lastDay) >= from);
        var source = SourceOf(segments, from, to);
        return new GateNumbers(
            days.Count == 0 ? from : days[0].Date,
            days.Count == 0 ? to : days[^1].Date,
            days.Count,
            Math.Round(total, 10),
            Math.Round(annualized, 10),
            Math.Round(drawdown, 10),
            ddPeak,
            ddTrough,
            intervals,
            days.Count(d => d.FillCount > 0),
            source);
    }

    /// <summary>
    /// The source mark of [<paramref name="from"/>, <paramref name="to"/>] (2.3 point 1): the one segment's label, or the
    /// segments it crosses in order (<c>A ~ end, 그 뒤 B ~ end, 그 뒤 C</c>).
    /// </summary>
    public static string SourceOf(IReadOnlyList<LongDailySegment> segments, DateOnly from, DateOnly to)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var crossed = segments.Where(x => x.From <= to && x.To >= from).ToList();
        if (crossed.Count == 0)
        {
            return segments.Count == 0 ? LongHistoryRules.SurvivorLabel : segments[0].Label;
        }

        var b = new StringBuilder(crossed[0].Label);
        for (var i = 1; i < crossed.Count; i++)
        {
            b.Append(CultureInfo.InvariantCulture, $" ~ {crossed[i - 1].To:yyyy-MM-dd}, 그 뒤 {crossed[i].Label}");
        }

        return b.ToString();
    }

    private static string Percent(decimal rate) => rate.ToString("0.00%", CultureInfo.InvariantCulture);

    private static string Date(DateOnly? date) => date is null ? "-" : date.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static void Write(GateReport report, string outFolder)
    {
        Directory.CreateDirectory(outFolder);
        File.WriteAllBytes(Path.Combine(outFolder, JsonFile), Utf8NoBom.GetBytes(JsonSerializer.Serialize(report, JsonOptions) + "\n"));
        File.WriteAllBytes(Path.Combine(outFolder, ReportFile), Utf8NoBom.GetBytes(Markdown(report)));
    }

    /// <summary>The human report. No time stamp: the same inputs give the same bytes.</summary>
    public static string Markdown(GateReport r)
    {
        var b = new StringBuilder();
        b.Append("# 긴 과거 관문 보고서\n\n");
        b.Append("docs/long-history.md 4절. **과거의 좋은 성적은 앞으로의 성적을 약속하지 않는다.**\n\n");
        b.Append($"**판정: {r.Verdict}**{(r.Passed || !r.Applicable ? string.Empty : " → 레시피는 `no-trade`")}\n\n");
        b.Append("| 항목 | 값 |\n| --- | --- |\n");
        b.Append($"| 후보 | {r.Candidate} (`{r.CandidateSha256[..Math.Min(12, r.CandidateSha256.Length)]}`) |\n");
        b.Append($"| 관문 기간 | {Date(r.GateFrom)} ~ {Date(r.GateTo)} (읽은 날 {Date(r.ReadFrom)} ~ {Date(r.ReadTo)}) |\n");
        b.Append($"| 구간 B 첫날 | {Date(r.Boundary)} (그 앞은 구간 A: {LongHistoryRules.SurvivorLabel}) |\n");
        b.Append($"| 관문을 읽은 횟수 K | {r.GateReads} (이 관문 기간·기준 판 {r.CriteriaVersion}, 모든 탐색) |\n");
        b.Append($"| 자료의 판 / 기준의 판 | `{r.DataVersion[..Math.Min(12, r.DataVersion.Length)]}` / {r.CriteriaVersion} |\n");
        b.Append($"| 감시 종목 | {r.Watchlist} |\n");
        b.Append($"| 상장폐지 목록 | {(r.Delisting is { } list ? $"{list.List}{(list.Events is { } eventCount ? $", {eventCount}건" : string.Empty)}" : "-")} |\n\n");
        b.Append("## 자료의 구간과 상장폐지 포함 여부 (2.4)\n\n| 구간 | 출처 | 기간 | 날 | 상장폐지 종목 |\n| --- | --- | --- | --- | --- |\n");
        foreach (var segment in r.Coverage)
        {
            b.Append($"| {segment.Part} | {segment.Label} (`{segment.Source}`) | {Date(segment.From)} ~ {Date(segment.To)} | {segment.Days} | {(segment.IncludesDelisted ? "포함 (폐지일까지)" : "없음 (지금 상장 종목만)")} |\n");
        }

        b.Append('\n');
        if (!r.Applicable)
        {
            b.Append($"관문에 걸 수 없는 후보다: {r.NotApplicableReason}. 장부에 적지 않았고 아무 날도 읽지 않았다.\n");
            return b.ToString();
        }

        if (r.AlreadyRead)
        {
            b.Append("이 탐색의 1등은 이미 관문을 읽었다. 다시 읽지 않고 장부의 판정을 쓴다 (4.2의 1). 숫자는 그때의 보고서에 있다.\n");
            return b.ToString();
        }

        if (r.Synthetic is { } both)
        {
            b.Append($"이 관문은 구간 A를 두 번 쟀다. **둘 다** 네 기준을 넘어야 합격이다 (2.6): 지금 상장 종목만 {(both.ListedOnlyPassed ? "넘음" : "못 넘음")}, 가상 상장폐지 종목을 더함 {(both.Passed ? "넘음" : "못 넘음")}. 바로 아래의 기준·국면 구간·상장폐지 보유는 지금 상장 종목만으로 잰 것이다.\n\n");
        }

        b.Append("## 기준 (넷 다 넘어야 합격, 4.3)\n\n| # | 기준 | 값 | 기준값 | 결과 |\n| --- | --- | --- | --- | --- |\n");
        foreach (var c in r.Criteria)
        {
            b.Append($"| {c.Key} | {c.What} | {c.Value} | {c.Threshold} | {(c.Passed ? "넘음" : "못 넘음")} |\n");
        }

        var w = r.Whole!;
        b.Append($"\n관문 전체: {w.TradingDays}거래일, 총수익 {Percent(w.TotalReturn)}, 연 환산 {Percent(w.AnnualizedReturn)}, 최대 낙폭 {Percent(w.MaxDrawdown)} ({Date(w.DrawdownPeak)} → {Date(w.DrawdownTrough)}), 보유 구간 {w.HoldingIntervals}, 거래가 있던 날 {w.DaysWithFills}. 출처: {w.Source}.\n\n");
        if (r.WholeAtLastClose is { } close)
        {
            b.Append($"위 숫자와 기준은 못 판 상장폐지 보유를 0원으로 본 셈이다. 마지막 종가로 둔 셈(보이기만 함): 총수익 {Percent(close.TotalReturn)}, 연 환산 {Percent(close.AnnualizedReturn)}, 최대 낙폭 {Percent(close.MaxDrawdown)}.\n\n");
        }

        bool Reached(string criterion) => r.Criteria.First(c => c.Key == criterion).Passed && r.Synthetic?.Criteria.First(c => c.Key == criterion).Passed != false;
        var annualOk = Reached("G4");
        var ddOk = Reached("G2");
        b.Append($"목표(연 20% · 낙폭 30%): 공통 기간 <탐색 보고서를 보라>, 관문 기간 수익 {(annualOk ? "충족" : "미달")} · 기준, 낙폭 {(ddOk ? "충족" : "미달")} · 기준\n\n");

        if (r.Synthetic is { } s)
        {
            b.Append($"## 가상 상장폐지 종목을 더한 성적 (2.6)\n\n**{s.Notice}.** 구간 A에 없는, 망해서 폐지된 종목을 가상 일봉으로 채워 같은 후보를 한 번 더 쟀다.\n\n");
            b.Append("| # | 기준 | 지금 상장 종목만 | 가상 종목을 더함 | 기준값 | 가상 종목을 더한 결과 |\n| --- | --- | --- | --- | --- | --- |\n");
            foreach (var (listed, added) in r.Criteria.Zip(s.Criteria))
            {
                b.Append($"| {added.Key} | {added.What} | {listed.Value} | {added.Value} | {added.Threshold} | {(added.Passed ? "넘음" : "못 넘음")} |\n");
            }

            var x = s.Whole;
            b.Append($"\n차이 (가상 종목을 더함 − 지금 상장 종목만): 총수익 {Percent(s.TotalDifference)}, 연 환산 {Percent(s.AnnualizedDifference)}, 최대 낙폭 {Percent(s.DrawdownDifference)}, 보유 구간 {s.IntervalsDifference}.\n\n");
            b.Append($"가상 종목을 더한 관문 전체: {x.TradingDays}거래일, 총수익 {Percent(x.TotalReturn)}, 연 환산 {Percent(x.AnnualizedReturn)}, 최대 낙폭 {Percent(x.MaxDrawdown)} ({Date(x.DrawdownPeak)} → {Date(x.DrawdownTrough)}). 마지막 종가로 둔 셈(보이기만 함): 총수익 {Percent(s.WholeAtLastClose.TotalReturn)}. 출처: {x.Source}.\n\n");
            b.Append($"가상 종목을 산 보유 구간 {s.IntervalsOfSynthetic}, 끝까지 못 팔아 0원이 된 것 {s.StuckSynthetic}.{(s.IntervalsOfSynthetic == 0 ? " **후보가 가상 종목을 한 번도 사지 않았다: 이 재기는 상장폐지를 견디는지 보여 주지 못한다** (감시 종목을 정해 주었으면 가상 종목은 거기에 없다)." : string.Empty)}\n\n");
            SyntheticDelisted.AppendCounts(b, s.Made);
        }

        b.Append("## 국면 구간 (보이기만 한다, 4.4)\n\n");
        b.Append("| 구간 | 후보 | 날 | 총수익 | 연 환산 | 최대 낙폭 (정점 → 바닥) | 보유 구간 | 거래한 날 | 출처 |\n| --- | --- | --- | --- | --- | --- | --- | --- | --- |\n");
        void RegimeRows(string who, IReadOnlyList<GateRegimeResult> regimes)
        {
            foreach (var regime in regimes)
            {
                if (regime.Rows.Count == 0)
                {
                    b.Append($"| {regime.Name} | {who} | {Date(regime.From)} ~ {Date(regime.To)} | - | - | - | - | - | {regime.NotAvailable} |\n");
                    continue;
                }

                foreach (var n in regime.Rows)
                {
                    b.Append($"| {regime.Name} | {who} | {Date(n.From)} ~ {Date(n.To)} ({n.TradingDays}일) | {Percent(n.TotalReturn)} | {Percent(n.AnnualizedReturn)} | {Percent(n.MaxDrawdown)} ({Date(n.DrawdownPeak)} → {Date(n.DrawdownTrough)}) | {n.HoldingIntervals} | {n.DaysWithFills} | {n.Source} |\n");
                }
            }
        }

        RegimeRows(r.Candidate, r.Regimes);
        if (r.Synthetic is not null)
        {
            RegimeRows(r.Candidate + " (가상 종목을 더함)", r.Synthetic.Regimes);
        }

        foreach (var baseline in r.Baselines)
        {
            if (baseline.NotAvailable is not null)
            {
                b.Append($"| (전체) | {baseline.Label} | - | - | - | - | - | - | {baseline.NotAvailable} |\n");
                continue;
            }

            RegimeRows(baseline.Label, baseline.Regimes);
        }

        b.Append("| (모든 구간) | 현금 | - | 0.00% | 0.00% | 0.00% | 0 | 0 | 견줄 자리 |\n\n");

        if (r.Baselines.Any(x => x.Whole is not null))
        {
            b.Append("## 기준 후보 (견줄 자리, 합격할 필요 없음)\n\n| 후보 | 총수익 | 연 환산 | 최대 낙폭 | 보유 구간 |\n| --- | --- | --- | --- | --- |\n");
            foreach (var baseline in r.Baselines.Where(x => x.Whole is not null))
            {
                var n = baseline.Whole!;
                b.Append($"| {baseline.Label} | {Percent(n.TotalReturn)} | {Percent(n.AnnualizedReturn)} | {Percent(n.MaxDrawdown)} | {n.HoldingIntervals} |\n");
            }

            b.Append('\n');
        }
        else if (r.Baselines.Count > 0)
        {
            b.Append("## 기준 후보 (견줄 자리, 합격할 필요 없음)\n\n");
            foreach (var baseline in r.Baselines)
            {
                b.Append($"- {baseline.Label}: {baseline.NotAvailable ?? "해당 없음"}\n");
            }

            b.Append('\n');
        }

        if (r.Delisting is { } delisting)
        {
            b.Append("## 상장폐지 보유 (2.5)\n\n");
            b.Append($"규칙: {delisting.Rule}.\n\n");
            if (delisting.Holdings.Count == 0)
            {
                b.Append("끝까지 못 판 보유 없음. 기간 끝에 들고 있던 종목은 모두 마지막 날 일봉이 있었다.\n\n");
            }
            else
            {
                b.Append("| 종목 | 구분 | 산 날 | 마지막 일봉 | 폐지일 (목록) |\n| --- | --- | --- | --- | --- |\n");
                foreach (var h in delisting.Holdings)
                {
                    b.Append($"| {h.Symbol} | {(h.Delisted ? "상장폐지 (0원)" : "거래 정지 (마지막 종가)")} | {Date(h.BoughtOn)} | {Date(h.LastBar)} | {Date(h.DelistedOn)} |\n");
                }

                b.Append('\n');
            }
        }

        b.Append("## 생존 편향 (2.3)\n\n");
        if (r.SurvivorEstimate is { } e)
        {
            var share = e.SymbolDays == 0 ? "-" : (e.MissingSymbolDays / (decimal)e.SymbolDays).ToString("0.00%", CultureInfo.InvariantCulture);
            b.Append($"구간 B({Date(e.From)} ~ {Date(e.To)})에서 같은 후보를 두 번 잼:\n\n| 자료 | 연 환산 | 최대 낙폭 |\n| --- | --- | --- |\n");
            b.Append($"| (가) {e.AllSymbols.Source} | {Percent(e.AllSymbols.AnnualizedReturn)} | {Percent(e.AllSymbols.MaxDrawdown)} |\n");
            b.Append($"| (나) {e.SurvivorsOnly.Source} | {Percent(e.SurvivorsOnly.AnnualizedReturn)} | {Percent(e.SurvivorsOnly.MaxDrawdown)} |\n\n");
            b.Append($"**생존 편향 어림**: 연 환산 수익 (나) − (가) = {Percent(e.AnnualizedDifference)}, 최대 낙폭 (나) − (가) = {Percent(e.DrawdownDifference)}. ");
            b.Append($"구간 B에서 그날 공공데이터포털에 있었는데 지금 상장돼 있지 않은 종목·날: {e.MissingSymbolDays:N0} / {e.SymbolDays:N0} ({share}). ");
            b.Append("구간 A에서는 빠진 수를 셀 수 없다(모름). 구간 A에 같은 크기가 맞는다는 보장은 없다 (2000년 무렵은 퇴출이 더 많았을 수 있다).\n\n");
        }
        else
        {
            b.Append("구간 B가 관문 기간에 없어 편향을 어림하지 못했다. 관문 전체가 지금 상장 종목만으로 잰 값이다.\n\n");
        }

        b.Append("## 알아 둘 것\n\n");
        foreach (var note in r.Notes)
        {
            b.Append("- ").Append(note).Append('\n');
        }

        return b.ToString();
    }
}
