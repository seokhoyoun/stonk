namespace Stonk.Backtest.Search;

/// <summary>
/// The shape of a stretch's daily returns after every cost: what the deflated Sharpe
/// ratio needs (docs/rule-blocks.md 3.1). Every day of the stretch counts, days without
/// a trade as a return of zero.
/// </summary>
/// <param name="Days">Trading days of the stretch (T).</param>
/// <param name="Sharpe">Mean over standard deviation of the daily returns, per day (not annualised); 0 when they do not vary.</param>
/// <param name="Skewness">Third standardised moment; 0 when the returns do not vary.</param>
/// <param name="Kurtosis">Fourth standardised moment, not excess (3 for a normal distribution); 3 when the returns do not vary.</param>
public sealed record ReturnShape(int Days, double Sharpe, double Skewness, double Kurtosis)
{
    public static readonly ReturnShape Empty = new(0, 0d, 0d, 3d);

    public static ReturnShape Of(IReadOnlyList<decimal> dailyReturns)
    {
        ArgumentNullException.ThrowIfNull(dailyReturns);
        var n = dailyReturns.Count;
        if (n == 0)
        {
            return Empty;
        }

        var values = dailyReturns.Select(r => (double)r).ToArray();
        var mean = values.Sum() / n;
        double m2 = 0d, m3 = 0d, m4 = 0d;
        foreach (var value in values)
        {
            var d = value - mean;
            var d2 = d * d;
            m2 += d2;
            m3 += d2 * d;
            m4 += d2 * d2;
        }

        m2 /= n;
        m3 /= n;
        m4 /= n;

        // A stretch whose returns never vary (no trade at all, say) has no Sharpe ratio worth the name.
        if (n < 2 || m2 <= 1e-24)
        {
            return new ReturnShape(n, 0d, 0d, 3d);
        }

        var deviation = Math.Sqrt(m2 * n / (n - 1));
        return new ReturnShape(n, mean / deviation, m3 / Math.Pow(m2, 1.5), m4 / (m2 * m2));
    }
}

/// <summary>
/// The deflated Sharpe ratio (Bailey and López de Prado, 2014; docs/rule-blocks.md 3.1):
/// the probability that a candidate's true Sharpe ratio is above what the best of
/// <c>N</c> candidates without any edge would show by luck alone.
/// </summary>
public static class DeflatedSharpe
{
    /// <summary>The owner's decision (docs/rule-blocks.md 3.3): a recipe needs at least this on the check part and on the held-back stretch.</summary>
    public const double Threshold = 0.95;

    private const double EulerGamma = 0.5772156649015329;

    /// <summary>
    /// The expected best Sharpe ratio of <paramref name="trials"/> candidates without any
    /// edge whose Sharpe ratios spread with <paramref name="variance"/>: the bar the chosen one must clear.
    /// 0 for a single trial (then the deflated Sharpe ratio is the probability the true Sharpe ratio is above 0).
    /// </summary>
    public static double ExpectedMaxSharpe(long trials, double variance)
    {
        if (trials <= 1 || variance <= 0d)
        {
            return 0d;
        }

        var n = (double)trials;
        return Math.Sqrt(variance) * (
            (1d - EulerGamma) * InverseNormal(1d - 1d / n) +
            EulerGamma * InverseNormal(1d - 1d / (n * Math.E)));
    }

    /// <summary>
    /// The probability that the true Sharpe ratio behind <paramref name="shape"/> is above
    /// <paramref name="benchmark"/>, allowing for the length of the stretch, its skewness and its kurtosis.
    /// </summary>
    public static double Probability(ReturnShape shape, double benchmark)
    {
        ArgumentNullException.ThrowIfNull(shape);
        if (shape.Days < 2)
        {
            return 0d;
        }

        var sr = shape.Sharpe;
        var spread = 1d - shape.Skewness * sr + (shape.Kurtosis - 1d) / 4d * sr * sr;
        var z = (sr - benchmark) * Math.Sqrt(shape.Days - 1) / Math.Sqrt(Math.Max(spread, 1e-12));
        return NormalCdf(z);
    }

    /// <summary>
    /// How much the daily Sharpe ratio of a candidate without any edge spreads, measured on <paramref name="days"/>
    /// trading days: 1 / (T - 1) (the variance of the estimate when the true Sharpe ratio is 0). 0 for fewer than two days.
    /// </summary>
    public static double NullVariance(int days) => days < 2 ? 0d : 1d / (days - 1);

