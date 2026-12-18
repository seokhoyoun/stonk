namespace Stonk.Screener.Formula;

/// <summary>A company that passed every rule, with its figures (KRW) and how each was settled.</summary>
public sealed record ScreenedCompany(
    ListedStock Stock,
    string? Sector,
    long PriceKrw,
    PriceResolution PriceResolution,
    long MarketCapKrw,
    PriceResolution MarketCapResolution,
    long PreferredMarketCapKrw,
    TtmResult OperatingIncome,
    decimal HoldingAdjustmentKrw,
    decimal AdjustedEbitKrw,
    decimal NetWorkingCapitalKrw,
    BalanceResolution NetWorkingCapitalResolution,
    decimal PropertyPlantAndEquipmentKrw,
    BalanceResolution PropertyPlantAndEquipmentResolution,
    decimal NetFixedAssetsKrw,
    decimal NetInterestBearingDebtKrw,
    BalanceResolution NetDebtResolution,
    decimal NonControllingInterestKrw,
    BalanceResolution NonControllingInterestResolution,
    decimal InvestedTangibleCapitalKrw,
    decimal EnterpriseValueKrw,
    decimal RocPercent,
    decimal EyPercent);

/// <summary>The outcome for one company: screened, or left out and why.</summary>
public sealed record CompanyOutcome(ListedStock Stock, ScreenedCompany? Screened, ExclusionReason? Excluded, string? Detail = null);

/// <summary>Applies the formula and the cross-checks to what the sources said about one company.</summary>
public static class CompanyScreen
{
    public const string WiseReportSource = "WiseReport";
    public const string DaumSource = "Daum";
    public const string YahooSource = "Yahoo";

    public static CompanyOutcome Evaluate(CompanySources sources, string? sector, long preferredMarketCapKrw)
    {
        var stock = sources.Stock;
        if (Exclusions.ByIndustryOrName(sector, stock.Name) is { } early)
        {
            return new CompanyOutcome(stock, null, early);
        }

        if (sources.WiseReport is not { } wise)
        {
            return new CompanyOutcome(stock, null, ExclusionReason.NoStatements);
        }

        var balance = WiseReportBalance.From(wise.BalanceSheet);
        if (balance is null)
        {
            return new CompanyOutcome(stock, null, ExclusionReason.UnsplitBalanceSheet);
        }

        // Operating income: WiseReport's latest confirmed quarter is the reference; it must
        // have all four quarters.
        var income = wise.IncomeStatement;
        var wiseSeries = SeriesOf(income, WiseReportAccounts.OperatingIncome);
        if (income.Latest is not { } quarter || CrossCheck.TrailingFour(wiseSeries, quarter) is null)
        {
            return new CompanyOutcome(stock, null, ExclusionReason.MissingQuarters);
        }

        var ttm = CrossCheck.TrailingOperatingIncome(quarter,
        [
            (WiseReportSource, wiseSeries),
            (DaumSource, sources.DaumOperatingIncome),
            (YahooSource, sources.YahooFundamentals?.Get("OperatingIncome"))
        ])!;

        var adjustment = MagicFormula.HoldingCompanyAdjustment(
            SumLastFour(income, WiseReportAccounts.EquityMethodIncomeInRevenue),
            SumLastFour(income, WiseReportAccounts.FinancialIncomeInRevenue),
            SumLastFour(income, WiseReportAccounts.EquityMethodLossInCost));
        var ebit = ttm.MedianKrw + adjustment;

        // Price and market cap: Naver, Daum, and Yahoo as the tie-breaker.
        decimal? yahooPrice = sources.YahooQuote?.PriceKrw;
        var (price, priceHow) = CrossCheck.ResolvePrice(stock.PriceKrw, sources.DaumQuote?.PriceKrw, yahooPrice);
        decimal? yahooCap = yahooPrice is { } yp && stock.PriceKrw > 0
            ? yp * decimal.Round((decimal)stock.MarketCapKrw / stock.PriceKrw)
            : null;
        var (cap, capHow) = CrossCheck.ResolvePrice(stock.MarketCapKrw, sources.DaumQuote?.MarketCapKrw, yahooCap);
        if (price is null || cap is null)
        {
            return new CompanyOutcome(stock, null, ExclusionReason.PriceUnresolved,
                price is null ? "price" : "market cap");
        }

        // Balance sheet: averaged with Yahoo only at the same latest quarter.
        YahooBalance? yahoo = null;
        var sameQuarter = true;
        if (sources.YahooFundamentals is { } yf)
        {
            var yahooLatest = yf.Get("CurrentAssets").Select(v => (QuarterEnd?)v.Quarter).LastOrDefault();
            sameQuarter = yahooLatest == balance.Quarter;
            yahoo = YahooBalance.At(yf, balance.Quarter);
        }

        var (nwc, nwcHow) = CrossCheck.ResolveBalance(balance.NetWorkingCapital, yahoo?.NetWorkingCapital, sameQuarter);
        var (ppe, ppeHow) = CrossCheck.ResolveBalance(balance.PropertyPlantAndEquipment, yahoo?.PropertyPlantAndEquipment, sameQuarter);
        var (netDebt, debtHow) = CrossCheck.ResolveBalance(balance.NetInterestBearingDebt, yahoo?.NetInterestBearingDebt, sameQuarter);
        var (nci, nciHow) = CrossCheck.ResolveBalance(balance.NonControllingInterest, yahoo?.NonControllingInterest, sameQuarter);

        var nfa = MagicFormula.NetFixedAssets(ppe, balance.LongTermReceivables, balance.OtherNonCurrentAssets,
            balance.NonInterestBearingNonCurrentLiabilities);
        var capital = MagicFormula.InvestedTangibleCapital(nwc, nfa);
        var ev = MagicFormula.EnterpriseValue(cap.Value, preferredMarketCapKrw, nci, netDebt);

        if (ebit <= 0)
        {
            return new CompanyOutcome(stock, null, ExclusionReason.NonPositiveEbit);
        }

        if (capital <= 0)
        {
            return new CompanyOutcome(stock, null, ExclusionReason.NonPositiveCapital);
        }

        if (ev <= 0)
        {
            return new CompanyOutcome(stock, null, ExclusionReason.NonPositiveEnterpriseValue);
        }

        return new CompanyOutcome(stock, new ScreenedCompany(
            stock,
            sector,
            (long)decimal.Round(price.Value),
            priceHow,
            (long)decimal.Round(cap.Value),
            capHow,
            preferredMarketCapKrw,
            ttm,
            adjustment,
            ebit,
            nwc,
            nwcHow,
            ppe,
            ppeHow,
            nfa,
            netDebt,
            debtHow,
            nci,
            nciHow,
            capital,
            ev,
            MagicFormula.ReturnOnCapitalPercent(ebit, capital),
            MagicFormula.EarningsYieldPercent(ebit, ev)), null);
    }

    private static IReadOnlyList<QuarterValue> SeriesOf(WiseReportStatement statement, string account)
    {
        List<QuarterValue> values = [];
        for (var i = 0; i < statement.Quarters.Count; i++)
        {
            if (statement.Get(account, i) is { } v)
            {
                values.Add(new QuarterValue(statement.Quarters[i], v));
            }
        }

        return values;
    }

    private static decimal SumLastFour(WiseReportStatement statement, string account)
    {
        decimal sum = 0;
        for (var i = Math.Max(0, statement.Quarters.Count - 4); i < statement.Quarters.Count; i++)
        {
            sum += statement.Get(account, i) ?? 0m;
        }

        return sum;
    }
}
