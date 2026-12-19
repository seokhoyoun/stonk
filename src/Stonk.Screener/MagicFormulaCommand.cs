using Stonk.Screener.Publishing;
using Stonk.Screener.Sources;

namespace Stonk.Screener;

/// <summary>
/// <c>Stonk.Worker magic-formula run [--feed-dir DIR] [--report-dir DIR] [--force]</c>: one run of the
/// magic-formula screen (docs/magic-formula.md). Run by stonk-magic-formula.service on its
/// own account, beside the worker and never inside it. It reads no settings file and no
/// environment of the worker, never builds the worker's services and never calls the broker.
///
/// Exit codes: 0 when the feed was replaced, or when nothing was to be done (weekend,
/// holiday, too early); 1 on a bad day (the feed in place stays; the log says why);
/// 2 on a usage error.
/// </summary>
public static class MagicFormulaCommand
{
    public const string Name = "magic-formula";

    public const int ExitOk = 0;
    public const int ExitKept = 1;
    public const int ExitUsage = 2;

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length == 0 || args[0] != "run")
        {
            return Usage(error);
        }

        var settings = new ScreenerSettings();
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--feed-dir" when i + 1 < args.Length:
                    settings = settings with { FeedDirectory = args[++i] };
                    break;
                case "--report-dir" when i + 1 < args.Length:
                    settings = settings with { ReportDirectory = args[++i] };
                    break;
                case "--force":
                    settings = settings with { Force = true };
                    break;
                default:
                    return Usage(error);
            }
        }

        using var http = new PoliteHttp();
        var run = new ScreenerRun(settings, new HttpScreenerSources(http), TimeProvider.System, output);
        ScreenerResult result;
        try
        {
            result = await run.RunAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            output.WriteLine($"stonk-magic-formula: failed ({ex.GetType().Name}: {ex.Message}); the feed in place stays. The trading worker is not affected.");
            return ExitKept;
        }

        var requests = string.Join(", ", http.Counts.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => $"{kv.Key} {kv.Value.Requests} ({kv.Value.Failures} failed)"));
        if (requests.Length > 0)
        {
            output.WriteLine($"stonk-magic-formula: requests: {requests}.");
        }

        if (result.Outcome is ScreenerOutcome.Published or ScreenerOutcome.KeptBadDay)
        {
            try
            {
                var report = await ReportWriter.WriteAsync(result, settings.ReportDirectory, ct).ConfigureAwait(false);
                result = result with { ReportPath = report };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                output.WriteLine($"stonk-magic-formula: could not write the report into {settings.ReportDirectory} ({ex.Message}).");
            }
        }

        // The reasons are sentences of their own; the line adds its own full stop.
        var reason = result.Reason.TrimEnd('.', ' ');
        var c = result.Coverage;
        var coverage = c is null
            ? ""
            : $" Sources answered for WiseReport {c.WiseReport}/{c.Candidates}, Daum {c.DaumQuote}/{c.Candidates}, Yahoo {c.YahooAny}/{c.Candidates}.";
        switch (result.Outcome)
        {
            case ScreenerOutcome.Published:
                output.WriteLine($"stonk-magic-formula: published {result.FeedPath} for {result.Date:yyyy-MM-dd}: {reason}.{coverage}");
                return ExitOk;
            case ScreenerOutcome.KeptNotTradingDay:
            case ScreenerOutcome.KeptTooEarly:
                output.WriteLine($"stonk-magic-formula: nothing to do: {reason}. The feed in place stays.");
                return ExitOk;
            default:
                output.WriteLine($"stonk-magic-formula: kept the feed in place (bad day): {reason}.{coverage} The trading worker is not affected.");
                return ExitKept;
        }
    }

    private static int Usage(TextWriter error)
    {
        error.WriteLine("usage: magic-formula run [--feed-dir DIR] [--report-dir DIR] [--force]");
        return ExitUsage;
    }
}
