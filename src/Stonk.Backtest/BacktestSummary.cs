namespace Stonk.Backtest;

public sealed record DayExtreme(DateOnly Date, decimal ReturnRate, decimal NetPnL);

/// <summary>The headline numbers of a run. Rates are fractions (0.01 is 1%); money is won.</summary>
public sealed record BacktestSummary
{
    public required int TradingDays { get; init; }
    public required decimal InitialCash { get; init; }
    public required decimal FinalEquity { get; init; }
    public required decimal NetPnL { get; init; }
    public required decimal TotalReturnRate { get; init; }
    public required decimal AverageDailyReturnRate { get; init; }
    public required decimal MedianDailyReturnRate { get; init; }

    public required decimal TargetDailyReturnRate { get; init; }
    public required int DaysAtOrAboveTarget { get; init; }
    public required decimal ShareOfDaysAtOrAboveTarget { get; init; }

    /// <summary>Average daily return minus the target; negative when the average falls short.</summary>
    public required decimal AverageDailyReturnMinusTarget { get; init; }

    public required int PositiveDays { get; init; }
    public required int NegativeDays { get; init; }
    public required int FlatDays { get; init; }
    public required DayExtreme? WorstDay { get; init; }
    public required DayExtreme? BestDay { get; init; }

    /// <summary>Largest fall from a peak of end-of-day equity, as a fraction of that peak.</summary>
    public required decimal MaxDrawdownRate { get; init; }
    public required decimal MaxDrawdownAmount { get; init; }
    public required DateOnly? MaxDrawdownPeakDate { get; init; }
    public required DateOnly? MaxDrawdownTroughDate { get; init; }

    public required int FillCount { get; init; }
    public required int BuyFillCount { get; init; }
    public required int SellFillCount { get; init; }
    public required decimal TradedAmount { get; init; }

    public required int ClosedTradeCount { get; init; }
    public required int WinningTradeCount { get; init; }
    public required int LosingTradeCount { get; init; }

    /// <summary>Winning closed trades over all closed trades (net of costs).</summary>
    public required decimal WinRate { get; init; }
    public required decimal AverageWin { get; init; }

    /// <summary>Average net result of losing trades; a negative number.</summary>
    public required decimal AverageLoss { get; init; }

    public required decimal Commission { get; init; }
    public required decimal Tax { get; init; }
    public required decimal SpreadSlippageCost { get; init; }
    public required decimal TotalCost { get; init; }
    public required decimal CommissionShareOfCost { get; init; }
    public required decimal TaxShareOfCost { get; init; }
    public required decimal SpreadSlippageShareOfCost { get; init; }

    /// <summary>Total cost over traded amount.</summary>
    public required decimal CostRateOfTradedAmount { get; init; }

    /// <summary>Net profit with every cost added back: roughly what the price moves alone gave.</summary>
    public required decimal PnLBeforeCosts { get; init; }

    public required int SignalCount { get; init; }
    public required int RejectedByRiskGuard { get; init; }
    public required int RejectedAtSubmission { get; init; }
    public required int RejectedAtFill { get; init; }
    public required int ExpiredOrders { get; init; }
    public required int QuantityReducedFills { get; init; }
    public required int FlattenFills { get; init; }
    public required int FlattenAtLastCloseFills { get; init; }

    /// <summary>Largest filled quantity as a fraction of its fill bar's volume.</summary>
    public required decimal MaxFillShareOfBarVolume { get; init; }

    /// <summary>Fills that took more than 10% of their bar's volume (or filled on a bar with no volume).</summary>
    public required int FillsAboveTenthOfBarVolume { get; init; }

    public required decimal MinimumCash { get; init; }

    /// <summary>Symbol-days whose previous close was the day's base price (docs/holding-period.md 5.5).</summary>
    public int PreviousCloseBasePriceDays { get; init; }

    /// <summary>Symbol-days whose base price was not known: the last close was used, or withheld (next).</summary>
    public int PreviousCloseUnknownBaseDays { get; init; }

