using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Stonk.Backtest.Cli.Colab;

/// <summary>One piece of an upload: where it starts, how long it is, and its "chunk" number (null: the whole file in one request).</summary>
public readonly record struct UploadPiece(long Offset, int Length, int? Chunk);

/// <summary>
/// Moves files between the research PC and the runtime over the runtime's HTTP address (get_runtime's
/// connectionInfo), never through execute_code. Uploads go as base64 JSON to <c>/api/contents/&lt;path&gt;</c>, in
/// pieces under 50 MB (<c>"chunk": 1, 2, …, -1</c>); downloads are a GET of <c>/files/&lt;path&gt;</c>. The proxy token
/// lasts about an hour, so it is fetched again before it runs out and after a 404 (an expired token answers 404).
/// </summary>
public sealed class RuntimeFiles : IRuntimeFileTransfer
{
    /// <summary>Raw bytes per upload request: 24 MiB, which is 32 MiB of base64, well under the 50 MB limit.</summary>
    public const int DefaultChunkBytes = 24 * 1024 * 1024;

    public const int MaxRequestBytes = 50 * 1000 * 1000;

    private readonly HttpClient _http;
    private readonly Func<CancellationToken, Task<ConnectionInfo>> _fetchConnection;
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private ConnectionInfo? _connection;

