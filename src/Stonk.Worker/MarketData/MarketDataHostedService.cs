using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Stonk.Worker.MarketData;

/// <summary>
/// Runs <see cref="MarketDataService"/> on its own task, next to the trading loop.
/// Nothing that goes wrong here may end the process: every error is logged and
/// the loop goes on.
/// </summary>
public sealed class MarketDataHostedService : BackgroundService
{
    private readonly MarketDataService _service;
    private readonly MarketDataOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<MarketDataHostedService> _logger;

    public MarketDataHostedService(
        MarketDataService service,
        IOptions<MarketDataOptions> options,
        TimeProvider timeProvider,
        ILogger<MarketDataHostedService> logger)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the host finish starting (and the trading loop start) before any disk work.
        await Task.Yield();

        if (!_options.Enabled)
        {
            _logger.LogInformation("Market data recording is off (MarketData:Enabled=false).");
            return;
        }

        var idle = TimeSpan.FromSeconds(Math.Max(1, _options.IdleSeconds));
        var betweenFetches = TimeSpan.FromMilliseconds(Math.Max(0, _options.FetchPauseMilliseconds));
        while (!stoppingToken.IsCancellationRequested)
        {
            var worked = false;
            try
            {
                worked = await _service.TickAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error while recording market data. Continuing; the trading loop is not affected.");
            }

            try
            {
                // After a fetch the next one follows after a short pause: these are never urgent.
                await Task.Delay(worked ? betweenFetches : idle, _timeProvider, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
