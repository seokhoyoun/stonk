using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Stonk.Backtest.Data;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;

namespace Stonk.Backtest.Search;

/// <summary>How the search runs (docs/rule-search.md). None of these change how a backtest is calculated.</summary>
public sealed record SearchSettings
{
    /// <summary>Seed of the genetic search. The same seed, data and settings give the same ranking.</summary>
    public int Seed { get; init; } = 1;

    /// <summary>Candidates per generation, per rule type, per fold.</summary>
    public int Population { get; init; } = 40;

    /// <summary>Generations per rule type, per fold (the first is random).</summary>
    public int Generations { get; init; } = 15;

    /// <summary>Walk-forward folds wanted; fewer are used when the period is short (<see cref="FoldPlan"/>).</summary>
    public int Folds { get; init; } = 3;

    /// <summary>Share of the period's trading days, at its end, used only to check (0.3 = the last 30%).</summary>
    public decimal CheckShare { get; init; } = 0.3m;

    /// <summary>
    /// Share of the period's trading days, at its very end, held back (0.2 = the last 20%).
    /// Neither the search nor the ranking reads these days; only the chosen candidate runs
    /// on them, once, after the choice. The check share is taken from the days before.
    /// </summary>
    public decimal HoldoutShare { get; init; } = 0.2m;

    /// <summary>
    /// Fewest closed trades a candidate needs, on its search part to be kept, on its
    /// check part to be ranked, and on the held-back stretch to be written as a recipe.
    /// A result from a handful of trades is mostly luck (docs/rule-blocks.md 3.2).
    /// </summary>
    public int MinTrades { get; init; } = 30;

    /// <summary>
    /// Fewest different days with a closed trade a recipe needs, on the check part and on
    /// the held-back stretch each (docs/rule-blocks.md 3.2). Many trades on one lucky day are one bet.
    /// </summary>
    public int MinTradedDays { get; init; } = 5;

    /// <summary>
    /// Fewest different symbols with a closed trade a recipe needs, on the check part and on
    /// the held-back stretch each (docs/rule-blocks.md 3.2). Many trades in one symbol are one bet.
    /// </summary>
    public int MinTradedSymbols { get; init; } = 3;

    /// <summary>
    /// Search time after which no new generation starts (docs/rule-blocks.md 5.4, the owner's
    /// decision: 6 hours); <c>null</c> for no limit. Only the search itself counts, across
    /// resumed runs; the check, the held-back run and the time the process was not running do not.
    /// It is not part of the <see cref="RuleSearch.Fingerprint"/>, so a larger limit goes on from a saved state.
    /// </summary>
    public TimeSpan? TimeLimit { get; init; } = DefaultTimeLimit;

    public static readonly TimeSpan DefaultTimeLimit = TimeSpan.FromHours(6);

    /// <summary>
    /// Best candidates of each rule type (with <see cref="Blocks"/>, of each entry
    /// structure), per fold, that go on to be checked.
    /// </summary>
    public int KeepPerType { get; init; } = 5;

    /// <summary>
    /// A rule type's search in a fold stops early when its leader's score (the best of the
    /// generation) has not risen for this many generations in a row; 0 never stops early.
    /// It depends only on results, so the same seed still gives the same ranking.
    /// </summary>
    public int StallGenerations { get; init; } = 3;

    /// <summary>Backtests run at the same time. It does not change any result.</summary>
    public int Threads { get; init; } = CpuBudget.Detect().Threads;

    /// <summary>
    /// Skips calling a rule on a bar where its entry condition cannot hold
    /// (<see cref="EntryScreen"/>), and a backtest whose rule has no bar to buy on at all
    /// (<see cref="EntrySignals"/>). It changes no result, only the time; off is for checking that.
    /// </summary>
    public bool ScreenEntries { get; init; } = true;

    /// <summary>
    /// Rule types to search; <c>null</c> for every type in <see cref="RuleCatalog"/> that has numbers.
    /// With <see cref="Blocks"/>, the entry blocks the combinations may use; <c>null</c> for every block.
    /// </summary>
    public IReadOnlyList<string>? RuleTypes { get; init; }

    /// <summary>
    /// Searches block combinations, structure and numbers together (docs/rule-blocks.md 2.1,
    /// 2.2), instead of the numbers of each old rule type. Off by default; with it on the
    /// recipe is format 2 unless <see cref="RecipeFormat"/> says 1.
    /// </summary>
    public bool Blocks { get; init; }

    /// <summary>
    /// The recipe format the search writes (docs/rule-blocks.md 4.4, step 9): 1 (a rule type
    /// and its numbers; a chosen block combination no old type is the same as is then
    /// no-trade) or 2 (a block combination; an old rule type as its own block, 1.5).
    /// <c>null</c> for the search's own: 2 with <see cref="Blocks"/>, 1 without. It only
    /// changes what is written, not the search, so it is not in the fingerprint.
    /// </summary>
    public int? RecipeFormat { get; init; }

    /// <summary>The format the recipe is written in: <see cref="RecipeFormat"/>, or the search's own.</summary>
    public int WrittenRecipeFormat => RecipeFormat ?? (Blocks ? RecipeFile.BlocksFormatVersion : RecipeFile.FormatVersion);

    /// <summary>Most entry blocks a combination of the structure search has (<c>maxEntryBlocks</c>, the owner's decision: 2).</summary>
    public int MaxEntryBlocks { get; init; } = 2;

    public void Validate()
    {
        if (Population < 2)
        {
            throw new ArgumentException("The population must be at least 2.");
        }

        if (Generations < 1)
        {
            throw new ArgumentException("There must be at least 1 generation.");
        }

        if (MinTrades < 1)
        {
            throw new ArgumentException("The minimum number of trades must be at least 1.");
        }

        if (MinTradedDays < 1 || MinTradedSymbols < 1)
        {
            throw new ArgumentException("The minimum traded days and traded symbols must each be at least 1.");
        }

        if (TimeLimit is { } limit && limit <= TimeSpan.Zero)
        {
            throw new ArgumentException("The time limit must be more than zero (or off).");
        }

        if (KeepPerType < 1)
        {
            throw new ArgumentException("At least 1 candidate per rule type must be kept.");
        }

        if (StallGenerations < 0)
        {
            throw new ArgumentException("The generations without a new leader before stopping must be 0 (off) or more.");
        }

        if (Threads < 1)
        {
            throw new ArgumentException("At least 1 thread is needed.");
        }

        if (RecipeFormat is { } format && format != RecipeFile.FormatVersion && format != RecipeFile.BlocksFormatVersion)
        {
            throw new ArgumentException($"The recipe format must be {RecipeFile.FormatVersion} or {RecipeFile.BlocksFormatVersion}.");
        }

        if (Blocks)
        {
            if (MaxEntryBlocks < 1 || MaxEntryBlocks > BlockCatalog.MaxEntryBlocks)
            {
                throw new ArgumentException($"The most entry blocks of a combination must be 1 to {BlockCatalog.MaxEntryBlocks}.");
            }

            foreach (var name in RuleTypes ?? [])
            {
                if (!BlockCatalog.TryGetEntry(name, out _))
                {
                    throw new ArgumentException(
                        $"'{name}' is not an entry block. Blocks: {string.Join(", ", BlockCatalog.Entries.Select(t => t.Name))}");
                }
            }

            if (EntryBlocks().All(t => !t.StandsAlone))
            {
                throw new ArgumentException("The entry blocks to search need at least one that can be used alone (time-window cannot).");
            }

            return;
        }

        foreach (var name in RuleTypes ?? [])
        {
            if (!RuleCatalog.TryGet(name, out var type) || type.Numbers.Count == 0)
            {
                throw new ArgumentException(
                    $"'{name}' is not a rule type with numbers to search. Types: {string.Join(", ", Searchable().Select(t => t.Name))}");
            }
        }
    }

