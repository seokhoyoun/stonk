namespace Stonk.Backtest.LongHistory;

/// <summary>A dated stretch the gate report shows on its own (docs/long-history.md 4.4).</summary>
public sealed record GateRegime(string Key, string Name, DateOnly From, DateOnly To);

/// <summary>
/// The fixed numbers of the long-history gate (docs/long-history.md 4.2–4.4). They are constants, never options: changing
/// one needs a pull request to that document and the owner's decision, and the gate's ledger then counts from a new
/// <see cref="CriteriaVersion"/> (4.2 point 3).
/// </summary>
public static class LongHistoryRules
{
    /// <summary>The gate's first day: the first trading day of 2000.</summary>
    public static readonly DateOnly GateFrom = new(2000, 1, 4);

    /// <summary>
    /// The gate's last day (docs/daily-base-search.md 2.2, owner's decision 2026-12-22, D7): the last trading day of
    /// 2009 (part A only). Because the daily-base search reads 2010–2025, the gate never reads a day after 2009-12-30 so
    /// no day is used twice (docs/long-history.md 4.2 point 4).
    /// </summary>
    public static readonly DateOnly GateTo = new(2009, 12, 30);

    /// <summary>
    /// The last day stored in a <c>long-daily build</c> folder: the day before the common period with minute bars
    /// (2022-11-23) begins. Part B (2010-01-04 ~ 2022-11-22) stays in the folder for <c>long-daily join</c> (D2) and
    /// <c>long-daily survivorship</c> (7.2), while the gate stops at <see cref="GateTo"/>.
    /// </summary>
    public static readonly DateOnly LongDailyTo = new(2022, 11, 22);

    /// <summary>
    /// The version of <see cref="GateFrom"/>, <see cref="GateTo"/>, <see cref="MinReturn"/>, <see cref="MaxDrawdown"/>,
    /// <see cref="MinIntervals"/>, <see cref="MinAnnualReturn"/> and <see cref="Regimes"/>. Bumped to 2026-12-22 (D7)
    /// when the gate period narrowed to 2000-01-04 ~ 2009-12-30 so K counts fresh from this version.
    /// </summary>
    public const string CriteriaVersion = "2026-12-22";

    /// <summary>G1: the after-cost return over the whole gate must be above this (better than cash).</summary>
    public const decimal MinReturn = 0m;

    /// <summary>G2: the largest drop of the liquidation value over the whole gate must not be above this.</summary>
    public const decimal MaxDrawdown = 0.30m;

    /// <summary>G3: at least this many holding intervals (docs/holding-period.md 8.2 point 6); fewer is "cannot tell" and fails.</summary>
    public const int MinIntervals = 30;

    /// <summary>G4: the annualized after-cost return over the whole gate must reach this (owner's decision 2026-12-20: a pass condition, not a reference).</summary>
    public const decimal MinAnnualReturn = 0.20m;

    /// <summary>The two regimes shown in the gate report (2000–2009; docs/daily-base-search.md 2.2, D7). They pass or fail nothing.</summary>
    public static readonly IReadOnlyList<GateRegime> Regimes =
    [
        new("dotcom", "2000년 닷컴 붕괴", new DateOnly(2000, 1, 4), new DateOnly(2001, 12, 31)),
        new("gfc", "2008년 금융위기", new DateOnly(2007, 10, 1), new DateOnly(2009, 3, 31))
    ];

    /// <summary>The two later regimes moved out of the gate into the daily-base search report for reference only (docs/daily-base-search.md 2.2).</summary>
    public static readonly IReadOnlyList<GateRegime> SearchRegimes =
    [
        new("covid", "2020년 폭락", new DateOnly(2020, 1, 2), new DateOnly(2020, 6, 30)),
        new("bear-2022", "2022년 하락장", new DateOnly(2022, 1, 3), new DateOnly(2022, 11, 22))
    ];

    /// <summary>The source mark of a part A number (docs/long-history.md 2.3 point 1).</summary>
    public const string SurvivorLabel = "생존 편향: 지금 상장 종목만 (토스 일봉)";

    /// <summary>The source mark of a part B number from data.go.kr (2020 on).</summary>
    public const string AllSymbolsLabel = "전 종목 (공공데이터포털)";

    /// <summary>The source mark of a part B number from KRX's daily trading files (2010–2019, docs/long-history.md 2.4).</summary>
    public const string KrxLabel = "전 종목 (KRX 일별매매)";

    /// <summary>The first day the daily price limit was ±30% (before it, ±15%; docs/long-history.md 5.1, L5).</summary>
    public static readonly DateOnly ThirtyPercentLimitFrom = new(2015, 6, 15);

    /// <summary>
    /// The daily price limit of a day as far as it is confirmed (docs/long-history.md 5.1): ±30% from 2015-06-15, ±15%
    /// before. That KOSDAQ's limit around 2000 may have been narrower is not confirmed and is not used.
    /// </summary>
    public static decimal PriceLimitOn(DateOnly day) => day >= ThirtyPercentLimitFrom ? 0.30m : 0.15m;
}
