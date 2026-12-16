using Stonk.Core.Models;

namespace Stonk.Core.Interfaces;

public interface IMarketDataStream : IAsyncDisposable
{
    Task ConnectAsync(CancellationToken cancellationToken = default);

    Task SubscribeExecutionAsync(string symbol, CancellationToken cancellationToken = default);

    Task UnsubscribeExecutionAsync(string symbol, CancellationToken cancellationToken = default);

    IAsyncEnumerable<MarketTick> ReadTicksAsync(CancellationToken cancellationToken = default);

    Task DisconnectAsync(CancellationToken cancellationToken = default);
}
