using System.Net;
using System.Text;
using System.Text.Json;
using Stonk.Broker.Toss;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Worker.MarketData;

/// <summary>How a long daily history run ended.</summary>
public enum DailyHistoryOutcome
{
    /// <summary>Every symbol of the list has both files, or is known to the broker as not found.</summary>
    Done,

    /// <summary>Stopped before the end (the allowed hours ended, the disk is low, or too many failures): run it again.</summary>
    Stopped
}

/// <summary>What one run did.</summary>
public sealed record DailyHistoryRunResult(
    DailyHistoryOutcome Outcome,
    string? StopReason,
    int Calls,
    int FilesWritten,
    int Remaining,
    IReadOnlyList<string> NotFound,
    IReadOnlyList<string> FailedThisRun);

/// <summary>
/// Fetches the long daily history of a list of symbols (docs/long-history.md L3, docs/market-data.md "긴 일봉"): for
/// each symbol, every Toss daily candle from <see cref="From"/> to <see cref="Through"/>, once in the prices that really
/// traded and once in the broker's adjusted prices, into <c>&lt;folder&gt;/raw/&lt;symbol&gt;.csv</c> and
/// <c>&lt;folder&gt;/adjusted/&lt;symbol&gt;.csv</c> (<see cref="DailyHistoryFile"/>).
///
/// - Only from the one-off command a person runs; no service of the worker builds this.
/// - At most <see cref="PerSecond"/> queries a second of its own (on top of the API client's own spacing), and before
///   every query it asks <c>whyNotNow</c>: when that gives a reason (the market may be open, or the hours kept for the
///   trading loop and the after-close work), it stops at once and says so. Nothing is lost: a symbol's file is written
///   whole when its last page has come, and a run picks up at the first symbol without both files.
/// - A <c>404</c> (delisted or unknown) is written into the state once and never asked again. Any other failure is
///   tried <see cref="AttemptsPerQuery"/> times with a pause, then the symbol is left for the next run.
/// </summary>
public sealed class DailyHistoryFetch
{
    public const string StateFileName = "state.json";
    public const string Source = DailyBarFile.SourceTossDaily;

    /// <summary>The highest pace the command allows: with the worker's own off-hours queries (one at a time, 300 ms apart: about 3 a second) it stays under 10.</summary>
    public const double MaxPerSecond = 6;

    public const double DefaultPerSecond = 5;

    public const int AttemptsPerQuery = 3;

    /// <summary>This many symbols failing one after another stop the run (the broker or the network is not well).</summary>
    public const int FailedSymbolsInARowToStop = 5;

    /// <summary>More pages than any symbol can have since 2000 (about 6,700 trading days, 200 a page).</summary>
    public const int MaxPagesPerSymbol = 60;

    public static readonly TimeSpan PauseAfterFailure = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly IDailyHistoryClient _client;
    private readonly TimeProvider _time;
    private readonly Func<DateTimeOffset, string?> _whyNotNow;
    private readonly Func<string?> _diskProblem;
    private readonly Action<string> _log;
    private readonly TimeSpan _interval;
    private DateTimeOffset _nextCall = DateTimeOffset.MinValue;

    public DailyHistoryFetch(
        string folder,
        DateOnly from,
        DateOnly through,
        double perSecond,
        IDailyHistoryClient client,
        TimeProvider time,
        Func<DateTimeOffset, string?> whyNotNow,
        Func<string?>? diskProblem = null,
        Action<string>? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        if (from > through)
        {
            throw new ArgumentException("The first day is after the last one.");
        }

        if (perSecond is <= 0 or > MaxPerSecond)
        {
            throw new ArgumentOutOfRangeException(nameof(perSecond), $"The pace must be above 0 and at most {MaxPerSecond} queries a second.");
        }

        Folder = folder;
        From = from;
        Through = through;
        PerSecond = perSecond;
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _whyNotNow = whyNotNow ?? throw new ArgumentNullException(nameof(whyNotNow));
        _diskProblem = diskProblem ?? (() => null);
        _log = log ?? (_ => { });
        _interval = TimeSpan.FromSeconds(1.0 / perSecond);
    }

    public string Folder { get; }

