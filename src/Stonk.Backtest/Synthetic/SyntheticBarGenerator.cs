using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Backtest.Synthetic;

public sealed record SyntheticDataSettings
{
    public required int Seed { get; init; }

    public required IReadOnlyList<string> Symbols { get; init; }

    /// <summary>First calendar date; weekends are skipped.</summary>
    public required DateOnly From { get; init; }

    /// <summary>Number of weekdays to generate.</summary>
    public required int Days { get; init; }
}

/// <summary>
/// Makes up minute bars: a seeded random walk on the KRX tick grid. The files are
/// stamped <c>source=synthetic</c>.
///
/// THE PRICES ARE NOISE. A return measured on them says nothing about any rule;
/// the data exists only to check that the tooling runs. The same settings always
/// give the same files (the generator uses <see cref="Random"/> with a fixed seed).
/// </summary>
public static class SyntheticBarGenerator
{
    private static readonly decimal[] StartPrices = [1_500m, 3_200m, 8_700m, 31_500m, 74_300m, 248_000m, 612_000m];

    private static readonly TimeOnly SessionOpen = new(9, 0);
    private static readonly TimeOnly ContinuousEnd = new(15, 20);
    private static readonly TimeOnly ClosingPrint = new(15, 30);

    /// <summary>Generates the bars, keyed by date then symbol.</summary>
    public static IReadOnlyList<(DateOnly Date, string Symbol, IReadOnlyList<MinuteBar> Bars)> Generate(SyntheticDataSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(settings.Days);
        if (settings.Symbols.Count == 0)
        {
            throw new ArgumentException("At least one symbol is needed.", nameof(settings));
        }

        var invalid = settings.Symbols.FirstOrDefault(s => !MinuteBarFile.IsValidSymbol(s));
        if (invalid is not null)
        {
            throw new ArgumentException($"'{invalid}' is not a 6-character KRX stock code.", nameof(settings));
        }

        var result = new List<(DateOnly, string, IReadOnlyList<MinuteBar>)>();
        for (var s = 0; s < settings.Symbols.Count; s++)
        {
            var symbol = settings.Symbols[s];

            // One independent stream per symbol, so adding a symbol does not change the others.
            var random = new Random(unchecked(settings.Seed * 31 + StableHash(symbol)));
            var price = StartPrices[random.Next(StartPrices.Length)];

            var date = settings.From;
            for (var generated = 0; generated < settings.Days; date = date.AddDays(1))
            {
                if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                {
                    continue;
                }

                generated++;
                var bars = new List<MinuteBar>();
                for (var time = SessionOpen; time < ContinuousEnd; time = time.AddMinutes(1))
                {
                    var bar = NextBar(random, symbol, date, time, ref price);

                    // About one minute in fifty has no trade: no row for it.
                    if (random.Next(50) != 0)
                    {
                        bars.Add(bar);
                    }
                }

                bars.Add(NextBar(random, symbol, date, ClosingPrint, ref price));
                result.Add((date, symbol, bars.AsReadOnly()));
            }
        }

        return result
            .OrderBy(r => r.Item1)
            .ThenBy(r => r.Item2, StringComparer.Ordinal)
            .ToList()
            .AsReadOnly();
    }

    /// <summary>Generates the bars and writes them under <paramref name="store"/>. Returns the number of files.</summary>
    public static int WriteTo(MinuteBarStore store, SyntheticDataSettings settings)
    {
        ArgumentNullException.ThrowIfNull(store);
        var files = Generate(settings);
        foreach (var (date, symbol, bars) in files)
        {
            store.Write(date, symbol, MinuteBarFile.SourceSynthetic, bars);
        }

        return files.Count;
    }

    private static MinuteBar NextBar(Random random, string symbol, DateOnly date, TimeOnly time, ref decimal price)
    {
        // Small steps: about one tick a minute, a few percent over a day.
        var open = random.Next(4) == 0 ? Move(price, random.Next(-1, 2)) : price;
        var close = Move(open, random.Next(-1, 2));
        var high = Move(Math.Max(open, close), random.Next(0, 2));
        var low = Move(Math.Min(open, close), -random.Next(0, 2));
        var volume = 1L + random.Next(1, 4000);
        price = close;
        return new MinuteBar(symbol, date, time, open, high, low, close, volume);
    }

    private static decimal Move(decimal price, int ticks) => ticks >= 0
        ? KrxTickSize.StepUp(price, ticks)
        : KrxTickSize.StepDown(price, -ticks);

    // string.GetHashCode differs per process; this one does not.
    private static int StableHash(string text)
    {
        var hash = 17;
        foreach (var c in text)
        {
            hash = unchecked(hash * 31 + c);
        }

        return hash;
    }
}
