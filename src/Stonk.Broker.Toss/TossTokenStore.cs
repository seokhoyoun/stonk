using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Stonk.Broker.Toss;

/// <summary>An access token as kept in the shared file.</summary>
/// <param name="ClientFingerprint">
/// A short hash of the client id the token was issued for, so that a token of
/// another key (after the key was rotated) is not used. It is not the client id.
/// </param>
public sealed record TossStoredToken(
    string AccessToken,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt,
    string ClientFingerprint);

/// <summary>
/// The one file through which every process on a server shares the Toss access
/// token, and the lock under which a new token is issued.
///
/// The API allows a single valid token per client: issuing a new one revokes the
/// one before at once. The worker, the worker's own <c>market-data</c> and
/// <c>broker</c> commands, and anything else on the server must therefore use
/// the same token, and no two of them may issue at the same time.
///
/// The file holds a secret. It is written through a temporary file with owner-only
/// permissions (0600), in a folder that is owner-only (0700).
/// </summary>
public sealed class TossTokenStore
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan LockRetry = TimeSpan.FromMilliseconds(50);

    private readonly string _path;

    public TossTokenStore(string tokenFilePath)
    {
        _path = tokenFilePath ?? string.Empty;
    }

    public string Path => _path;

    public static string Fingerprint(string clientId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(clientId ?? string.Empty)))[..16];

    /// <summary>
    /// Makes sure the folder exists and is writable. Returns a description of the
    /// problem, or <c>null</c> when the store is usable. Never throws. The folder's
    /// parent is never created: where it does not exist (a machine that is not an
    /// installed server) nothing is created anywhere and the token stays in memory.
    /// </summary>
    public string? TryPrepare()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_path))
            {
                return "Toss:TokenFilePath is empty.";
            }

            var directory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_path));
            var parent = directory is null ? null : System.IO.Path.GetDirectoryName(directory);
            if (directory is null || parent is null || !Directory.Exists(parent))
            {
                return "the parent of the token folder does not exist.";
            }

            if (!Directory.Exists(directory))
            {
                if (OperatingSystem.IsWindows())
                {
                    Directory.CreateDirectory(directory);
                }
                else
                {
                    Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }

            var probe = System.IO.Path.Combine(directory, $".write-test-{Guid.NewGuid():N}");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return $"the token folder cannot be written ({ex.GetType().Name}).";
        }
    }

    /// <summary>The token in the file, or <c>null</c> when there is none or it cannot be read.</summary>
    public TossStoredToken? Read()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return null;
            }

            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var token = JsonSerializer.Deserialize<TossStoredToken>(stream);
            return token is null || string.IsNullOrWhiteSpace(token.AccessToken) ? null : token;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Replaces the file with <paramref name="token"/>; a reader never sees half of it.</summary>
    public void Write(TossStoredToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        var directory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_path))!;
        var temporary = System.IO.Path.Combine(directory, $".{System.IO.Path.GetFileName(_path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var stream = new FileStream(temporary, options))
            {
                var bytes = Utf8NoBom.GetBytes(JsonSerializer.Serialize(token));
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    /// <summary>
    /// Takes the lock that guards issuing a token, across processes. Dispose the
    /// result to release it.
    /// </summary>
    public async Task<IDisposable> AcquireLockAsync(TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var lockPath = _path + ".lock";
        var deadline = timeProvider.GetUtcNow() + LockTimeout;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // An exclusive open is the lock: a second process fails to open until it is closed.
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (timeProvider.GetUtcNow() < deadline)
            {
                await Task.Delay(LockRetry, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
