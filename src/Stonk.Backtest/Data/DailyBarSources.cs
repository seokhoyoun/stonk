using System.Globalization;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Backtest.Data;

/// <summary>
/// The research PC's daily bars of one day (docs/daily-bar-format.md, docs/holding-period.md 5.7): the regular-session
/// bars. data.go.kr's daily bars written by <c>mf-history daily-bars</c> (<c>derived/daily/YYYY-MM-DD.csv</c>,
/// delisted symbols included) where the day has them, otherwise the day's regular-session minute bars folded into one
/// bar. The server's Toss daily bars (<c>&lt;data&gt;/YYYY-MM-DD/daily.csv</c>) are read by <see cref="Toss"/> only:
/// their close reflects trades after the regular session, so it is not the regular-session close (issue #85).
/// Prices are as they traded (not adjusted).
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

        if (content is not null)
        {
            LongHistory.SyntheticDelisted.Refuse(content.Source, path);
        }

        return content;
    }

    /// <summary>The data.go.kr daily-bar file of the day, or <c>null</c>.</summary>
    public DailyBarFileContent? DataGo(DateOnly date) => _dataGo?.TryRead(date);

    /// <summary>
    /// Every symbol's regular-session bar of the day: data.go.kr's where the day has one; on a day data.go.kr does
    /// not have yet, the day's regular-session minute bars folded into one bar (<see cref="DailyBarFile.SourceMinuteBars"/>).
    /// The Toss daily close is not used: it reflects trades after the regular session (issue #85).
    /// </summary>
    public IReadOnlyDictionary<string, (DailyBar Bar, string Source)> Read(DateOnly date)
    {
        var bars = new Dictionary<string, (DailyBar, string)>(StringComparer.Ordinal);
        if (DataGo(date) is { } dataGo && dataGo.Bars.Count > 0)
        {
            foreach (var bar in dataGo.Bars)
            {
                bars.TryAdd(bar.Symbol, (bar, dataGo.Source));
            }

            return bars;
        }

        foreach (var bar in FromMinutes(date))
        {
            bars[bar.Symbol] = (bar, DailyBarFile.SourceMinuteBars);
        }

        return bars;
    }

    /// <summary>The day's minute bars of every symbol (the folder <c>import-days</c> fills) as one daily bar each.</summary>
    public IReadOnlyList<DailyBar> FromMinutes(DateOnly date)
    {
        var result = new List<DailyBar>();
        if (_minuteData is null || !Directory.Exists(_minuteData))
        {
            return result;
        }

        var store = new MinuteBarStore(_minuteData);
        foreach (var symbol in store.ListSymbols(date))
        {
            var content = store.TryRead(date, symbol);
            if (content is null || content.Bars.Count == 0)
            {
                continue;
            }

            var minutes = content.Bars.OrderBy(m => m.Time).ToList();
            result.Add(new DailyBar(
                symbol,
                date,
                minutes[0].Open,
                minutes.Max(m => m.High),
                minutes.Min(m => m.Low),
                minutes[^1].Close,
                minutes.Sum(m => m.Volume)));
        }

        return result;
    }

    /// <summary>Where <c>import-days</c> leaves a day's Toss daily bars.</summary>
    public static string TossPath(string minuteData, DateOnly date) =>
        Path.Combine(minuteData, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), DailyBarFile.DayFolderFileName);
}
