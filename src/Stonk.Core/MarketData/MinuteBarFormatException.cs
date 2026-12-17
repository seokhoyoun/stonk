namespace Stonk.Core.MarketData;

/// <summary>Thrown when a minute-bar file does not follow docs/minute-bar-format.md.</summary>
public sealed class MinuteBarFormatException : Exception
{
    public MinuteBarFormatException(string message, string? path = null, int? lineNumber = null)
        : base(BuildMessage(message, path, lineNumber))
    {
        FilePath = path;
        LineNumber = lineNumber;
    }

    public string? FilePath { get; }

    public int? LineNumber { get; }

    private static string BuildMessage(string message, string? path, int? lineNumber)
    {
        var where = path is null ? "minute-bar data" : $"minute-bar file '{path}'";
        return lineNumber is null ? $"{where}: {message}" : $"{where}, line {lineNumber}: {message}";
    }
}
