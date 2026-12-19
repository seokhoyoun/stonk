using System.Text;
using Stonk.Backtest.Cli;
using Stonk.Core.MarketData;
using Stonk.Worker.MarketData;

namespace Stonk.Tests.MarketData;

/// <summary>
/// <see cref="BasePriceEstimateFile"/> format validation and <c>adjustments verify</c> parity between
/// <see cref="AdjustmentsCommand"/> (server worker) and <see cref="AdjustmentsVerifyCommand"/> (research PC).
/// </summary>
public sealed class BasePriceEstimateFileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"stonk-base-price-file-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void BasePriceEstimateFile_RoundTripsDeterministically_SortedBySymbol()
    {
        var date = new DateOnly(2026, 12, 16);
        var t = new DateTimeOffset(2026, 12, 16, 8, 30, 5, TimeSpan.FromHours(9));
        var rows = new BasePriceEstimate[]
        {
            new("066570", BasePriceEstimateStatus.Failed, null, null, null, null, null, null, 95_000m, null, t.AddSeconds(2), [BasePriceEstimateFlags.QueryFailed]),
            new("005930", BasePriceEstimateStatus.Ok, 25_900m, 13_960m, 19_935m, 19_930m, 19_940m, 2, 19_930m, 1m, t, [BasePriceEstimateFlags.Estimated]),
            new("035420", BasePriceEstimateStatus.Ok, 130_000m, 70_000m, 100_000m, 100_000m, 100_000m, 1, 200_000m, 0.5m, t.AddSeconds(1), [BasePriceEstimateFlags.Changed]),
            new("000660", BasePriceEstimateStatus.NoLimits, null, null, null, null, null, null, null, null, t, [BasePriceEstimateFlags.NoLimits])
        };

        var store = new BasePriceEstimateStore(Path.Combine(_root, "base-prices"));
        store.Write(date, rows);

        var loaded = store.TryRead(date);
        Assert.NotNull(loaded);
        Assert.Equal(date, loaded.Date);
        Assert.Equal(BasePriceEstimateFile.SourceTossPriceLimits, loaded.Source);
        Assert.Equal(["000660", "005930", "035420", "066570"], loaded.Estimates.Select(e => e.Symbol).ToArray());

        var bytes1 = File.ReadAllBytes(store.GetPath(date));
        var bytes2 = BasePriceEstimateFile.ToBytes(date, BasePriceEstimateFile.SourceTossPriceLimits, loaded.Estimates);
        Assert.Equal(bytes1, bytes2);
    }

    [Theory]
    [InlineData("", "empty")]
    [InlineData("#stonk-base-prices v1 date=2026-12-16 tz=Asia/Seoul source=toss-price-limits\nsymbol,status,upper_limit,lower_limit,base_price,candidate_min,candidate_max,candidate_count,previous_close,estimated_factor,queried_at,flags", "newline")]
    [InlineData("#stonk-base-prices v2 date=2026-12-16 tz=Asia/Seoul source=toss-price-limits\nsymbol,status,upper_limit,lower_limit,base_price,candidate_min,candidate_max,candidate_count,previous_close,estimated_factor,queried_at,flags\n", "unsupported version")]
    [InlineData("#stonk-base-prices v1 date=2026-12-16 tz=Asia/Seoul source=toss-price-limits\nsymbol,status\n", "expected header")]
    [InlineData("#stonk-base-prices v1 date=2026-12-16 tz=Asia/Seoul source=toss-price-limits\nsymbol,status,upper_limit,lower_limit,base_price,candidate_min,candidate_max,candidate_count,previous_close,estimated_factor,queried_at,flags\n005930,ok,,,,,,,,,2026-12-16T08:30:05+09:00,\n", "requires limits")]
    [InlineData("#stonk-base-prices v1 date=2026-12-16 tz=Asia/Seoul source=toss-price-limits\nsymbol,status,upper_limit,lower_limit,base_price,candidate_min,candidate_max,candidate_count,previous_close,estimated_factor,queried_at,flags\n005930,failed,,,70000,,,,,,2026-12-16T08:30:05+09:00,query-failed\n", "must not carry")]
    public void BasePriceEstimateFile_RejectsMalformedContent(string content, string expectedError)
    {
        var ex = Assert.Throws<FormatException>(() => BasePriceEstimateFile.Parse(content, "test.csv"));
        Assert.Contains(expectedError, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AdjustmentsVerify_WorkerAndResearchCli_PrintIdenticalVerdictAndExitCodes()
    {
        Directory.CreateDirectory(_root);
        var goodPath = Path.Combine(_root, "factors.csv");
        File.WriteAllText(goodPath,
            PriceAdjustmentFile.Header + "\n" +
            "100020,2024-04-15,2024-04-12,20000,10000,0.5,1,,rights,\n",
            new UTF8Encoding(false));

        var (wCode, wOut, wErr) = RunWorker("verify", goodPath);
        var (rCode, rOut, rErr) = RunResearch("verify", goodPath);
        Assert.Equal(0, wCode);
        Assert.Equal(0, rCode);
        Assert.Equal(wOut, rOut);
        Assert.Empty(wErr);
        Assert.Empty(rErr);
        Assert.StartsWith("ok rows=1 symbols=1 range=2024-04-15..2024-04-15 sha256=", wOut.Trim(), StringComparison.Ordinal);

        // Truncated (no trailing newline) is refused.
        var cutPath = Path.Combine(_root, "cut.csv");
        File.WriteAllText(cutPath,
            PriceAdjustmentFile.Header + "\n100020,2024-04-15,2024-04-12,20000,10000,0.5,1,,rights,",
            new UTF8Encoding(false));
        var (wcCut, woCut, _) = RunWorker("verify", cutPath);
        var (rcCut, roCut, _) = RunResearch("verify", cutPath);
        Assert.Equal(1, wcCut);
        Assert.Equal(1, rcCut);
        Assert.Equal(woCut, roCut);
        Assert.Contains("refused:", woCut, StringComparison.Ordinal);

        // Oversized (> MaxBytes) is refused.
        var bigPath = Path.Combine(_root, "big.csv");
        File.WriteAllBytes(bigPath, new byte[PriceAdjustmentFile.MaxBytes + 1]);
        var (wcBig, woBig, _) = RunWorker("verify", bigPath);
        Assert.Equal(1, wcBig);
        Assert.Contains("larger than", woBig, StringComparison.Ordinal);

        // Bad usage returns exit code 2.
        var (wcUse, _, weUse) = RunWorker("bad");
        var (rcUse, _, reUse) = RunResearch("bad");
        Assert.Equal(2, wcUse);
        Assert.Equal(2, rcUse);
        Assert.NotEmpty(weUse);
        Assert.NotEmpty(reUse);
    }

    private static (int Code, string Out, string Err) RunWorker(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = AdjustmentsCommand.Run(args, o, e);
        return (code, o.ToString(), e.ToString());
    }

    private static (int Code, string Out, string Err) RunResearch(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = AdjustmentsVerifyCommand.Run(args, o, e);
        return (code, o.ToString(), e.ToString());
    }
}