    /// <summary>The rule types this search covers, in catalog order.</summary>
    public IReadOnlyList<RuleType> Types() =>
        Searchable().Where(t => RuleTypes is null || RuleTypes.Contains(t.Name, StringComparer.Ordinal)).ToList();

    /// <summary>The entry blocks the structure search may use, in catalog order.</summary>
    public IReadOnlyList<EntryBlockType> EntryBlocks() =>
        BlockCatalog.Entries.Where(t => RuleTypes is null || RuleTypes.Contains(t.Name, StringComparer.Ordinal)).ToList();

    private static IEnumerable<RuleType> Searchable() => RuleCatalog.All.Where(t => t.Numbers.Count > 0);
}

/// <summary>How one candidate did on one stretch of days, from the backtest engine's own result.</summary>
/// <param name="TotalReturnRate">Equity at the end over the starting cash, minus 1, after every cost.</param>
/// <param name="AverageDailyReturnRate">Mean of the daily returns: comparable between stretches of different lengths.</param>
/// <param name="MaxDrawdownRate">Largest fall of end-of-day equity from a peak, as a fraction of the peak.</param>
/// <param name="Trades">Closed trades (sales matched against purchases).</param>
public sealed record PartResult(
    DateOnly From,
    DateOnly To,
    int Days,
    decimal TotalReturnRate,
    decimal AverageDailyReturnRate,
    decimal NetPnL,
    decimal MaxDrawdownRate,
    int Trades,
    decimal WinRate)
{
    /// <summary>Different days with a closed trade (docs/rule-blocks.md 3.2).</summary>
    public int TradedDays { get; init; }

    /// <summary>Different symbols with a closed trade (docs/rule-blocks.md 3.2).</summary>
    public int TradedSymbols { get; init; }

    /// <summary>The shape of the daily returns, for the deflated Sharpe ratio (docs/rule-blocks.md 3.1).</summary>
    public ReturnShape Shape { get; init; } = ReturnShape.Empty;

    /// <summary>The whole result of one backtest of the stretch: its summary, its trades and its daily returns.</summary>
    public static PartResult Of(BacktestResult result, DateOnly from, DateOnly to)
    {
        ArgumentNullException.ThrowIfNull(result);
        return Of(BacktestSummary.From(result), from, to) with
        {
            TradedDays = result.Trades.Select(t => t.Date).Distinct().Count(),
            TradedSymbols = result.Trades.Select(t => t.Symbol).Distinct(StringComparer.Ordinal).Count(),
            Shape = ReturnShape.Of(result.Days.Select(d => d.ReturnRate).ToList())
        };
    }

    /// <summary>The headline numbers only (no traded days, symbols or return shape).</summary>
    public static PartResult Of(BacktestSummary summary, DateOnly from, DateOnly to)
    {
        ArgumentNullException.ThrowIfNull(summary);
        return new PartResult(
            from,
            to,
            summary.TradingDays,
            summary.TotalReturnRate,
            summary.AverageDailyReturnRate,
            summary.NetPnL,
            summary.MaxDrawdownRate,
            summary.ClosedTradeCount,
            summary.WinRate);
    }
}

/// <summary>A rule type with numbers, and how it did where it was found and where it was checked.</summary>
/// <param name="Fold">The fold whose search found it; its check part is that fold's.</param>
/// <param name="Check">The result on the check part, or <c>null</c> when it was not checked.</param>
/// <param name="Excluded">Why it is left out of the ranking, or <c>null</c> when it is ranked.</param>
public sealed record SearchCandidate(
    string RuleType,
    IReadOnlyDictionary<string, decimal> Numbers,
    int Fold,
    PartResult Search,
    PartResult? Check,
    string? Excluded)
{
    /// <summary>
    /// The block combination when <see cref="RuleType"/> is <c>blocks</c> (then
    /// <see cref="Numbers"/> lists its numbers flat); <c>null</c> for an old rule type.
    /// </summary>
    public BlockRuleSetting? Blocks { get; init; }

    public string Key => Blocks is null ? RuleSearch.KeyOf(RuleType, Numbers) : RuleSearch.KeyOf(Blocks);

    /// <summary>The entry structure: the rule type, or the entry blocks' names joined by <c>&amp;</c>.</summary>
    public string Structure => Blocks is null ? RuleType : RuleSearch.StructureOf(Blocks.Entry.Select(e => e.Block));
}

/// <summary>What the structure search did for one entry structure in one fold.</summary>
/// <param name="Evaluated">Distinct combinations of this structure backtested on the fold's search part.</param>
public sealed record FoldStructureSummary(int Fold, string Structure, int Evaluated, int KeptForCheck, decimal? BestSearchReturnRate);

/// <summary>What one rule type's search in one fold did.</summary>
/// <param name="Generations">
/// Generations run: fewer than the setting when the leader stalled (<see cref="SearchSettings.StallGenerations"/>)
/// or the time limit was reached (<see cref="SearchSettings.TimeLimit"/>); 0 when the limit was reached before it started.
/// </param>
public sealed record FoldTypeSummary(int Fold, string RuleType, int Evaluated, int KeptForCheck, decimal? BestSearchReturnRate, int Generations)
{
    /// <summary>Why it ran fewer generations than the setting: <see cref="StoppedByStall"/>, <see cref="StoppedByTimeLimit"/>, or <c>null</c>.</summary>
    public string? StoppedBy { get; init; }

    public const string StoppedByStall = "stall";
    public const string StoppedByTimeLimit = "time-limit";
}

/// <summary>One of the conditions a recipe must meet (docs/rule-blocks.md 3.3).</summary>
/// <param name="Name">A fixed name, as in <c>search-ranking.json</c> and the recipe's evidence.</param>
/// <param name="Met"><c>null</c> when it was not looked at: an earlier condition was not met, so the held-back stretch was not read.</param>
/// <param name="Actual">The value found, as text; when <paramref name="Met"/> is <c>null</c>, why it was not looked at.</param>
/// <param name="Required">What it must be, as text.</param>
public sealed record ExportCriterion(string Name, string Korean, bool? Met, string Actual, string Required);

