using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Stonk.Worker.Orders;

/// <summary>
/// The request of <c>Stonk.Worker positions close-all</c> (docs/holding-period.md 6.2): sell every holding of the
/// program now, the multi-day ones too, instead of waiting for the rules' own exits. It is a file
/// (<c>Worker:CloseAllRequestFile</c>) so that the one running worker sells, on its one order road; the command never
/// sends an order itself and never touches the order records or the virtual account.
///
/// While the file is there and the market is open, the trading loop does not ask the rule and sells the program's
/// holdings the way the end-of-day flatten does (<see cref="EndOfDayFlattener.RunAsync(Stonk.Core.Models.AccountBalance, bool, CancellationToken)"/>):
/// the virtual account's with DryRun's virtual fills, else the order records'. Once nothing is left the worker deletes
/// the file and the rule is asked again. A request made while the market is closed waits for the next session.
/// </summary>
public sealed class CloseAllRequest
{
    private readonly string _path;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<CloseAllRequest> _logger;
    private bool _seen;

    public CloseAllRequest(IOptions<WorkerOptions> options, TimeProvider timeProvider, ILogger<CloseAllRequest> logger)
    {
        _path = (options ?? throw new ArgumentNullException(nameof(options))).Value.CloseAllRequestFile ?? string.Empty;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Where the request is kept; empty when the setting is empty (then there is never a request).</summary>
    public string Path => _path;

    /// <summary>Whether a close-all is asked for. Never throws: a file that cannot be looked at is no request.</summary>
    public bool IsPending
    {
        get
        {
            bool exists;
            try
            {
                exists = !string.IsNullOrWhiteSpace(_path) && File.Exists(_path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                exists = false;
            }

            if (exists && !_seen)
            {
                _seen = true;
                _logger.LogWarning(
                    "positions close-all was asked for ({File}): every position the program bought is sold on the order road, and the trading rule is not asked until none is left.",
                    _path);
            }

            return exists;
        }
    }

    /// <summary>Everything is sold: the request is removed and the rule is asked again.</summary>
    public void Complete()
    {
        try
        {
            if (File.Exists(_path))
            {
                File.Delete(_path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(
                "positions close-all is done, but its request file {File} could not be removed ({Error}). Remove it by hand; until then the rule is not asked.",
                _path, ex.Message);
            return;
        }

        _seen = false;
        _logger.LogWarning("positions close-all is done: the program holds nothing and has no open order. The trading rule is asked again.");
    }

    /// <summary>Writes the request (the command's side). Returns what to print.</summary>
    internal static string Write(string path, DateTimeOffset now)
    {
        var folder = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(folder))
        {
            Directory.CreateDirectory(folder);
        }

        var temporary = path + ".tmp";
        File.WriteAllText(
            temporary,
            string.Create(CultureInfo.InvariantCulture, $"{{\"kind\":\"stonk-close-all\",\"requestedAt\":\"{now:O}\"}}\n"),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temporary, path, overwrite: true);
        return path;
    }
}
