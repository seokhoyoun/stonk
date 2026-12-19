using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stonk.Core.Interfaces;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Worker.MarketData;

/// <summary>
/// Writes each recorded trading day as one archive (<c>stonk-day-YYYY-MM-DD.tar.gz</c>,
/// a <see cref="MinuteBarBundle"/> of version 2 with the day's bars and its
/// <see cref="TradingDayRecord"/>) into the outbox folder (docs/data-sync.md).
///
/// - With <c>MarketData:DailyBarsEnabled</c>, a day that has a daily-bar file (<see cref="DailyBars"/>) goes
///   out with it as <c>bars/YYYY-MM-DD/daily.csv</c>, which makes the archive version 3. A day already written
///   without one is written once more when its daily-bar file appears; later changes to that file alone (a
///   new symbol's history) do not write the day again, so they never send the whole window again. With the
///   setting off, this does exactly what it did before: version 2, the same days, the same bytes.
///
/// - Today is written only once the day's final bars are stored; earlier days whenever
///   they have bars and are not in the outbox's ledger yet, so days missed while the
///   worker was down are caught up.
/// - A day is written again only when its files changed since (the backfill added a
///   symbol, or replaced bars collected during the session with final ones).
/// - The archive appears under its final name only when complete.
/// - Upload receipts (<see cref="DataOutboxOptions.UploadReceiptsFile"/>, written by the
///   upload unit after it checked the remote) confirm archives by name and SHA-256. A
///   confirmed archive is deleted from the outbox, and the day counts as uploaded for as
///   long as its files stay as they were (<see cref="IsUploaded"/>). Only then may the
///   market-data service free the day's bars from the server.
/// - An archive not confirmed is never deleted: above <see cref="DataOutboxOptions.MaxTotalMegabytes"/>
///   no new archive is written until uploads are confirmed. An archive lost before it was
///   confirmed is written again.
///
/// Disk only: no broker call, no network. One call writes at most one archive.
/// </summary>
public sealed class DataOutbox
{
    public const string LedgerFileName = "outbox.json";

    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(30);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly DataOutboxOptions _options;
    private readonly MarketDataStorage _storage;
    private readonly TradingDayLog _dayLog;
    private readonly IMarketCalendar _calendar;
    private readonly string _timeZoneId;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DataOutbox> _logger;
    private readonly bool _dailyBars;
    private readonly bool _basePrices;

    private readonly Queue<DateOnly> _queue = new();
    private string? _planKey;
    private int _plannedCount;
    private int _writtenInPlan;
    private bool _loggedStart;
    private string? _loggedProblem;
    private DateTimeOffset _retryAfter = DateTimeOffset.MinValue;
    private long? _outboxBytes;
    private bool _loggedFull;
    private DateTime? _receiptsReadAt;
    private bool _loggedReceiptsProblem;

    public DataOutbox(
        IOptions<DataOutboxOptions> options,
        MarketDataStorage storage,
        TradingDayLog dayLog,
        IMarketCalendar calendar,
        IOptions<RiskConfig> riskConfig,
        TimeProvider timeProvider,
        ILogger<DataOutbox> logger,
        IOptions<MarketDataOptions>? marketData = null)
    {
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _dayLog = dayLog ?? throw new ArgumentNullException(nameof(dayLog));
        _calendar = calendar ?? throw new ArgumentNullException(nameof(calendar));
        _timeZoneId = (riskConfig ?? throw new ArgumentNullException(nameof(riskConfig))).Value.MarketSession.TimeZoneId;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _dailyBars = marketData?.Value.DailyBarsEnabled == true;
        _basePrices = marketData?.Value.BasePriceEstimateEnabled == true;
    }

    public bool Enabled => _options.Enabled;

    public string LedgerPath => Path.Combine(_storage.StateDirectory, LedgerFileName);

