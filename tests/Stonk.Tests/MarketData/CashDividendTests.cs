using System.Text;
using Stonk.Backtest.Cli;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules.Blocks;
using Stonk.Core.Strategies;
using Stonk.Worker.MarketData;

namespace Stonk.Tests.MarketData;

/// <summary>
/// H6 cash-dividend support in Stonk.Core (docs/holding-period.md 5.6, docs/price-adjustment-format.md):
/// v2 factor table format (with v1 backward compatibility), separate price_factor vs dividend_factor,
/// look-ahead protection when disclosed_date &gt; ex_date, dividend-adjusted daily bars &amp; average buy price
/// (preventing false stop-loss on ex-dividend drops), while keeping BasePrice / PreviousClose (gap blocks) unadjusted.
/// All prices and dividends here are made up.
/// </summary>
public sealed class CashDividendTests
{
    private const string DivStock = "100110";    // 5% cash dividend: prev close 20,000, cash 1,000 (d = 0.95)
    private const string LateDiv = "100120";     // late-disclosed cash dividend (ex 12-27, disclosed 02-15)
    private const string BothStock = "100130";   // 1:2 split (r = 0.5) + 5% cash dividend (1,000 on 20,000) same day
    private const string SplitOnly = "100140";   // 5:1 split only (r = 0.2)

    private static DateOnly Day(int year, int month, int day) => new(year, month, day);

    private static PriceAdjustment CashDivRow(
        string symbol,
        DateOnly exDate,
        DateOnly prevDate,
        decimal prevClose,
        decimal cashDividend,
        DateOnly? recordDate = null,
        DateOnly? payDate = null,
        DateOnly? disclosedDate = null,
        params string[] flags) =>
        new(symbol, exDate, prevDate, prevClose, prevClose, 1m, null, cashDividend, PriceAdjustmentKind.CashDividend, flags)
        {
            DividendFactor = PriceAdjustmentFile.ComputeDividendFactor(prevClose, cashDividend),
            RecordDate = recordDate ?? exDate.AddDays(1),
            PayDate = payDate,
            DisclosedDate = disclosedDate ?? exDate.AddDays(-14)
        };

    [Fact]
    public void FileV2_RoundTrips_DeterministicBytes_WithSplitsCashDividendsAndSimultaneousRows()
    {
        var rows = new[]
        {
            CashDivRow(DivStock, Day(2024, 2, 28), Day(2024, 2, 27), 20_000m, 1_000m,
                recordDate: Day(2024, 2, 29), payDate: Day(2024, 4, 19), disclosedDate: Day(2024, 2, 7)),
            new PriceAdjustment(BothStock, Day(2024, 4, 15), Day(2024, 4, 12), 20_000m, 10_000m, 0.5m, 2m, 1_000m,
                PriceAdjustmentKind.SplitMerge, [PriceAdjustmentFlags.PayDateMissing])
            {
                DividendFactor = PriceAdjustmentFile.ComputeDividendFactor(20_000m, 1_000m),
                RecordDate = Day(2024, 4, 16),
                PayDate = null,
                DisclosedDate = Day(2024, 3, 20)
            },
            new PriceAdjustment(SplitOnly, Day(2024, 4, 25), Day(2024, 4, 8), 50_000m, 10_000m, 0.2m, 5m, null,
                PriceAdjustmentKind.SplitMerge, [])
        };

        var bytes = PriceAdjustmentFile.ToBytes(rows.Reverse());
        var text = Encoding.UTF8.GetString(bytes);

        Assert.Equal(
            PriceAdjustmentFile.HeaderV2 + "\n" +
            "100110,2024-02-28,2024-02-27,20000,20000,1,,1000,0.95,2024-02-29,2024-04-19,2024-02-07,cash-dividend,\n" +
            "100130,2024-04-15,2024-04-12,20000,10000,0.5,2,1000,0.95,2024-04-16,,2024-03-20,split-merge,pay-date-missing\n" +
            "100140,2024-04-25,2024-04-08,50000,10000,0.2,5,,1,,,,split-merge,\n",
            text);
        Assert.False(bytes.AsSpan().StartsWith("\xEF\xBB\xBF"u8));

        var parsed = PriceAdjustmentFile.Read(new StringReader(text), "factors.csv");
        Assert.Equal(bytes, PriceAdjustmentFile.ToBytes(parsed));

        var div = parsed[0];
        Assert.Equal(PriceAdjustmentKind.CashDividend, div.Kind);
        Assert.False(div.HasPriceFactor);
        Assert.True(div.HasCashDividend);
        Assert.Equal(1_000m, div.CashDividend);
        Assert.Equal(0.95m, div.DividendFactor);
        Assert.Equal(Day(2024, 2, 29), div.RecordDate);
        Assert.Equal(Day(2024, 4, 19), div.PayDate);
        Assert.Equal(Day(2024, 2, 7), div.DisclosedDate);

        var both = parsed[1];
        Assert.True(both.HasPriceFactor);
        Assert.True(both.HasCashDividend);
        Assert.Equal(0.5m, both.Factor);
        Assert.Equal(0.95m, both.DividendFactor);
        Assert.Null(both.PayDate);
        Assert.Equal(Day(2024, 4, 15).AddDays(30), both.EffectivePayDate);
    }

