namespace Stonk.Broker.Kis;

public interface IKisTokenManager
{
    Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default);

    void InvalidateToken();
}
