namespace Stonk.Backtest;

public sealed record DayExtreme(DateOnly Date, decimal ReturnRate, decimal NetPnL);

/// <summary>How many holding intervals were held for a range of trading days.</summary>
public sealed record DaysHeldBucket(string Label, int MinDays, int? MaxDays, int Count);

/// <summary>
/// The holding-period numbers of a run (docs/holding-period.md 7.1, 8.2): everything measured on the daily liquidation
/// value (what selling everything at the day's end would bring, after costs and with dividends), the split of the result
/// into the over-night gap, the intraday part and dividends, the holding intervals, and the goal check. Rates are
/// fractions.
/// </summary>
public sealed record HoldingPeriodSummary
{
    /// <summary>The goal the reports are read against: at least 20% a year after costs, tax and dividends.</summary>
    public const decimal GoalAnnualReturn = 0.20m;

    /// <summary>The goal's largest drawdown: no more than 30%.</summary>
    public const decimal GoalMaxDrawdown = 0.30m;

    /// <summary>Trading days in a year, to annualize.</summary>
    public const int TradingDaysPerYear = 252;

    public required decimal LiquidationValueEnd { get; init; }
    public required decimal LiquidationReturnRate { get; init; }

    /// <summary>(1 + <see cref="LiquidationReturnRate"/>)^(252 / trading days) − 1.</summary>
    public required decimal AnnualizedReturnRate { get; init; }

    /// <summary>Mean over standard deviation of the daily liquidation-value returns, times √252. 0 with fewer than 2 days or no spread.</summary>
    public required decimal AnnualizedSharpe { get; init; }

    public required decimal MaxDrawdownRate { get; init; }
    public required DateOnly? MaxDrawdownPeakDate { get; init; }
    public required DateOnly? MaxDrawdownTroughDate { get; init; }

    /// <summary>True when the annualized return reaches <see cref="GoalAnnualReturn"/> and the drawdown stays within <see cref="GoalMaxDrawdown"/>.</summary>
    public required bool MeetsGoal { get; init; }

    /// <summary>Over-night part: carried shares × (first open − carried price), summed over the run (7.2).</summary>
    public required decimal GapPnL { get; init; }

    /// <summary>The rest of the equity change: intraday moves and every cost (equity change − gap − dividends).</summary>
    public required decimal IntradayPnL { get; init; }

    /// <summary>After-tax cash dividends recognized during the run.</summary>
    public required decimal DividendNet { get; init; }

    public required int HoldingIntervals { get; init; }

    /// <summary>Intervals held over at least one night.</summary>
    public required int OvernightIntervals { get; init; }

    /// <summary>Intervals still open at the end (valued, not sold).</summary>
    public required int OpenIntervalsAtEnd { get; init; }

    public required int DistinctSymbolsHeld { get; init; }

    /// <summary>Days that ended with something held.</summary>
    public required int DaysWithHoldings { get; init; }

    public required int DaysHeldMin { get; init; }
    public required decimal DaysHeldMedian { get; init; }
    public required decimal DaysHeldMean { get; init; }
    public required int DaysHeldMax { get; init; }
    public required IReadOnlyList<DaysHeldBucket> DaysHeldBuckets { get; init; }

    public required int EndingHoldings { get; init; }
    public required decimal EndingHoldingsLiquidationValue { get; init; }
    public required decimal EndingUnrealizedPnL { get; init; }

    private static readonly (string Label, int Min, int? Max)[] Buckets =
        [("0", 0, 0), ("1", 1, 1), ("2-5", 2, 5), ("6-20", 6, 20), ("21-60", 21, 60), ("61+", 61, null)];