    /// <summary>
    /// Writes the next archive that is due, if any. Returns true when it wrote one (more
    /// may follow). Never throws for a disk or data problem: it logs and tries again later.
    /// </summary>
    /// <param name="todayIsFinal">The final bars of <paramref name="today"/> are stored.</param>
    /// <param name="backfillIdle">The backfill has nothing left to fetch right now.</param>
    /// <param name="dailyGeneration"><see cref="DailyBars.Generation"/>: the days are looked at again when it changes.</param>
    /// <param name="basePriceGeneration"><see cref="MorningBasePrices.Generation"/>: the days are looked at again when it changes.</param>
    public bool Step(DateOnly today, bool todayIsFinal, bool backfillIdle, int dailyGeneration = 0, int basePriceGeneration = 0)
    {
        if (!_options.Enabled)
        {
            return false;
        }

        var now = _timeProvider.GetUtcNow();
        if (now < _retryAfter)
        {
            return false;
        }

        try
        {
            var planKey = $"{today:yyyy-MM-dd}|{todayIsFinal}|{backfillIdle}|{dailyGeneration}|{basePriceGeneration}";
            if (planKey != _planKey)
            {
                PrepareFolder();
                Plan(today, todayIsFinal);
                _planKey = planKey;
            }

            if (IsFull())
            {
                return false;
            }

            while (_queue.Count > 0)
            {
                var date = _queue.Dequeue();
                if (WriteDay(date, now))
                {
                    _writtenInPlan++;
                    if (_queue.Count == 0 && _plannedCount > 1)
                    {
                        _logger.LogInformation(
                            "Data outbox: {Count} daily archive(s) written into {Directory}.", _writtenInPlan, _options.Directory);
                    }

                    _loggedProblem = null;
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException)
        {
            _queue.Clear();
            _planKey = null;
            _retryAfter = now + RetryAfterFailure;
            var problem = ex.Message;
            if (problem != _loggedProblem)
            {
                _logger.LogWarning(
                    "Data outbox: could not write into {Directory}: {Error} Trying again in {Minutes} minutes. The trading loop is not affected.",
                    _options.Directory, problem, (int)RetryAfterFailure.TotalMinutes);
                _loggedProblem = problem;
            }

            return false;
        }
    }

    private void PrepareFolder()
    {
        if (string.IsNullOrWhiteSpace(_options.Directory))
        {
            throw new IOException("DataOutbox:Directory is empty.");
        }

        var full = Path.GetFullPath(_options.Directory);
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(full));
        if (parent is null || !Directory.Exists(parent))
        {
            throw new IOException(
                $"the parent folder of '{_options.Directory}' does not exist (on the server it comes from StateDirectory=stonk-worker).");
        }

        if (!Directory.Exists(full))
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(full);
            }
            else
            {
                // Group-readable: the upload unit runs with the worker's group (docs/data-sync.md).
                // Set after creating, as the worker's umask (0077) would mask the mode given to mkdir.
                Directory.CreateDirectory(full);
                File.SetUnixFileMode(full, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                                           | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
            }
        }

        if (!_loggedStart)
        {
            _logger.LogInformation(
                "Data outbox is on: each trading day is written as one archive into {Directory} after its final bars are stored (cap {Cap} MB).",
                _options.Directory, _options.MaxTotalMegabytes);
            _loggedStart = true;
        }
    }

    private void Plan(DateOnly today, bool todayIsFinal)
    {
        _queue.Clear();
        _writtenInPlan = 0;
        var ledger = LoadLedger();
        var store = _storage.Store;

        // Newest first: the days the research machine most likely lacks go out first.
        foreach (var date in store.ListDates().Reverse())
        {
            if (date > today || (date == today && !todayIsFinal))
            {
                continue;
            }

            var fingerprint = Fingerprint(store, date);
            if (fingerprint is null)
            {
                continue;
            }

            var key = Format(date);
            var written = ledger.Days.GetValueOrDefault(key) == fingerprint;
            var uploaded = ledger.Uploaded.GetValueOrDefault(key)?.Fingerprint == fingerprint;

            // Written from these files and either confirmed or still waiting in the outbox:
            // nothing to do. An archive lost before its upload was confirmed is written again.
            // With the daily bars on, a day whose daily-bar file appeared after it was written goes out once more.
            if (written && (uploaded || File.Exists(Path.Combine(_options.Directory, DailyArchive.FileName(date))))
                && !DailyFileDue(ledger, date)
                && !BasePriceFileDue(ledger, date))
            {
                continue;
            }

            _queue.Enqueue(date);
        }

        _plannedCount = _queue.Count;
        if (_plannedCount > 1)
        {
            _logger.LogInformation(
                "Data outbox: {Count} trading day(s) to write as archives ({Newest:yyyy-MM-dd} back to {Oldest:yyyy-MM-dd}).",
                _plannedCount, _queue.First(), _queue.Last());
        }
    }

