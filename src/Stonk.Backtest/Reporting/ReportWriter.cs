using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Stonk.Core.Models;

namespace Stonk.Backtest.Reporting;

/// <summary>
/// Writes a run's reports: a summary for people (summary.txt), the same numbers
/// for programs (summary.json), and the full detail as CSV (daily, signals, fills,
/// closed trades, rejected orders).
/// </summary>
public static class ReportWriter
{
    public const string SummaryTextFile = "summary.txt";
    public const string SummaryJsonFile = "summary.json";
    public const string DailyFile = "daily.csv";
    public const string SignalsFile = "signals.csv";
    public const string FillsFile = "fills.csv";
    public const string TradesFile = "trades.csv";
    public const string RejectedOrdersFile = "rejected-orders.csv";
    public const string HoldingsFile = "holdings.csv";

    public const string SyntheticWarning =
        "경고: 가짜(합성) 시세로 돌린 결과입니다. 이 수익률은 아무 뜻이 없습니다. 도구가 도는지 확인하는 데만 쓰십시오.";

    public const string FrameworkCheckWarning =
        "주의: 틀을 시험하는 기준 규칙입니다. 매매에 쓸 규칙이 아닙니다.";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    /// <summary>Writes every report file into <paramref name="directory"/> and returns the summary text.</summary>
    public static string WriteAll(string directory, BacktestResult result, bool isFrameworkCheck)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(result);
        Directory.CreateDirectory(directory);

        var summary = BacktestSummary.From(result);
        var text = FormatSummary(result, summary, isFrameworkCheck);