    public static HoldingPeriodSummary From(BacktestResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var initial = result.Settings.InitialCash;
        var days = result.Days;
        var values = days.Select(d => d.LiquidationValue ?? d.EndEquity).ToList();
        var end = values.Count == 0 ? initial : values[^1];
        var total = initial == 0m ? 0m : end / initial - 1m;

        var annualized = 0m;
        if (days.Count > 0)
        {
            annualized = total <= -1m
                ? -1m
                : (decimal)(Math.Pow((double)(1m + total), (double)TradingDaysPerYear / days.Count) - 1.0);
        }

        // Daily returns of the liquidation value, from the initial cash.
        var returns = new List<double>(values.Count);
        var previous = initial;
        foreach (var value in values)
        {
            returns.Add(previous == 0m ? 0.0 : (double)(value / previous - 1m));
            previous = value;
        }

        var sharpe = 0.0;
        if (returns.Count >= 2)
        {
            var mean = returns.Average();
            var sd = Math.Sqrt(returns.Sum(r => (r - mean) * (r - mean)) / (returns.Count - 1));
            sharpe = sd > 1e-12 ? mean / sd * Math.Sqrt(TradingDaysPerYear) : 0.0;
        }

        var peak = initial;
        DateOnly? peakDate = null;
        var maxDrawdown = 0m;
        DateOnly? drawdownPeak = null;
        DateOnly? drawdownTrough = null;
        for (var i = 0; i < days.Count; i++)
        {
            if (values[i] > peak)
            {
                peak = values[i];
                peakDate = days[i].Date;
                continue;
            }

            var rate = peak == 0m ? 0m : (peak - values[i]) / peak;
            if (rate > maxDrawdown)
            {
                maxDrawdown = rate;
                drawdownPeak = peakDate;
                drawdownTrough = days[i].Date;
            }
        }

        var gap = days.Sum(d => d.GapPnL);
        var dividends = days.Sum(d => d.DividendNet);
        var equityChange = days.Sum(d => d.EndEquity - d.StartEquity);

        var intervals = result.HoldingIntervals;
        var held = intervals.Select(i => i.TradingDaysHeld).Order().ToList();
        var median = held.Count == 0
            ? 0m
            : held.Count % 2 == 1 ? held[held.Count / 2] : (held[held.Count / 2 - 1] + held[held.Count / 2]) / 2m;

        return new HoldingPeriodSummary
        {
            LiquidationValueEnd = end,
            LiquidationReturnRate = total,
            AnnualizedReturnRate = Math.Round(annualized, 10),
            AnnualizedSharpe = Math.Round((decimal)sharpe, 6),
            MaxDrawdownRate = maxDrawdown,
            MaxDrawdownPeakDate = drawdownPeak,
            MaxDrawdownTroughDate = drawdownTrough,
            MeetsGoal = days.Count > 0 && annualized >= GoalAnnualReturn && maxDrawdown <= GoalMaxDrawdown,
            GapPnL = gap,
            IntradayPnL = equityChange - gap - dividends,
            DividendNet = dividends,
            HoldingIntervals = intervals.Count,
            OvernightIntervals = intervals.Count(i => i.TradingDaysHeld > 0),
            OpenIntervalsAtEnd = intervals.Count(i => i.SoldOn is null),
            DistinctSymbolsHeld = intervals.Select(i => i.Symbol).Distinct(StringComparer.Ordinal).Count(),
            DaysWithHoldings = days.Count(d => d.OpenPositions > 0),
            DaysHeldMin = held.Count == 0 ? 0 : held[0],
            DaysHeldMedian = median,
            DaysHeldMean = held.Count == 0 ? 0m : Math.Round((decimal)held.Sum() / held.Count, 4),
            DaysHeldMax = held.Count == 0 ? 0 : held[^1],
            DaysHeldBuckets = Buckets
                .Select(b => new DaysHeldBucket(b.Label, b.Min, b.Max, held.Count(h => h >= b.Min && (b.Max is null || h <= b.Max))))
                .ToList(),
            EndingHoldings = result.EndingHoldings.Count,
            EndingHoldingsLiquidationValue = result.EndingHoldings.Sum(h => h.LiquidationValue),
            EndingUnrealizedPnL = result.EndingHoldings.Sum(h => h.UnrealizedPnL)
        };
    }
}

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

    /// <summary>The holding-period numbers: liquidation value, annualized return, drawdown, the goal, gap and intervals (H7).</summary>
    public HoldingPeriodSummary? HoldingPeriod { get; init; }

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
            DividendsDisclosedAfterExDate = recognizedDividends.Count(d => d.DisclosedAfterExDate),
            HoldingPeriod = HoldingPeriodSummary.From(result)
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