/// <summary>
/// A deflated Sharpe ratio (docs/rule-blocks.md 3.1): the stretch's Sharpe ratio against the
/// expected best of <paramref name="Trials"/> candidates without any edge.
/// </summary>
/// <param name="Trials">N.</param>
/// <param name="SharpeVariance">
/// How much the daily Sharpe ratio of a candidate without any edge spreads on a stretch this long:
/// 1 / (T - 1), T the stretch's trading days (docs/rule-blocks.md 3.1).
/// </param>
/// <param name="ExpectedMaxSharpe">The bar: the expected best Sharpe ratio of N trials without any edge.</param>
/// <param name="Sharpe">The stretch's own daily Sharpe ratio.</param>
/// <param name="Probability">The deflated Sharpe ratio: the probability the true Sharpe ratio is above the bar.</param>
public sealed record DeflatedSharpeResult(long Trials, double SharpeVariance, double ExpectedMaxSharpe, double Sharpe, double Probability)
{
    public bool Passes => Probability >= DeflatedSharpe.Threshold;
}

/// <summary>The whole outcome of a search.</summary>
/// <param name="Ranked">Candidates with enough trades on their check part, best first by the check part.</param>
/// <param name="Excluded">Candidates that were checked but left out, with the reason.</param>
/// <param name="CandidatesTried">Distinct rule-and-numbers settings backtested on a search part, over all folds.</param>
/// <param name="Picked">
/// The top ranked candidate when it met every condition on its check part (docs/rule-blocks.md 3.3:
/// money made, trades, traded days and symbols, deflated Sharpe ratio): the choice, made before the held-back stretch is read.
/// </param>
/// <param name="Holdout">The picked candidate's one run on the held-back stretch, or <c>null</c> when nothing was picked.</param>
/// <param name="Chosen">The picked candidate when it also met every condition on the held-back stretch; <c>null</c> means no-trade.</param>
public sealed record SearchOutcome(
    DateOnly From,
    DateOnly To,
    int TradingDays,
    SearchSettings Settings,
    BacktestSettings Backtest,
    IReadOnlyList<SearchFold> Folds,
    DateOnly HoldoutFrom,
    DateOnly HoldoutTo,
    int HoldoutDays,
    IReadOnlyList<FoldTypeSummary> FoldTypes,
    IReadOnlyList<SearchCandidate> Ranked,
    IReadOnlyList<SearchCandidate> Excluded,
    int CandidatesTried,
    int BacktestsRun,
    SearchCandidate? Picked,
    PartResult? Holdout,
    SearchCandidate? Chosen,
    bool UsesSyntheticData,
    string WatchlistDescription,
    TimeSpan Elapsed)
{
    /// <summary>With the structure search: per fold, each entry structure it tried, in name order. Empty otherwise.</summary>
    public IReadOnlyList<FoldStructureSummary> FoldStructures { get; init; } = [];

    /// <summary>
    /// Each day of the period (holdout included): the watched symbols and how many had bars.
    /// Counted after the holdout run, for the report and <c>daily.csv</c> only.
    /// </summary>
    public IReadOnlyList<WatchlistDay> WatchlistDays { get; init; } = [];

    /// <summary>Search time counted against the limit, this run and the runs it resumed together (docs/rule-blocks.md 5.4).</summary>
    public TimeSpan SearchTime { get; init; }

    /// <summary>True when the time limit kept at least one generation from starting.</summary>
    public bool TimeLimitReached { get; init; }

    /// <summary>
    /// Candidates tried by earlier searches with the same held-back stretch (the trial ledger,
    /// docs/rule-blocks.md 3.1); with <see cref="CandidatesTried"/>, the N of the check part's deflated Sharpe ratio.
    /// </summary>
    public int EarlierTrials { get; init; }

    /// <summary>Earlier searches with the same held-back stretch in the trial ledger.</summary>
    public int EarlierSearches { get; init; }

    /// <summary>
    /// How much the daily Sharpe ratios of every candidate tried spread on their search parts. For the
    /// report only: it is not the deflated Sharpe ratio's bar (<see cref="DeflatedSharpeResult.SharpeVariance"/>).
    /// </summary>
    public double TrialSharpeVariance { get; init; }

    /// <summary>The top ranked candidate's deflated Sharpe ratio on its check part; <c>null</c> when nothing was ranked.</summary>
    public DeflatedSharpeResult? CheckDeflatedSharpe { get; init; }

    /// <summary>
    /// The picked candidate's deflated Sharpe ratio on the held-back stretch, N being the times the
    /// ledger saw this stretch read (1 without a ledger); <c>null</c> when it was not read.
    /// </summary>
    public DeflatedSharpeResult? HoldoutDeflatedSharpe { get; init; }

    /// <summary>Every condition of docs/rule-blocks.md 3.3, in order, for the top ranked candidate.</summary>
    public IReadOnlyList<ExportCriterion> Criteria { get; init; } = [];
}

public enum SearchEventKind
{
    FoldSearchStarted = 0,
    GenerationDone = 1,
    FoldSearchFinished = 2,
    FoldCheckStarted = 3,
    FoldCheckFinished = 4,

    /// <summary>The choice is made; only now is the held-back stretch read, by the picked candidate alone.</summary>
    HoldoutStarted = 5,
    HoldoutFinished = 6,

    /// <summary>A rule type's search in a fold stopped before its last generation: the leader stalled.</summary>
    StoppedEarly = 7,

    /// <summary>The search time reached the limit: no new generation starts, in this fold or any later one.</summary>
    TimeLimitReached = 8
}

/// <summary>Progress of a search, reported on the calling thread between batches of backtests.</summary>
public sealed record SearchEvent(SearchEventKind Kind, int Fold, string? RuleType, int Generation, string Message);

/// <summary>
/// Searches the numbers of the known rule types with a genetic algorithm, each
/// candidate judged by the backtest engine as it is, and ranks what it found by the
/// days its search never saw (walk-forward). docs/rule-search.md explains the method
/// and its limits. It only reads bars; it places no order and changes no setting.
/// </summary>
public sealed class RuleSearch
{
    private const int TournamentSize = 3;

    private readonly IMinuteBarSource _source;
    private readonly IWatchlistSource _watchlist;
    private readonly BacktestSettings _backtest;
    private readonly SearchSettings _settings;
    private readonly RuleSettings _ruleSettings;
    private readonly SearchCheckpoint? _checkpoint;
    private readonly TrialLedger? _ledger;
    private readonly TimeProvider _clock;
    private readonly PriceAdjustments? _adjustments;

    // Search time after each generation run so far, in order over every fold and rule type
    // (docs/rule-blocks.md 5.4); taken from the checkpoint for the generations it already holds.
    private readonly List<TimeSpan> _searchTimes = [];

