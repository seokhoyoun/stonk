namespace Stonk.Core.Feeds;

public sealed class MagicFormulaFeedOptions
{
    public const string SectionName = "MalphiteFeed";
    public const string FeedPathEnvironmentVariable = "MALPHITE_FEED_PATH";
    public const string DefaultFeedFilePath = "/home/hatch/shared/stonk-feeds/magic-formula/latest.json";

    /// <summary>Enables loading the active watch universe from Malphite's Magic Formula feed.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Path to Malphite's latest Magic Formula JSON feed file.</summary>
    public string FeedFilePath { get; set; } = DefaultFeedFilePath;

    /// <summary>Maximum number of top-ranked symbols to select for watching and strategy input.</summary>
    public int TopN { get; set; } = 30;

    /// <summary>Maximum calendar days allowed between current KST date and feed asOfDate before logging a warning.</summary>
    public int MaxStaleDays { get; set; } = 5;
}
