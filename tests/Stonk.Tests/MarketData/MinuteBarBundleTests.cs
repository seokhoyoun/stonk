using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.MarketData;

public sealed class MinuteBarBundleTests : IDisposable
{
    private const string A = "005930";
    private const string B = "000660";
    private static readonly DateOnly Day1 = new(2026, 12, 15);
    private static readonly DateOnly Day2 = new(2026, 12, 16);
    private static readonly DateOnly Day3 = new(2026, 12, 17);

    private readonly string _root;
    private readonly MinuteBarStore _store;

    public MinuteBarBundleTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"stonk-bundle-tests-{Guid.NewGuid():N}");
        _store = new MinuteBarStore(Path.Combine(_root, "server", "minute"));
        foreach (var date in new[] { Day1, Day2, Day3 })
        {
            _store.Write(date, A, MinuteBarFile.SourceTossCandles, Bars(A, date, 70_000m, 3));
            _store.Write(date, B, date == Day3 ? MinuteBarFile.SourceTossCandlesLive : MinuteBarFile.SourceTossCandles, Bars(B, date, 150_000m, 2));
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static MinuteBar[] Bars(string symbol, DateOnly date, decimal price, int count) =>
        Enumerable.Range(0, count)
            .Select(i => new MinuteBar(symbol, date, new TimeOnly(9, i), price, price, price, price, 100 + i))
            .ToArray();

    private string BundlePath => Path.Combine(_root, "out", "bundle.tar.gz");

    private string Target(string name) => Path.Combine(_root, name);

    private static FakeTimeProvider Clock() => FakeTimeProvider.FromKst(2026, 12, 17, 18, 0);

    [Fact]
    public void ExportThenExtract_GivesBackTheSameBars_AndAManifestThatCountsThem()
    {
        var exported = MinuteBarBundle.Export(_store, Day1, Day3, BundlePath, Clock());

        var manifest = MinuteBarBundle.Extract(BundlePath, Target("unpacked"));

        Assert.Equal(MinuteBarBundle.FormatName, manifest.Format);
        Assert.Equal(1, manifest.Version);
        Assert.Equal(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero), manifest.CreatedAt);
        Assert.Equal(Day1, manifest.RequestedFrom);
        Assert.Equal(Day3, manifest.RequestedTo);
        Assert.Equal(Day1, manifest.FirstDate);
        Assert.Equal(Day3, manifest.LastDate);
        Assert.Equal(3, manifest.DateCount);
        Assert.Equal(2, manifest.SymbolCount);
        Assert.Equal(6, manifest.FileCount);
        Assert.Equal(15, manifest.BarCount); // 3 days x (3 + 2)
        Assert.Equal([MinuteBarFile.SourceTossCandles, MinuteBarFile.SourceTossCandlesLive], manifest.Sources);
        Assert.Equal(exported.Files, manifest.Files);
        Assert.All(manifest.Files, f => Assert.Matches("^[0-9a-f]{64}$", f.Sha256));

        // The unpacked "bars" folder is a normal minute-bar folder.
        var unpacked = new MinuteBarStore(Path.Combine(Target("unpacked"), MinuteBarBundle.BarsFolder));
        Assert.Equal([Day1, Day2, Day3], unpacked.ListDates());
        Assert.Equal(_store.TryRead(Day2, A)!.Bars, unpacked.TryRead(Day2, A)!.Bars);
        Assert.Equal(MinuteBarFile.SourceTossCandlesLive, unpacked.TryRead(Day3, B)!.Source);
        Assert.False(File.Exists(BundlePath + ".tmp"));
        Assert.Equal(["bundle.tar.gz"], Directory.GetFiles(Path.GetDirectoryName(BundlePath)!).Select(Path.GetFileName));
    }

    [Fact]
    public void Export_TakesOnlyTheDatesAskedFor()
    {
        var manifest = MinuteBarBundle.Export(_store, Day2, Day2, BundlePath, Clock());

        Assert.Equal(1, manifest.DateCount);
        Assert.Equal(Day2, manifest.FirstDate);
        Assert.Equal(2, manifest.FileCount);
    }

    [Fact]
    public void Export_OfARangeWithNoData_IsAnEmptyButValidBundle()
    {
        var manifest = MinuteBarBundle.Export(_store, new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31), BundlePath, Clock());
        var unpacked = MinuteBarBundle.Extract(BundlePath, Target("unpacked"));

        Assert.Equal(0, manifest.FileCount);
        Assert.Null(unpacked.FirstDate);
        Assert.Empty(unpacked.Files);
    }

    [Fact]
    public void Export_PutsNothingButBarFilesAndTheManifestInTheBundle()
    {
        // Things that sit near the bars on a server and must never travel.
        var serverRoot = Path.Combine(_root, "server");
        File.WriteAllText(Path.Combine(serverRoot, "stonk.env"), "TOSS_CLIENT_SECRET=do-not-export");
        Directory.CreateDirectory(Path.Combine(serverRoot, "state"));
        File.WriteAllText(Path.Combine(serverRoot, "state", "backfill.json"), "{}");
        File.WriteAllText(Path.Combine(_store.RootDirectory, "orders.log"), "order journal");
        File.WriteAllText(Path.Combine(_store.GetDateDirectory(Day2), "notes.txt"), "not a bar file");
        File.WriteAllText(Path.Combine(_store.GetDateDirectory(Day2), "secrets.csv"), "TOSS_CLIENT_SECRET=do-not-export");
        Directory.CreateDirectory(Path.Combine(_store.RootDirectory, "not-a-date"));
        File.WriteAllText(Path.Combine(_store.RootDirectory, "not-a-date", A + ".csv"), "x");

        MinuteBarBundle.Export(_store, Day1, Day3, BundlePath, Clock());

        var names = ReadEntryNames(BundlePath);
        Assert.Equal(7, names.Count);
        Assert.Contains(MinuteBarBundle.ManifestName, names);
        Assert.All(names.Where(n => n != MinuteBarBundle.ManifestName),
            n => Assert.Matches(@"^bars/\d{4}-\d{2}-\d{2}/[0-9][0-9A-Z]{5}\.csv$", n));

        using var input = File.OpenRead(BundlePath);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var plain = new MemoryStream();
        gzip.CopyTo(plain);
        var everything = Encoding.UTF8.GetString(plain.ToArray());
        Assert.DoesNotContain("do-not-export", everything, StringComparison.Ordinal);
        Assert.DoesNotContain("order journal", everything, StringComparison.Ordinal);
    }

    [Fact]
    public void Export_RefusesACorruptBarFile_InsteadOfShippingIt()
    {
        File.AppendAllText(_store.GetPath(Day2, A), "garbage,row\n");

        var ex = Assert.Throws<MinuteBarBundleException>(() => MinuteBarBundle.Export(_store, Day1, Day3, BundlePath, Clock()));

        Assert.Contains("005930.csv", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(BundlePath));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(BundlePath)!));
    }

    [Fact]
    public void Verify_CatchesAChangedFile()
    {
        MinuteBarBundle.Export(_store, Day1, Day3, BundlePath, Clock());
        MinuteBarBundle.Extract(BundlePath, Target("unpacked"));
        var file = Path.Combine(Target("unpacked"), "bars", "2026-12-16", "005930.csv");
        File.WriteAllText(file, File.ReadAllText(file).Replace("70000", "70001"));

        var ex = Assert.Throws<MinuteBarBundleException>(() => MinuteBarBundle.VerifyDirectory(Target("unpacked")));

        Assert.Contains("does not match its hash", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Verify_CatchesAMissingFile_AnExtraFile_AndAMissingManifest()
    {
        MinuteBarBundle.Export(_store, Day1, Day3, BundlePath, Clock());

        MinuteBarBundle.Extract(BundlePath, Target("missing"));
        File.Delete(Path.Combine(Target("missing"), "bars", "2026-12-15", "000660.csv"));
        Assert.Contains("missing from the bundle",
            Assert.Throws<MinuteBarBundleException>(() => MinuteBarBundle.VerifyDirectory(Target("missing"))).Message, StringComparison.Ordinal);

        MinuteBarBundle.Extract(BundlePath, Target("extra"));
        File.Copy(_store.GetPath(Day1, A), Path.Combine(Target("extra"), "bars", "2026-12-15", "035420.csv"));
        Assert.Contains("not in the manifest",
            Assert.Throws<MinuteBarBundleException>(() => MinuteBarBundle.VerifyDirectory(Target("extra"))).Message, StringComparison.Ordinal);

        MinuteBarBundle.Extract(BundlePath, Target("no-manifest"));
        File.Delete(Path.Combine(Target("no-manifest"), MinuteBarBundle.ManifestName));
        Assert.Contains("incomplete",
            Assert.Throws<MinuteBarBundleException>(() => MinuteBarBundle.VerifyDirectory(Target("no-manifest"))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Verify_CatchesTotalsThatDoNotMatchTheFiles()
    {
        MinuteBarBundle.Export(_store, Day1, Day3, BundlePath, Clock());
        MinuteBarBundle.Extract(BundlePath, Target("unpacked"));
        var manifestPath = Path.Combine(Target("unpacked"), MinuteBarBundle.ManifestName);
        File.WriteAllText(manifestPath, File.ReadAllText(manifestPath).Replace("\"symbolCount\": 2", "\"symbolCount\": 30"));

        var ex = Assert.Throws<MinuteBarBundleException>(() => MinuteBarBundle.VerifyDirectory(Target("unpacked")));

        Assert.Contains("totals", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Extract_RefusesACutOffBundle()
    {
        MinuteBarBundle.Export(_store, Day1, Day3, BundlePath, Clock());
        var bytes = File.ReadAllBytes(BundlePath);
        var cut = Path.Combine(_root, "cut.tar.gz");
        File.WriteAllBytes(cut, bytes[..(bytes.Length / 2)]);

        Assert.Throws<MinuteBarBundleException>(() => MinuteBarBundle.Extract(cut, Target("unpacked")));
    }

    [Fact]
    public void Extract_RefusesAFileThatIsNotABundle()
    {
        var notABundle = Path.Combine(_root, "plain.tar.gz");
        Directory.CreateDirectory(_root);
        File.WriteAllText(notABundle, "this is not gzip");

        Assert.Throws<MinuteBarBundleException>(() => MinuteBarBundle.Extract(notABundle, Target("unpacked")));
        Assert.Throws<MinuteBarBundleException>(() => MinuteBarBundle.Extract(Path.Combine(_root, "nope.tar.gz"), Target("unpacked2")));
    }

    [Theory]
    [InlineData("../escape.csv")]
    [InlineData("bars/2026-12-16/../../escape.csv")]
    [InlineData("/etc/stonk/stonk.env")]
    [InlineData("stonk.env")]
    [InlineData("bars/2026-12-16/notes.txt")]
    [InlineData("bars/latest/005930.csv")]
    [InlineData("state/backfill.json")]
    public void Extract_RefusesAnyEntryThatIsNotABarFileOrTheManifest(string entryName)
    {
        var hostile = Path.Combine(_root, "hostile.tar.gz");
        Directory.CreateDirectory(_root);
        using (var output = File.Create(hostile))
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax))
        {
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, entryName)
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("TOSS_CLIENT_SECRET=x"))
            });
        }

        var ex = Assert.Throws<MinuteBarBundleException>(() => MinuteBarBundle.Extract(hostile, Target("unpacked")));

        Assert.Contains("does not belong", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_root, "escape.csv")));
        Assert.Empty(Directory.EnumerateFiles(Target("unpacked"), "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void Extract_RefusesAFolderThatAlreadyHoldsSomething()
    {
        MinuteBarBundle.Export(_store, Day1, Day3, BundlePath, Clock());
        Directory.CreateDirectory(Target("busy"));
        File.WriteAllText(Path.Combine(Target("busy"), "something"), "x");

        Assert.Contains("not empty",
            Assert.Throws<MinuteBarBundleException>(() => MinuteBarBundle.Extract(BundlePath, Target("busy"))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DefaultFileName_SaysTheRange()
    {
        Assert.Equal("stonk-bars-2026-12-01_2026-12-17.tar.gz", MinuteBarBundle.DefaultFileName(new DateOnly(2026, 12, 1), Day3));
    }

    private static List<string> ReadEntryNames(string bundlePath)
    {
        using var input = File.OpenRead(bundlePath);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var tar = new TarReader(gzip);
        var names = new List<string>();
        while (tar.GetNextEntry() is { } entry)
        {
            if (entry.EntryType is TarEntryType.RegularFile)
            {
                names.Add(entry.Name);
            }
        }

        return names;
    }
}