    private bool WriteDay(DateOnly date, DateTimeOffset now)
    {
        var store = _storage.Store;
        var fingerprint = Fingerprint(store, date);
        if (fingerprint is null)
        {
            return false;
        }

        var record = _dayLog.ForArchive(date, _calendar.GetDay(date), _timeZoneId);
        var path = Path.Combine(_options.Directory, DailyArchive.FileName(date));
        MinuteBarBundleManifest manifest;
        try
        {
            manifest = MinuteBarBundle.Export(
                store, date, date, path, _timeProvider,
                new Dictionary<DateOnly, TradingDayRecord> { [date] = record },
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead,
                dailyBarPath: _dailyBars ? _storage.DailyStore.GetPath : null,
                basePricePath: _basePrices ? _storage.BasePriceStore.GetPath : null);
        }
        catch (MinuteBarBundleException ex)
        {
            // A broken bar file: this day is left out until its files change.
            _logger.LogWarning("Data outbox: {Date:yyyy-MM-dd} is not archived: {Error}", date, ex.Message);
            return false;
        }

        var ledger = LoadLedger();
        ledger.Days[Format(date)] = fingerprint;
        ledger.Archives[Format(date)] = new ArchiveEntry
        {
            Fingerprint = fingerprint,
            Sha256 = Sha256OfFile(path),
            Bytes = new FileInfo(path).Length
        };
        if (manifest.DailyBars is { Count: > 0 } dailies)
        {
            ledger.Dailies ??= new Dictionary<string, string>(StringComparer.Ordinal);
            ledger.Dailies[Format(date)] = dailies[0].Sha256;
        }

        if (manifest.BasePrices is { Count: > 0 } basePrices)
        {
            ledger.BasePrices ??= new Dictionary<string, string>(StringComparer.Ordinal);
            ledger.BasePrices[Format(date)] = basePrices[0].Sha256;
        }

        SaveLedger(ledger);

        if (_plannedCount <= 1)
        {
            _logger.LogInformation(
                "Data outbox: wrote {File} ({Symbols} symbol(s), {Bars} bars, daily bars {Daily}, watchlist {Watchlist}, session {Session}).",
                Path.GetFileName(path), manifest.SymbolCount, manifest.BarCount,
                manifest.DailyBars is { Count: > 0 } daily ? daily[0].Rows + " symbol(s)" : "none",
                record.Watchlist is null ? "not recorded" : record.Watchlist.Symbols.Count + " symbol(s)",
                record.Session.Status);
        }

        Prune(date, now);
        return true;
    }

    /// <summary>
    /// Clears old temporary files and measures the outbox. Archives that are not confirmed
    /// uploaded are never deleted here: above the cap, writing waits instead (<see cref="IsFull"/>).
    /// </summary>
    private void Prune(DateOnly justWritten, DateTimeOffset now)
    {
        long total = 0;
        foreach (var file in new DirectoryInfo(_options.Directory).EnumerateFiles())
        {
            if (DailyArchive.TryParseFileName(file.Name, out _))
            {
                total += file.Length;
            }
            else if (file.Name.StartsWith('.') && file.Name.EndsWith(".tmp", StringComparison.Ordinal)
                     && now.UtcDateTime - file.LastWriteTimeUtc > TimeSpan.FromHours(1))
            {
                file.Delete();
            }
        }

        _outboxBytes = total;
    }

    /// <summary>
    /// The archives waiting in the outbox (not yet confirmed uploaded) are at the cap: no new
    /// archive until uploads are confirmed. Said once each time it starts.
    /// </summary>
    private bool IsFull()
    {
        if (_options.MaxTotalMegabytes <= 0)
        {
            return false;
        }

        _outboxBytes ??= Directory.Exists(_options.Directory)
            ? new DirectoryInfo(_options.Directory).EnumerateFiles()
                .Where(f => DailyArchive.TryParseFileName(f.Name, out _)).Sum(f => f.Length)
            : 0;
        var full = _outboxBytes >= _options.MaxTotalMegabytes * 1024L * 1024L;
        if (full && !_loggedFull)
        {
            _logger.LogWarning(
                "Data outbox: the archives waiting for upload take {Megabytes} MB, at DataOutbox:MaxTotalMegabytes={Cap}. No new archive is written until stonk-data-sync confirms uploads " +
                "(archives are never deleted before that). Is stonk-data-sync.timer running? The trading loop is not affected.",
                _outboxBytes / (1024 * 1024), _options.MaxTotalMegabytes);
        }

        _loggedFull = full;
        return full;
    }

