using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Stonk.Core.MarketData;

namespace Stonk.Backtest.LongHistory;

/// <summary>One line of a manual factor file: a base-price factor a person confirmed that the automatic table missed.</summary>
/// <param name="Line">The line number in the file (for errors).</param>
public sealed record ManualFactor(string Symbol, DateOnly Date, decimal Factor, PriceAdjustmentKind Kind, int Line);

/// <summary>
/// The manual factor file <c>long-daily build --manual-factors</c> reads (docs/long-history.md 5.3, docs/daily-base-search.md
/// D1): UTF-8 CSV with the header <see cref="Header"/>, one confirmed base-price factor per line. The build fills the
/// previous day and close from the folder's own bars, writes the row into <c>factors.csv</c> with the flag
/// <see cref="Flag"/> (in place of an automatic row of the same symbol and day) and uses it in the gap check and the
/// part B comparison. The file holds no prices. Any problem refuses the whole file.
/// </summary>
public static partial class ManualFactorFile
{
    public const string Header = "symbol,date,factor,kind,note";

    /// <summary>The <c>flags</c> mark of a row from this file.</summary>
    public const string Flag = "manual";

    /// <summary>The smallest factor accepted (a 100:1 merge).</summary>
    public const decimal MinFactor = 0.01m;

    /// <summary>The largest factor accepted (a 1:100 split, read backwards).</summary>
    public const decimal MaxFactor = 100m;

    public static IReadOnlyList<ManualFactor> Read(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var bytes = File.ReadAllBytes(path);
        string text;
        try
        {
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException($"{path}: not UTF-8.");
        }

        return Parse(text, path);
    }

    /// <summary>
    /// Reads every line and checks it: the header; a 6-character code; a <c>yyyy-MM-dd</c> date within the long-daily folder
    /// (<see cref="LongHistoryRules.GateFrom"/> ~ <see cref="LongHistoryRules.LongDailyTo"/>); a factor within
    /// <see cref="MinFactor"/> ~ <see cref="MaxFactor"/> and more than <see cref="LongDailyBuild.RatioTolerance"/> away from
    /// 1; a kind of <c>split-merge</c>, <c>rights</c>, <c>relisting</c>, <c>other</c> or empty (then split-merge near a
    /// common ratio, else rights below 1 and other above); no (code, date) twice. The note (everything after the fourth
    /// comma) is for people only. Blank lines are skipped.
    /// </summary>
    public static IReadOnlyList<ManualFactor> Parse(string text, string source)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = text.TrimStart('﻿').Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (lines[0] != Header)
        {
            throw new InvalidDataException($"{source}:1: the first line must be '{Header}'.");
        }

        var rows = new List<ManualFactor>();
        var problems = new List<string>();
        var seen = new Dictionary<(string, DateOnly), int>();
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            var number = i + 1;
            if (line.Trim().Length == 0)
            {
                continue;
            }

            var cells = line.Split(',', 5);
            if (cells.Length < 4)
            {
                problems.Add($"{source}:{number}: expected symbol,date,factor,kind[,note].");
                continue;
            }

            var symbol = cells[0].Trim();
            if (!SymbolRegex().IsMatch(symbol))
            {
                problems.Add($"{source}:{number}: '{symbol}' is not a 6-character code.");
                continue;
            }

            if (!DateOnly.TryParseExact(cells[1].Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                problems.Add($"{source}:{number}: '{cells[1]}' is not a yyyy-MM-dd date.");
                continue;
            }

            if (date < LongHistoryRules.GateFrom || date > LongHistoryRules.LongDailyTo)
            {
                problems.Add($"{source}:{number}: {date:yyyy-MM-dd} is outside {LongHistoryRules.GateFrom:yyyy-MM-dd} ~ {LongHistoryRules.LongDailyTo:yyyy-MM-dd}.");
                continue;
            }

            if (!decimal.TryParse(cells[2].Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var factor))
            {
                problems.Add($"{source}:{number}: '{cells[2]}' is not a number.");
                continue;
            }

            if (factor < MinFactor || factor > MaxFactor || Math.Abs(factor - 1m) <= LongDailyBuild.RatioTolerance)
            {
                problems.Add($"{source}:{number}: factor {cells[2].Trim()} is outside {MinFactor} ~ {MaxFactor} or within {LongDailyBuild.RatioTolerance:P1} of 1.");
                continue;
            }

            var kindText = cells[3].Trim();
            PriceAdjustmentKind kind;
            if (kindText.Length == 0)
            {
                kind = LongDailyBuild.NearestCommon(factor).Distance <= LongDailyBuild.SnapTolerance ? PriceAdjustmentKind.SplitMerge
                    : factor < 1m ? PriceAdjustmentKind.Rights
                    : PriceAdjustmentKind.Other;
            }
            else if (PriceAdjustmentFile.ParseKind(kindText) is { } parsed and not PriceAdjustmentKind.CashDividend)
            {
                kind = parsed;
            }
            else
            {
                problems.Add($"{source}:{number}: kind '{kindText}' is not split-merge, rights, relisting, other or empty.");
                continue;
            }

            if (seen.TryGetValue((symbol, date), out var first))
            {
                problems.Add($"{source}:{number}: {symbol} {date:yyyy-MM-dd} is already on line {first}.");
                continue;
            }

            seen[(symbol, date)] = number;
            rows.Add(new ManualFactor(symbol, date, PriceAdjustmentFile.RoundFactor(factor), kind, number));
        }

        if (problems.Count > 0)
        {
            throw new InvalidDataException(
                $"The manual factor file has {problems.Count} problem(s); nothing was read:\n" + string.Join('\n', problems.Take(20)));
        }

        return rows;
    }

    [GeneratedRegex("^[0-9][0-9A-Z]{5}$", RegexOptions.CultureInvariant)]
    private static partial Regex SymbolRegex();
}
