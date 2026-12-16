using Stonk.Core.Models;

namespace Stonk.Core.Interfaces;

public interface IBrokerClient
{
    Task<StockQuote> GetCurrentPriceAsync(string symbol, CancellationToken cancellationToken = default);

    Task<AccountBalance> GetAccountBalanceAsync(CancellationToken cancellationToken = default);

    Task<OrderResult> PlaceOrderAsync(OrderRequest request, CancellationToken cancellationToken = default);
}
