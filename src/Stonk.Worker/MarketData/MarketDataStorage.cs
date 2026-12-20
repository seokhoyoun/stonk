using Microsoft.Extensions.Options;
using Stonk.Core.MarketData;

namespace Stonk.Worker.MarketData;

/// <summary>
/// The folders under <see cref="MarketDataOptions.DataDirectory"/>:
/// <c>minute/</c> holds the minute-bar files (docs/minute-bar-format.md) and
/// <c>state/</c> the backfill progress. Only <c>minute/</c> ever goes into a daily bundle.
/// <c>extra/</c> (only with <c>MarketData:ExtraBarsEnabled</c>) holds the bars fetched for the
/// research PC's list until their own archives are confirmed uploaded (<see cref="ExtraBars"/>).
/// <c>daily/</c> (only with <c>MarketData:DailyBarsEnabled</c>) holds the daily bars, one file per day
/// (<see cref="DailyBars"/>, docs/daily-bar-format.md); it has its own window, apart from <c>minute/</c>.
/// Next to it, <c>daily-minute/</c> holds the same days' regular-session bars made from the server's own minute bars and
/// <c>daily-datago/</c> the data.go.kr daily bars a person copies in; the trading side reads the three together
/// (<see cref="RegularDailyBars"/>, issue #85).
/// </summary>
public sealed class MarketDataStorage
{
    public const string MinuteFolder = "minute";
    public const string StateFolder = "state";
    public const string ExtraFolder = "extra";
    public const string DailyFolder = "daily";
    public const string DailyMinuteFolder = "daily-minute";
    public const string DailyDataGoFolder = "daily-datago";
    public const string BasePricesFolder = "base-prices";

    private readonly MarketDataOptions _options;

    public MarketDataStorage(IOptions<MarketDataOptions> options)
    {
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
    }

    public string DataDirectory => _options.DataDirectory;

    public string MinuteDirectory => Path.Combine(_options.DataDirectory, MinuteFolder);

    public string StateDirectory => Path.Combine(_options.DataDirectory, StateFolder);

    /// <summary>Extra bars for the research PC (<see cref="ExtraBars"/>); made only when that is on.</summary>
    public string ExtraDirectory => Path.Combine(_options.DataDirectory, ExtraFolder);

    /// <summary>The daily bars (<see cref="DailyBars"/>); made only when that is on.</summary>
    public string DailyDirectory => Path.Combine(_options.DataDirectory, DailyFolder);

    public DailyBarStore DailyStore => new(DailyDirectory, DailyBarFile.SourceTossDaily);

    /// <summary>The regular-session bars made from the server's minute bars (<see cref="RegularDailyBars"/>).</summary>
    public string DailyMinuteDirectory => Path.Combine(_options.DataDirectory, DailyMinuteFolder);

    public DailyBarStore DailyMinuteStore => new(DailyMinuteDirectory, DailyBarFile.SourceMinuteBars);

    /// <summary>data.go.kr daily bars (the research PC's <c>derived/daily/</c> files), copied in by a person.</summary>
    public string DailyDataGoDirectory => Path.Combine(_options.DataDirectory, DailyDataGoFolder);

    public DailyBarStore DailyDataGoStore => new(DailyDataGoDirectory, DailyBarFile.SourceDataGoKr);

    /// <summary>Morning base-price estimates (<see cref="MorningBasePrices"/>); made only when that is on.</summary>
    public string BasePricesDirectory => Path.Combine(_options.DataDirectory, BasePricesFolder);

    public BasePriceEstimateStore BasePriceStore => new(BasePricesDirectory, BasePriceEstimateFile.SourceTossPriceLimits);

    public MinuteBarStore Store => new(MinuteDirectory);

    /// <summary>
    /// Makes sure the folders exist and can be written. Returns a description of the
    /// problem, or <c>null</c> when the storage is usable. Never throws.
    /// </summary>
    public string? TryPrepare()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_options.DataDirectory))
            {
                return "MarketData:DataDirectory is empty.";
            }

            var full = Path.GetFullPath(_options.DataDirectory);
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(full));

            // The parent is made by whoever installs the server (systemd's StateDirectory),
            // never by the worker: on a machine without it nothing is created anywhere.
            if (parent is null || !Directory.Exists(parent))
            {
                return $"the parent folder of '{_options.DataDirectory}' does not exist.";
            }

            Directory.CreateDirectory(MinuteDirectory);
            Directory.CreateDirectory(StateDirectory);

            var probe = Path.Combine(StateDirectory, $".write-test-{Guid.NewGuid():N}");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return $"'{_options.DataDirectory}' cannot be written ({ex.GetType().Name}: {ex.Message})";
        }
    }

    /// <summary>Free room on the disk holding the data, or <c>null</c> when it cannot be told.</summary>
    public long? TryGetFreeBytes()
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(_options.DataDirectory));
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(Path.GetFullPath(_options.DataDirectory)).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
