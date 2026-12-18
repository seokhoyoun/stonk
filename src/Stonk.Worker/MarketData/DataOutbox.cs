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
/// - Today is written only once the day's final bars are stored; earlier days whenever
///   they have bars and are not in the outbox's ledger yet, so days missed while the
///   worker was down are caught up.
/// - A day is written again only when its files changed since (the backfill added a
///   symbol, or replaced bars collected during the session with final ones).
/// - The archive appears under its final name only when complete.
/// - The outbox is kept under <see cref="DataOutboxOptions.MaxTotalMegabytes"/>.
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

    private readonly Queue<DateOnly> _queue = new();
    private string? _planKey;
    private int _plannedCount;
    private int _writtenInPlan;
    private bool _loggedStart;
    private string? _loggedProblem;
    private DateTimeOffset _retryAfter = DateTimeOffset.MinValue;

    public DataOutbox(
        IOptions<DataOutboxOptions> options,
        MarketDataStorage storage,
        TradingDayLog dayLog,
        IMarketCalendar calendar,
        IOptions<RiskConfig> riskConfig,
        TimeProvider timeProvider,
        ILogger<DataOutbox> logger)
    {
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _dayLog = dayLog ?? throw new ArgumentNullException(nameof(dayLog));
        _calendar = calendar ?? throw new ArgumentNullException(nameof(calendar));
        _timeZoneId = (riskConfig ?? throw new ArgumentNullException(nameof(riskConfig))).Value.MarketSession.TimeZoneId;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public bool Enabled => _options.Enabled;

    public string LedgerPath => Path.Combine(_storage.StateDirectory, LedgerFileName);

    /// <summary>
    /// Writes the next archive that is due, if any. Returns true when it wrote one (more
    /// may follow). Never throws for a disk or data problem: it logs and tries again later.
    /// </summary>
    /// <param name="todayIsFinal">The final bars of <paramref name="today"/> are stored.</param>
    /// <param name="backfillIdle">The backfill has nothing left to fetch right now.</param>
    public bool Step(DateOnly today, bool todayIsFinal, bool backfillIdle)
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
            var planKey = $"{today:yyyy-MM-dd}|{todayIsFinal}|{backfillIdle}";
            if (planKey != _planKey)
            {
                PrepareFolder();
                Plan(today, todayIsFinal);
                _planKey = planKey;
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
            if (fingerprint is null || ledger.Days.GetValueOrDefault(Format(date)) == fingerprint)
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
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        }
        catch (MinuteBarBundleException ex)
        {
            // A broken bar file: this day is left out until its files change.
            _logger.LogWarning("Data outbox: {Date:yyyy-MM-dd} is not archived: {Error}", date, ex.Message);
            return false;
        }

        var ledger = LoadLedger();
        ledger.Days[Format(date)] = fingerprint;
        SaveLedger(ledger);

        if (_plannedCount <= 1)
        {
            _logger.LogInformation(
                "Data outbox: wrote {File} ({Symbols} symbol(s), {Bars} bars, watchlist {Watchlist}, session {Session}).",
                Path.GetFileName(path), manifest.SymbolCount, manifest.BarCount,
                record.Watchlist is null ? "not recorded" : record.Watchlist.Symbols.Count + " symbol(s)",
                record.Session.Status);
        }

        Prune(date, now);
        return true;
    }

    /// <summary>Keeps the outbox under its cap by deleting the oldest days' archives, and clears old temporary files.</summary>
    private void Prune(DateOnly justWritten, DateTimeOffset now)
    {
        var archives = new List<(DateOnly Date, FileInfo File)>();
        foreach (var file in new DirectoryInfo(_options.Directory).EnumerateFiles())
        {
            if (DailyArchive.TryParseFileName(file.Name, out var date))
            {
                archives.Add((date, file));
            }
            else if (file.Name.StartsWith('.') && file.Name.EndsWith(".tmp", StringComparison.Ordinal)
                     && now.UtcDateTime - file.LastWriteTimeUtc > TimeSpan.FromHours(1))
            {
                file.Delete();
            }
        }

        if (_options.MaxTotalMegabytes <= 0)
        {
            return;
        }

        var cap = _options.MaxTotalMegabytes * 1024L * 1024L;
        var total = archives.Sum(a => a.File.Length);
        foreach (var (date, file) in archives.OrderBy(a => a.Date))
        {
            if (total <= cap)
            {
                break;
            }

            if (date == justWritten)
            {
                continue;
            }

            total -= file.Length;
            var recent = now.UtcDateTime - file.LastWriteTimeUtc < TimeSpan.FromDays(2);
            file.Delete();
            if (recent)
            {
                _logger.LogWarning(
                    "Data outbox: deleted {File}, written less than two days ago, to stay under DataOutbox:MaxTotalMegabytes={Cap}. " +
                    "It may not have been uploaded; raise the cap if this repeats.",
                    file.Name, _options.MaxTotalMegabytes);
            }
        }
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
        return ledger is { Version: 1, Days: not null } ? ledger : new Ledger();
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

    private static string Format(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Which days are in the outbox, with the fingerprint of the files each was written from.</summary>
    private sealed class Ledger
    {
        public int Version { get; set; } = 1;

        public Dictionary<string, string> Days { get; set; } = new(StringComparer.Ordinal);
    }
}