    [Fact]
    public void VerifyCommands_AcceptV2TableWithCashDividends_AndPrintSameOneLineVerdict()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"stonk-h6-verify-{Guid.NewGuid():N}.csv");
        try
        {
            var rows = new[]
            {
                CashDivRow(DivStock, Day(2024, 2, 28), Day(2024, 2, 27), 20_000m, 1_000m,
                    recordDate: Day(2024, 2, 29), payDate: Day(2024, 4, 19), disclosedDate: Day(2024, 2, 7))
            };
            File.WriteAllBytes(temp, PriceAdjustmentFile.ToBytes(rows));

            var workerOut = new StringWriter();
            var workerErr = new StringWriter();
            var researchOut = new StringWriter();
            var researchErr = new StringWriter();

            Assert.Equal(0, AdjustmentsCommand.Run(["verify", temp], workerOut, workerErr));
            Assert.Equal(0, AdjustmentsVerifyCommand.Run(["verify", temp], researchOut, researchErr));
            Assert.Equal(workerOut.ToString(), researchOut.ToString());
            Assert.StartsWith("ok rows=1 symbols=1 range=2024-02-28..2024-02-28 sha256=", workerOut.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    [Theory]
    [InlineData("100110,2024-02-28,2024-02-27,20000,20000,1,,1000,0.95,2024-02-29,2024-04-19,2024-02-07,cash-dividend", "expected 14 columns")]
    [InlineData("100110,2024-02-28,2024-02-27,20000,10000,0.5,,1000,0.95,2024-02-29,2024-04-19,2024-02-07,cash-dividend,", "factor 1")]
    [InlineData("100110,2024-02-28,2024-02-27,20000,20000,1,,,1,2024-02-29,2024-04-19,2024-02-07,cash-dividend,", "cash_dividend above 0")]
    [InlineData("100110,2024-02-28,2024-02-27,20000,20000,1,,,1,,,,split-merge,", "only allowed on cash-dividend")]
    [InlineData("100110,2024-02-28,2024-02-27,20000,20000,1,,1000,0.80,2024-02-29,2024-04-19,2024-02-07,cash-dividend,", "is not cash_dividend")]
    [InlineData("100110,2024-02-28,2024-02-27,20000,10000,0.5,,,0.95,,,,rights,", "dividend_factor must be 1")]
    [InlineData("100110,2024-02-28,2024-02-27,20000,20000,1,,20000,0.01,2024-02-29,2024-04-19,2024-02-07,cash-dividend,", "smaller than previous_close")]
    [InlineData("100110,2024-02-28,2024-02-27,20000,20000,1,,1000,0.95,2024-02-27,2024-04-19,2024-02-07,cash-dividend,", "record_date must not be before")]
    [InlineData("100110,2024-02-28,2024-02-27,20000,20000,1,,1000,1.05,2024-02-29,2024-04-19,2024-02-07,cash-dividend,", "at most 1")]
    public void FileV2_RefusesInvalidRows(string line, string expectedMessage)
    {
        var text = PriceAdjustmentFile.HeaderV2 + "\n" + line + "\n";

        var ex = Assert.Throws<PriceAdjustmentFormatException>(() => PriceAdjustmentFile.Read(new StringReader(text), "factors.csv"));

        Assert.Equal(2, ex.Line);
        Assert.Contains(expectedMessage, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void View_KeepsBasePriceUnchangedOnCashDividend_WhileAdjustingDailyBarsAndMultiDayExits()
    {
        // 20,000 close on 2-27; 5% cash dividend (1,000 won) on ex-date 2-28, disclosed 2-07.
        var table = new PriceAdjustments([
            CashDivRow(DivStock, Day(2024, 2, 28), Day(2024, 2, 27), 20_000m, 1_000m,
                recordDate: Day(2024, 2, 29), payDate: Day(2024, 4, 19), disclosedDate: Day(2024, 2, 7))
        ]);

        var view = table.AsOf(Day(2024, 2, 28));

        // 1. Exchange base price / previous close (5.5 gap blocks, H4 BasePriceBook) NEVER uses dividend_factor!
        Assert.Equal(1m, view.Factor(DivStock, Day(2024, 2, 28)));
        Assert.Equal(1m, view.Cumulative(DivStock, Day(2024, 2, 27)));
        Assert.Equal(20_000m, view.BasePrice(DivStock, Day(2024, 2, 27), 20_000m));
        var bpAnswer = BasePriceBook.FromTable(table).Answer(DivStock, Day(2024, 2, 28), Day(2024, 2, 27), 20_000m);
        Assert.Equal(new PreviousCloseAnswer(20_000m, PreviousCloseBasis.BasePrice), bpAnswer);

        // 2. Holding adjustment (shares/cost basis) does NOT change for a cash-dividend-only row!
        var holdingAdj = view.AdjustHolding(DivStock, 10, 20_000m, Day(2024, 2, 27));
        Assert.Equal(10, holdingAdj.Quantity);
        Assert.Equal(20_000m, holdingAdj.AveragePrice);
        Assert.Equal(0m, holdingAdj.CashInLieu);
        Assert.Empty(holdingAdj.Applied);

        // 3. Daily bars and multi-day exit average price DO apply dividend_factor (0.95)!
        Assert.Equal(0.95m, view.CumulativeDividend(DivStock, Day(2024, 2, 27)));
        Assert.Equal(0.95m, view.CumulativeWithDividends(DivStock, Day(2024, 2, 27)));
        Assert.Equal(19_000m, view.AdjustWithDividends(DivStock, Day(2024, 2, 27), 20_000m));
        Assert.Equal(19_000m, view.AdjustAveragePriceWithDividends(DivStock, Day(2024, 2, 27), 20_000m));

        // DailyBarHistory.Adjust adjusts OHLC by dividend_factor, and leaves Volume untouched (share count didn't change).
        var rawDaily = new DailyBar(DivStock, Day(2024, 2, 27), 19_800m, 20_200m, 19_600m, 20_000m, 500_000);
        var adjustedDaily = DailyBarHistory.Adjust(view, rawDaily);
        Assert.Equal(new DailyBar(DivStock, Day(2024, 2, 27), 18_810m, 19_190m, 18_620m, 19_000m, 500_000), adjustedDaily);
    }

    [Fact]
    public void ExDividendDrop_StopLossDoesNotFire_WhileGapDownStillSeesUnadjustedPreviousClose()
    {
        // Bought 10 shares on 2-27 at 20,000; 5% cash dividend (1,000) goes ex on 2-28; stock opens & trades at 19,000.
        var table = new PriceAdjustments([
            CashDivRow(DivStock, Day(2024, 2, 28), Day(2024, 2, 27), 20_000m, 1_000m,
                recordDate: Day(2024, 2, 29), payDate: Day(2024, 4, 19), disclosedDate: Day(2024, 2, 7))
        ]);

        var view = table.AsOf(Day(2024, 2, 28));
        var prevCloseForGap = view.BasePrice(DivStock, Day(2024, 2, 27), 20_000m); // 20,000 (NO dividend adjustment)
        Assert.Equal(20_000m, prevCloseForGap);

        var dailyHistory = new DailyBarHistory(
            [Day(2024, 2, 27)],
            d => d == Day(2024, 2, 27)
                ? new Dictionary<string, DailyBar> { [DivStock] = new(DivStock, d, 20_000m, 20_000m, 20_000m, 20_000m, 1_000) }
                : null,
            table);
        var dayData = new StrategyDayData(
            Day(2024, 2, 28),
            [Day(2024, 2, 27)],
            symbol => dailyHistory.Before(symbol, Day(2024, 2, 28)),
            adjustments: table);

        var zone = MarketTimeZone.Resolve("Asia/Seoul");
        var exBar = new MinuteBar(DivStock, Day(2024, 2, 28), new TimeOnly(9, 0), 19_000m, 19_000m, 19_000m, 19_000m, 100);
        var pos = new Position(DivStock, "배당회사", 10, 20_000m, 19_000m, 190_000m, -10_000m, -5m)
        {
            BoughtOn = Day(2024, 2, 27),
            Holding = HoldingStyle.Days
        };
        var balance = new AccountBalance(0m, 0m, 190_000m + 8_460m, 0m, -10_000m, [pos],
            MarketTimeZone.ToInstant(zone, Day(2024, 2, 28), new TimeOnly(9, 1)));
        var summary = new SessionSummary(19_000m, 19_000m, 19_000m, 100, prevCloseForGap);
        var context = StrategyContextFactory.Create([exBar], summary, balance, zone, dayData);

        // Dividend-adjusted daily bar and average buy price both equal 19,000 → 3% stop-loss does NOT fire!
        Assert.Equal(19_000m, Assert.Single(context.DailyBars).Close);
        Assert.Equal(19_000m, context.DividendAdjustedAveragePrice);
        var stopLoss = new StopLossExit(3m);
        Assert.Null(stopLoss.Check(new ExitInput(context, [exBar], context.DividendAdjustedAveragePrice!.Value)));

        // Without dividend adjustment, the raw 20,000 average vs 19,000 (-5%) WOULD fire stop-loss.
        Assert.NotNull(stopLoss.Check(new ExitInput(context, [exBar], pos.AveragePurchasePrice)));

        // Gap-down block (3%) reads Session.PreviousClose (20,000) vs open 19,000 (-5%) → STILL fires!
        var gapDown = new GapBlock(down: true, gapPercent: 3m);
        Assert.NotNull(gapDown.Check(new BlockDay(context.Bars, context.Session.PreviousClose)));
    }

    [Fact]
    public void LookAhead_LateDisclosedDividend_NotAppliedBeforeDisclosure_AppliedTheMorningAfter()
    {
        // Classic pre-reform year-end dividend (깜깜이 배당): ex-date 2023-12-27, disclosed 2024-02-15.
        var lateRow = CashDivRow(LateDiv, Day(2023, 12, 27), Day(2023, 12, 26), 10_000m, 500m,
            recordDate: Day(2023, 12, 31), payDate: Day(2024, 4, 12), disclosedDate: Day(2024, 2, 15),
            PriceAdjustmentFlags.DisclosedAfterExDate);
        var table = new PriceAdjustments([lateRow]);

        // On ex-date (2023-12-27) through disclosure date (2024-02-15), dividend_factor is NOT known yet!
        foreach (var morning in new[] { Day(2023, 12, 27), Day(2024, 1, 2), Day(2024, 2, 15) })
        {
            var view = table.AsOf(morning);
            Assert.Empty(view.DividendsKnownSince(LateDiv, Day(2023, 12, 26)));
            Assert.Equal(1m, view.CumulativeDividend(LateDiv, Day(2023, 12, 26)));
            Assert.Equal(10_000m, view.AdjustWithDividends(LateDiv, Day(2023, 12, 26), 10_000m));
        }

        // On the morning after disclosure (2024-02-16), dividend_factor (0.95) becomes known for prior bars!
        var after = table.AsOf(Day(2024, 2, 16));
        Assert.Single(after.DividendsKnownSince(LateDiv, Day(2023, 12, 26)));
        Assert.Equal(0.95m, after.CumulativeDividend(LateDiv, Day(2023, 12, 26)));
        Assert.Equal(9_500m, after.AdjustWithDividends(LateDiv, Day(2023, 12, 26), 10_000m));

        // BasePrice is still unaffected even after disclosure.
        Assert.Equal(10_000m, after.BasePrice(LateDiv, Day(2023, 12, 26), 10_000m));
    }

    [Fact]
    public void SimultaneousSplitAndCashDividend_CombinesFactorsAndPreservesTotalWealth()
    {
        // 20,000 close on 4-12; 1:2 split (base 10,000, r=0.5) + 1,000 cash dividend per pre-split share (d=0.95).
        // Holder of 10 shares at 20,000 (cost 200,000) gets 20 shares + 10,000 cash -> theoretical ex-price is 9,500.
        var row = new PriceAdjustment(BothStock, Day(2024, 4, 15), Day(2024, 4, 12), 20_000m, 10_000m, 0.5m, 2m, 1_000m,
            PriceAdjustmentKind.SplitMerge, [])
        {
            DividendFactor = PriceAdjustmentFile.ComputeDividendFactor(20_000m, 1_000m),
            RecordDate = Day(2024, 4, 16),
            PayDate = Day(2024, 5, 15),
            DisclosedDate = Day(2024, 3, 20)
        };
        var view = new PriceAdjustments([row]).AsOf(Day(2024, 4, 15));

        // BasePrice = 10,000 (split only); total-return daily bar close = 9,500 (split × dividend).
        Assert.Equal(10_000m, view.BasePrice(BothStock, Day(2024, 4, 12), 20_000m));
        Assert.Equal(9_500m, view.AdjustWithDividends(BothStock, Day(2024, 4, 12), 20_000m));

        // DailyBar volume scales by 1/price_factor (×2) and NOT by dividend_factor.
        var bar = new DailyBar(BothStock, Day(2024, 4, 12), 20_000m, 20_000m, 20_000m, 20_000m, 1_000);
        var adjusted = DailyBarHistory.Adjust(view, bar);
        Assert.Equal(9_500m, adjusted.Close);
        Assert.Equal(2_000, adjusted.Volume);

        // Holding adjustment adjusts shares 10 -> 20 and avg 20,000 -> 10,000; dividend-adjusted avg = 9,500.
        var held = view.AdjustHolding(BothStock, 10, 20_000m, Day(2024, 4, 12));
        Assert.Equal(20, held.Quantity);
        Assert.Equal(10_000m, held.AveragePrice);
        Assert.Equal(9_500m, view.AdjustAveragePriceWithDividends(BothStock, Day(2024, 4, 12), held.AveragePrice));
    }
}
