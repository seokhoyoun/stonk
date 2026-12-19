using System.Globalization;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Backtest.Data;

/// <summary>
/// The research PC's daily bars of one day (docs/daily-bar-format.md, docs/holding-period.md 5.7): the server's
/// Toss daily bars where the day's archive brought them (<c>&lt;data&gt;/YYYY-MM-DD/daily.csv</c>), and for every
/// other symbol and day the data.go.kr daily bars written by <c>mf-history daily-bars</c>
/// (<c>derived/daily/YYYY-MM-DD.csv</c>, delisted symbols included). Per symbol, the server's bar wins: the
/// check runs on what the server sees in live trading. Prices are as they traded (not adjusted).
/// </summary>
public sealed class DailyBarSources
{
    private readonly string? _minuteData;
    private readonly DailyBarStore? _dataGo;

    /// <param name="minuteData">The price folder <c>import-days</c> fills, or <c>null</c>.</param>
    /// <param name="dataGoDaily">The folder of data.go.kr daily-bar files, or <c>null</c>.</param>
    public DailyBarSources(string? minuteData, string? dataGoDaily)
    {
        _minuteData = minuteData;
        _dataGo = dataGoDaily is null ? null : new DailyBarStore(dataGoDaily, DailyBarFile.SourceDataGoKr);
    }

    /// <summary>The server's daily-bar file of the day, as <c>import-days</c> left it, or <c>null</c>.</summary>
    public DailyBarFileContent? Toss(DateOnly date)
    {
        if (_minuteData is null)
        {
            return null;
        }

        var path = TossPath(_minuteData, date);
        var content = DailyBarFile.TryRead(path);
        if (content is not null && content.Date != date)
        {
            throw new FormatException($"{path}: the file says date={content.Date:yyyy-MM-dd}, but its folder is {date:yyyy-MM-dd}.");
        }

        return content;
    }

    /// <summary>The data.go.kr daily-bar file of the day, or <c>null</c>.</summary>
    public DailyBarFileContent? DataGo(DateOnly date) => _dataGo?.TryRead(date);

    /// <summary>Every symbol's bar of the day: the server's where it has one, data.go.kr's otherwise.</summary>
    public IReadOnlyDictionary<string, (DailyBar Bar, string Source)> Read(DateOnly date)
    {
        var bars = new Dictionary<string, (DailyBar, string)>(StringComparer.Ordinal);
        if (Toss(date) is { } toss)
        {
            foreach (var bar in toss.Bars)
            {
                bars[bar.Symbol] = (bar, toss.Source);
            }
        }

        if (DataGo(date) is { } dataGo)
        {
            foreach (var bar in dataGo.Bars)
            {
                bars.TryAdd(bar.Symbol, (bar, dataGo.Source));
            }
        }

        return bars;
    }

    /// <summary>Where <c>import-days</c> leaves a day's Toss daily bars.</summary>
    public static string TossPath(string minuteData, DateOnly date) =>
        Path.Combine(minuteData, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), DailyBarFile.DayFolderFileName);
}
