using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Stonk.Worker.Status;

/// <summary>
/// The encrypted status file: PBKDF2-HMAC-SHA256 turns the passphrase into a 256-bit
/// key, AES-256-GCM encrypts the snapshot. A fresh random salt and nonce every time.
/// The browser's WebCrypto undoes exactly this (site/status-crypto.js); the format is
/// in docs/dashboard.md. Nothing outside the ciphertext says anything about the server.
/// </summary>
public static class StatusEncryption
{
    public const string Format = "stonk-status-encrypted";
    public const int Version = 1;
    public const string KdfName = "PBKDF2-SHA256";
    public const string CipherName = "AES-256-GCM";

    /// <summary>PBKDF2 rounds. The page accepts 100,000 to 10,000,000.</summary>
    public const int Iterations = 600_000;

    public const int SaltBytes = 16;
    public const int NonceBytes = 12;
    public const int TagBytes = 16;
    public const int KeyBytes = 32;

    /// <summary>Bound to the ciphertext as additional data, so a file of another kind never decrypts as this one.</summary>
    public const string AssociatedData = "stonk-status/v1";

    private static readonly JsonSerializerOptions EnvelopeJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    /// <summary>The file as it is written and published. Every field is public.</summary>
    public sealed record Envelope(
        string Format,
        int Version,
        string Kdf,
        int Iterations,
        string Salt,
        string Cipher,
        string Nonce,
        string Data);

    /// <summary>Encrypts <paramref name="plaintext"/> and returns the envelope's JSON text.</summary>
    public static string Encrypt(ReadOnlySpan<byte> plaintext, string passphrase, int iterations = Iterations)
    {
        ArgumentException.ThrowIfNullOrEmpty(passphrase);
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var key = DeriveKey(passphrase, salt, iterations);
        try
        {
            var sealedBytes = new byte[plaintext.Length + TagBytes];
            using (var aes = new AesGcm(key, TagBytes))
            {
                // WebCrypto expects the tag after the ciphertext, as one buffer.
                aes.Encrypt(nonce, plaintext, sealedBytes.AsSpan(0, plaintext.Length), sealedBytes.AsSpan(plaintext.Length), Encoding.UTF8.GetBytes(AssociatedData));
            }

            var envelope = new Envelope(
                Format, Version, KdfName, iterations, Convert.ToBase64String(salt), CipherName, Convert.ToBase64String(nonce), Convert.ToBase64String(sealedBytes));
            return JsonSerializer.Serialize(envelope, EnvelopeJson) + "\n";
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// Decrypts an envelope (for tests and checks on the server). Throws
    /// <see cref="CryptographicException"/> for a wrong passphrase or a changed file,
    /// <see cref="FormatException"/> for something that is not an envelope.
    /// </summary>
    public static byte[] Decrypt(string envelopeJson, string passphrase)
    {
        ArgumentNullException.ThrowIfNull(envelopeJson);
        ArgumentNullException.ThrowIfNull(passphrase);
        Envelope envelope;
        byte[] salt, nonce, data;
        try
        {
            envelope = JsonSerializer.Deserialize<Envelope>(envelopeJson, EnvelopeJson) ?? throw new FormatException("empty");
            if (envelope.Format != Format || envelope.Version != Version || envelope.Kdf != KdfName || envelope.Cipher != CipherName
                || envelope.Iterations is < 100_000 or > 10_000_000)
            {
                throw new FormatException("not a stonk status envelope of a known version");
            }

            salt = Convert.FromBase64String(envelope.Salt);
            nonce = Convert.FromBase64String(envelope.Nonce);
            data = Convert.FromBase64String(envelope.Data);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentNullException or NullReferenceException)
        {
            throw new FormatException("not a stonk status envelope", ex);
        }

        if (nonce.Length != NonceBytes || salt.Length < SaltBytes || data.Length < TagBytes)
        {
            throw new FormatException("the envelope's salt, nonce or data has the wrong length");
        }

        var key = DeriveKey(passphrase, salt, envelope.Iterations);
        try
        {
            var plaintext = new byte[data.Length - TagBytes];
            using var aes = new AesGcm(key, TagBytes);
            aes.Decrypt(nonce, data.AsSpan(0, plaintext.Length), data.AsSpan(plaintext.Length), plaintext, Encoding.UTF8.GetBytes(AssociatedData));
            return plaintext;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>The page normalizes the passphrase the same way (NFC), so a Korean passphrase typed on another device still matches.</summary>
    private static byte[] DeriveKey(string passphrase, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase.Normalize(NormalizationForm.FormC)), salt, iterations, HashAlgorithmName.SHA256, KeyBytes);
}