    public DateOnly From { get; }

    public DateOnly Through { get; }

    public double PerSecond { get; }

    public string StatePath => Path.Combine(Folder, StateFileName);

    public string PathOf(string symbol, bool adjusted) =>
        Path.Combine(Folder, DailyHistoryFile.FolderOf(adjusted), symbol + DailyHistoryFile.FileExtension);

    /// <summary>
    /// The list and settings of the folder: those of its state when it has one (a list given again must be the same),
    /// otherwise <paramref name="symbols"/>, which is then kept in a new state.
    /// </summary>
    public FetchState Prepare(IReadOnlyList<string>? symbols)
    {
        var existing = LoadState(Folder);
        if (existing is not null)
        {
            if (existing.From != From || existing.Through != Through)
            {
                throw new InvalidOperationException(
                    $"The folder already holds a run from {existing.From:yyyy-MM-dd} to {existing.Through:yyyy-MM-dd}; give the same --from and --through, or another --out.");
            }

            if (symbols is not null && !symbols.SequenceEqual(existing.Symbols, StringComparer.Ordinal))
            {
                throw new InvalidOperationException(
                    "The folder already holds a run with another symbol list; run it again without --symbols-file, or use another --out.");
            }

            return existing;
        }

        if (symbols is null || symbols.Count == 0)
        {
            throw new InvalidOperationException("The folder holds no run yet: a symbol list (--symbols-file) is needed.");
        }

        var state = new FetchState { Version = 1, Source = Source, From = From, Through = Through, Symbols = symbols.ToList(), NotFound = [] };
        SaveState(state);
        return state;
    }

    public async Task<DailyHistoryRunResult> RunAsync(FetchState state, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        var calls = 0;
        var written = 0;
        var failed = new List<string>();
        var failedInARow = 0;
        var notFound = new HashSet<string>(state.NotFound, StringComparer.Ordinal);
        string? stop = null;
        var position = 0;
        foreach (var symbol in state.Symbols)
        {
            position++;
            if (notFound.Contains(symbol) || (File.Exists(PathOf(symbol, false)) && File.Exists(PathOf(symbol, true))))
            {
                continue;
            }

            var symbolFailed = false;
            foreach (var adjusted in new[] { false, true })
            {
                if (File.Exists(PathOf(symbol, adjusted)))
                {
                    continue;
                }

                var (bars, why, outcome, used) = await FetchSymbolAsync(symbol, adjusted, cancellationToken).ConfigureAwait(false);
                calls += used;
                if (outcome == SymbolOutcome.Stopped)
                {
                    stop = why;
                    break;
                }

                if (outcome == SymbolOutcome.NotFound)
                {
                    notFound.Add(symbol);
                    state.NotFound = state.Symbols.Where(notFound.Contains).ToList();
                    SaveState(state);
                    _log($"[{position}/{state.Symbols.Count}] {symbol}: 증권사가 모르는 종목 (404). 건너뜀");
                    break;
                }

                if (outcome == SymbolOutcome.Failed)
                {
                    symbolFailed = true;
                    _log($"[{position}/{state.Symbols.Count}] {symbol}: 받지 못함 ({why}). 다음 실행에서 다시");
                    break;
                }

                DailyHistoryFile.Write(PathOf(symbol, adjusted), symbol, adjusted, Source, bars!);
                written++;
                _log($"[{position}/{state.Symbols.Count}] {symbol} {(adjusted ? "adjusted" : "raw")}: {bars!.Count}일" +
                     (bars.Count == 0 ? string.Empty : $" ({bars[0].Date:yyyy-MM-dd} ~ {bars[^1].Date:yyyy-MM-dd})"));
            }

            if (stop is not null)
            {
                break;
            }

            if (symbolFailed)
            {
                failed.Add(symbol);
                if (++failedInARow >= FailedSymbolsInARowToStop)
                {
                    stop = $"{FailedSymbolsInARowToStop}종목이 잇달아 실패함";
                    break;
                }
            }
            else
            {
                failedInARow = 0;
            }
        }

        var remaining = state.Symbols.Count(s => !notFound.Contains(s) && !(File.Exists(PathOf(s, false)) && File.Exists(PathOf(s, true))));
        var outcomeAll = stop is null && remaining == 0 ? DailyHistoryOutcome.Done : DailyHistoryOutcome.Stopped;
        return new DailyHistoryRunResult(
            outcomeAll,
            stop ?? (remaining > 0 ? "실패한 종목이 남음" : null),
            calls,
            written,
            remaining,
            state.Symbols.Where(notFound.Contains).ToList(),
            failed);
    }

