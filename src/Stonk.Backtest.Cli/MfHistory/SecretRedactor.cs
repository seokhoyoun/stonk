using System.Text;
using System.Text.RegularExpressions;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// Keeps the API keys out of everything the mf-history commands write: it replaces the keys read for
/// this run (also as they look URL-encoded in a query string), and anything after <c>crtfc_key=</c> (DART)
/// or <c>serviceKey=</c> (data.go.kr), which put the key in the query string, with <see cref="Mask"/>.
/// Requests are never logged whole in the first place; this is the net under that.
/// </summary>
public sealed partial class SecretRedactor
{
    public const string Mask = "[가림]";

    private readonly string[] _secrets;

    public SecretRedactor(IEnumerable<string?> secrets)
    {
        // Longest first, so a key that contains another is masked whole.
        _secrets = secrets
            .Where(s => !string.IsNullOrEmpty(s))
            .SelectMany(s => new[] { s!, Uri.EscapeDataString(s!) })
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(s => s.Length)
            .ToArray();
    }

    public string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        foreach (var secret in _secrets)
        {
            text = text.Replace(secret, Mask, StringComparison.Ordinal);
        }

        return KeyInQuery().Replace(text, "$1" + Mask);
    }

    /// <summary>True if the bytes about to be written hold one of the keys (as UTF-8 text).</summary>
    public bool Contains(ReadOnlySpan<byte> bytes)
    {
        foreach (var secret in _secrets)
        {
            if (bytes.IndexOf(Encoding.UTF8.GetBytes(secret)) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"((?:crtfc_key|serviceKey)=)[^&\s""'<>]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KeyInQuery();
}

/// <summary>
/// A writer that passes text on line by line, after <see cref="SecretRedactor.Redact"/>. Whole lines
/// are redacted, so a key written in pieces is still caught.
/// </summary>
public sealed class RedactingTextWriter(TextWriter inner, SecretRedactor redactor) : TextWriter
{
    private readonly StringBuilder _line = new();

    public override Encoding Encoding => inner.Encoding;

    public override void Write(char value)
    {
        if (value == '\n')
        {
            var line = _line.ToString();
            _line.Clear();
            inner.Write(redactor.Redact(line) + "\n");
            return;
        }

        _line.Append(value);
    }

    public override void Write(string? value)
    {
        if (value is null)
        {
            return;
        }

        foreach (var c in value)
        {
            Write(c);
        }
    }

    public override void Write(char[] buffer, int index, int count)
    {
        for (var i = 0; i < count; i++)
        {
            Write(buffer[index + i]);
        }
    }

    public override void Flush()
    {
        if (_line.Length > 0)
        {
            inner.Write(redactor.Redact(_line.ToString()));
            _line.Clear();
        }

        inner.Flush();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Flush();
        }

        base.Dispose(disposing);
    }
}
