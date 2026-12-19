using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Stonk.Backtest.Data;
using Stonk.Core.Rules;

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
    /// Fewest closed trades a candidate needs, on its search part to be kept and on
    /// its check part to be ranked. A result from a handful of trades is mostly luck.
    /// </summary>
    public int MinTrades { get; init; } = 20;

    /// <summary>Best candidates of each rule type, per fold, that go on to be checked.</summary>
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
    /// (<see cref="EntryScreen"/>). It changes no result, only the time; off is for checking that.
    /// </summary>
    public bool ScreenEntries { get; init; } = true;

    /// <summary>Rule types to search; <c>null</c> for every type in <see cref="RuleCatalog"/> that has numbers.</summary>
    public IReadOnlyList<string>? RuleTypes { get; init; }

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
    public string Key => RuleSearch.KeyOf(RuleType, Numbers);
}

/// <summary>What one rule type's search in one fold did.</summary>
/// <param name="Generations">Generations run: fewer than the setting when the leader stalled (<see cref="SearchSettings.StallGenerations"/>).</param>
public sealed record FoldTypeSummary(int Fold, string RuleType, int Evaluated, int KeptForCheck, decimal? BestSearchReturnRate, int Generations);

/// <summary>The whole outcome of a search.</summary>
/// <param name="Ranked">Candidates with enough trades on their check part, best first by the check part.</param>
/// <param name="Excluded">Candidates that were checked but left out, with the reason.</param>
/// <param name="CandidatesTried">Distinct rule-and-numbers settings backtested on a search part, over all folds.</param>
/// <param name="Picked">The top ranked candidate when it beat doing nothing on its check part: the choice, made before the held-back stretch is read.</param>
/// <param name="Holdout">The picked candidate's one run on the held-back stretch, or <c>null</c> when nothing was picked.</param>
/// <param name="Chosen">The picked candidate when it also made money on the held-back stretch; <c>null</c> means no-trade.</param>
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
    /// <summary>
    /// Each day of the period (holdout included): the watched symbols and how many had bars.
    /// Counted after the holdout run, for the report and <c>daily.csv</c> only.
    /// </summary>
    public IReadOnlyList<WatchlistDay> WatchlistDays { get; init; } = [];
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
    StoppedEarly = 7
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
    private const double MutationChance = 0.3;
    private const double MutationScale = 0.15;
    private const decimal DecimalStep = 0.1m;

    private readonly IMinuteBarSource _source;
    private readonly IWatchlistSource _watchlist;
    private readonly BacktestSettings _backtest;
    private readonly SearchSettings _settings;
    private readonly RuleSettings _ruleSettings;
    private readonly SearchCheckpoint? _checkpoint;
    private int _backtestsRun;
    private int _reused;
    private bool _synthetic;

    /// <param name="source">The bars, best loaded once (<see cref="PreloadedMinuteBarSource"/>).</param>
    /// <param name="backtest">Cash, costs, fills, flatten and risk limits, as for any backtest. Its period is the search period.</param>
    /// <param name="checkpoint">
    /// Where finished backtests are saved after every generation and taken from instead of
    /// running them again; opened with this search's <see cref="Fingerprint"/>. <c>null</c> saves nothing.
    /// </param>
    public RuleSearch(
        IMinuteBarSource source,
        IWatchlistSource watchlist,
        BacktestSettings backtest,
        SearchSettings settings,
        SearchCheckpoint? checkpoint = null)
    {
        _checkpoint = checkpoint;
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
    /// What a saved state must match to be used (<see cref="SearchCheckpoint"/>): every
    /// setting that can change a result (all but the number of threads and the entry
    /// screen), every bar and watchlist the search can read, and the build of the tool.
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
            $"stall={_settings.StallGenerations} types={string.Join(",", _settings.Types().Select(t => t.Name))}"));
        Text(JsonSerializer.Serialize(_backtest));
        Text(_watchlist.Describe());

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

    public static string KeyOf(string ruleType, IReadOnlyDictionary<string, decimal> numbers) =>
        ruleType + "|" + string.Join(
            ",",
            numbers.OrderBy(n => n.Key, StringComparer.Ordinal).Select(n => n.Key + "=" + n.Value.ToString("0.###", CultureInfo.InvariantCulture)));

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
        var types = _settings.Types();
        var foldTypes = new List<FoldTypeSummary>();
        var checkedCandidates = new List<SearchCandidate>();
        var tried = 0;

        foreach (var fold in folds)
        {
            // Everything after the search part is out of reach while searching.
            var searchSource = new DateLimitedMinuteBarSource(_source, fold.SearchTo);
            progress?.Invoke(new SearchEvent(
                SearchEventKind.FoldSearchStarted, fold.Number, null, 0,
                $"접기 {fold.Number}/{folds.Count}: 찾는 기간 {Day(fold.SearchFrom)} ~ {Day(fold.SearchTo)} ({fold.SearchDays}일)"));

            var kept = new List<Scored>();
            for (var t = 0; t < types.Count; t++)
            {
                var type = types[t];
                var (evaluated, generations) = await SearchTypeAsync(fold, folds.Count, t, type, searchSource, progress, cancellationToken).ConfigureAwait(false);
                tried += evaluated.Count;
                var best = evaluated.Values
                    .Where(s => s.Result.Trades >= _settings.MinTrades && s.Result.TotalReturnRate > 0m)
                    .OrderByDescending(s => s.Score)
                    .ThenBy(s => s.Genome.Key, StringComparer.Ordinal)
                    .Take(_settings.KeepPerType)
                    .ToList();
                kept.AddRange(best);
                foldTypes.Add(new FoldTypeSummary(
                    fold.Number, type.Name, evaluated.Count, best.Count,
                    evaluated.Count == 0 ? null : evaluated.Values.Max(s => s.Result.TotalReturnRate),
                    generations));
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
                checkedCandidates.Add(new SearchCandidate(kept[i].Genome.Type.Name, kept[i].Genome.Numbers(), fold.Number, kept[i].Result, check, excluded));
            }

            progress?.Invoke(new SearchEvent(SearchEventKind.FoldCheckFinished, fold.Number, null, 0, $"접기 {fold.Number}/{folds.Count}: 확인 끝"));
        }

        // The same numbers found by several folds count once, with the earliest fold (the longest check).
        var unique = checkedCandidates
            .GroupBy(c => c.Key, StringComparer.Ordinal)
            .Select(g => g.OrderBy(c => c.Fold).First())
            .ToList();
        var ranked = unique
            .Where(c => c.Excluded is null)
            .OrderByDescending(c => c.Check!.AverageDailyReturnRate)
            .ThenByDescending(c => c.Check!.TotalReturnRate)
            .ThenBy(c => c.Check!.MaxDrawdownRate)
            .ThenBy(c => c.Fold)
            .ThenBy(c => c.Key, StringComparer.Ordinal)
            .ToList();
        var excludedList = unique.Where(c => c.Excluded is not null).OrderBy(c => c.Fold).ThenBy(c => c.Key, StringComparer.Ordinal).ToList();

        // Doing nothing makes exactly zero; a candidate must do better than that on days it never saw.
        var picked = ranked.FirstOrDefault() is { Check: { } top } first && top.TotalReturnRate > 0m && top.AverageDailyReturnRate > 0m
            ? first
            : null;

        // The check part also chose the winner, so its check result flatters it. Only now,
        // with the choice made, is the held-back stretch read: by the picked candidate, once.
        PartResult? holdout = null;
        if (picked is not null)
        {
            progress?.Invoke(new SearchEvent(
                SearchEventKind.HoldoutStarted, 0, picked.RuleType, 0,
                $"남겨 둔 기간 {Day(plan.HoldoutFrom)} ~ {Day(plan.HoldoutTo)} ({plan.HoldoutDays}일): 고른 후보 하나만 한 번 돌립니다"));
            var genome = Genome.Of(picked.RuleType, picked.Numbers);
            holdout = (await EvaluateAllAsync([genome], new DateLimitedMinuteBarSource(_source, periodEnd), plan.HoldoutFrom, plan.HoldoutTo, cancellationToken)
                .ConfigureAwait(false))[0];
            _checkpoint?.Save();
            progress?.Invoke(new SearchEvent(
                SearchEventKind.HoldoutFinished, 0, picked.RuleType, 0,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"남겨 둔 기간: 합계 {holdout.TotalReturnRate:P2}, 거래 {holdout.Trades}번")));
        }

        var chosen = picked is not null && holdout is { TotalReturnRate: > 0m } ? picked : null;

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
            WatchlistDays = WatchlistCoverage.Measure(_watchlist, _source, dates)
        };
    }

    private async Task<(Dictionary<string, Scored> Evaluated, int Generations)> SearchTypeAsync(
        SearchFold fold,
        int foldCount,
        int typeIndex,
        RuleType type,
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
            population.Add(RandomGenome(type, random));
        }

        List<Scored> scored = [];
        decimal? bestScore = null;
        var unchanged = 0;
        var generation = 1;
        for (; generation <= _settings.Generations; generation++)
        {
            var fresh = population.Where(g => !evaluated.ContainsKey(g.Key)).DistinctBy(g => g.Key).ToList();
            var results = await EvaluateAllAsync(fresh, searchSource, fold.SearchFrom, fold.SearchTo, cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < fresh.Count; i++)
            {
                evaluated[fresh[i].Key] = new Scored(fresh[i], results[i], Score(results[i]));
            }

            _checkpoint?.Save();

            scored = population
                .Select(g => evaluated[g.Key])
                .OrderByDescending(s => s.Score)
                .ThenBy(s => s.Genome.Key, StringComparer.Ordinal)
                .ToList();
            var leader = scored[0];
            // The leader's score, not its numbers: other numbers that do exactly as well
            // (an exit that never triggers, say) are not progress.
            if (bestScore is { } before && leader.Score <= before)
            {
                unchanged++;
            }
            else
            {
                bestScore = leader.Score;
                unchanged = 0;
            }

            progress?.Invoke(new SearchEvent(
                SearchEventKind.GenerationDone, fold.Number, type.Name, generation,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"접기 {fold.Number}/{foldCount} {type.Name} 세대 {generation}/{_settings.Generations}: " +
                    $"시도 {evaluated.Count}개, 찾는 기간의 1등 {leader.Result.TotalReturnRate:P2} (거래 {leader.Result.Trades}번)")));

            if (generation == _settings.Generations)
            {
                break;
            }

            // The elite carries the leader over, so the best score never falls; when it has not risen
            // for so many generations, more of the same is unlikely to find better.
            if (_settings.StallGenerations > 0 && unchanged >= _settings.StallGenerations)
            {
                progress?.Invoke(new SearchEvent(
                    SearchEventKind.StoppedEarly, fold.Number, type.Name, generation,
                    $"접기 {fold.Number}/{foldCount} {type.Name}: 1등의 성적이 {_settings.StallGenerations}세대 동안 나아지지 않아 여기서 멈춥니다 " +
                    $"(세대 {generation}/{_settings.Generations})"));
                break;
            }

            population = Breed(type, scored, random);
        }

        return (evaluated, Math.Min(generation, _settings.Generations));
    }

    /// <summary>Higher is better. A candidate with too few trades ranks below every candidate with enough.</summary>
    private decimal Score(PartResult result) =>
        result.Trades >= _settings.MinTrades
            ? result.TotalReturnRate
            : -1m - (decimal)(_settings.MinTrades - result.Trades) / _settings.MinTrades;

    private List<Genome> Breed(RuleType type, List<Scored> ranked, Random random)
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
                var values = new decimal[type.Numbers.Count];
                for (var i = 0; i < values.Length; i++)
                {
                    values[i] = random.Next(2) == 0 ? a.Values[i] : b.Values[i];
                    if (random.NextDouble() < MutationChance)
                    {
                        values[i] = Mutate(type.Numbers[i], values[i], random);
                    }
                }

                var candidate = new Genome(type, values);
                if (candidate.IsValid && seen.Add(candidate.Key))
                {
                    child = candidate;
                }
            }

            // A small space can run out of new children; a random one keeps the population full.
            next.Add(child ?? RandomGenome(type, random));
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

    private static Genome RandomGenome(RuleType type, Random random)
    {
        for (var attempt = 0; ; attempt++)
        {
            var values = type.Numbers.Select(n => Draw(n, random)).ToArray();
            var genome = new Genome(type, values);
            if (genome.IsValid || attempt >= 1_000)
            {
                return genome.IsValid
                    ? genome
                    : throw new InvalidOperationException($"No valid numbers found for {type.Name}.");
            }
        }
    }

    /// <summary>
    /// A random value in the number's range. Whole numbers are drawn evenly; percentages
    /// evenly on a log scale, so 0.5% and 1% are as likely as 10% and 20%.
    /// </summary>
    private static decimal Draw(RuleNumber number, Random random)
    {
        if (number.IsInteger)
        {
            return random.Next((int)number.Min, (int)number.Max + 1);
        }

        var low = Math.Log((double)number.Min);
        var high = Math.Log((double)number.Max);
        return Snap(number, Math.Exp(low + random.NextDouble() * (high - low)));
    }

    private static decimal Mutate(RuleNumber number, decimal value, Random random)
    {
        // A normal step (Box-Muller) of MutationScale of the range, on the same scale Draw uses.
        var gaussian = Math.Sqrt(-2.0 * Math.Log(1.0 - random.NextDouble())) * Math.Cos(2.0 * Math.PI * random.NextDouble());
        if (number.IsInteger)
        {
            var step = gaussian * MutationScale * (double)(number.Max - number.Min);
            return Snap(number, (double)value + step);
        }

        var low = Math.Log((double)number.Min);
        var high = Math.Log((double)number.Max);
        return Snap(number, Math.Exp(Math.Log((double)value) + gaussian * MutationScale * (high - low)));
    }

    /// <summary>Onto the number's grid (whole numbers, or steps of 0.1) and inside its range.</summary>
    private static decimal Snap(RuleNumber number, double value)
    {
        var step = number.IsInteger ? 1m : DecimalStep;
        var snapped = Math.Round((decimal)value / step, MidpointRounding.AwayFromZero) * step;
        return Math.Clamp(snapped, number.Min, number.Max);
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
        var engine = new BacktestEngine(source, _watchlist, settings);
        var rule = genome.Type.Create(genome.Numbers(), _ruleSettings);
        var strategy = _settings.ScreenEntries ? EntryScreen.Wrap(rule) : rule;
        var result = await engine.RunAsync(strategy, cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _backtestsRun);
        if (result.UsesSyntheticData)
        {
            Volatile.Write(ref _synthetic, true);
        }

        return (PartResult.Of(BacktestSummary.From(result), from, to), result.UsesSyntheticData);
    }

    private static string Day(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private sealed record Scored(Genome Genome, PartResult Result, decimal Score);

    private sealed class Genome
    {
        public Genome(RuleType type, decimal[] values)
        {
            Type = type;
            Values = values;
            Key = KeyOf(type.Name, Numbers());
            IsValid = type.Check(Numbers()) is null;
        }

        public RuleType Type { get; }

        public static Genome Of(string ruleType, IReadOnlyDictionary<string, decimal> numbers)
        {
            var type = RuleCatalog.TryGet(ruleType, out var found) ? found : throw new InvalidOperationException($"Unknown rule type {ruleType}.");
            return new Genome(type, type.Numbers.Select(n => numbers[n.Name]).ToArray());
        }

        public decimal[] Values { get; }

        public string Key { get; }

        public bool IsValid { get; }

        public IReadOnlyDictionary<string, decimal> Numbers()
        {
            var numbers = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
            for (var i = 0; i < Values.Length; i++)
            {
                numbers[Type.Numbers[i].Name] = Values[i];
            }

            return numbers;
        }
    }
}