    private enum SymbolOutcome
    {
        Done,
        NotFound,
        Failed,
        Stopped
    }

    private async Task<(List<DailyBar>? Bars, string? Why, SymbolOutcome Outcome, int Calls)> FetchSymbolAsync(
        string symbol, bool adjusted, CancellationToken cancellationToken)
    {
        var bars = new SortedDictionary<DateOnly, DailyBar>();
        DateOnly? through = Through;
        var calls = 0;
        for (var page = 0; through is { } day && day >= From; page++)
        {
            if (page >= MaxPagesPerSymbol)
            {
                return (null, $"쪽이 {MaxPagesPerSymbol}개를 넘음", SymbolOutcome.Failed, calls);
            }

            DailyHistoryPage? answer = null;
            for (var attempt = 1; answer is null; attempt++)
            {
                if (WhyStop() is { } why)
                {
                    return (null, why, SymbolOutcome.Stopped, calls);
                }

                await PaceAsync(cancellationToken).ConfigureAwait(false);
                calls++;
                try
                {
                    answer = await _client.GetDailyHistoryPageAsync(symbol, day, adjusted, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (TossApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    return (null, null, SymbolOutcome.NotFound, calls);
                }
                catch (Exception ex) when (ex is TossApiException or HttpRequestException or TimeoutException or IOException or InvalidOperationException or OperationCanceledException)
                {
                    if (attempt >= AttemptsPerQuery)
                    {
                        return (null, ex.Message, SymbolOutcome.Failed, calls);
                    }

                    await Task.Delay(PauseAfterFailure, _time, cancellationToken).ConfigureAwait(false);
                }
            }

            foreach (var bar in answer.Bars)
            {
                if (bar.Date >= From && bar.Date <= Through)
                {
                    bars[bar.Date] = bar;
                }
            }

            if (answer.Bars.Count == 0 || answer.NextThrough is not { } next || next >= day || answer.Bars[0].Date < From)
            {
                break;
            }

            through = next;
        }

        return (bars.Values.ToList(), null, SymbolOutcome.Done, calls);
    }

    private string? WhyStop() => _whyNotNow(_time.GetUtcNow()) ?? _diskProblem();

    private async Task PaceAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var start = _nextCall > now ? _nextCall : now;
        _nextCall = start + _interval;
        if (start > now)
        {
            await Task.Delay(start - now, _time, cancellationToken).ConfigureAwait(false);
        }
    }

    public static FetchState? LoadState(string folder)
    {
        var path = Path.Combine(folder, StateFileName);
        if (!File.Exists(path))
        {
            return null;
        }

        var state = JsonSerializer.Deserialize<FetchState>(File.ReadAllText(path), JsonOptions);
        if (state is not { Version: 1, Symbols: not null, NotFound: not null })
        {
            throw new InvalidOperationException($"{path} is not a state this command wrote.");
        }

        return state;
    }

    private void SaveState(FetchState state)
    {
        Directory.CreateDirectory(Folder);
        var temporary = Path.Combine(Folder, $".{StateFileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temporary, Utf8NoBom.GetBytes(JsonSerializer.Serialize(state, JsonOptions) + "\n"));
            File.Move(temporary, StatePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    /// <summary>The run's settings and list, kept in <c>state.json</c> of its folder.</summary>
    public sealed class FetchState
    {
        public int Version { get; set; } = 1;

        public string Source { get; set; } = DailyHistoryFetch.Source;

        public DateOnly From { get; set; }

        public DateOnly Through { get; set; }

        public List<string> Symbols { get; set; } = [];

        /// <summary>Symbols the broker answered <c>404</c> for.</summary>
        public List<string> NotFound { get; set; } = [];
    }
}
