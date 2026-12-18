using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Stonk.Worker.MarketData;

/// <summary>
/// Runs <see cref="RecordingOnlyBarPoller"/> on its own task, next to the trading loop.
/// Nothing that goes wrong here may end the process: every error is logged and the loop goes on.
/// </summary>
public sealed class RecordingOnlyBarHostedService : BackgroundService
{
    private readonly RecordingOnlyBarPoller _poller;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<RecordingOnlyBarHostedService> _logger;

    public RecordingOnlyBarHostedService(
        RecordingOnlyBarPoller poller,
        TimeProvider timeProvider,
        ILogger<RecordingOnlyBarHostedService> logger)
    {
        _poller = poller ?? throw new ArgumentNullException(nameof(poller));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the host finish starting (and the trading loop start) first.
        await Task.Yield();

        while (!stoppingToken.IsCancellationRequested)
        {
            var wait = TimeSpan.FromSeconds(5);
            try
            {
                wait = await _poller.StepAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error while recording the recording-only symbols. Continuing; the trading loop is not affected.");
            }

            try
            {
                var bounded = wait < TimeSpan.FromMilliseconds(200) ? TimeSpan.FromMilliseconds(200)
                    : wait > TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : wait;
                await Task.Delay(bounded, _timeProvider, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