    // Counted entry bars (EntrySignals), shared by the candidates with the same entry on the same
    // stretch, and the result of a backtest without a signal on each stretch (docs/rule-blocks.md 5.2).
    private readonly ConcurrentDictionary<(IMinuteBarSource Source, DateOnly From, DateOnly To, string Entry), Lazy<TimeOnly?>> _entryCloses = new();
    private readonly ConcurrentDictionary<(IMinuteBarSource Source, DateOnly From, DateOnly To), Lazy<Task<BacktestResult>>> _noSignalResults = new();
    private int _skippedWithoutSignal;
    private int _backtestsRun;
    private int _reused;
    private bool _synthetic;
    private bool _limitReached;

    /// <param name="source">The bars, best loaded once (<see cref="PreloadedMinuteBarSource"/>).</param>
    /// <param name="backtest">Cash, costs, fills, flatten and risk limits, as for any backtest. Its period is the search period.</param>
    /// <param name="checkpoint">
    /// Where finished backtests and the search time are saved after every generation and taken from
    /// instead of running them again; opened with this search's <see cref="Fingerprint"/>. <c>null</c> saves nothing.
    /// </param>
    /// <param name="ledger">
    /// The trial ledger of the output folder (docs/rule-blocks.md 3.1): earlier searches of the same
    /// held-back stretch raise N. <c>null</c> counts this search alone.
    /// </param>
    /// <param name="clock">Measures the search time against the limit; tests give a clock that ticks per call.</param>
    public RuleSearch(
        IMinuteBarSource source,
        IWatchlistSource watchlist,
        BacktestSettings backtest,
        SearchSettings settings,
        SearchCheckpoint? checkpoint = null,
        TrialLedger? ledger = null,
        TimeProvider? clock = null,
        PriceAdjustments? adjustments = null)
    {
        _adjustments = adjustments;
        _checkpoint = checkpoint;
        _ledger = ledger;
        _clock = clock ?? TimeProvider.System;
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _watchlist = watchlist ?? throw new ArgumentNullException(nameof(watchlist));
        _backtest = backtest ?? throw new ArgumentNullException(nameof(backtest));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _backtest.Validate();
        _settings.Validate();

        // The size of a buy comes from the risk settings, as for the worker; the search does not tune it.
        _ruleSettings = RuleSettings.FromRisk(backtest.Risk);
    }

    /// <summary>Backtests whose result came from the checkpoint instead of being run (they still count in <see cref="SearchOutcome.BacktestsRun"/>).</summary>
    public int BacktestsReused => Volatile.Read(ref _reused);

    /// <summary>
    /// Backtests not run because the rule had no bar to buy on (<see cref="EntrySignals"/>): their
    /// result is the stretch's backtest without a signal. They count in <see cref="SearchOutcome.BacktestsRun"/>.
    /// </summary>
    public int BacktestsWithoutSignal => Volatile.Read(ref _skippedWithoutSignal);

    /// <summary>
    /// What a saved state must match to be used (<see cref="SearchCheckpoint"/>): every
    /// setting that can change a backtest or a step of the search (all but the number of
    /// threads, the entry screen, the time limit, and the traded days and symbols a recipe
    /// needs, which only judge results already there), every bar and watchlist the search
    /// can read, and the build of the tool. It also names the search in the trial ledger.
    /// </summary>
    public string Fingerprint()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Text(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }

