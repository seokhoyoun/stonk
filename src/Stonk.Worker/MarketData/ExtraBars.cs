using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Broker.Toss;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Worker.MarketData;

/// <summary>
/// Fetches the minute bars of the research PC's list of missing bars (docs/bar-request-format.md,
/// docs/magic-formula-history.md section 7) and leaves them for upload as archives of their own. Off unless
/// <see cref="MarketDataOptions.ExtraBarsEnabled"/>; when off, nothing here reads, writes or asks anything.
///
/// - <see cref="MarketDataService"/> calls <see cref="StepAsync"/> only while the market is closed, and only
///   after the after-close fetch, the daily archive and the backfill all had nothing to do. So the trading
///   loop and the server's own recording always go first, and this uses the same candle client (one access
///   token, one rate limit) one call at a time with the same pause between symbol-days.
/// - Bars go into <c>extra/YYYY-MM-DD/&lt;symbol&gt;.csv</c>, never into <c>minute/</c>: the server's window,
///   its released days and its daily archives do not change. A pair the server's own <c>minute/</c> has is
///   not fetched.
/// - What each pair got is kept in <c>state/extra.json</c> (<see cref="ExtraBarsState"/>).
/// - A day's new files go out as <c>stonk-extra-YYYY-MM-DD-NN.tar.gz</c> (<see cref="ExtraArchive"/>) into
///   the outbox once no pair of that day is left to fetch, with <c>stonk-extra-status.json</c> next to them.
/// - Only when the upload receipts confirm an archive by name, size and SHA-256 are it and its files in
///   <c>extra/</c> deleted. Above <see cref="MarketDataOptions.ExtraMaxMegabytes"/> fetching waits for that.
/// - A day that closes after 15:30 (<see cref="KrxSessionDays"/>, a CSAT day) is fetched to its own close. A pair of
///   such a day answered before with the old 15:30 cut (<c>fetched</c> or <c>on-server</c> without
///   <see cref="ExtraBarsState.PairEntry.Through"/>) is fetched again when a new list names it, and a file of
///   <c>minute/</c> or <c>extra/</c> that stops before the close does not count as an answer (docs/market-data.md,
///   "장 시간이 다른 날").
/// </summary>
public sealed class ExtraBars
{
    /// <summary>A pair that failed this many times is given up as <c>failed</c>.</summary>
    public const int AttemptsBeforeGivingUp = 5;

