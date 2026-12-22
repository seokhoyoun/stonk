using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Stonk.Backtest.LongHistory;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Tests.LongHistory;

/// <summary>
/// The factor review tables and the manual factor file of <c>long-daily build</c> (docs/daily-base-search.md D1,
/// docs/long-history.md 5.3, stonk#141) on a small made-up market: Toss history from late 2009, KRX files for 2010.
/// <list type="bullet">
/// <item>survivor 0 splits 1:5 on <see cref="SplitInB"/>; Toss's ratio has it but KRX's 대비 does not (a missed factor:
/// "Toss only" and a gap in part B);</item>
/// <item>survivor 1 halves on <see cref="SplitInA"/> and Toss's adjusted prices miss it too (a gap in part A);</item>
/// <item>survivor 2's adjusted prices step by 3% on <see cref="TossOnlyStep"/> with nothing in the raw prices ("Toss
/// only", not a missed factor);</item>
/// <item>a delisted symbol halves three days before its last bar (a gap in its last days, as 정리매매).</item>
/// </list>
/// Every number and code is made up.
/// </summary>
public sealed class FactorReviewTests : IDisposable
{
    private static readonly string[] Survivors = ["100010", "100020", "100030"];
    private const string Delisted = "199990";

    private static readonly DateOnly TossFrom = new(2009, 11, 2);
    private static readonly DateOnly KrxFrom = new(2010, 1, 4);
    private static readonly DateOnly End = new(2010, 12, 31);
    private static readonly DateOnly SplitInA = new(2009, 12, 1);
    private static readonly DateOnly SplitInB = new(2010, 8, 2);
    private static readonly DateOnly TossOnlyStep = new(2010, 4, 1);
    private static readonly DateOnly DelistedDrop = new(2010, 6, 28);
    private static readonly DateOnly DelistedLastBar = new(2010, 6, 30);