        File.WriteAllText(Path.Combine(directory, SummaryTextFile), text, Utf8NoBom);
        File.WriteAllText(Path.Combine(directory, SummaryJsonFile), FormatJson(result, summary, isFrameworkCheck), Utf8NoBom);
        File.WriteAllText(Path.Combine(directory, DailyFile), FormatDaily(result), Utf8NoBom);
        File.WriteAllText(Path.Combine(directory, SignalsFile), FormatSignals(result), Utf8NoBom);
        File.WriteAllText(Path.Combine(directory, FillsFile), FormatFills(result), Utf8NoBom);
        File.WriteAllText(Path.Combine(directory, TradesFile), FormatTrades(result), Utf8NoBom);
        File.WriteAllText(Path.Combine(directory, RejectedOrdersFile), FormatRejectedOrders(result), Utf8NoBom);
        File.WriteAllText(Path.Combine(directory, HoldingsFile), FormatHoldings(result), Utf8NoBom);
        return text;
    }

    public static string FormatSummary(BacktestResult result, BacktestSummary summary, bool isFrameworkCheck)
    {
        var settings = result.Settings;
        var b = new StringBuilder();

        if (result.UsesSyntheticData)
        {
            b.AppendLine(SyntheticWarning).AppendLine();
        }

        if (isFrameworkCheck)
        {
            b.AppendLine(FrameworkCheckWarning).AppendLine();
        }

        b.AppendLine("== 검증 결과 ==");
        b.AppendLine($"규칙: {result.StrategyName}");
        b.AppendLine(summary.TradingDays == 0
            ? "기간: 시세가 있는 날 없음"
            : $"기간: {result.Days[0].Date:yyyy-MM-dd} ~ {result.Days[^1].Date:yyyy-MM-dd} (거래일 {summary.TradingDays}일)");
        b.AppendLine($"시세 출처: {(result.DataSources.Count == 0 ? "(읽은 파일 없음)" : string.Join(", ", result.DataSources))}");
        b.AppendLine($"감시 종목: {result.WatchlistDescription}");
        b.AppendLine(WatchlistCoverage.Of(result.Days.Select(d => new WatchlistDay(d.Date, d.WatchedSymbols, d.WatchedSymbolsWithData, d.WatchlistOrigin))).Describe());
        b.AppendLine();

        b.AppendLine("-- 세후 수익 (수수료, 거래세, 호가 차이를 모두 뺀 값) --");
        b.AppendLine($"시작 금액: {Won(summary.InitialCash)}");
        b.AppendLine($"끝 평가 금액: {Won(summary.FinalEquity)}");
        b.AppendLine($"순손익: {SignedWon(summary.NetPnL)} (누적 {Percent(summary.TotalReturnRate)})");
        b.AppendLine($"하루 평균 수익률: {Percent(summary.AverageDailyReturnRate)} (중앙값 {Percent(summary.MedianDailyReturnRate)})");
        b.AppendLine($"오른 날 {summary.PositiveDays}일, 내린 날 {summary.NegativeDays}일, 변동 없는 날 {summary.FlatDays}일");
        b.AppendLine();

        if (summary.HoldingPeriod is { } h)
        {
            AppendHoldingPeriod(b, result, h);
        }

        b.AppendLine($"-- 하루 {Percent(summary.TargetDailyReturnRate)} 잣대와 비교 --");
        b.AppendLine($"잣대 이상인 날: {summary.DaysAtOrAboveTarget}일 / {summary.TradingDays}일 ({Percent(summary.ShareOfDaysAtOrAboveTarget)})");
        b.AppendLine($"하루 평균 수익률 - 잣대: {SignedPercentPoints(summary.AverageDailyReturnMinusTarget)}");
        b.AppendLine();

        b.AppendLine("-- 위험 --");
        b.AppendLine(summary.MaxDrawdownTroughDate is null
            ? "가장 큰 낙폭: 없음"
            : $"가장 큰 낙폭: {Percent(summary.MaxDrawdownRate)} ({Won(summary.MaxDrawdownAmount)}), " +
              $"{(summary.MaxDrawdownPeakDate is null ? "시작" : summary.MaxDrawdownPeakDate.Value.ToString("yyyy-MM-dd", Invariant))} 고점에서 " +
              $"{summary.MaxDrawdownTroughDate:yyyy-MM-dd}까지 (하루 끝 평가 금액 기준)");
        b.AppendLine(summary.WorstDay is null
            ? "가장 나쁜 날: 없음"
            : $"가장 나쁜 날: {summary.WorstDay.Date:yyyy-MM-dd} {Percent(summary.WorstDay.ReturnRate)} ({SignedWon(summary.WorstDay.NetPnL)})");
        b.AppendLine(summary.BestDay is null
            ? "가장 좋은 날: 없음"
            : $"가장 좋은 날: {summary.BestDay.Date:yyyy-MM-dd} {Percent(summary.BestDay.ReturnRate)} ({SignedWon(summary.BestDay.NetPnL)})");
        b.AppendLine($"현금이 가장 적었을 때: {Won(summary.MinimumCash)} (0 아래로 내려가지 않습니다)");
        b.AppendLine();

        b.AppendLine("-- 거래 --");
        b.AppendLine($"신호 {summary.SignalCount}건, 체결 {summary.FillCount}건 (매수 {summary.BuyFillCount}, 매도 {summary.SellFillCount}), 거래 대금 {Won(summary.TradedAmount)}");
        b.AppendLine($"끝난 거래(매도 기준) {summary.ClosedTradeCount}건: 이익 {summary.WinningTradeCount}건, 손실 {summary.LosingTradeCount}건, 이긴 비율 {Percent(summary.WinRate)}");
        b.AppendLine($"평균 이익 {SignedWon(summary.AverageWin)}, 평균 손실 {SignedWon(summary.AverageLoss)} (비용을 뺀 값)");
        b.AppendLine($"받아들여지지 않은 주문: RiskGuard {summary.RejectedByRiskGuard}건, 주문 시점 {summary.RejectedAtSubmission}건, 체결 시점 {summary.RejectedAtFill}건, 미체결 만료 {summary.ExpiredOrders}건");
        b.AppendLine($"현금이 모자라 수량이 줄어든 체결 {summary.QuantityReducedFills}건");
        b.AppendLine($"장 마감 전 정리로 판 것 {summary.FlattenFills}건, 그중 뒤 봉이 없어 마지막 종가로 판 것 {summary.FlattenAtLastCloseFills}건");
        b.AppendLine($"체결 수량이 그 봉 거래량의 10%를 넘은 체결 {summary.FillsAboveTenthOfBarVolume}건 (가장 큰 비율 {Percent(summary.MaxFillShareOfBarVolume)}). 많으면 체결 가정이 낙관적입니다.");
        b.AppendLine();

        b.AppendLine("-- 비용 --");
        b.AppendLine($"수수료 {Won(summary.Commission)} ({Percent(summary.CommissionShareOfCost)})");
        b.AppendLine($"거래세 {Won(summary.Tax)} ({Percent(summary.TaxShareOfCost)})");
        b.AppendLine($"호가 차이와 미끄러짐 {Won(summary.SpreadSlippageCost)} ({Percent(summary.SpreadSlippageShareOfCost)})");
        b.AppendLine($"비용 합계 {Won(summary.TotalCost)} (거래 대금의 {Percent(summary.CostRateOfTradedAmount)})");
        b.AppendLine($"비용을 모두 더해 돌려놓은 손익(참고): {SignedWon(summary.PnLBeforeCosts)}");
        if (summary.DividendGross > 0m || summary.DividendPaidCash > 0m)
        {
            b.AppendLine(
                $"현금 배당: 세전 {Won(summary.DividendGross)}, 원천징수({Percent(settings.Costs.DividendTaxRate, 1)}) {Won(summary.DividendTax)}, " +
                $"세후 {Won(summary.DividendNet)} (지급 현금 {Won(summary.DividendPaidCash)}, 미지급 채권 {Won(summary.DividendReceivableEnd)}, " +
                $"배당락일 뒤 공시 {summary.DividendsDisclosedAfterExDate}건)");
        }

        b.AppendLine();

        b.AppendLine("-- 가정 --");
        b.AppendLine($"체결: 신호가 난 봉이 아니라 그 종목의 다음 봉 시가에서, 주문에 불리한 쪽으로 {settings.Fills.AdverseTicks}틱 (호가 차이 {settings.Fills.SpreadTicks} + 미끄러짐 {settings.Fills.SlippageTicks}, KRX 호가 단위)");
        b.AppendLine($"수수료 {Percent(settings.Costs.CommissionRate, 4)} (매수와 매도 각각), 거래세 {Percent(settings.Costs.SellTaxRate, 4)} (매도 금액), 원 미만 {(settings.Costs.Rounding == CostRounding.Ceiling ? "올림" : "버림")}");
        b.AppendLine($"현물 계좌: 현금을 넘겨 사지 않고, 없는 주식을 팔지 않습니다. 판 돈은 {(settings.ProceedsUse == SaleProceedsUse.SameDay ? "체결 직후 같은 날" : "다음 거래일부터")} 다시 씁니다.");
        b.AppendLine(settings.FlattenAt is null
            ? "장 마감 전 정리: 끔 (보유를 다음 날로 넘깁니다)"
            : $"장 마감 전 정리: {settings.FlattenAt:HH\\:mm}부터 규칙을 부르지 않고 전량 매도");
        b.AppendLine($"RiskGuard: 1회 주문 한도 {Won(settings.Risk.MaxSingleOrderAmount)}, 일일 손실 한도 {Won(settings.Risk.MaxDailyLoss)}, 매수 마감 {settings.Risk.MarketSession.NewEntryCutoffTime:HH\\:mm}, 킬 스위치 {(settings.Risk.TradingEnabled ? "꺼짐(매매 허용)" : "켜짐(모든 주문 차단)")}");
        b.AppendLine($"전일 종가: 기준가 {summary.PreviousCloseBasePriceDays}종목·일, 기준가를 모른 날 {summary.PreviousCloseUnknownBaseDays}종목·일 " +
                     $"(그중 시가가 앞 종가에서 그날 가격제한폭(±30%, 2015-06-15 전 ±15%) 밖이라 전일 종가를 주지 않은 날 {summary.PreviousCloseWithheldDays}). 계수 표(--adjustments)가 덮는 날만 기준가를 압니다.");
        b.AppendLine("상한가와 하한가, 변동성 완화 장치, 거래 정지, 부분 체결은 흉내 내지 않습니다. docs/backtest.md 참고.");

        if (result.Notes.Count > 0)
        {
            b.AppendLine();
            b.AppendLine("-- 알림 --");
            const int shown = 20;
            foreach (var note in result.Notes.Take(shown))
            {
                b.AppendLine(note);
            }

            if (result.Notes.Count > shown)
            {
                b.AppendLine($"... 외 {result.Notes.Count - shown}건 (summary.json의 notes에 모두 있습니다)");
            }
        }

        if (result.UsesSyntheticData)
        {
            b.AppendLine().AppendLine(SyntheticWarning);
        }

        return b.ToString();
    }

    /// <summary>
    /// The holding-period part of the summary (docs/holding-period.md 7.1, 8.2): the liquidation value, the annualized
    /// return and drawdown against the goal, the gap / intraday / dividend split, the holding intervals and what is left.
    /// </summary>
    private static void AppendHoldingPeriod(StringBuilder b, BacktestResult result, HoldingPeriodSummary h)
    {
        b.AppendLine("-- 보유 기간과 목표 (날마다의 청산 가치: 지금 모두 팔면 손에 쥘 돈, 비용·거래세·배당세 뒤) --");
        b.AppendLine($"끝 청산 가치: {Won(h.LiquidationValueEnd)} (누적 {Percent(h.LiquidationReturnRate)}), 연 환산 {Percent(h.AnnualizedReturnRate)} " +
                     $"(거래일 {result.Days.Count}일, 한 해 {HoldingPeriodSummary.TradingDaysPerYear}거래일로 셈), 연 환산 Sharpe {h.AnnualizedSharpe.ToString("0.00", Invariant)}");
        b.AppendLine(h.MaxDrawdownTroughDate is null
            ? "청산 가치의 가장 큰 낙폭: 없음"
            : $"청산 가치의 가장 큰 낙폭: {Percent(h.MaxDrawdownRate)}, " +
              $"{(h.MaxDrawdownPeakDate is null ? "시작" : Date(h.MaxDrawdownPeakDate.Value))} 고점에서 {Date(h.MaxDrawdownTroughDate.Value)}까지");
        b.AppendLine(
            $"목표 (비용·세금·배당 뒤 연 {Percent(HoldingPeriodSummary.GoalAnnualReturn, 0)} 이상, 최대 낙폭 {Percent(HoldingPeriodSummary.GoalMaxDrawdown, 0)} 이내): " +
            (h.MeetsGoal ? "충족" : "미달") +
            $" (연 환산 {Percent(h.AnnualizedReturnRate)}, 낙폭 {Percent(h.MaxDrawdownRate)}). 과거의 성적은 앞으로를 약속하지 않습니다.");
        b.AppendLine($"손익 나눔: 밤 사이 갭 {SignedWon(h.GapPnL)}, 장중과 비용 {SignedWon(h.IntradayPnL)}, 현금 배당(세후) {SignedWon(h.DividendNet)}");
        b.AppendLine(
            $"보유 구간 {h.HoldingIntervals}개 ({h.DistinctSymbolsHeld}종목, 밤을 넘긴 것 {h.OvernightIntervals}개, 기간 끝에 남은 것 {h.OpenIntervalsAtEnd}개), " +
            $"보유한 날 {h.DaysWithHoldings}일");
        if (h.HoldingIntervals > 0)
        {
            b.AppendLine(
                $"보유 일수 (산 날 0일): 최소 {h.DaysHeldMin}, 중앙 {Number(h.DaysHeldMedian)}, 평균 {Number(Math.Round(h.DaysHeldMean, 1))}, 최대 {h.DaysHeldMax}. " +
                "분포: " + string.Join(", ", h.DaysHeldBuckets.Select(k => $"{k.Label}일 {k.Count}")));
        }

        if (h.EndingHoldings > 0)
        {
            b.AppendLine(
                $"기간 끝에 남은 보유 {h.EndingHoldings}종목: 팔지 않고 청산 가치 {Won(h.EndingHoldingsLiquidationValue)}로 셈, 평가 손익 {SignedWon(h.EndingUnrealizedPnL)}");
            const int shown = 20;
            foreach (var e in result.EndingHoldings.Take(shown))
            {
                b.AppendLine(
                    $"  {e.Symbol} {HoldingStyleName(e.Style)} 산 날 {(e.BoughtOn is { } bought ? Date(bought) : "모름")}, {e.Quantity}주, " +
                    $"평균 매수가 {Number(Math.Round(e.AveragePrice, 2))}, 마지막 값 {Number(e.LastPrice)}, 청산 가치 {Won(e.LiquidationValue)}, 평가 손익 {SignedWon(e.UnrealizedPnL)}");
            }

            if (result.EndingHoldings.Count > shown)
            {
                b.AppendLine($"  ... 외 {result.EndingHoldings.Count - shown}종목 (summary.json의 endingHoldings)");
            }
        }

        b.AppendLine();
    }

    private static string HoldingStyleName(HoldingStyle style) => style switch
    {
        HoldingStyle.Days => "days",
        HoldingStyle.Rebalance => "rebalance",
        HoldingStyle.Open => "open",
        _ => "same-day"
    };

    public static string FormatJson(BacktestResult result, BacktestSummary summary, bool isFrameworkCheck)
    {
        var settings = result.Settings;
        var document = new
        {
            formatVersion = "1.0",
            strategy = result.StrategyName,
            isFrameworkCheck,
            syntheticData = result.UsesSyntheticData,
            warning = result.UsesSyntheticData ? SyntheticWarning : null,
            dataSources = result.DataSources,
            watchlist = result.WatchlistDescription,
            firstDate = result.Days.Count == 0 ? null : result.Days[0].Date.ToString("yyyy-MM-dd", Invariant),
            lastDate = result.Days.Count == 0 ? null : result.Days[^1].Date.ToString("yyyy-MM-dd", Invariant),
            assumptions = new
            {
                fill = "next bar open of the symbol, moved against the order by adverseTicks KRX ticks; never the signal bar",
                adverseTicks = settings.Fills.AdverseTicks,
                spreadTicks = settings.Fills.SpreadTicks,
                slippageTicks = settings.Fills.SlippageTicks,
                commissionRate = settings.Costs.CommissionRate,
                sellTaxRate = settings.Costs.SellTaxRate,
                costRounding = settings.Costs.Rounding,
                saleProceedsUse = settings.ProceedsUse,
                flattenAt = settings.FlattenAt?.ToString("HH\\:mm", Invariant),
                targetDailyReturn = settings.TargetDailyReturn,
                risk = new
                {
                    tradingEnabled = settings.Risk.TradingEnabled,
                    maxSingleOrderAmount = settings.Risk.MaxSingleOrderAmount,
                    maxDailyLoss = settings.Risk.MaxDailyLoss,
                    duplicateOrderCooldown = settings.Risk.DuplicateOrderCooldown.ToString("c", Invariant),
                    marketOpenTime = settings.Risk.MarketSession.MarketOpenTime.ToString("HH\\:mm", Invariant),
                    newEntryCutoffTime = settings.Risk.MarketSession.NewEntryCutoffTime.ToString("HH\\:mm", Invariant),
                    marketCloseTime = settings.Risk.MarketSession.MarketCloseTime.ToString("HH\\:mm", Invariant)
                }
            },
            engine = result.Engine,
            summary,
            endingHoldings = result.EndingHoldings,
            notes = result.Notes
        };

        return JsonSerializer.Serialize(document, JsonOptions) + "\n";
    }

    public static string FormatDaily(BacktestResult result)
    {
        var csv = new CsvBuilder(
            "date", "start_equity", "end_equity", "net_pnl", "return_rate", "cumulative_return_rate",
            "met_target", "fills", "closed_trades", "traded_amount", "commission", "tax", "spread_slippage_cost",
            "end_cash", "open_positions", "watched_symbols", "watched_symbols_with_data", "watchlist_origin",
            "liquidation_value", "gap_pnl", "dividend_net");
        foreach (var d in result.Days)
        {
            csv.Row(
                Date(d.Date), Number(d.StartEquity), Number(d.EndEquity), Number(d.NetPnL), Number(d.ReturnRate),
                Number(d.CumulativeReturnRate), d.ReturnRate >= result.Settings.TargetDailyReturn ? "true" : "false",
                Number(d.FillCount), Number(d.ClosedTradeCount), Number(d.TradedAmount), Number(d.Commission),
                Number(d.Tax), Number(d.SpreadSlippageCost), Number(d.EndCash), Number(d.OpenPositions),
                Number(d.WatchedSymbols), Number(d.WatchedSymbolsWithData), d.WatchlistOrigin,
                Number(d.LiquidationValue ?? d.EndEquity), Number(d.GapPnL), Number(d.DividendNet));
        }

        return csv.ToString();
    }

    /// <summary>One row per holding interval (docs/holding-period.md 8.2, 보유 구간).</summary>
    public static string FormatHoldings(BacktestResult result)
    {
        var csv = new CsvBuilder("symbol", "holding", "bought_on", "sold_on", "trading_days_held", "realized_pnl");
        foreach (var i in result.HoldingIntervals)
        {
            csv.Row(i.Symbol, HoldingStyleName(i.Style), Date(i.BoughtOn), i.SoldOn is { } sold ? Date(sold) : string.Empty,
                Number(i.TradingDaysHeld), Number(i.RealizedPnL));
        }

        return csv.ToString();
    }

    public static string FormatSignals(BacktestResult result)
    {
        var csv = new CsvBuilder(
            "date", "time", "evaluated_symbol", "symbol", "side", "type", "quantity", "limit_price", "reason");
        foreach (var s in result.Signals)
        {
            csv.Row(
                Date(s.Date), Time(s.Time), s.EvaluatedSymbol, s.Symbol, s.Side.ToString(), s.Type.ToString(),
                Number(s.Quantity), s.LimitPrice is null ? string.Empty : Number(s.LimitPrice.Value), s.Reason);
        }

        return csv.ToString();
    }

    public static string FormatFills(BacktestResult result)
    {
        var csv = new CsvBuilder(
            "date", "time", "signal_time", "symbol", "side", "type", "kind", "requested_quantity", "quantity",
            "reference_price", "price", "amount", "commission", "tax", "spread_slippage_cost", "cash_after",
            "bar_volume", "reason");
        foreach (var f in result.Fills)
        {
            csv.Row(
                Date(f.Date), Time(f.Time), Time(f.SignalTime), f.Symbol, f.Side.ToString(), f.Type.ToString(),
                f.Kind.ToString(), Number(f.RequestedQuantity), Number(f.Quantity), Number(f.ReferencePrice),
                Number(f.Price), Number(f.Amount), Number(f.Commission), Number(f.Tax),
                Number(f.SpreadSlippageCost), Number(f.CashAfter), Number(f.BarVolume), f.Reason);
        }

        return csv.ToString();
    }

    public static string FormatTrades(BacktestResult result)
    {
        var csv = new CsvBuilder(
            "date", "time", "symbol", "quantity", "average_buy_price", "sell_price", "gross_pnl",
            "buy_commission", "sell_commission", "tax", "net_pnl");
        foreach (var t in result.Trades)
        {
            csv.Row(
                Date(t.Date), Time(t.Time), t.Symbol, Number(t.Quantity), Number(t.AverageBuyPrice),
                Number(t.SellPrice), Number(t.GrossPnL), Number(t.BuyCommission), Number(t.SellCommission),
                Number(t.Tax), Number(t.NetPnL));
        }

        return csv.ToString();
    }

    public static string FormatRejectedOrders(BacktestResult result)
    {
        var csv = new CsvBuilder("date", "time", "symbol", "side", "type", "quantity", "price", "stage", "reason");
        foreach (var r in result.RejectedOrders)
        {
            csv.Row(
                Date(r.Date), Time(r.Time), r.Symbol, r.Side.ToString(), r.Type.ToString(), Number(r.Quantity),
                Number(r.Price), r.Stage.ToString(), r.Reason);
        }

        return csv.ToString();
    }

    private static string Won(decimal value) => Math.Round(value, 0, MidpointRounding.AwayFromZero).ToString("#,0", Invariant) + "원";

    private static string SignedWon(decimal value)
    {
        var rounded = Math.Round(value, 0, MidpointRounding.AwayFromZero);
        return (rounded > 0m ? "+" : string.Empty) + rounded.ToString("#,0", Invariant) + "원";
    }

    private static string Percent(decimal rate, int decimals = 2) =>
        (rate * 100m).ToString("F" + decimals.ToString(Invariant), Invariant) + "%";

    private static string SignedPercentPoints(decimal rate)
    {
        var points = rate * 100m;
        return (points > 0m ? "+" : string.Empty) + points.ToString("F2", Invariant) + "%p";
    }

    private static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", Invariant);

    private static string Time(TimeOnly time) => time.ToString("HH\\:mm", Invariant);

    private static string Number(decimal value) => value.ToString("0.############", Invariant);

    private static string Number(long value) => value.ToString(Invariant);

    internal sealed class CsvBuilder
    {
        private readonly StringBuilder _builder = new();
        private readonly int _columns;

        public CsvBuilder(params string[] header)
        {
            _columns = header.Length;
            Row(header);
        }

        public void Row(params string[] fields)
        {
            if (fields.Length != _columns)
            {
                throw new InvalidOperationException($"CSV row has {fields.Length} fields, expected {_columns}.");
            }

            for (var i = 0; i < fields.Length; i++)
            {
                if (i > 0)
                {
                    _builder.Append(',');
                }

                _builder.Append(Escape(fields[i]));
            }

            _builder.Append('\n');
        }

        public override string ToString() => _builder.ToString();

        private static string Escape(string field) =>
            field.AsSpan().IndexOfAny(",\"\r\n") < 0 ? field : "\"" + field.Replace("\"", "\"\"") + "\"";
    }
}