    /// <summary>The sample variance of <paramref name="values"/> (0 for fewer than two).</summary>
    public static double Variance(IReadOnlyList<double> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count < 2)
        {
            return 0d;
        }

        var mean = values.Sum() / values.Count;
        return values.Sum(v => (v - mean) * (v - mean)) / (values.Count - 1);
    }

    /// <summary>
    /// The standard normal distribution function (Hart's double precision algorithm as given by
    /// G. West, "Better approximations to cumulative normal functions", 2005; about 1e-14).
    /// </summary>
    public static double NormalCdf(double x)
    {
        var ax = Math.Abs(x);
        double tail;
        if (ax > 37d)
        {
            tail = 0d;
        }
        else if (ax < 7.07106781186547)
        {
            var top = 3.52624965998911e-02;
            top = top * ax + 0.700383064443688;
            top = top * ax + 6.37396220353165;
            top = top * ax + 33.912866078383;
            top = top * ax + 112.079291497871;
            top = top * ax + 221.213596169931;
            top = top * ax + 220.206867912376;
            var bottom = 8.83883476483184e-02;
            bottom = bottom * ax + 1.75566716318264;
            bottom = bottom * ax + 16.064177579207;
            bottom = bottom * ax + 86.7807322029461;
            bottom = bottom * ax + 296.564248779674;
            bottom = bottom * ax + 637.333633378831;
            bottom = bottom * ax + 793.826512519948;
            bottom = bottom * ax + 440.413735824752;
            tail = Math.Exp(-ax * ax / 2d) * top / bottom;
        }
        else
        {
            var fraction = ax + 0.65;
            fraction = ax + 4d / fraction;
            fraction = ax + 3d / fraction;
            fraction = ax + 2d / fraction;
            fraction = ax + 1d / fraction;
            tail = Math.Exp(-ax * ax / 2d) / fraction / 2.506628274631;
        }

        return x > 0d ? 1d - tail : tail;
    }

    /// <summary>The inverse of <see cref="NormalCdf"/> (Acklam's rational approximation, one Halley step).</summary>
    public static double InverseNormal(double p)
    {
        if (p <= 0d)
        {
            return double.NegativeInfinity;
        }

        if (p >= 1d)
        {
            return double.PositiveInfinity;
        }

        ReadOnlySpan<double> a = [-3.969683028665376e+01, 2.209460984245205e+02, -2.759285104469687e+02, 1.383577518672690e+02, -3.066479806614716e+01, 2.506628277459239e+00];
        ReadOnlySpan<double> b = [-5.447609879822406e+01, 1.615858368580409e+02, -1.556989798598866e+02, 6.680131188771972e+01, -1.328068155288572e+01];
        ReadOnlySpan<double> c = [-7.784894002430293e-03, -3.223964580411365e-01, -2.400758277161838e+00, -2.549732539343734e+00, 4.374664141464968e+00, 2.938163982698783e+00];
        ReadOnlySpan<double> d = [7.784695709041462e-03, 3.224671290700398e-01, 2.445134137142996e+00, 3.754408661907416e+00];
        const double low = 0.02425;

        double x;
        if (p < low)
        {
            var q = Math.Sqrt(-2d * Math.Log(p));
            x = (((((c[0] * q + c[1]) * q + c[2]) * q + c[3]) * q + c[4]) * q + c[5]) / ((((d[0] * q + d[1]) * q + d[2]) * q + d[3]) * q + 1d);
        }
        else if (p <= 1d - low)
        {
            var q = p - 0.5;
            var r = q * q;
            x = (((((a[0] * r + a[1]) * r + a[2]) * r + a[3]) * r + a[4]) * r + a[5]) * q / (((((b[0] * r + b[1]) * r + b[2]) * r + b[3]) * r + b[4]) * r + 1d);
        }
        else
        {
            var q = Math.Sqrt(-2d * Math.Log(1d - p));
            x = -(((((c[0] * q + c[1]) * q + c[2]) * q + c[3]) * q + c[4]) * q + c[5]) / ((((d[0] * q + d[1]) * q + d[2]) * q + d[3]) * q + 1d);
        }

        // One Halley step on the exact distribution function.
        var e = NormalCdf(x) - p;
        var u = e * Math.Sqrt(2d * Math.PI) * Math.Exp(x * x / 2d);
        return x - u / (1d + x * u / 2d);
    }
}