    /// <summary>
    /// SHA-256 over the folder's data files (daily/, factors.csv, long-daily.json without the two hashes that depend on the
    /// gzip bytes) of this market built without a manual file, by the code before D1. The build without a manual file must
    /// keep these bytes.
    /// </summary>
    private const string GoldenDataHash = "76ed7c28537a73a32ef847527034dc6aafe3be3016ab1fffc4a917069b008d71";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-factor-review-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static List<DateOnly> Weekdays(DateOnly from, DateOnly to)
    {
        var days = new List<DateOnly>();
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                days.Add(d);
            }
        }

        return days;
    }

    private static decimal Value(int symbol, int i) => Math.Round((decimal)(10_000.0 * (1 + 0.1 * symbol) * Math.Pow(1.001, i)), 0);

    private static DailyBar Bar(string symbol, DateOnly date, decimal price) =>
        new(symbol, date, Math.Round(price * 0.995m, 0), price, Math.Round(price * 0.99m, 0), price, 1_000);

    private static decimal Raw(int s, int i, DateOnly date) => s switch
    {
        0 when date < SplitInB => Value(s, i) * 5m,
        1 when date < SplitInA => Value(s, i) * 2m,
        _ => Value(s, i)
    };

    private static decimal Adjusted(int s, int i, DateOnly date) => s switch
    {
        0 => Value(s, i),
        1 => Raw(s, i, date), // Toss missed survivor 1's halving too
        _ => date < TossOnlyStep ? Math.Round(Value(s, i) * 0.97m, 0) : Value(s, i)
    };

    private static Dictionary<string, string> KrxRow(DailyBar bar, decimal previousClose) => new()
    {
        ["BAS_DD"] = bar.Date.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
        ["ISU_CD"] = bar.Symbol,
        ["TDD_CLSPRC"] = bar.Close.ToString(CultureInfo.InvariantCulture),
        ["CMPPREVDD_PRC"] = (bar.Close - previousClose).ToString(CultureInfo.InvariantCulture),
        ["TDD_OPNPRC"] = bar.Open.ToString(CultureInfo.InvariantCulture),
        ["TDD_HGPRC"] = bar.High.ToString(CultureInfo.InvariantCulture),
        ["TDD_LWPRC"] = bar.Low.ToString(CultureInfo.InvariantCulture),
        ["ACC_TRDVOL"] = bar.Volume.ToString(CultureInfo.InvariantCulture),
        ["LIST_SHRS"] = "1000000"
    };

    private sealed record Inputs(string Bundle, string Krx);

    /// <summary>Writes the Toss bundle and KRX's files (KRX's 대비 always from the last close: it misses the split).</summary>
    private Inputs Write()
    {
        var toss = Path.Combine(_root, "toss-history");
        var days = Weekdays(TossFrom, End);
        var krx = Path.Combine(_root, "krx");
        var krxDays = days.Where(d => d >= KrxFrom).ToDictionary(d => d, _ => new List<Dictionary<string, string>>());
        for (var s = 0; s < Survivors.Length; s++)
        {
            var raw = new List<DailyBar>();
            var adjusted = new List<DailyBar>();
            decimal? last = null;
            for (var i = 0; i < days.Count; i++)
            {
                var bar = Bar(Survivors[s], days[i], Raw(s, i, days[i]));
                raw.Add(bar);
                adjusted.Add(Bar(Survivors[s], days[i], Adjusted(s, i, days[i])));
                if (krxDays.TryGetValue(days[i], out var rows))
                {
                    rows.Add(KrxRow(bar, last ?? bar.Close));
                }

                last = bar.Close;
            }

            DailyHistoryFile.Write(Path.Combine(toss, "raw", Survivors[s] + ".csv"), Survivors[s], false, "toss-daily", raw);
            DailyHistoryFile.Write(Path.Combine(toss, "adjusted", Survivors[s] + ".csv"), Survivors[s], true, "toss-daily", adjusted);
        }

        decimal? lastDelisted = null;
        var k = 0;
        foreach (var date in days.Where(d => d >= KrxFrom && d <= DelistedLastBar))
        {
            var price = date >= DelistedDrop ? Math.Round(Value(3, k) * 0.5m, 0) : Value(3, k);
            var bar = Bar(Delisted, date, price);
            krxDays[date].Add(KrxRow(bar, lastDelisted ?? bar.Close));
            lastDelisted = bar.Close;
            k++;
        }

        foreach (var (date, rows) in krxDays)
        {
            foreach (var (service, list) in new[] { ("stk_bydd_trd", rows), ("ksq_bydd_trd", new List<Dictionary<string, string>>()) })
            {
                var path = Path.Combine(krx, service, date.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".json");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonSerializer.Serialize(new Dictionary<string, object> { ["OutBlock_1"] = list }));
            }
        }

        var bundle = Path.Combine(_root, "toss.tar.gz");
        DailyHistoryBundle.Pack(toss, Survivors, new HashSet<string>(), TossFrom, End, "toss-daily", bundle);
        return new Inputs(bundle, krx);
    }

    /// <summary>The data files of a folder (not toss/, not reports/), with the gzip-dependent hashes taken out of the meta.</summary>
    private static string DataHash(string folder)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/'))
            .Where(f => !f.StartsWith("toss/", StringComparison.Ordinal) && !f.StartsWith("reports/", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();
        foreach (var file in files)
        {
            var bytes = File.ReadAllBytes(Path.Combine(folder, file));
            if (file == LongDailyBuild.MetaFile)
            {
                var meta = JsonNode.Parse(bytes)!.AsObject();
                meta.Remove("tossBundleSha256");
                meta.Remove("dataVersion");
                bytes = Encoding.UTF8.GetBytes(meta.ToJsonString());
            }

            hash.AppendData(Encoding.UTF8.GetBytes(file + "\n"));
            hash.AppendData(bytes);
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    [Fact]
    public void WithoutAManualFile_TheFolderIsTheSameAsBeforeD1()
    {
        var inputs = Write();
        var folder = Path.Combine(_root, "long");

        LongDailyBuild.Build(inputs.Bundle, null, null, folder, null, inputs.Krx);

        Assert.Equal(GoldenDataHash, DataHash(folder));
    }

    [Fact]
    public void WithoutAManualFile_TheReviewTableHasEachCaseWithItsClass_AndTheReportOnlyCounts()
    {
        var inputs = Write();
        var folder = Path.Combine(_root, "long");

        var result = LongDailyBuild.Build(inputs.Bundle, null, null, folder, null, inputs.Krx);
        var review = result.Review!;

        Assert.Equal(
            [(Survivors[2], TossOnlyStep, FactorReview.Below1), (Survivors[0], SplitInB, FactorReview.SplitRatio)],
            review.TossOnly.OrderBy(r => r.Date).Select(r => (r.Symbol, r.Date, r.Class)));
        Assert.Equal(2, result.Overlap.OnlyEstimated);
        var a = Assert.Single(review.GapsA);
        Assert.Equal((Survivors[1], SplitInA, FactorReview.SplitRatio, 0.5m), (a.Symbol, a.Date, a.Class, a.NearestCommon));
        Assert.Equal(1, result.GapsOverLimitCount);
        Assert.Equal(
            [(Delisted, DelistedDrop, FactorReview.LastDaysOfDelisted), (Survivors[0], SplitInB, FactorReview.SplitRatio)],
            review.GapsB.OrderBy(r => r.Date).Select(r => (r.Symbol, r.Date, r.Class)));
        Assert.Equal(0.2m, review.GapsB.Single(r => r.Symbol == Survivors[0]).NearestCommon);
        Assert.Null(LongDailyBuild.ReadMeta(folder).ManualFactorRows);

        var csv = File.ReadAllLines(Path.Combine(folder, FactorReview.File));
        Assert.Equal(FactorReview.Header, csv[0]);
        Assert.Equal(6, csv.Length);
        Assert.Contains(csv, l => l.StartsWith($"toss-only,B,{Survivors[0]},2010-08-02,0.2,0.2,0,split-ratio", StringComparison.Ordinal));
        var report = File.ReadAllText(Path.Combine(folder, LongDailyBuild.ReportFile));
        Assert.Contains("| 토스 비에만 있는 계수 (구간 B) | 2 | split-ratio 1, below-1 1 |", report, StringComparison.Ordinal);
        Assert.Contains("| 가격제한폭 밖 갭, 구간 A | 1 | split-ratio 1 |", report, StringComparison.Ordinal);
        Assert.All(Survivors.Append(Delisted), code => Assert.DoesNotContain(code, report, StringComparison.Ordinal));
    }

    [Fact]
    public void AManualFile_PutsTheConfirmedFactorsInTheTableAsManual_AndBothCountsFall()
    {
        var inputs = Write();
        var manual = Path.Combine(_root, "manual-factors.csv");
        File.WriteAllText(manual, $"""
            {ManualFactorFile.Header}
            {Survivors[0]},2010-08-02,0.2,split-merge,KRX 대비가 놓친 1:5 분할 (지어낸 것)
            {Survivors[1]},2009-12-01,0.5,,"토스도 놓친 1:2, 확인함"

            """);
        var plain = Path.Combine(_root, "long");
        var folder = Path.Combine(_root, "long-manual");
        var before = LongDailyBuild.Build(inputs.Bundle, null, null, plain, null, inputs.Krx);

        var result = LongDailyBuild.Build(inputs.Bundle, null, null, folder, null, inputs.Krx, null, manual);
        var review = result.Review!;

        Assert.Equal((2, 1), (before.Overlap.OnlyEstimated, result.Overlap.OnlyEstimated));
        Assert.Equal((1, 0), (before.GapsOverLimitCount, result.GapsOverLimitCount));
        Assert.Equal((2, 1), (before.Review!.GapsB.Count, review.GapsB.Count));
        Assert.Equal(FactorReview.Below1, Assert.Single(review.TossOnly).Class); // the Toss-only step nobody confirmed stays
        Assert.Equal(FactorReview.LastDaysOfDelisted, Assert.Single(review.GapsB).Class);
        Assert.Equal((2, 0), (review.ManualRows, review.ManualReplaced));

        var rows = PriceAdjustmentFile.Read(Path.Combine(folder, LongDailyBuild.FactorsFile)).Where(r => r.HasFlag(ManualFactorFile.Flag)).ToList();
        Assert.Equal(
            [(Survivors[1], SplitInA, new DateOnly(2009, 11, 30), 0.5m, PriceAdjustmentKind.SplitMerge), (Survivors[0], SplitInB, new DateOnly(2010, 7, 30), 0.2m, PriceAdjustmentKind.SplitMerge)],
            rows.Select(r => (r.Symbol, r.Date, r.PreviousDate, r.Factor, r.Kind)));
        var meta = LongDailyBuild.ReadMeta(folder);
        Assert.Equal(2, meta.ManualFactorRows);
        Assert.NotEqual(LongDailyBuild.ReadMeta(plain).DataVersion, meta.DataVersion);
        Assert.Contains("| 보정 파일 (`manual`) | 2행 (자동 계수를 바꾼 것 0) |", File.ReadAllText(Path.Combine(folder, LongDailyBuild.ReportFile)), StringComparison.Ordinal);
    }

    [Fact]
    public void AManualRowKeepsTheKindWritten_AndOtherIsMarkedForReview()
    {
        var inputs = Write();
        var manual = Path.Combine(_root, "manual-factors.csv");
        File.WriteAllText(manual, $"{ManualFactorFile.Header}\n{Survivors[1]},2009-12-01,0.5,rights,\n{Survivors[2]},2010-04-01,1.03,,\n");
        var folder = Path.Combine(_root, "long-manual");

        var result = LongDailyBuild.Build(inputs.Bundle, null, null, folder, null, inputs.Krx, null, manual);

        var rows = PriceAdjustmentFile.Read(Path.Combine(folder, LongDailyBuild.FactorsFile));
        var rights = Assert.Single(rows, r => r.Symbol == Survivors[1]);
        Assert.Equal(PriceAdjustmentKind.Rights, rights.Kind);
        Assert.Equal([ManualFactorFile.Flag], rights.Flags);
        var other = Assert.Single(rows, r => r.Symbol == Survivors[2]);
        Assert.Equal(PriceAdjustmentKind.Other, other.Kind);
        Assert.Equal([ManualFactorFile.Flag, "review"], other.Flags);
        Assert.Empty(result.Review!.GapsA);
        Assert.Equal(FactorReview.SameDayOtherRatio, Assert.Single(result.Review.TossOnly, r => r.Symbol == Survivors[2]).Class); // Toss says 0.97, the file 1.03
    }

    [Theory]
    [InlineData("symbol,date,factor\n", ":1:")]
    [InlineData("symbol,date,factor,kind,note\n100010,2010-08-02,0.2,,\n100010,2010-08-02,0.25,,\n", "already on line 2")]
    [InlineData("symbol,date,factor,kind,note\n100010,1999-12-30,0.2,,\n", "outside 2000-01-04 ~ 2022-11-22")]
    [InlineData("symbol,date,factor,kind,note\n100010,2022-11-23,0.2,,\n", "outside 2000-01-04 ~ 2022-11-22")]
    [InlineData("symbol,date,factor,kind,note\n100010,2010-08-02,0.001,,\n", "factor 0.001 is outside")]
    [InlineData("symbol,date,factor,kind,note\n100010,2010-08-02,1.003,,\n", "factor 1.003 is outside")]
    [InlineData("symbol,date,factor,kind,note\n100010,2010-08-02,0.2,cash-dividend,\n", "kind 'cash-dividend'")]
    [InlineData("symbol,date,factor,kind,note\n10001,2010-08-02,0.2,,\n", "not a 6-character code")]
    [InlineData("symbol,date,factor,kind,note\n100010,2010/08/02,0.2,,\n", "not a yyyy-MM-dd date")]
    public void ABadManualFile_IsRefusedWhole(string text, string problem)
    {
        var error = Assert.Throws<InvalidDataException>(() => ManualFactorFile.Parse(text, "m.csv"));
        Assert.Contains(problem, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AManualRowOnADayTheSymbolHasNoBar_StopsTheBuild()
    {
        var inputs = Write();
        var manual = Path.Combine(_root, "manual-factors.csv");
        File.WriteAllText(manual, $"{ManualFactorFile.Header}\n{Survivors[2]},2010-08-01,0.5,,\n{Delisted},2010-07-01,0.5,,\n"); // a Sunday; after its last bar

        var error = Assert.Throws<InvalidDataException>(() => LongDailyBuild.Build(inputs.Bundle, null, null, Path.Combine(_root, "long"), null, inputs.Krx, null, manual));
        Assert.Contains("line 2, line 3", error.Message, StringComparison.Ordinal);
    }
}