        Text("stonk-search-fingerprint 1");
        Text(typeof(RuleSearch).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?");
        Text(string.Create(
            CultureInfo.InvariantCulture,
            $"seed={_settings.Seed} population={_settings.Population} generations={_settings.Generations} folds={_settings.Folds} " +
            $"check={_settings.CheckShare} holdout={_settings.HoldoutShare} minTrades={_settings.MinTrades} keep={_settings.KeepPerType} " +
            $"stall={_settings.StallGenerations} types={string.Join(",", _settings.Blocks ? [] : _settings.Types().Select(t => t.Name))}"));
        if (_settings.Blocks)
        {
            // Only with the structure search, so the old search's state stays usable.
            Text(string.Create(
                CultureInfo.InvariantCulture,
                $"blocks maxEntryBlocks={_settings.MaxEntryBlocks} entryBlocks={string.Join(",", _settings.EntryBlocks().Select(t => t.Name))}"));
            Text(BlockDefinitions.Describe());
        }

        Text(JsonSerializer.Serialize(_backtest));
        Text(_watchlist.Describe());

        // How the previous close is worked out (H4), and the factor table it reads, if any.
        Text(BasePriceBook.Revision);
        Text(_adjustments is null ? "adjustments none" : PriceAdjustmentDigest(_adjustments));

        Span<byte> buffer = stackalloc byte[8 + 5 * 16 + 8];
        Span<int> bits = stackalloc int[4];
        foreach (var date in _source.ListDates())
        {
            var symbols = _source.ListSymbols(date);
            var selection = _watchlist.GetWatchlist(date, symbols);
            Text(string.Create(CultureInfo.InvariantCulture, $"{date:yyyyMMdd} {string.Join(",", symbols)} | {selection.Origin} {string.Join(",", selection.Symbols)}"));
            foreach (var symbol in symbols)
            {
                if (_source.TryRead(date, symbol) is not { } content)
                {
                    Text("-");
                    continue;
                }

                Text(string.Create(CultureInfo.InvariantCulture, $"{content.Source} {content.HadIncompleteLastLine} {content.Bars.Count}"));
                foreach (var bar in content.Bars)
                {
                    BinaryPrimitives.WriteInt64LittleEndian(buffer, bar.Time.Ticks);
                    var offset = 8;
                    foreach (var value in (ReadOnlySpan<decimal>)[bar.Open, bar.High, bar.Low, bar.Close])
                    {
                        decimal.GetBits(value, bits);
                        for (var i = 0; i < 4; i++)
                        {
                            BinaryPrimitives.WriteInt32LittleEndian(buffer[offset..], bits[i]);
                            offset += 4;
                        }
                    }

                    BinaryPrimitives.WriteInt64LittleEndian(buffer[offset..], bar.Volume);
                    offset += 8;
                    hash.AppendData(buffer[..offset]);
                }
            }
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static string PriceAdjustmentDigest(PriceAdjustments table)
    {
        var text = new StringBuilder("adjustments ");
        foreach (var row in table.AllRows())
        {
            text.Append(CultureInfo.InvariantCulture, $"{row.Symbol} {row.Date:yyyyMMdd} {row.PreviousDate:yyyyMMdd} {row.PreviousClose} {row.BasePrice} {row.Factor};");
        }

        return text.ToString();
    }

    public static string KeyOf(string ruleType, IReadOnlyDictionary<string, decimal> numbers) =>
        ruleType + "|" + string.Join(
            ",",
            numbers.OrderBy(n => n.Key, StringComparer.Ordinal).Select(n => n.Key + "=" + n.Value.ToString("0.###", CultureInfo.InvariantCulture)));

    /// <summary>
    /// A block combination's key: <c>blocks|</c>, its numbers flat (<c>&lt;block&gt;.&lt;number&gt;</c>
    /// and the exit numbers) as for a rule type, and the optional exits that are on.
    /// The same for the same blocks whatever order they are written in.
    /// </summary>
    public static string KeyOf(BlockRuleSetting setting)
    {
        ArgumentNullException.ThrowIfNull(setting);
        var key = KeyOf(BlockCatalog.RuleType, FlatNumbers(setting));
        var exits = BlockCatalog.OptionalExits.Where(t => setting.OptionalExits.Contains(t.Name, StringComparer.Ordinal)).Select(t => t.Name).ToList();
        return exits.Count == 0 ? key : key + "|" + string.Join("+", exits);
    }

    /// <summary>An entry structure's name: the entry blocks' names in name order, joined by <c>&amp;</c>.</summary>
    public static string StructureOf(IEnumerable<string> blocks) => string.Join("&", blocks.Order(StringComparer.Ordinal));

    /// <summary>
    /// A combination's numbers as one list: <c>&lt;block&gt;.&lt;number&gt;</c> and the exit
    /// numbers, as a format 2 recipe's numbers are logged.
    /// </summary>
    public static IReadOnlyDictionary<string, decimal> FlatNumbers(BlockRuleSetting setting)
    {
        ArgumentNullException.ThrowIfNull(setting);
        var flat = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var entry in setting.Entry)
        {
            foreach (var (name, value) in entry.Numbers)
            {
                flat[$"{entry.Block}.{name}"] = value;
            }
        }

        foreach (var (name, value) in setting.ExitNumbers)
        {
            flat[name] = value;
        }

        return flat;
    }

    public async Task<SearchOutcome> RunAsync(Action<SearchEvent>? progress = null, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var dates = _source.ListDates()
            .Where(d => (_backtest.From is null || d >= _backtest.From) && (_backtest.To is null || d <= _backtest.To))
            .ToList();
        var plan = FoldPlan.Plan(dates, _settings.Folds, _settings.CheckShare, _settings.HoldoutShare);
        var folds = plan.Folds;
        var periodEnd = dates[^1];

        // The search and the ranking never see a day after this one.
        var rankingEnd = plan.RankingEnd;
        // One population per old rule type, or one of block combinations for the structure search.
        IReadOnlyList<SearchSpace> spaces = _settings.Blocks
            ? [new BlockSpace(_settings.EntryBlocks(), _settings.MaxEntryBlocks)]
            : _settings.Types().Select(t => (SearchSpace)new TypeSpace(t)).ToList();
        var foldTypes = new List<FoldTypeSummary>();
        var foldStructures = new List<FoldStructureSummary>();
        var checkedCandidates = new List<SearchCandidate>();
        var trialSharpes = new List<double>();
        var tried = 0;

        foreach (var fold in folds)
        {
            // Everything after the search part is out of reach while searching.
            var searchSource = new DateLimitedMinuteBarSource(_source, fold.SearchTo);
            progress?.Invoke(new SearchEvent(
                SearchEventKind.FoldSearchStarted, fold.Number, null, 0,
                $"접기 {fold.Number}/{folds.Count}: 찾는 기간 {Day(fold.SearchFrom)} ~ {Day(fold.SearchTo)} ({fold.SearchDays}일)"));

            var kept = new List<Scored>();
            for (var t = 0; t < spaces.Count; t++)
            {
                var space = spaces[t];
                var (evaluated, generations, stoppedBy) = await SearchSpaceAsync(fold, folds.Count, t, space, searchSource, progress, cancellationToken).ConfigureAwait(false);
                tried += evaluated.Count;

                // Every trial's Sharpe ratio on its search part: how much they spread is reported, not used for the bar (see Deflate).
                trialSharpes.AddRange(evaluated.Values.OrderBy(s => s.Genome.Key, StringComparer.Ordinal).Select(s => s.Result.Shape.Sharpe));

                // The best of each entry structure go on, so one structure cannot take every place.
                var keptHere = 0;
                foreach (var structure in evaluated.Values.GroupBy(s => s.Genome.Structure, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
                {
                    var best = structure
                        .Where(Qualifies)
                        .OrderByDescending(s => s.Score)
                        .ThenBy(s => s.Genome.Key, StringComparer.Ordinal)
                        .Take(_settings.KeepPerType)
                        .ToList();
                    kept.AddRange(best);
                    keptHere += best.Count;
                    if (_settings.Blocks)
                    {
                        foldStructures.Add(new FoldStructureSummary(
                            fold.Number, structure.Key, structure.Count(), best.Count, structure.Max(s => s.Result.TotalReturnRate)));
                    }
                }

                foldTypes.Add(new FoldTypeSummary(
                    fold.Number, space.Name, evaluated.Count, keptHere,
                    evaluated.Count == 0 ? null : evaluated.Values.Max(s => s.Result.TotalReturnRate),
                    generations)
                {
                    StoppedBy = stoppedBy
                });
            }

            progress?.Invoke(new SearchEvent(
                SearchEventKind.FoldSearchFinished, fold.Number, null, 0,
                $"접기 {fold.Number}/{folds.Count}: 찾기 끝. 거래 {_settings.MinTrades}번 이상으로 돈을 번 후보 {kept.Count}개를 확인합니다"));

            // Only now are the later days used: each kept candidate once on its check part.
            progress?.Invoke(new SearchEvent(
                SearchEventKind.FoldCheckStarted, fold.Number, null, 0,
                $"접기 {fold.Number}/{folds.Count}: 확인 기간 {Day(fold.CheckFrom)} ~ {Day(fold.CheckTo)} ({fold.CheckDays}일)"));
            var checkSource = new DateLimitedMinuteBarSource(_source, rankingEnd);
            var checks = await EvaluateAllAsync(kept.Select(k => k.Genome).ToList(), checkSource, fold.CheckFrom, fold.CheckTo, cancellationToken)
                .ConfigureAwait(false);
            _checkpoint?.Save();
            for (var i = 0; i < kept.Count; i++)
            {
                var check = checks[i];
                var excluded = check.Trades < _settings.MinTrades
                    ? $"{check.Trades} trade(s) on the check part, fewer than {_settings.MinTrades}"
                    : null;
                checkedCandidates.Add(kept[i].Genome.ToCandidate(fold.Number, kept[i].Result, check, excluded));
            }

            progress?.Invoke(new SearchEvent(SearchEventKind.FoldCheckFinished, fold.Number, null, 0, $"접기 {fold.Number}/{folds.Count}: 확인 끝"));
        }

        // The trial ledger (docs/rule-blocks.md 3.1): every candidate tried on these days by any
        // search of the same held-back stretch counts in N, this one's as soon as its search is done.
        var fingerprint = _ledger is null ? null : _checkpoint?.Fingerprint ?? Fingerprint();
        var earlierTrials = 0;
        var earlierSearches = 0;
        if (_ledger is not null)
        {
            earlierTrials = _ledger.EarlierTrials(fingerprint!, plan.HoldoutFrom, plan.HoldoutTo);
            earlierSearches = _ledger.EarlierSearches(fingerprint!, plan.HoldoutFrom, plan.HoldoutTo);
            _ledger.RecordTrials(fingerprint!, dates[0], periodEnd, plan.HoldoutFrom, plan.HoldoutTo, tried);
            _ledger.Save();
        }

        // The same numbers found by several folds count once, with the earliest fold (the longest check).
        var unique = checkedCandidates
            .GroupBy(c => c.Key, StringComparer.Ordinal)
            .Select(g => g.OrderBy(c => c.Fold).First())
            .ToList();
        var ranked = unique
            .Where(c => c.Excluded is null)
            .OrderByDescending(c => c.Check!.AverageDailyReturnRate)
            // The same score: fewer entry blocks first (docs/rule-blocks.md 3.3, item 5). Old rule types are all one.
            .ThenBy(BlockCount)
            .ThenByDescending(c => c.Check!.TotalReturnRate)
            .ThenBy(c => c.Check!.MaxDrawdownRate)
            .ThenBy(c => c.Fold)
            .ThenBy(c => c.Key, StringComparer.Ordinal)
            .ToList();
        var excludedList = unique.Where(c => c.Excluded is not null).OrderBy(c => c.Fold).ThenBy(c => c.Key, StringComparer.Ordinal).ToList();

        // The conditions on the check part (docs/rule-blocks.md 3.3, items 1 and 2). Doing nothing
        // makes exactly zero; the top candidate must do better than that on days it never saw, on
        // enough trades, days and symbols, and better than the best of N candidates without any edge would by luck.
        var top = ranked.FirstOrDefault();
        DeflatedSharpeResult? checkDeflated = top is null ? null : Deflate(top.Check!, (long)tried + earlierTrials);
        var criteria = new List<ExportCriterion>();
        criteria.AddRange(PartCriteria("check", "확인 기간", top?.Check, checkDeflated, "순위에 든 후보가 없습니다"));
        var picked = top is not null && criteria.All(c => c.Met == true) ? top : null;

        // The check part also chose the winner, so its check result flatters it. Only now,
        // with the choice made, is the held-back stretch read: by the picked candidate, once.
        PartResult? holdout = null;
        DeflatedSharpeResult? holdoutDeflated = null;
        if (picked is not null)
        {
            // Counted before it is read, so a search cut off right after still counts the look.
            var reads = 1;
            if (_ledger is not null)
            {
                reads = _ledger.RecordHoldoutRead(fingerprint!, dates[0], periodEnd, plan.HoldoutFrom, plan.HoldoutTo, picked.Key);
                _ledger.Save();
            }

            progress?.Invoke(new SearchEvent(
                SearchEventKind.HoldoutStarted, 0, picked.RuleType, 0,
                $"남겨 둔 기간 {Day(plan.HoldoutFrom)} ~ {Day(plan.HoldoutTo)} ({plan.HoldoutDays}일): 고른 후보 하나만 한 번 돌립니다"));
            var genome = Genome.Of(picked);
            holdout = (await EvaluateAllAsync([genome], new DateLimitedMinuteBarSource(_source, periodEnd), plan.HoldoutFrom, plan.HoldoutTo, cancellationToken)
                .ConfigureAwait(false))[0];
            _checkpoint?.Save();
            holdoutDeflated = Deflate(holdout, reads);
            progress?.Invoke(new SearchEvent(
                SearchEventKind.HoldoutFinished, 0, picked.RuleType, 0,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"남겨 둔 기간: 합계 {holdout.TotalReturnRate:P2}, 거래 {holdout.Trades}번")));
        }

        // Items 3 and 4: the same conditions on the held-back stretch; not looked at when it was not read.
        var holdoutCriteria = PartCriteria(
            "holdout",
            "남겨 둔 기간",
            holdout,
            holdoutDeflated,
            top is null ? "순위에 든 후보가 없습니다" : "1등이 확인 기간의 기준을 못 넘어 남겨 둔 기간을 읽지 않았습니다");
        criteria.AddRange(holdoutCriteria);
        var chosen = picked is not null && holdoutCriteria.All(c => c.Met == true) ? picked : null;

        stopwatch.Stop();
        return new SearchOutcome(
            dates[0],
            periodEnd,
            dates.Count,
            _settings,
            _backtest,
            folds,
            plan.HoldoutFrom,
            plan.HoldoutTo,
            plan.HoldoutDays,
            foldTypes,
            ranked,
            excludedList,
            tried,
            _backtestsRun,
            picked,
            holdout,
            chosen,
            _synthetic,
            _watchlist.Describe(),
            stopwatch.Elapsed)
        {
            WatchlistDays = WatchlistCoverage.Measure(_watchlist, _source, dates),
            FoldStructures = foldStructures,
            SearchTime = SearchTime,
            TimeLimitReached = _limitReached,
            EarlierTrials = earlierTrials,
            EarlierSearches = earlierSearches,
            TrialSharpeVariance = DeflatedSharpe.Variance(trialSharpes),
            CheckDeflatedSharpe = checkDeflated,
            HoldoutDeflatedSharpe = holdoutDeflated,
            Criteria = criteria
        };
    }

    private static int BlockCount(SearchCandidate candidate) => candidate.Blocks?.Entry.Count ?? 1;

    /// <summary>
    /// The deflated Sharpe ratio of <paramref name="part"/> against the expected best of <paramref name="trials"/>
    /// candidates without any edge run on the same days. Their Sharpe ratios would spread by the estimation
    /// noise alone, 1 / (T - 1). The spread of the trials the search actually ran is not used: the genetic
    /// search gathers its trials around whatever works, so that spread measures the edge found, not luck,
    /// and would set the bar above any pattern it finds (docs/rule-blocks.md 3.1).
    /// </summary>
    private static DeflatedSharpeResult Deflate(PartResult part, long trials)
    {
        var variance = DeflatedSharpe.NullVariance(part.Shape.Days);
        var bar = DeflatedSharpe.ExpectedMaxSharpe(trials, variance);
        return new DeflatedSharpeResult(trials, variance, bar, part.Shape.Sharpe, DeflatedSharpe.Probability(part.Shape, bar));
    }

    /// <summary>
    /// The conditions on one stretch (docs/rule-blocks.md 3.3): money made, trades, traded days,
    /// traded symbols, deflated Sharpe ratio. <paramref name="part"/> <c>null</c>: not looked at, for <paramref name="notLookedAt"/>.
    /// </summary>
    private List<ExportCriterion> PartCriteria(string prefix, string korean, PartResult? part, DeflatedSharpeResult? deflated, string notLookedAt)
    {
        string Text(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
        ExportCriterion Of(string name, string what, bool? met, string actual, string required) =>
            new($"{prefix}-{name}", $"{korean}의 {what}", met, actual, required);

        if (part is null)
        {
            return
            [
                Of("return", "세후 수익", null, notLookedAt, "> 0"),
                Of("trades", "거래 수", null, notLookedAt, Text($">= {_settings.MinTrades}")),
                Of("traded-days", "거래한 날", null, notLookedAt, Text($">= {_settings.MinTradedDays}")),
                Of("traded-symbols", "거래한 종목", null, notLookedAt, Text($">= {_settings.MinTradedSymbols}")),
                Of("deflated-sharpe", "deflated Sharpe", null, notLookedAt, Text($">= {DeflatedSharpe.Threshold:0.00}"))
            ];
        }

        return
        [
            Of("return", "세후 수익", part.TotalReturnRate > 0m && part.AverageDailyReturnRate > 0m,
                Text($"total {part.TotalReturnRate:P2}, daily mean {part.AverageDailyReturnRate:P3}"), "> 0"),
            Of("trades", "거래 수", part.Trades >= _settings.MinTrades, Text($"{part.Trades}"), Text($">= {_settings.MinTrades}")),
            Of("traded-days", "거래한 날", part.TradedDays >= _settings.MinTradedDays, Text($"{part.TradedDays}"), Text($">= {_settings.MinTradedDays}")),
            Of("traded-symbols", "거래한 종목", part.TradedSymbols >= _settings.MinTradedSymbols, Text($"{part.TradedSymbols}"), Text($">= {_settings.MinTradedSymbols}")),
            Of("deflated-sharpe", "deflated Sharpe", deflated!.Passes, Text($"{deflated.Probability:0.0000}"), Text($">= {DeflatedSharpe.Threshold:0.00}"))
        ];
    }

    /// <summary>Search time so far, this run and the runs it resumed together (docs/rule-blocks.md 5.4).</summary>
    private TimeSpan SearchTime => _searchTimes.Count == 0 ? TimeSpan.Zero : _searchTimes[^1];

    private async Task<(Dictionary<string, Scored> Evaluated, int Generations, string? StoppedBy)> SearchSpaceAsync(
        SearchFold fold,
        int foldCount,
        int typeIndex,
        SearchSpace space,
        IMinuteBarSource searchSource,
        Action<SearchEvent>? progress,
        CancellationToken cancellationToken)
    {
        // One stream of random numbers per fold and type, so the result does not depend on thread timing.
        var random = new Random(unchecked(_settings.Seed * 486_187_739 + fold.Number * 7_919 + typeIndex * 104_729));
        var evaluated = new Dictionary<string, Scored>(StringComparer.Ordinal);
        var population = new List<Genome>();
        for (var i = 0; i < _settings.Population; i++)
        {
            population.Add(space.Random(random));
        }

        List<Scored> scored = [];
        decimal? bestScore = null;
        var bestByStructure = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var unchanged = 0;
        var done = 0;
        string? stoppedBy = null;
        for (var generation = 1; generation <= _settings.Generations; generation++)
        {
            // The time limit (docs/rule-blocks.md 5.4): no new generation once the search time reached it.
            if (LimitReached())
            {
                stoppedBy = FoldTypeSummary.StoppedByTimeLimit;
                if (!_limitReached)
                {
                    _limitReached = true;
                    progress?.Invoke(new SearchEvent(
                        SearchEventKind.TimeLimitReached, fold.Number, space.Name, generation - 1,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"탐색 시간이 한도 {SearchReportWriter.Duration(_settings.TimeLimit!.Value)}에 닿아 (탐색 시간 {SearchReportWriter.Duration(SearchTime)}) 새 세대를 시작하지 않습니다 " +
                            $"(접기 {fold.Number}/{foldCount} {space.Name}, 세대 {generation - 1}/{_settings.Generations}까지). 그때까지 찾은 것으로 끝냅니다")));
                }

                break;
            }

            var started = _clock.GetTimestamp();
            var fresh = population.Where(g => !evaluated.ContainsKey(g.Key)).DistinctBy(g => g.Key).ToList();
            var results = await EvaluateAllAsync(fresh, searchSource, fold.SearchFrom, fold.SearchTo, cancellationToken).ConfigureAwait(false);
            // A structure's leader among the candidates that could go on to the check rising
            // (or a structure getting its first such candidate) is progress too.
            var structureRose = false;
            for (var i = 0; i < fresh.Count; i++)
            {
                var item = new Scored(fresh[i], results[i], Score(results[i]));
                evaluated[fresh[i].Key] = item;
                if (Qualifies(item) && (!bestByStructure.TryGetValue(item.Genome.Structure, out var was) || item.Score > was))
                {
                    bestByStructure[item.Genome.Structure] = item.Score;
                    structureRose = true;
                }
            }

            scored = population
                .Select(g => evaluated[g.Key])
                .OrderByDescending(s => s.Score)
                .ThenBy(s => s.Genome.Key, StringComparer.Ordinal)
                .ToList();
            CountSearchTime(_clock.GetElapsedTime(started));
            done = generation;
            _checkpoint?.Save();

            var leader = scored[0];
            // The leader's score, not its numbers: other numbers that do exactly as well
            // (an exit that never triggers, say) are not progress.
            // With one structure (an old rule type) this is the leader's score alone: a structure's
            // qualifying leader cannot rise without the leader rising (it scores above every other).
            if (bestScore is { } before && leader.Score <= before && !structureRose)
            {
                unchanged++;
            }
            else
            {
                bestScore = leader.Score;
                unchanged = 0;
            }

            progress?.Invoke(new SearchEvent(
                SearchEventKind.GenerationDone, fold.Number, space.Name, generation,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"접기 {fold.Number}/{foldCount} {space.Name} 세대 {generation}/{_settings.Generations}: " +
                    $"시도 {evaluated.Count}개{StructuresText(evaluated)}, 찾는 기간의 1등 {leader.Result.TotalReturnRate:P2} (거래 {leader.Result.Trades}번){LeaderText(leader)}")));

            if (generation == _settings.Generations)
            {
                break;
            }

            // The elite carries the leader over, so the best score never falls; when it has not risen
            // for so many generations, more of the same is unlikely to find better.
            if (_settings.StallGenerations > 0 && unchanged >= _settings.StallGenerations)
            {
                stoppedBy = FoldTypeSummary.StoppedByStall;
                progress?.Invoke(new SearchEvent(
                    SearchEventKind.StoppedEarly, fold.Number, space.Name, generation,
                    $"접기 {fold.Number}/{foldCount} {space.Name}: 1등의 성적이 {_settings.StallGenerations}세대 동안 나아지지 않아 여기서 멈춥니다 " +
                    $"(세대 {generation}/{_settings.Generations})"));
                break;
            }

            population = Breed(space, scored, random);
        }

        return (evaluated, done, stoppedBy);
    }

    private bool LimitReached() => _settings.TimeLimit is { } limit && SearchTime >= limit;

    /// <summary>
    /// Adds one generation's search time. A generation the checkpoint already holds keeps its saved
    /// time: the resumed run only took its results from the file, and where the first run stopped
    /// for the limit, the resumed one stops too (docs/rule-blocks.md 5.4).
    /// </summary>
    private void CountSearchTime(TimeSpan spent)
    {
        var index = _searchTimes.Count;
        if (_checkpoint is not null && _checkpoint.TryGetSearchTime(index, out var saved))
        {
            _searchTimes.Add(saved);
            return;
        }

        var total = SearchTime + (spent < TimeSpan.Zero ? TimeSpan.Zero : spent);
        _searchTimes.Add(total);
        _checkpoint?.AddSearchTime(index, total);
    }

    private string StructuresText(Dictionary<string, Scored> evaluated) =>
        _settings.Blocks
            ? string.Create(CultureInfo.InvariantCulture, $" (구조 {evaluated.Values.Select(s => s.Genome.Structure).Distinct(StringComparer.Ordinal).Count()}가지)")
            : "";

    private string LeaderText(Scored leader) => _settings.Blocks ? " " + leader.Genome.Structure : "";

    /// <summary>Could go on to the check: enough trades, and money made on the search part.</summary>
    private bool Qualifies(Scored s) => s.Result.Trades >= _settings.MinTrades && s.Result.TotalReturnRate > 0m;

    /// <summary>Higher is better. A candidate with too few trades ranks below every candidate with enough.</summary>
    private decimal Score(PartResult result) =>
        result.Trades >= _settings.MinTrades
            ? result.TotalReturnRate
            : -1m - (decimal)(_settings.MinTrades - result.Trades) / _settings.MinTrades;

    private List<Genome> Breed(SearchSpace space, List<Scored> ranked, Random random)
    {
        var next = new List<Genome>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var elite = Math.Max(1, _settings.Population / 10);
        foreach (var s in ranked.Take(elite))
        {
            if (seen.Add(s.Genome.Key))
            {
                next.Add(s.Genome);
            }
        }

        while (next.Count < _settings.Population)
        {
            Genome? child = null;
            for (var attempt = 0; attempt < 20 && child is null; attempt++)
            {
                var a = Tournament(ranked, random);
                var b = Tournament(ranked, random);
                var candidate = space.Child(a, b, random);
                if (candidate.IsValid && seen.Add(candidate.Key))
                {
                    child = candidate;
                }
            }

            // A small space can run out of new children; a random one keeps the population full.
            next.Add(child ?? space.Random(random));
        }

        return next;
    }

    private static Genome Tournament(List<Scored> ranked, Random random)
    {
        var best = ranked.Count - 1;
        for (var i = 0; i < TournamentSize; i++)
        {
            best = Math.Min(best, random.Next(ranked.Count));
        }

        return ranked[best].Genome;
    }

    private async Task<PartResult[]> EvaluateAllAsync(
        IReadOnlyList<Genome> genomes,
        IMinuteBarSource source,
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken)
    {
        var results = new PartResult[genomes.Count];
        var toRun = new List<int>();
        for (var i = 0; i < genomes.Count; i++)
        {
            // Already run before the search was cut off: the same backtest gives the same result.
            if (_checkpoint is not null && _checkpoint.TryGet(from, to, genomes[i].Key, out var saved, out var synthetic))
            {
                results[i] = saved;
                Interlocked.Increment(ref _backtestsRun);
                Interlocked.Increment(ref _reused);
                if (synthetic)
                {
                    Volatile.Write(ref _synthetic, true);
                }
            }
            else
            {
                toRun.Add(i);
            }
        }

        var options = new ParallelOptions { MaxDegreeOfParallelism = _settings.Threads, CancellationToken = cancellationToken };
        try
        {
            await Parallel.ForEachAsync(toRun, options, async (i, ct) =>
            {
                var (result, synthetic) = await EvaluateAsync(genomes[i], source, from, to, ct).ConfigureAwait(false);
                results[i] = result;
                _checkpoint?.Add(genomes[i].Key, result, synthetic);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopped by hand (Ctrl+C): keep what finished in this batch too.
            _checkpoint?.Save();
            throw;
        }

        return results;
    }

    /// <summary>One candidate on one stretch of days: an ordinary backtest, nothing calculated twice.</summary>
    private async Task<(PartResult Result, bool Synthetic)> EvaluateAsync(
        Genome genome,
        IMinuteBarSource source,
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken)
    {
        var settings = _backtest with { From = from, To = to };
        var engine = new BacktestEngine(source, _watchlist, settings, adjustments: _adjustments);
        var rule = genome.CreateRule(_ruleSettings);
        var strategy = _settings.ScreenEntries ? EntryScreen.Wrap(rule) : rule;
        BacktestResult result;
        if (strategy is IFlatScreen screen && !MaySignal(genome, screen, source, settings))
        {
            // No bar to buy on: the same backtest as a rule that never trades (EntrySignals).
            result = await _noSignalResults.GetOrAdd(
                (source, from, to),
                _ => new Lazy<Task<BacktestResult>>(() => engine.RunAsync(NeverSignal.Instance, CancellationToken.None))).Value.ConfigureAwait(false);
            Interlocked.Increment(ref _skippedWithoutSignal);
        }
        else
        {
            result = await engine.RunAsync(strategy, cancellationToken).ConfigureAwait(false);
        }

        Interlocked.Increment(ref _backtestsRun);
        if (result.UsesSyntheticData)
        {
            Volatile.Write(ref _synthetic, true);
        }

        return (PartResult.Of(result, from, to), result.UsesSyntheticData);
    }

    /// <summary>Whether the candidate's rule may make any signal on the stretch, from its entry bars counted once per entry.</summary>
    private bool MaySignal(Genome genome, IFlatScreen screen, IMinuteBarSource source, BacktestSettings settings)
    {
        var earliest = _entryCloses.GetOrAdd(
            (source, settings.From!.Value, settings.To!.Value, screen.EntryKey),
            _ => new Lazy<TimeOnly?>(() =>
            {
                // A screen of its own: the counting moves its figures over every day.
                var fresh = (IFlatScreen)EntryScreen.Wrap(genome.CreateRule(_ruleSettings));
                return EntrySignals.EarliestEntryClose(fresh, source, _watchlist, settings, CancellationToken.None, _adjustments);
            })).Value;
        return EntrySignals.MaySignal(earliest, screen.LatestEntryClose);
    }

    /// <summary>A rule that never makes a signal, for the backtest of a stretch without one.</summary>
    private sealed class NeverSignal : ITradingStrategy, IFlatScreen
    {
        public static readonly NeverSignal Instance = new();

        public string Name => "no-signal";

        public string EntryKey => Name;

        public TimeOnly? LatestEntryClose => null;

        public bool MayEnter(IReadOnlyList<MinuteBar> bars, decimal? previousClose) => false;

        public Task<TradeSignal?> EvaluateAsync(StrategyContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult<TradeSignal?>(null);
    }

    private static string Day(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private sealed record Scored(Genome Genome, PartResult Result, decimal Score);
}
