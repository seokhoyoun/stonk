using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Stonk.Worker.Status;

/// <summary>
/// Writes the encrypted status snapshot (docs/dashboard.md) on its own task, next to
/// the trading loop: at start, every <see cref="StatusSnapshotOptions.IntervalMinutes"/>,
/// when the market opens or closes, when a virtual day's result appears, and once when
/// the worker stops. Off by default.
///
/// Disk only: it never calls the broker or the network, and nothing the trading loop
/// does waits for it. Encrypting (a slow key derivation, on purpose) runs on a
/// thread-pool thread of its own. Anything that goes wrong is a log line; the next
/// attempt comes at the next tick.
/// </summary>
public sealed class StatusSnapshotService : BackgroundService
{
    /// <summary>How often it looks whether a snapshot is due (cheap: a clock and a folder listing).</summary>
    internal static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);

    internal static readonly JsonSerializerOptions SnapshotJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly StatusSnapshotBuilder _builder;
    private readonly StatusSnapshotOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<StatusSnapshotService> _logger;

    private DateTimeOffset _lastAttempt = DateTimeOffset.MinValue;
    private string? _lastPhase;
    private string? _lastDayResult;
    private string? _lastError;

    public StatusSnapshotService(
        StatusSnapshotBuilder builder,
        IOptions<StatusSnapshotOptions> options,
        TimeProvider time,
        ILogger<StatusSnapshotService> logger)
    {
        _builder = builder ?? throw new ArgumentNullException(nameof(builder));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the host finish starting (and the trading loop start) first.
        await Task.Yield();

        if (!_options.Enabled)
        {
            _logger.LogInformation("Status snapshot is off (StatusSnapshot:Enabled=false).");
            return;
        }

        if (_options.Problem() is { } problem)
        {
            _logger.LogWarning("Status snapshot is on but nothing is written: {Problem}. The trading loop is not affected.", problem);
            return;
        }

        _logger.LogInformation(
            "Status snapshot is on: an encrypted status file is written to {Path} every {Minutes} minute(s) and when the market opens or closes. Publishing it is a separate unit (docs/dashboard.md).",
            _options.FilePath, (int)_options.Interval.TotalMinutes);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Failed(ex);
            }

            try
            {
                await Task.Delay(Tick, _time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        // One last snapshot that says the worker stopped on purpose (an update, a restart).
        try
        {
            await Task.Run(() => Write("stopping"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Failed(ex);
        }
    }

    /// <summary>Writes a snapshot when one is due. Returns the trigger it wrote for, or <c>null</c>.</summary>
    internal async Task<string?> TickAsync(CancellationToken cancellationToken)
    {
        var phase = _builder.Phase();
        var dayResult = _builder.NewestDayResult();
        string? trigger = null;
        var now = _time.GetUtcNow();
        if (_lastAttempt == DateTimeOffset.MinValue)
        {
            trigger = "start";
        }
        else if (phase != _lastPhase)
        {
            trigger = "session";
        }
        else if (dayResult != _lastDayResult)
        {
            trigger = "day-result";
        }
        else if (now - _lastAttempt >= _options.Interval)
        {
            trigger = "interval";
        }

        if (trigger is null)
        {
            return null;
        }

        // Counted as done even if the write fails: a failing disk is tried again at the
        // next interval, not every tick.
        _lastAttempt = now;
        _lastPhase = phase;
        _lastDayResult = dayResult;

        // The key derivation takes a fraction of a second on purpose: off this task's thread.
        await Task.Run(() => Write(trigger), cancellationToken).ConfigureAwait(false);
        return trigger;
    }

    /// <summary>Builds, encrypts and writes one snapshot (temporary file, then rename).</summary>
    internal void Write(string trigger)
    {
        var snapshot = _builder.Build(trigger);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(snapshot, SnapshotJson);
        var envelope = StatusEncryption.Encrypt(plaintext, _options.Passphrase);
        StatusFile.WriteAtomically(_options.FilePath, envelope);
        if (_lastError is not null)
        {
            _lastError = null;
            _logger.LogInformation("Status snapshot: written again to {Path}.", _options.FilePath);
        }
    }

    private void Failed(Exception ex)
    {
        // Once per kind of failure, not every half minute. The message names no secret:
        // the passphrase is never part of an exception here.
        var message = $"{ex.GetType().Name}: {ex.Message}";
        if (message == _lastError)
        {
            return;
        }

        _lastError = message;
        _logger.LogWarning("Status snapshot: could not write {Path} ({Error}). Trying again at the next tick. The trading loop is not affected.", _options.FilePath, message);
    }
}

/// <summary>Writing the status file so that a reader (the publisher) never sees half of it.</summary>
internal static class StatusFile
{
    public const UnixFileMode FolderMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                                           | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;

    public static void WriteAtomically(string path, string content)
    {
        var full = Path.GetFullPath(path);
        var folder = Path.GetDirectoryName(full) ?? throw new IOException($"'{path}' has no folder.");
        if (!Directory.Exists(folder))
        {
            var parent = Path.GetDirectoryName(folder);
            if (parent is null || !Directory.Exists(parent))
            {
                throw new DirectoryNotFoundException($"the folder above '{folder}' does not exist");
            }

            Directory.CreateDirectory(folder);
        }

        if (!OperatingSystem.IsWindows() && File.GetUnixFileMode(folder) != FolderMode)
        {
            // 0750: the publisher reads it through the worker's group (docs/dashboard.md). Set after creating, not
            // given to mkdir: the worker's umask (0077) would mask that to 0700. A folder left 0700 by an older
            // version is put right here too.
            File.SetUnixFileMode(folder, FolderMode);
        }

        // A dot name: the publisher only reads the final name.
        var temporary = Path.Combine(folder, "." + Path.GetFileName(full) + ".tmp");
        File.WriteAllText(temporary, content, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        }

        File.Move(temporary, full, overwrite: true);
    }
}
