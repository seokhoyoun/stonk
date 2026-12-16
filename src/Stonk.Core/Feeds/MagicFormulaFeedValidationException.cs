namespace Stonk.Core.Feeds;

public sealed class MagicFormulaFeedValidationException : Exception
{
    public IReadOnlyList<string> Errors { get; }

    public string? FeedFilePath { get; }

    public MagicFormulaFeedValidationException(
        string message,
        string? feedFilePath = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Errors = [message];
        FeedFilePath = feedFilePath;
    }

    public MagicFormulaFeedValidationException(
        IReadOnlyList<string> errors,
        string? feedFilePath = null,
        Exception? innerException = null)
        : base(BuildMessage(errors, feedFilePath), innerException)
    {
        Errors = errors is { Count: > 0 } ? errors : ["Unknown Magic Formula feed validation error."];
        FeedFilePath = feedFilePath;
    }

    private static string BuildMessage(IReadOnlyList<string> errors, string? feedFilePath)
    {
        var target = string.IsNullOrWhiteSpace(feedFilePath)
            ? "Magic Formula feed"
            : $"Magic Formula feed '{feedFilePath}'";

        if (errors is null || errors.Count == 0)
        {
            return $"{target} failed validation.";
        }

        return $"{target} failed validation with {errors.Count} error(s): {string.Join("; ", errors)}";
    }
}