    public RuntimeFiles(
        HttpClient http,
        Func<CancellationToken, Task<ConnectionInfo>> fetchConnection,
        TimeProvider time,
        Func<TimeSpan, CancellationToken, Task> delay,
        int chunkBytes = DefaultChunkBytes)
    {
        if (chunkBytes <= 0 || (chunkBytes + 2L) / 3 * 4 >= MaxRequestBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkBytes), "조각은 base64로 50MB 미만이어야 합니다.");
        }

        _http = http;
        _fetchConnection = fetchConnection;
        _time = time;
        _delay = delay;
        ChunkBytes = chunkBytes;
    }

    public int ChunkBytes { get; }

    /// <summary>How a file of <paramref name="length"/> bytes is cut. A file that fits goes whole, with no chunk number.</summary>
    public static IReadOnlyList<UploadPiece> PlanPieces(long length, int chunkBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkBytes);
        if (length <= chunkBytes)
        {
            return [new UploadPiece(0, (int)length, null)];
        }

        var pieces = new List<UploadPiece>();
        var count = (int)((length + chunkBytes - 1) / chunkBytes);
        for (var i = 0; i < count; i++)
        {
            var offset = (long)i * chunkBytes;
            var size = (int)Math.Min(chunkBytes, length - offset);
            pieces.Add(new UploadPiece(offset, size, i == count - 1 ? -1 : i + 1));
        }

        return pieces;
    }

    /// <summary>The JSON body of one upload request.</summary>
    public static string PieceBody(ReadOnlySpan<byte> bytes, int? chunk)
    {
        var body = new JsonObject
        {
            ["type"] = "file",
            ["format"] = "base64",
            ["content"] = Convert.ToBase64String(bytes)
        };
        if (chunk is { } c)
        {
            body["chunk"] = c;
        }

        return body.ToJsonString();
    }

    /// <summary>
    /// The runtime path as the proxy wants it: absolute without the leading slash, each part escaped
    /// (<c>/content/a b.txt</c> → <c>content/a%20b.txt</c>).
    /// </summary>
    public static string ProxyPath(string remotePath) =>
        string.Join('/', remotePath.TrimStart('/').Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));

    /// <summary>Uploads a local file. The parent folder must exist on the runtime. Returns the number of requests.</summary>
    public async Task<int> UploadAsync(string localPath, string remotePath, CancellationToken cancellationToken)
    {
        var length = new FileInfo(localPath).Length;
        var pieces = PlanPieces(length, ChunkBytes);
        var buffer = new byte[Math.Max(1, pieces.Max(p => p.Length))];
        await using var file = File.OpenRead(localPath);
        foreach (var piece in pieces)
        {
            file.Seek(piece.Offset, SeekOrigin.Begin);
            await file.ReadExactlyAsync(buffer.AsMemory(0, piece.Length), cancellationToken).ConfigureAwait(false);
            var body = PieceBody(buffer.AsSpan(0, piece.Length), piece.Chunk);
            await SendAsync(
                c => new HttpRequestMessage(HttpMethod.Put, $"{c.Url.TrimEnd('/')}/api/contents/{ProxyPath(remotePath)}")
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                },
                // A repeated append could double a piece; the caller checks the SHA-256 on the runtime and sends the
                // whole file again if it differs. So only a piece that surely did not arrive (no answer) is repeated here.
                allowNotFoundRetry: true,
                cancellationToken).ConfigureAwait(false);
        }

        return pieces.Count;
    }

    /// <summary>Puts a few bytes in a runtime file in one request (never written to the PC's disk first).</summary>
    public async Task UploadBytesAsync(ReadOnlyMemory<byte> bytes, string remotePath, CancellationToken cancellationToken)
    {
        if (bytes.Length > ChunkBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(bytes), "한 요청에 들어가는 크기만 됩니다.");
        }

        var body = PieceBody(bytes.Span, null);
        using var _ = await SendAsync(
            c => new HttpRequestMessage(HttpMethod.Put, $"{c.Url.TrimEnd('/')}/api/contents/{ProxyPath(remotePath)}")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            },
            allowNotFoundRetry: true,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Downloads a runtime file to <paramref name="localPath"/> (written to a side file first). Returns its size.</summary>
    public async Task<long> DownloadAsync(string remotePath, string localPath, CancellationToken cancellationToken)
    {
        var partial = localPath + ".part";
        using var response = await SendAsync(
            c => new HttpRequestMessage(HttpMethod.Get, $"{c.Url.TrimEnd('/')}/files/{ProxyPath(remotePath)}"),
            allowNotFoundRetry: true,
            cancellationToken).ConfigureAwait(false);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(localPath))!);
        long size;
        await using (var target = File.Create(partial))
        {
            await response.Content.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
            size = target.Length;
        }

        File.Move(partial, localPath, overwrite: true);
        return size;
    }

    private async Task<ConnectionInfo> ConnectionAsync(bool refresh, CancellationToken cancellationToken)
    {
        if (refresh || _connection is null || _connection.ExpireTime - _time.GetUtcNow() < TimeSpan.FromMinutes(5))
        {
            _connection = await _fetchConnection(cancellationToken).ConfigureAwait(false);
        }

        return _connection;
    }

    private async Task<HttpResponseMessage> SendAsync(
        Func<ConnectionInfo, HttpRequestMessage> build,
        bool allowNotFoundRetry,
        CancellationToken cancellationToken)
    {
        var refreshed = false;
        for (var attempt = 1; ; attempt++)
        {
            var connection = await ConnectionAsync(refresh: false, cancellationToken).ConfigureAwait(false);
            HttpResponseMessage response;
            try
            {
                using var request = build(connection);
                request.Headers.TryAddWithoutValidation("X-Colab-Runtime-Proxy-Token", connection.Token);
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < 5 && Retry.Classify(ex, cancellationToken) is not null)
            {
                await _delay(Retry.Backoff(attempt), cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (response.IsSuccessStatusCode)
            {
                return response;
            }

            var status = response.StatusCode;
            response.Dispose();
            if (status == HttpStatusCode.NotFound && allowNotFoundRetry && !refreshed)
            {
                // An expired proxy token answers 404: get a new one and try once more.
                refreshed = true;
                await ConnectionAsync(refresh: true, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (status == HttpStatusCode.NotFound)
            {
                throw new FileNotFoundException("런타임에 파일이 없습니다 (HTTP 404).");
            }

            if (attempt < 5 && (status == HttpStatusCode.TooManyRequests || (int)status >= 500))
            {
                await _delay(Retry.Backoff(attempt), cancellationToken).ConfigureAwait(false);
                continue;
            }

            throw new IOException($"런타임 파일 전송이 실패했습니다 (HTTP {(int)status}).");
        }
    }
}