    /// <summary>
    /// Reads the upload receipts when they changed since the last look (or when <paramref name="force"/>):
    /// archives confirmed by name and SHA-256 count as uploaded, and are deleted from the outbox.
    /// Returns how many days became confirmed. Never throws for a disk or data problem.
    /// </summary>
    public int RefreshUploads(bool force = false)
    {
        if (!_options.Enabled || string.IsNullOrWhiteSpace(_options.UploadReceiptsFile))
        {
            return 0;
        }

        try
        {
            if (!File.Exists(_options.UploadReceiptsFile))
            {
                return 0;
            }

            var writtenAt = File.GetLastWriteTimeUtc(_options.UploadReceiptsFile);
            if (!force && _receiptsReadAt == writtenAt)
            {
                return 0;
            }

            var receipts = UploadReceipts.Parse(File.ReadAllText(_options.UploadReceiptsFile));
            _receiptsReadAt = writtenAt;
            _loggedReceiptsProblem = false;

            var ledger = LoadLedger();
            var changed = AdoptArchivesWithoutHash(ledger);
            var confirmed = 0;
            foreach (var (key, archive) in ledger.Archives.ToList())
            {
                if (!DateOnly.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                {
                    continue;
                }

                var name = DailyArchive.FileName(date);
                if (!receipts.TryGetValue(name, out var receipt)
                    || receipt.Sha256 != archive.Sha256
                    || receipt.Bytes != archive.Bytes)
                {
                    continue;
                }

                if (ledger.Uploaded.GetValueOrDefault(key) is not { } known || known.Sha256 != archive.Sha256)
                {
                    ledger.Uploaded[key] = archive;
                    confirmed++;
                    changed = true;
                }
            }

            // An archive in the outbox that is exactly the one confirmed: the remote has it,
            // the outbox need not keep it.
            if (Directory.Exists(_options.Directory))
            {
                foreach (var file in new DirectoryInfo(_options.Directory).EnumerateFiles())
                {
                    if (receipts.TryGetValue(file.Name, out var receipt)
                        && receipt.Bytes == file.Length
                        && Sha256OfFile(file.FullName) == receipt.Sha256)
                    {
                        file.Delete();
                        _outboxBytes = null;
                    }
                }
            }

            if (changed)
            {
                SaveLedger(ledger);
            }

            if (confirmed > 0)
            {
                _logger.LogInformation(
                    "Data outbox: {Count} daily archive(s) confirmed uploaded by stonk-data-sync; deleted from the outbox.", confirmed);
            }

            return confirmed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException)
        {
            if (!_loggedReceiptsProblem)
            {
                _logger.LogWarning(
                    "Data outbox: the upload receipts {File} could not be read: {Error} No recorded day is freed until they can. The trading loop is not affected.",
                    _options.UploadReceiptsFile, ex.Message);
                _loggedReceiptsProblem = true;
            }

            return 0;
        }
    }

    /// <summary>
    /// The day's archive was confirmed uploaded and its files have not changed since:
    /// Google Drive holds exactly what the server holds, so the server may free the day.
    /// </summary>
    public bool IsUploaded(DateOnly date) => UploadedCheck()(date);

    /// <summary><see cref="IsUploaded"/> for many days, reading the ledger once.</summary>
    public Func<DateOnly, bool> UploadedCheck()
    {
        if (!_options.Enabled)
        {
            return _ => false;
        }

        var ledger = LoadLedger();
        var store = _storage.Store;
        return date => ledger.Uploaded.GetValueOrDefault(Format(date)) is { } uploaded
                       && uploaded.Fingerprint == Fingerprint(store, date);
    }

    /// <summary>Archives written before the ledger kept hashes: hash them where they still are.</summary>
    private bool AdoptArchivesWithoutHash(Ledger ledger)
    {
        var changed = false;
        foreach (var (key, fingerprint) in ledger.Days)
        {
            if (ledger.Archives.ContainsKey(key)
                || !DateOnly.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                continue;
            }

            var path = Path.Combine(_options.Directory, DailyArchive.FileName(date));
            if (File.Exists(path))
            {
                ledger.Archives[key] = new ArchiveEntry { Fingerprint = fingerprint, Sha256 = Sha256OfFile(path), Bytes = new FileInfo(path).Length };
                changed = true;
            }
        }

        return changed;
    }

    private static string Sha256OfFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <summary>What the day's files look like now (names, sizes, write times), or <c>null</c> when it has no bars.</summary>
    private string? Fingerprint(MinuteBarStore store, DateOnly date)
    {
        var symbols = store.ListSymbols(date);
        if (symbols.Count == 0)
        {
            return null;
        }

        var text = new StringBuilder();
        foreach (var symbol in symbols)
        {
            var info = new FileInfo(store.GetPath(date, symbol));
            text.Append(symbol).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
        }

        text.Append("day|").Append(_dayLog.LastWriteUtc(date)?.Ticks ?? 0).Append('\n');
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..32];
    }