    /// <summary>Of those, the days that opened more than 30% away from the last close, so no previous close was given.</summary>
    public int PreviousCloseWithheldDays { get; init; }

    /// <summary>Total gross cash dividends recognized during the run (H6).</summary>
    public decimal DividendGross { get; init; }

    /// <summary>Total cash dividend withholding tax (15.4%) on recognized dividends (H6).</summary>
    public decimal DividendTax { get; init; }

    /// <summary>Total after-tax cash dividends recognized in equity during the run (H6).</summary>
    public decimal DividendNet { get; init; }

    /// <summary>After-tax cash dividends settled into spendable cash on their pay date during the run (H6).</summary>
    public decimal DividendPaidCash { get; init; }

    /// <summary>After-tax cash dividends recognized in equity and still awaiting payment at the end of the run (H6).</summary>
    public decimal DividendReceivableEnd { get; init; }

    /// <summary>Count of recognized cash dividends whose first disclosure was after the ex-dividend date (깜깜이 배당, H6).</summary>
    public int DividendsDisclosedAfterExDate { get; init; }

    public static BacktestSummary From(BacktestResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var days = result.Days;
        var initial = result.Settings.InitialCash;
        var final = days.Count == 0 ? initial : days[^1].EndEquity;
        var target = result.Settings.TargetDailyReturn;

        var returns = days.Select(d => d.ReturnRate).ToList();
        var average = returns.Count == 0 ? 0m : returns.Sum() / returns.Count;
        var atOrAbove = returns.Count(r => r >= target);

        DayExtreme? worst = null;
        DayExtreme? best = null;
        foreach (var day in days)
        {
            if (worst is null || day.ReturnRate < worst.ReturnRate)
            {
                worst = new DayExtreme(day.Date, day.ReturnRate, day.NetPnL);
            }

            if (best is null || day.ReturnRate > best.ReturnRate)
            {
                best = new DayExtreme(day.Date, day.ReturnRate, day.NetPnL);
            }
        }

        // Drawdown on end-of-day equity, starting from the initial cash.
        var peak = initial;
        DateOnly? peakDate = null;
        var maxDrawdownRate = 0m;
        var maxDrawdownAmount = 0m;
        DateOnly? drawdownPeakDate = null;
        DateOnly? drawdownTroughDate = null;
        foreach (var day in days)
        {
            if (day.EndEquity > peak)
            {
                peak = day.EndEquity;
                peakDate = day.Date;
                continue;
            }

            var rate = peak == 0m ? 0m : (peak - day.EndEquity) / peak;
            if (rate > maxDrawdownRate)
            {
                maxDrawdownRate = rate;
                maxDrawdownAmount = peak - day.EndEquity;
                drawdownPeakDate = peakDate;
                drawdownTroughDate = day.Date;
            }
        }

        var wins = result.Trades.Where(t => t.NetPnL > 0m).ToList();
        var losses = result.Trades.Where(t => t.NetPnL < 0m).ToList();

        var commission = result.Fills.Sum(f => f.Commission);
        var tax = result.Fills.Sum(f => f.Tax);
        var spread = result.Fills.Sum(f => f.SpreadSlippageCost);
        var totalCost = commission + tax + spread;
        var traded = result.Fills.Sum(f => f.Amount);

        var volumeShares = result.Fills
            .Where(f => f.Kind != FillKind.FlattenAtLastClose)
            .Select(f => f.BarVolume > 0 ? (decimal)f.Quantity / f.BarVolume : decimal.MaxValue)
            .ToList();
        var measurable = volumeShares.Where(s => s != decimal.MaxValue).ToList();

        var recognizedDividends = result.Dividends.Where(d => d.EventKind == "recognized").ToList();
        var paidDividends = result.Dividends.Where(d => d.EventKind == "paid").ToList();

        return new BacktestSummary
        {
            TradingDays = days.Count,
            InitialCash = initial,
            FinalEquity = final,
            NetPnL = final - initial,
            TotalReturnRate = final / initial - 1m,
            AverageDailyReturnRate = average,
            MedianDailyReturnRate = Median(returns),
            TargetDailyReturnRate = target,
            DaysAtOrAboveTarget = atOrAbove,
            ShareOfDaysAtOrAboveTarget = returns.Count == 0 ? 0m : (decimal)atOrAbove / returns.Count,
            AverageDailyReturnMinusTarget = average - target,
            PositiveDays = returns.Count(r => r > 0m),
            NegativeDays = returns.Count(r => r < 0m),
            FlatDays = returns.Count(r => r == 0m),
            WorstDay = worst,
            BestDay = best,
            MaxDrawdownRate = maxDrawdownRate,
            MaxDrawdownAmount = maxDrawdownAmount,
            MaxDrawdownPeakDate = drawdownPeakDate,
            MaxDrawdownTroughDate = drawdownTroughDate,
            FillCount = result.Fills.Count,
            BuyFillCount = result.Fills.Count(f => f.Side == Stonk.Core.Models.OrderSide.Buy),
            SellFillCount = result.Fills.Count(f => f.Side == Stonk.Core.Models.OrderSide.Sell),
            TradedAmount = traded,
            ClosedTradeCount = result.Trades.Count,
            WinningTradeCount = wins.Count,
            LosingTradeCount = losses.Count,
            WinRate = result.Trades.Count == 0 ? 0m : (decimal)wins.Count / result.Trades.Count,
            AverageWin = wins.Count == 0 ? 0m : wins.Sum(t => t.NetPnL) / wins.Count,
            AverageLoss = losses.Count == 0 ? 0m : losses.Sum(t => t.NetPnL) / losses.Count,
            Commission = commission,
            Tax = tax,
            SpreadSlippageCost = spread,
            TotalCost = totalCost,
            CommissionShareOfCost = totalCost == 0m ? 0m : commission / totalCost,
            TaxShareOfCost = totalCost == 0m ? 0m : tax / totalCost,
            SpreadSlippageShareOfCost = totalCost == 0m ? 0m : spread / totalCost,
            CostRateOfTradedAmount = traded == 0m ? 0m : totalCost / traded,
            PnLBeforeCosts = final - initial + totalCost,
            SignalCount = result.Signals.Count,
            RejectedByRiskGuard = result.RejectedOrders.Count(r => r.Stage == RejectionStage.RiskGuard),
            RejectedAtSubmission = result.RejectedOrders.Count(r => r.Stage == RejectionStage.Submission),
            RejectedAtFill = result.RejectedOrders.Count(r => r.Stage == RejectionStage.Fill),
            ExpiredOrders = result.RejectedOrders.Count(r => r.Stage == RejectionStage.Expired),
            QuantityReducedFills = result.Fills.Count(f => f.Quantity < f.RequestedQuantity),
            FlattenFills = result.Fills.Count(f => f.Kind == FillKind.Flatten),
            FlattenAtLastCloseFills = result.Fills.Count(f => f.Kind == FillKind.FlattenAtLastClose),
            MaxFillShareOfBarVolume = measurable.Count == 0 ? 0m : measurable.Max(),
            FillsAboveTenthOfBarVolume = volumeShares.Count(s => s > 0.10m),
            MinimumCash = result.MinimumCash,
            PreviousCloseBasePriceDays = result.PreviousCloses.BasePrice,
            PreviousCloseUnknownBaseDays = result.PreviousCloses.BasePriceUnknown,
            PreviousCloseWithheldDays = result.PreviousCloses.Withheld,
            DividendGross = recognizedDividends.Sum(d => d.GrossAmount),
            DividendTax = recognizedDividends.Sum(d => d.Tax),
            DividendNet = recognizedDividends.Sum(d => d.NetAmount),
            DividendPaidCash = paidDividends.Sum(d => d.NetAmount),
            DividendReceivableEnd = result.EndingReceivableDividends,
            DividendsDisclosedAfterExDate = recognizedDividends.Count(d => d.DisclosedAfterExDate)
        };
    }

    private static decimal Median(List<decimal> values)
    {
        if (values.Count == 0)
        {
            return 0m;
        }

        var sorted = values.Order().ToList();
        var middle = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2m;
    }
}