    private const int SaveEveryChanges = 100;
    private static readonly TimeSpan SaveAtLeastEvery = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan StatusAtLeastEvery = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan RetryAfterDiskFailure = TimeSpan.FromMinutes(30);

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions StatusJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault
    };

    private readonly MarketDataOptions _options;
    private readonly DataOutboxOptions _outbox;
    private readonly MarketDataStorage _storage;
    private readonly IMinuteBarClient _client;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ExtraBars> _logger;

    private ExtraBarsState? _state;
    private string? _requestKey;
    private string? _requestId;
    private readonly LinkedList<(DateOnly Date, string Symbol)> _queue = new();
    private readonly Dictionary<DateOnly, int> _pendingPerDate = [];
    private readonly Dictionary<string, List<DateOnly>> _requestDates = new(StringComparer.Ordinal);
    private readonly HashSet<DateOnly> _readyDates = [];
    private DateTime? _receiptsReadAt;
    private long? _pendingBytes;
    private int _unsaved;
    private DateTimeOffset _savedAt;
    private bool _statusDirty;
    private DateTimeOffset _statusAt;
    private int _fetchedInPlan;
    private bool _loggedStart;
    private bool _loggedNoOutbox;
    private bool _loggedWaiting;
    private string? _loggedProblem;
    private DateTimeOffset _retryAfter = DateTimeOffset.MinValue;

    public ExtraBars(
        IOptions<MarketDataOptions> options,
        IOptions<DataOutboxOptions> outbox,
        MarketDataStorage storage,
        IMinuteBarClient client,
        TimeProvider timeProvider,
        ILogger<ExtraBars> logger)
    {
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _outbox = (outbox ?? throw new ArgumentNullException(nameof(outbox))).Value;
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public bool Enabled => _options.ExtraBarsEnabled;

    /// <summary>The pairs still to fetch from the list in use.</summary>
    public int Remaining => _queue.Count;

    private string StatusPath => Path.Combine(_outbox.Directory, ExtraArchive.StatusFileName);

    private MinuteBarStore ExtraStore => new(_storage.ExtraDirectory);

    /// <summary>
    /// One step, while the market is closed and the server's own work is idle: frees what the receipts
    /// confirm, writes one archive that is due, or fetches one pair. Returns true when it did something and
    /// more may follow. A broker error other than "unknown symbol" is thrown to the caller's back-off.
    /// </summary>
    /// <param name="server">The server's own recording (<c>minute/</c>), read only here.</param>
    /// <param name="lowDisk">Below the free-disk floor: nothing is fetched.</param>
    public async Task<bool> StepAsync(MinuteBarStore server, DateOnly today, bool lowDisk, CancellationToken cancellationToken)
    {
        if (!_options.ExtraBarsEnabled)
        {
            return false;
        }

        if (!_outbox.Enabled)
        {
            if (!_loggedNoOutbox)
            {
                _logger.LogInformation(
                    "Extra minute bars (MarketData:ExtraBarsEnabled) are on, but the daily archives (DataOutbox:Enabled) are off: " +
                    "the bars would have no way to the research PC, so none is fetched.");
                _loggedNoOutbox = true;
            }

            return false;
        }

        var now = _timeProvider.GetUtcNow();
        if (now < _retryAfter)
        {
            return false;
        }

        try
        {
            if (!Prepare())
            {
                return false;
            }

            ReleaseUploaded();
            LoadRequest(today);
            if (WriteArchiveStep())
            {
                return true;
            }

            WriteStatusIfDue(now);
            SaveIfDue(now, force: _queue.Count == 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException)
        {
            _retryAfter = now + RetryAfterDiskFailure;
            if (ex.Message != _loggedProblem)
            {
                _logger.LogWarning(
                    "Extra minute bars: {Error} Trying again in {Minutes} minutes. The trading loop is not affected.",
                    ex.Message, (int)RetryAfterDiskFailure.TotalMinutes);
                _loggedProblem = ex.Message;
            }

            return false;
        }

        if (lowDisk || _queue.Count == 0 || MustWaitForRoom())
        {
            return false;
        }

        return await FetchStepAsync(server, cancellationToken).ConfigureAwait(false);
    }

    private bool Prepare()
    {
        if (!Directory.Exists(_outbox.Directory))
        {
            // The daily archives make the outbox (group-readable for the upload unit); until then, wait.
            return false;
        }

        Directory.CreateDirectory(_storage.ExtraDirectory);
        if (_state is null)
        {
            _state = ExtraBarsState.Load(_storage.StateDirectory);
            _savedAt = _timeProvider.GetUtcNow();
            MarkLostArchives();
        }

        if (!_loggedStart)
        {
            _logger.LogInformation(
                "Extra minute bars are on: the research PC's list {File} is fetched into {Directory} while the market is closed and the backfill is idle, " +
                "and leaves as stonk-extra-*.tar.gz through {Outbox} (cap {Cap} MB until uploads are confirmed).",
                _options.ExtraRequestFile, _storage.ExtraDirectory, _outbox.Directory, _options.ExtraMaxMegabytes);
            _loggedStart = true;
        }

        return true;
    }

    /// <summary>Reads the list when the file changed, and plans the pairs that have no answer yet.</summary>
    private void LoadRequest(DateOnly today)
    {
        var info = new FileInfo(_options.ExtraRequestFile);
        var key = info.Exists ? $"{info.Length}|{info.LastWriteTimeUtc.Ticks}" : "missing";
        if (key == _requestKey)
        {
            return;
        }

        _requestKey = key;
        _queue.Clear();
        _pendingPerDate.Clear();
        _requestDates.Clear();
        _requestId = null;
        _fetchedInPlan = 0;

        if (!info.Exists)
        {
            _logger.LogInformation(
                "Extra minute bars: there is no list at {File} (stonk-bar-request-fetch puts it there); nothing to fetch.", _options.ExtraRequestFile);
            MarkAllDatesReady();
            return;
        }

        var read = BarRequestFile.Read(_options.ExtraRequestFile, today);
        if (read.Request is not { } request)
        {
            _logger.LogWarning("Extra minute bars: the list is not used: {Problem} Nothing is fetched until it changes.", read.Problem);
            MarkAllDatesReady();
            return;
        }

        var state = _state!;
        var newList = state.RequestId != request.RequestId;
        state.RequestId = request.RequestId;
        _requestId = request.RequestId;
        var extra = ExtraStore;
        int done = 0, unknown = 0, refetch = 0;
        var pairs = new List<(DateOnly Date, string Symbol)>();
        foreach (var item in request.Items)
        {
            _requestDates[item.Symbol] = item.Dates.OrderDescending().ToList();
            var symbolUnknown = state.IsUnknownSymbol(item.Symbol);
            foreach (var date in item.Dates)
            {
                var entry = state.Get(item.Symbol, date);
                if (symbolUnknown && entry is null or { Status: ExtraBarsState.Pending or ExtraBarsState.Failed })
                {
                    state.Set(item.Symbol, date, ExtraBarsState.UnknownSymbol);
                    unknown++;
                    continue;
                }

                // Answered with the old 15:30 cut on a day that closes later: asked again, to the day's close.
                if (AnsweredBeforeLateClose(entry, date))
                {
                    state.Set(item.Symbol, date, ExtraBarsState.Pending);
                    state.MarkRefetch(item.Symbol, date);
                    refetch++;
                    pairs.Add((date, item.Symbol));
                    continue;
                }

                // A failed pair is tried again when a new list names it; anything else answered stays answered.
                if (entry is { Status: not ExtraBarsState.Pending } && !(newList && entry.Status == ExtraBarsState.Failed))
                {
                    done++;
                    continue;
                }

                // The file is the record of a fetch (the state may not have been saved before a restart).
                if (extra.Exists(date, item.Symbol) && entry?.Status != ExtraBarsState.Fetched
                    && !state.RefetchSymbols(date).Contains(item.Symbol) && !CutShort(extra, date, item.Symbol))
                {
                    state.Set(item.Symbol, date, ExtraBarsState.Fetched, through: Through(date));
                    done++;
                    continue;
                }

                if (newList && entry is { Status: ExtraBarsState.Failed })
                {
                    state.Set(item.Symbol, date, ExtraBarsState.Pending);
                }

                pairs.Add((date, item.Symbol));
            }
        }

        // Newest day first, a day's symbols together: whole days are done, and archived, one after another.
        foreach (var pair in pairs.OrderByDescending(p => p.Date).ThenBy(p => p.Symbol, StringComparer.Ordinal))
        {
            _queue.AddLast(pair);
            _pendingPerDate[pair.Date] = _pendingPerDate.GetValueOrDefault(pair.Date) + 1;
        }

        MarkAllDatesReady();
        _statusDirty = true;
        _unsaved++;
        _logger.LogInformation(
            "Extra minute bars: list {RequestId} has {Pairs} symbol-day(s) for {Symbols} symbol(s); {ToFetch} to fetch, {Done} already answered, {Unknown} of symbols the broker does not know. " +
            "Fetched only while the market is closed and the backfill is idle; continues after a restart.",
            request.RequestId, request.PairCount, request.Items.Count, _queue.Count, done, unknown);
        if (refetch > 0)
        {
            _logger.LogInformation(
                "Extra minute bars: {Count} of them are fetched again: days that close after 15:30 (CSAT days), answered before with the old 15:30 cut.",
                refetch);
        }
    }

    /// <summary>
    /// A pair of a day that closes after 15:30 (<see cref="KrxSessionDays"/>) answered with bars before the server kept
    /// that day's own close: no <see cref="ExtraBarsState.PairEntry.Through"/>, or an earlier one.
    /// </summary>
    private static bool AnsweredBeforeLateClose(ExtraBarsState.PairEntry? entry, DateOnly date)
    {
        if (entry is not { Status: ExtraBarsState.Fetched or ExtraBarsState.OnServer })
        {
            return false;
        }

        var hours = KrxSessionDays.For(date);
        return hours.ClosesLate
               && !(TimeOnly.TryParseExact(entry.Through, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var through)
                    && through >= hours.Close);
    }

    /// <summary>The close an answer of <paramref name="date"/> covers, written only for a day that closes after 15:30.</summary>
    private static string? Through(DateOnly date)
    {
        var hours = KrxSessionDays.For(date);
        return hours.ClosesLate ? hours.Close.ToString("HH:mm", CultureInfo.InvariantCulture) : null;
    }

    /// <summary>
    /// Whether the file of the pair stops before the close of a day that closes after 15:30 (cut at 15:30 by the old
    /// fixed hours). Read only on such a day; any other day is never cut short.
    /// </summary>
    private static bool CutShort(MinuteBarStore store, DateOnly date, string symbol)
    {
        var hours = KrxSessionDays.For(date);
        if (!hours.ClosesLate)
        {
            return false;
        }

        try
        {
            return store.TryRead(date, symbol) is not { } content || hours.LacksLateClose(content.Bars);
        }
        catch (MinuteBarFormatException)
        {
            return true;
        }
    }

    /// <summary>
    /// Every day in <c>extra/</c> with nothing left to fetch may be archived. Called when the plan changes;
    /// afterwards a day becomes ready when its last pair is answered.
    /// </summary>
    private void MarkAllDatesReady()
    {
        foreach (var date in ExtraStore.ListDates())
        {
            if (_pendingPerDate.GetValueOrDefault(date) == 0)
            {
                _readyDates.Add(date);
            }
        }
    }

    private async Task<bool> FetchStepAsync(MinuteBarStore server, CancellationToken cancellationToken)
    {
        var state = _state!;
        var progressed = false;
        while (_queue.First is { } node)
        {
            var (date, symbol) = node.Value;
            _queue.RemoveFirst();

            if (state.IsSettled(symbol, date))
            {
                Settle(date); // answered meanwhile (an unknown symbol found on another day)
                progressed = true;
                continue;
            }

            // The server's own recording has it: the daily archive carries it, nothing to ask. Not a file of a CSAT
            // day that stops at 15:30: that day is fetched again, to its close.
            if (server.Exists(date, symbol) && !CutShort(server, date, symbol))
            {
                Record(symbol, date, ExtraBarsState.OnServer);
                progressed = true;
                continue;
            }

            IReadOnlyList<MinuteBar> bars;
            try
            {
                bars = await _client.GetMinuteBarsAsync(symbol, date, cancellationToken).ConfigureAwait(false);
            }
            catch (TossApiException ex) when (IsSymbolProblem(ex) && !cancellationToken.IsCancellationRequested)
            {
                if (state.HasBarsAnswer(symbol))
                {
                    Failed(symbol, date); // the broker answered for this symbol before: not about the symbol
                }
                else
                {
                    await ConfirmUnknownSymbolAsync(symbol, date, ex, cancellationToken).ConfigureAwait(false);
                }

                return true;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                Failed(symbol, date);
                throw; // the caller backs off: 1, 2, 4 ... minutes, at most an hour
            }
            catch (OperationCanceledException)
            {
                _queue.AddFirst((date, symbol));
                throw;
            }

            Store(symbol, date, bars);
            return true;
        }

        return progressed; // pairs were answered without a call: what they freed is archived next
    }

    /// <summary>
    /// A 4xx about the symbol: ask once more, for the symbol's latest day in the list. The same answer means
    /// the broker does not know the symbol (delisted, or a code it never had): all its days are given up
    /// without asking. Any other answer means it was not the symbol; the pair counts one failed attempt.
    /// </summary>
    private async Task ConfirmUnknownSymbolAsync(string symbol, DateOnly date, TossApiException first, CancellationToken cancellationToken)
    {
        var latest = _requestDates.TryGetValue(symbol, out var dates) && dates.Count > 0 ? dates[0] : date;
        IReadOnlyList<MinuteBar> bars;
        try
        {
            bars = await _client.GetMinuteBarsAsync(symbol, latest, cancellationToken).ConfigureAwait(false);
        }
        catch (TossApiException again) when (IsSymbolProblem(again) && again.StatusCode == first.StatusCode && again.Code == first.Code)
        {
            var count = 0;
            foreach (var day in dates ?? [date])
            {
                if (!_state!.IsSettled(symbol, day))
                {
                    _state.Set(symbol, day, ExtraBarsState.UnknownSymbol);
                    count++;
                }
            }

            _logger.LogInformation(
                "Extra minute bars: the broker does not know {Symbol} (HTTP {Status} {Code}, twice); its {Count} day(s) are noted as unknown-symbol and not asked for.",
                symbol, (int)first.StatusCode, first.Code, count);

            // The first pair has left the queue: its day counts one less. The symbol's other days are
            // still queued and are passed over (and counted off) when they come up.
            Settle(date);
            Changed();
            return;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            Failed(symbol, date);
            throw;
        }

        // The symbol is known. Asked for the same day: that is its answer.
        if (latest == date)
        {
            Store(symbol, date, bars);
            return;
        }

        // Another day: that day got its answer, the first pair one failed attempt.
        if (latest != date && !_state!.IsSettled(symbol, latest) && _queue.Remove((latest, symbol)))
        {
            Store(symbol, latest, bars);
        }

        Failed(symbol, date);
    }

    private static bool IsSymbolProblem(TossApiException ex) =>
        ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity;

    private void Store(string symbol, DateOnly date, IReadOnlyList<MinuteBar> bars)
    {
        if (bars.Count == 0)
        {
            Record(symbol, date, ExtraBarsState.NoBars);
            return;
        }

        var extra = ExtraStore;
        extra.Write(date, symbol, MinuteBarFile.SourceTossCandles, bars);
        if (_pendingBytes is not null)
        {
            _pendingBytes += new FileInfo(extra.GetPath(date, symbol)).Length;
        }

        Record(symbol, date, ExtraBarsState.Fetched);
        _fetchedInPlan++;
        if (_queue.Count == 0)
        {
            _logger.LogInformation(
                "Extra minute bars: list {RequestId} is done ({Fetched} symbol-day(s) with bars in this run).", _requestId, _fetchedInPlan);
        }
        else if (_fetchedInPlan % 500 == 0)
        {
            _logger.LogInformation(
                "Extra minute bars: {Fetched} symbol-day(s) with bars, {Remaining} to go (now at {Date:yyyy-MM-dd}).",
                _fetchedInPlan, _queue.Count, date);
        }
    }

    private void Record(string symbol, DateOnly date, string status)
    {
        _state!.Set(symbol, date, status, through: status is ExtraBarsState.Fetched or ExtraBarsState.OnServer ? Through(date) : null);
        if (status != ExtraBarsState.Fetched)
        {
            _state.ClearRefetch(date, [symbol]); // no new file to archive
        }

        Settle(date);
        Changed();
    }

    private void Failed(string symbol, DateOnly date)
    {
        var attempts = (_state!.Get(symbol, date)?.Attempts ?? 0) + 1;
        if (attempts >= AttemptsBeforeGivingUp)
        {
            _state.Set(symbol, date, ExtraBarsState.Failed, attempts);
            Settle(date);
            _logger.LogWarning(
                "Extra minute bars: {Symbol} {Date:yyyy-MM-dd} failed {Attempts} times and is noted as failed; a new list may name it again.",
                symbol, date, attempts);
        }
        else
        {
            _state.Set(symbol, date, ExtraBarsState.Pending, attempts);
            _queue.AddLast((date, symbol)); // stays on the list; others go first
        }

        Changed();
    }

    /// <summary>One pair of <paramref name="date"/> left the queue for good.</summary>
    private void Settle(DateOnly date)
    {
        var left = _pendingPerDate.GetValueOrDefault(date) - 1;
        _pendingPerDate[date] = Math.Max(0, left);
        if (left <= 0)
        {
            _readyDates.Add(date);
        }
    }

    private void Changed()
    {
        _statusDirty = true;
        _unsaved++;
        SaveIfDue(_timeProvider.GetUtcNow(), force: false);
    }

    private void SaveIfDue(DateTimeOffset now, bool force)
    {
        if (_unsaved == 0 || (!force && _unsaved < SaveEveryChanges && now - _savedAt < SaveAtLeastEvery))
        {
            return;
        }

        _state!.Save();
        _unsaved = 0;
        _savedAt = now;
    }

    /// <summary>One archive of a day whose pairs are all answered (or of any day while fetching waits for room).</summary>
    private bool WriteArchiveStep()
    {
        if (_readyDates.Count == 0)
        {
            return false;
        }

        var extra = ExtraStore;
        var state = _state!;
        foreach (var date in _readyDates.Order().ToList())
        {
            _readyDates.Remove(date);
            var archived = state.ArchivedSymbols(date);
            var refetched = state.RefetchSymbols(date);
            var fresh = extra.ListSymbols(date)
                .Where(s => refetched.Contains(s) ? state.IsSettled(s, date) : !archived.Contains(s))
                .ToHashSet(StringComparer.Ordinal);
            if (fresh.Count == 0)
            {
                continue;
            }

            var number = state.NextNumber(date);
            if (number > ExtraArchive.MaxNumber)
            {
                _logger.LogWarning(
                    "Extra minute bars: {Date:yyyy-MM-dd} already has {Max} archives; its {Count} new file(s) stay in {Directory}.",
                    date, ExtraArchive.MaxNumber, fresh.Count, _storage.ExtraDirectory);
                continue;
            }

            var name = ExtraArchive.FileName(date, number);
            var path = Path.Combine(_outbox.Directory, name);
            MinuteBarBundleManifest manifest;
            try
            {
                manifest = MinuteBarBundle.Export(
                    extra, date, date, path, _timeProvider,
                    new Dictionary<DateOnly, TradingDayRecord>(),
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead,
                    includeSymbol: (_, symbol) => fresh.Contains(symbol),
                    kind: ExtraArchive.Kind);
            }
            catch (MinuteBarBundleException ex)
            {
                _logger.LogWarning("Extra minute bars: {Date:yyyy-MM-dd} is not archived: {Error}", date, ex.Message);
                continue;
            }

            var info = new FileInfo(path);
            state.AddArchive(name, new ExtraBarsState.ArchiveEntry
            {
                Date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Number = number,
                Symbols = manifest.Files.Select(f => f.Symbol).ToList(),
                Bytes = info.Length,
                Sha256 = Sha256OfFile(path)
            });
            state.ClearRefetch(date, manifest.Files.Select(f => f.Symbol));
            state.Save();
            _unsaved = 0;
            _savedAt = _timeProvider.GetUtcNow();
            _statusDirty = true;
            if (_pendingBytes is not null)
            {
                _pendingBytes += info.Length;
            }

            _logger.LogInformation(
                "Extra minute bars: wrote {File} ({Symbols} symbol(s), {Bars} bars) into the outbox.", name, manifest.SymbolCount, manifest.BarCount);
            WriteStatusIfDue(_timeProvider.GetUtcNow(), force: true);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Reads the upload receipts when they changed: an archive confirmed by name, size and SHA-256 is deleted
    /// from the outbox, and the files it carried from <c>extra/</c>. Nothing is deleted otherwise.
    /// </summary>
    private void ReleaseUploaded()
    {
        var receiptsFile = _outbox.UploadReceiptsFile;
        if (string.IsNullOrWhiteSpace(receiptsFile) || !File.Exists(receiptsFile))
        {
            return;
        }

        var writtenAt = File.GetLastWriteTimeUtc(receiptsFile);
        if (_receiptsReadAt == writtenAt)
        {
            return;
        }

        var receipts = UploadReceipts.ParseExtra(File.ReadAllText(receiptsFile));
        _receiptsReadAt = writtenAt;
        _pendingBytes = null; // measured again after every upload run
        var state = _state!;
        var extra = ExtraStore;
        var confirmed = 0;
        foreach (var (name, archive) in state.Archives)
        {
            if (archive.Uploaded
                || !receipts.TryGetValue(name, out var receipt)
                || receipt.Sha256 != archive.Sha256
                || receipt.Bytes != archive.Bytes
                || !DateOnly.TryParseExact(archive.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                continue;
            }

            archive.Uploaded = true;
            archive.Lost = false;
            confirmed++;
            var path = Path.Combine(_outbox.Directory, name);
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            // A file fetched again after this archive was written (a CSAT day, KrxSessionDays) is not this archive's:
            // it waits for the receipt of the newer archive that carries it, or of the one still to be written.
            var refetching = state.RefetchSymbols(date);
            var newer = state.Archives.Values
                .Where(a => KrxSessionDays.For(date).ClosesLate
                            && a.Date == archive.Date && a.Number > archive.Number && !a.Uploaded && !a.Lost)
                .SelectMany(a => a.Symbols ?? [])
                .ToHashSet(StringComparer.Ordinal);
            foreach (var symbol in archive.Symbols ?? [])
            {
                if (MinuteBarFile.IsValidSymbol(symbol) && extra.Exists(date, symbol) && !refetching.Contains(symbol) && !newer.Contains(symbol))
                {
                    File.Delete(extra.GetPath(date, symbol));
                }
            }

            var folder = extra.GetDateDirectory(date);
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
            {
                Directory.Delete(folder);
            }
        }

        if (confirmed > 0)
        {
            state.Save();
            _unsaved = 0;
            _pendingBytes = null;
            _loggedWaiting = false;
            _logger.LogInformation(
                "Extra minute bars: {Count} archive(s) confirmed uploaded by stonk-data-sync; deleted from the outbox and from {Directory}.",
                confirmed, _storage.ExtraDirectory);
        }

        MarkLostArchives();
    }

    /// <summary>An archive gone from the outbox before any receipt: its files go into a new number.</summary>
    private void MarkLostArchives()
    {
        var changed = false;
        foreach (var (name, archive) in _state!.Archives)
        {
            if (!archive.Uploaded && !archive.Lost && !File.Exists(Path.Combine(_outbox.Directory, name)))
            {
                archive.Lost = true;
                changed = true;
                if (DateOnly.TryParseExact(archive.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                {
                    _readyDates.Add(date);
                }

                _logger.LogWarning(
                    "Extra minute bars: {File} left the outbox without an upload receipt; its bars go out again in a new archive.", name);
            }
        }

        if (changed)
        {
            _state.Save();
            _unsaved = 0;
        }
    }

    /// <summary>Bars not yet confirmed uploaded fill <see cref="MarketDataOptions.ExtraMaxMegabytes"/>: wait (said once).</summary>
    private bool MustWaitForRoom()
    {
        if (_options.ExtraMaxMegabytes <= 0)
        {
            return false;
        }

        _pendingBytes ??= PendingBytes();
        var full = _pendingBytes >= _options.ExtraMaxMegabytes * 1024L * 1024L;
        if (full && !_loggedWaiting)
        {
            _logger.LogInformation(
                "Extra minute bars are waiting: {Megabytes} MB not yet confirmed uploaded, at MarketData:ExtraMaxMegabytes={Cap}. " +
                "They go on once stonk-data-sync confirms uploads ({Remaining} symbol-day(s) to go). The trading loop is not affected.",
                _pendingBytes / (1024 * 1024), _options.ExtraMaxMegabytes, _queue.Count);

            // Whatever is fetched goes out now, so that the uploads can make room.
            foreach (var date in ExtraStore.ListDates())
            {
                _readyDates.Add(date);
            }
        }

        _loggedWaiting = full;
        return full;
    }

    private long PendingBytes()
    {
        long total = 0;
        if (Directory.Exists(_storage.ExtraDirectory))
        {
            total += new DirectoryInfo(_storage.ExtraDirectory).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        }

        if (Directory.Exists(_outbox.Directory))
        {
            total += new DirectoryInfo(_outbox.Directory).EnumerateFiles()
                .Where(f => ExtraArchive.TryParseFileName(f.Name, out _, out _))
                .Sum(f => f.Length);
        }

        return total;
    }

    /// <summary>
    /// <c>stonk-extra-status.json</c> in the outbox: every pair the server has an answer for (and those still
    /// to fetch from the list in use), with totals. Rewritten when something changed, at most every half hour
    /// while fetching, at once when an archive was written or the list is done.
    /// </summary>
    private void WriteStatusIfDue(DateTimeOffset now, bool force = false)
    {
        if (!_statusDirty || (!force && _queue.Count > 0 && now - _statusAt < StatusAtLeastEvery))
        {
            return;
        }

        var pairs = new List<StatusPair>();
        var seen = new HashSet<(string, DateOnly)>();
        foreach (var (symbol, date, entry) in _state!.Pairs())
        {
            seen.Add((symbol, date));
            pairs.Add(new StatusPair(symbol, Format(date), entry.Status, entry.Attempts));
        }

        foreach (var (date, symbol) in _queue)
        {
            if (seen.Add((symbol, date)))
            {
                pairs.Add(new StatusPair(symbol, Format(date), ExtraBarsState.Pending, 0));
            }
        }

        pairs.Sort((a, b) => string.CompareOrdinal(a.Symbol, b.Symbol) is var c && c != 0 ? c : string.CompareOrdinal(a.Date, b.Date));
        var totals = pairs.GroupBy(p => p.Status, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var document = new StatusDocument(
            "stonk-extra-status", 1, now.ToOffset(TimeSpan.Zero).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            _requestId, totals, pairs);

        var temporary = Path.Combine(_outbox.Directory, $".{ExtraArchive.StatusFileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(document, StatusJson) + "\n", Utf8NoBom);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
            }

            File.Move(temporary, StatusPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }

        _statusDirty = false;
        _statusAt = now;
    }

    private static string Sha256OfFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static string Format(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private sealed record StatusPair(string Symbol, string Date, string Status, int Attempts);

    private sealed record StatusDocument(
        string Format,
        int Version,
        string UpdatedAt,
        string? RequestId,
        IReadOnlyDictionary<string, int> Totals,
        IReadOnlyList<StatusPair> Pairs);
}
