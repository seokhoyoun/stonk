using Stonk.Core.Models;

namespace Stonk.Core.Interfaces;

public interface IBrokerClient
{
    Task<StockQuote> GetCurrentPriceAsync(string symbol, CancellationToken cancellationToken = default);

    /// <summary>
    /// The latest prices of several symbols in as few broker calls as the broker allows.
    /// The result holds one quote per symbol the broker answered for.
    /// </summary>
    Task<IReadOnlyList<StockQuote>> GetCurrentPricesAsync(
        IReadOnlyList<string> symbols,
        CancellationToken cancellationToken = default);

    Task<AccountBalance> GetAccountBalanceAsync(CancellationToken cancellationToken = default);

    Task<OrderResult> PlaceOrderAsync(OrderRequest request, CancellationToken cancellationToken = default);
}