    private Ledger LoadLedger()
    {
        if (!File.Exists(LedgerPath))
        {
            return new Ledger();
        }

        var ledger = JsonSerializer.Deserialize<Ledger>(File.ReadAllText(LedgerPath), JsonOptions);
        if (ledger is not { Version: 1, Days: not null })
        {
            return new Ledger();
        }

        // Ledgers written before these two existed have neither.
        ledger.Archives ??= new Dictionary<string, ArchiveEntry>(StringComparer.Ordinal);
        ledger.Uploaded ??= new Dictionary<string, ArchiveEntry>(StringComparer.Ordinal);
        return ledger;
    }

    private void SaveLedger(Ledger ledger)
    {
        var temporary = Path.Combine(_storage.StateDirectory, $".{LedgerFileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(ledger, JsonOptions) + "\n");
            File.Move(temporary, LedgerPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    /// <summary>
    /// With the daily bars on: the day has a daily-bar file, and no archive of it carried one yet.
    /// </summary>
    private bool DailyFileDue(Ledger ledger, DateOnly date) =>
        _dailyBars
        && ledger.Dailies?.ContainsKey(Format(date)) != true
        && File.Exists(_storage.DailyStore.GetPath(date));

    /// <summary>
    /// With morning base-price estimates on: the day has a base-price estimate file, and no archive of it carried one yet.
    /// </summary>
    private bool BasePriceFileDue(Ledger ledger, DateOnly date) =>
        _basePrices
        && ledger.BasePrices?.ContainsKey(Format(date)) != true
        && File.Exists(_storage.BasePriceStore.GetPath(date));

    private static string Format(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>
    /// Which days are in the outbox, with the fingerprint of the files each was written from.
    /// Still version 1: the two later dictionaries are optional, and an older worker skips them.
    /// </summary>
    private sealed class Ledger
    {
        public int Version { get; set; } = 1;

        public Dictionary<string, string> Days { get; set; } = new(StringComparer.Ordinal);

        /// <summary>The last archive written for each day.</summary>
        public Dictionary<string, ArchiveEntry> Archives { get; set; } = new(StringComparer.Ordinal);

        /// <summary>The last archive of each day the upload receipts confirmed.</summary>
        public Dictionary<string, ArchiveEntry> Uploaded { get; set; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Only with the daily bars on: the days an archive carried a daily-bar file for (SHA-256 of that file).
        /// Absent otherwise, so the ledger of a server with the setting off is byte for byte what it was.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, string>? Dailies { get; set; }

        /// <summary>
        /// Only with morning base-price estimates on: the days an archive carried a base-price estimate file for (SHA-256).
        /// Absent otherwise, so the ledger of a server with the setting off is byte for byte what it was.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, string>? BasePrices { get; set; }
    }

    private sealed class ArchiveEntry
    {
        public string Fingerprint { get; set; } = string.Empty;

        public string Sha256 { get; set; } = string.Empty;

        public long Bytes { get; set; }
    }
}
