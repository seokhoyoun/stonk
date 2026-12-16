using System.Collections.Concurrent;

namespace Stonk.Tests.TestDoubles;

public sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;
    private readonly ConcurrentQueue<CapturedRequest> _requests = new();
    private int _callCount;

    public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
    {
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
    }

    public int CallCount => Volatile.Read(ref _callCount);

    public IReadOnlyList<CapturedRequest> Requests => _requests.ToArray();

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _callCount);

        string? body = null;
        if (request.Content is not null)
        {
            body = await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }

        var headers = request.Headers.ToDictionary(
            kvp => kvp.Key,
            kvp => string.Join(",", kvp.Value),
            StringComparer.OrdinalIgnoreCase);

        _requests.Enqueue(new CapturedRequest(request.Method, request.RequestUri!, headers, body));

        return await _handler(request, cancellationToken).ConfigureAwait(false);
    }

    public sealed record CapturedRequest(
        HttpMethod Method,
        Uri RequestUri,
        IReadOnlyDictionary<string, string> Headers,
        string? Body);
}
