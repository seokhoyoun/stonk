using System.Globalization;
using System.Text.Json;
using Stonk.Backtest.Data;
using Stonk.Backtest.LongHistory;
using Stonk.Backtest.Reporting;
using Stonk.Backtest.Search;
using Stonk.Backtest.Synthetic;
using Stonk.Core.Feeds;
using Stonk.Core.MarketData;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Strategies;

namespace Stonk.Backtest.Cli;

/// <summary>
/// The backtest command line: <c>run</c>, <c>search</c>, <c>verify-bundle</c>, <c>import-days</c>, <c>generate-synthetic</c>,
/// <c>strategies</c>. It reads and writes files only.
/// </summary>
public static partial class BacktestCommandLine
{
    public const int ExitOk = 0;
    public const int ExitFailed = 1;
    public const int ExitUsage = 2;

    /// <summary>The comparison of the minute and the fast daily engine that <c>run --engine compare</c> writes.</summary>
    public const string FastCompareFile = "fast-compare.txt";

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter output,
        TextWriter error,
        StrategyRegistry? registry = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        registry ??= StrategyRegistry.CreateDefault();

        if (args.Length == 0 || args[0] is "help" or "--help" or "-h")
        {
            output.Write(HelpText);
            output.Write(LongHistoryHelpText);
            return args.Length == 0 ? ExitUsage : ExitOk;
        }

        try
        {
            var options = Options.Parse(args.Skip(args[0] == "long-daily" ? 2 : 1));
            switch (args[0])
            {
                case "run":
                    return await RunBacktestAsync(options, registry, output, cancellationToken).ConfigureAwait(false);
                case "search":
                    return await SearchAsync(options, output, cancellationToken).ConfigureAwait(false);
                case "verify-bundle":
                    return VerifyBundle(options, output);
                case "import-days":
                    return ImportDays(options, output);
                case "generate-synthetic":
                    return GenerateSynthetic(options, output);
                case "long-daily" when args.Skip(1).FirstOrDefault() == "survivorship":
                    return await LongDailySurvivorshipAsync(options, output, cancellationToken).ConfigureAwait(false);
                case "long-daily":
                    return LongDaily(args.Skip(1).FirstOrDefault(), options, output);
                case "gate":
                    return await GateAsync(options, output, cancellationToken).ConfigureAwait(false);
                case "strategies":
                    options.RejectUnknown();
                    ListStrategies(registry, output);
                    return ExitOk;
                default:
                    throw new UsageException($"알 수 없는 명령 '{args[0]}'.");
            }
        }
        catch (UsageException ex)
        {
            error.WriteLine("사용법 오류: " + ex.Message);
            error.WriteLine("도움말: stonk-backtest --help");
            return ExitUsage;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            error.WriteLine("중단됨.");
            return ExitFailed;
        }
        catch (Exception ex) when (ex is MinuteBarFormatException
                                       or MinuteBarBundleException
                                       or MagicFormulaFeedValidationException
                                       or IOException
                                       or UnauthorizedAccessException
                                       or JsonException
                                       or ArgumentException
                                       or InvalidOperationException
                                       or InvalidDataException
                                       or FormatException
                                       or PriceAdjustmentFormatException)
        {
            error.WriteLine("실패: " + ex.Message);
            return ExitFailed;
        }
    }

    private static async Task<int> RunBacktestAsync(
        Options options,
        StrategyRegistry registry,
        TextWriter output,
        CancellationToken cancellationToken)
    {
        var dataPath = options.Required("data");
        var outDirectory = options.Required("out");
        var strategyName = options.Value("strategy");
        var recipePath = options.Value("recipe");
        var cash = options.RequiredDecimal("cash");
        var from = options.Date("from");
        var to = options.Date("to");
        var adjustmentsPath = options.Value("adjustments");
        var dailyPath = options.Value("daily");
        var engineChoice = options.Value("engine") ?? "minute";
        if (engineChoice is not ("minute" or "daily" or "compare"))
        {
            throw new UsageException($"--engine 은 minute, daily, compare 가운데 하나입니다 (받은 값: {engineChoice}).");
        }

        var extraTicks = options.Int("fast-extra-ticks") ?? DailyBacktest.DefaultExtraTicks;
        var common = CommonOptions.Read(options);

        var parameters = options.Parameters();
        options.RejectUnknown();
        common.Validate();

        if ((strategyName is null) == (recipePath is null))
        {
            throw new UsageException("--strategy <이름> 과 --recipe <레시피 파일> 가운데 하나만 주십시오.");
        }

        StrategyRegistration? registration = null;
        if (strategyName is not null && !registry.TryGet(strategyName, out registration))
        {
            throw new UsageException(
                $"규칙 '{strategyName}'을(를) 모릅니다. 쓸 수 있는 이름: {string.Join(", ", registry.All.Select(r => r.Name))}");
        }

        if (!Directory.Exists(dataPath) && !File.Exists(dataPath))
        {
            throw new UsageException($"시세 폴더나 묶음 파일 '{dataPath}'가 없습니다.");
        }

        var risk = common.LoadRisk();

        // A recipe is read with the worker's own checks; one the worker would refuse is refused here too.
        Recipe? recipe = null;
        if (recipePath is not null)
        {
            if (parameters.Count > 0)
            {
                throw new UsageException("--param 은 --recipe 와 함께 쓸 수 없습니다. 규칙의 숫자는 레시피에서만 옵니다.");
            }

            // Format 3 (a holding, docs/holding-period.md 4.1) is read here before the worker learns it (H8).
            var read = RecipeFile.Read(recipePath, acceptHoldingFormat: true);
            recipe = read.Recipe ?? throw new InvalidOperationException($"레시피를 쓸 수 없습니다: {read.Problem}");
        }

        BacktestSettings settings;
        Core.Interfaces.ITradingStrategy strategy;
        try
        {
            settings = common.Settings(cash, risk, from, to);
            strategy = recipe is not null
                ? recipe.CreateRule(RuleSettings.FromRisk(risk))
                : registration!.Create(parameters);
        }
        catch (ArgumentException ex)
        {
            throw new UsageException(ex.Message);
        }

        var watchlist = await common.LoadWatchlistAsync(risk, cancellationToken).ConfigureAwait(false);

        // A bundle (or an unpacked bundle) is checked against its manifest before anything runs.
        if (dailyPath is not null && !Directory.Exists(dailyPath))
        {
            throw new UsageException($"--daily 폴더 '{dailyPath}'가 없습니다.");
        }

        if (engineChoice != "minute")
        {
            if (dailyPath is null)
            {
                throw new UsageException($"--engine {engineChoice} 는 --daily <폴더> 와 함께 씁니다.");
            }

            if (DailyBacktest.WhyNot(strategy) is { } why)
            {
                throw new UsageException($"--engine {engineChoice}: 이 규칙은 일봉만으로 돌 수 없습니다 ({why}).");
            }

            if (extraTicks < 0)
            {
                throw new UsageException("--fast-extra-ticks 는 0 이상이어야 합니다.");
            }
        }
        else if (options.Value("fast-extra-ticks") is not null)
        {
            throw new UsageException("--fast-extra-ticks 는 --engine daily 또는 compare 와 함께 씁니다.");
        }

        if (recipe is not null)
        {
            output.WriteLine($"레시피: {recipe.Describe()}");
            if (recipe.Blocks?.Holding is { IsMultiDay: true } holding)
            {
                output.WriteLine(
                    $"  보유 방식 {Core.Rules.Blocks.HoldingCatalog.NameOf(holding.Kind)}: 정리(--flatten-at)는 당일 보유만 팝니다. 이 레시피의 보유는 날을 넘깁니다. " +
                    $"매수 한 번은 평가 금액 ÷ targetPositions({holding.TargetPositions})도 넘지 않습니다. " +
                    (holding.PositionWeightPercent is { } weight
                        ? $"종목 비중 한도는 레시피의 positionWeightPercent {weight.ToString(CultureInfo.InvariantCulture)}%입니다."
                        : "종목 비중 한도는 Risk:MaxPositionWeightPercent(기본 10%)입니다."));
                if (dailyPath is null)
                {
                    output.WriteLine("  --daily 가 없어 일봉이 없습니다: 일봉 블록은 거짓이고, 손절·추적 손절·목표 수익은 판단하지 않습니다.");
                }
            }

            output.WriteLine(
                $"  매수 한 번의 크기는 Risk:MaxSingleOrderAmount ({risk.MaxSingleOrderAmount.ToString("N0", Invariant)}원)와 주문 가능 현금 가운데 작은 쪽입니다. " +
                "레시피의 유효 기간은 서버에서만 봅니다. 여기서는 --from/--to 의 기간을 돌립니다.");
            output.WriteLine();
        }

        using var data = OpenedData.Open(dataPath, output);

        watchlist = common.WithRecordedDays(watchlist, data.BarsDirectory);

        // The factor table (docs/price-adjustment-format.md): a position carried over a split or rights day is adjusted.
        var adjustments = LoadAdjustments(adjustmentsPath, output);
        var dailyBars = dailyPath is null ? null : LoadDailyBars(data.BarsDirectory, dailyPath, adjustments, output);
        BacktestResult result;
        if (engineChoice == "daily")
        {
            // The fast engine runs on every daily-bar day of the range (docs/holding-period.md 7.3).
            result = await DailyBacktest.RunAsync(dailyBars!, watchlist, settings, strategy, adjustments, extraTicks, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            var engine = new BacktestEngine(
                new FileMinuteBarSource(new MinuteBarStore(data.BarsDirectory)), watchlist, settings, dailyBars, adjustments);
            result = await engine.RunAsync(strategy, cancellationToken).ConfigureAwait(false);
        }

        if (engineChoice == "compare")
        {
            // The same days as the minute run, the same rule (a fresh one), the fast engine's fills.
            var fastSettings = result.Days.Count == 0 ? settings : settings with { From = result.Days[0].Date, To = result.Days[^1].Date };
            var fast = await DailyBacktest.RunAsync(
                    dailyBars!, watchlist, fastSettings, recipe!.CreateRule(RuleSettings.FromRisk(risk)), adjustments, extraTicks, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            ReportWriter.WriteAll(Path.Combine(outDirectory, "fast"), fast, isFrameworkCheck: false);
            var comparison = DailyBacktest.Compare(result, fast).Describe();
            Directory.CreateDirectory(outDirectory);
            File.WriteAllText(Path.Combine(outDirectory, FastCompareFile), comparison, new System.Text.UTF8Encoding(false));
            output.Write(comparison);
            output.WriteLine();
        }

        var summaryText = ReportWriter.WriteAll(outDirectory, result, registration?.IsFrameworkCheck ?? false);
        output.Write(summaryText);
        output.WriteLine();
        output.WriteLine($"보고서 폴더: {outDirectory}");
        output.WriteLine(
            $"  {ReportWriter.SummaryTextFile}, {ReportWriter.SummaryJsonFile}, {ReportWriter.DailyFile}, " +
            $"{ReportWriter.SignalsFile}, {ReportWriter.FillsFile}, {ReportWriter.TradesFile}, {ReportWriter.RejectedOrdersFile}, {ReportWriter.HoldingsFile}" +
            (engineChoice == "compare" ? $", {FastCompareFile}, fast/" : string.Empty));
        return ExitOk;
    }

    /// <summary>
    /// The options <c>run</c> and <c>search</c> share: costs, fills, the flatten time,
    /// the risk settings and where the watchlist comes from. Both commands turn them
    /// into the same <see cref="BacktestSettings"/> and watchlist.
    /// </summary>
    private sealed class CommonOptions
    {
        private CommonOptions()
        {
        }

        public required string? Symbols { get; init; }

        public required string? FeedHistory { get; init; }

        public required int TopN { get; init; }

        public required string? RiskSettingsPath { get; init; }

        public required CostSettings Costs { get; init; }

        public required FillSettings Fills { get; init; }

        public required SaleProceedsUse Proceeds { get; init; }

        public required decimal TargetDailyReturn { get; init; }

        public required string? FlattenText { get; init; }

        public static CommonOptions Read(Options options)
        {
            var defaults = new BacktestSettings { InitialCash = 1m };
            return new CommonOptions
            {
                Symbols = options.Value("symbols"),
                FeedHistory = options.Value("feed-history"),
                TopN = options.Int("top-n") ?? new MagicFormulaFeedOptions().TopN,
                RiskSettingsPath = options.Value("risk-settings"),
                Costs = new CostSettings
                {
                    CommissionRate = options.Decimal("commission-rate") ?? defaults.Costs.CommissionRate,
                    SellTaxRate = options.Decimal("sell-tax-rate") ?? defaults.Costs.SellTaxRate,
                    Rounding = options.Choice("cost-rounding", new Dictionary<string, CostRounding>
                    {
                        ["ceiling"] = CostRounding.Ceiling,
                        ["floor"] = CostRounding.Floor
                    }) ?? defaults.Costs.Rounding
                },
                Fills = new FillSettings
                {
                    SpreadTicks = options.Int("spread-ticks") ?? defaults.Fills.SpreadTicks,
                    SlippageTicks = options.Int("slippage-ticks") ?? defaults.Fills.SlippageTicks
                },
                Proceeds = options.Choice("proceeds", new Dictionary<string, SaleProceedsUse>
                {
                    ["same-day"] = SaleProceedsUse.SameDay,
                    ["next-day"] = SaleProceedsUse.NextTradingDay
                }) ?? defaults.ProceedsUse,
                TargetDailyReturn = options.Decimal("target-daily-return") ?? defaults.TargetDailyReturn,
                FlattenText = options.Value("flatten-at")
            };
        }

        public void Validate()
        {
            if (TopN <= 0)
            {
                throw new UsageException("--top-n 은 1 이상이어야 합니다.");
            }
        }

        public RiskConfig LoadRisk() => RiskSettingsPath is null ? new RiskConfig() : LoadRiskConfig(RiskSettingsPath);

        /// <summary>The backtest settings. Throws <see cref="ArgumentException"/> for values the engine refuses.</summary>
        public BacktestSettings Settings(decimal cash, RiskConfig risk, DateOnly? from, DateOnly? to)
        {
            // The flatten time is one of the settings the live worker and the backtest share
            // (Risk:MarketSession:FlattenBeforeClose and FlattenTime). --flatten-at overrides it for one run.
            var flattenAt = FlattenText is null
                ? risk.MarketSession.EffectiveFlattenTime
                : FlattenText == "off" ? null : ParseTime(FlattenText, "flatten-at");
            var settings = new BacktestSettings
            {
                InitialCash = cash,
                Costs = Costs,
                Fills = Fills,
                FlattenAt = flattenAt,
                ProceedsUse = Proceeds,
                TargetDailyReturn = TargetDailyReturn,
                Risk = risk,
                From = from,
                To = to
            };
            settings.Validate();
            return settings;
        }

        /// <summary>The watchlist from --feed-history and --symbols; all symbols with data when neither is given.</summary>
        public async Task<IWatchlistSource> LoadWatchlistAsync(RiskConfig risk, CancellationToken cancellationToken)
        {
            var zone = MarketTimeZone.Resolve(risk.MarketSession.TimeZoneId);
            IWatchlistSource? fixedList = Symbols is null ? null : CreateFixedWatchlist(Symbols);
            if (FeedHistory is not null)
            {
                return await DatedFeedWatchlist
                    .LoadAsync(FeedHistory, TopN, fixedList, zone, risk.MarketSession.MarketOpenTime, cancellationToken)
                    .ConfigureAwait(false);
            }

            return fixedList ?? new AllDataSymbolsWatchlist();
        }

        /// <summary>
        /// The watchlists the worker recorded per day (daily archives, docs/data-sync.md)
        /// are used unless a feed history is given.
        /// </summary>
        public IWatchlistSource WithRecordedDays(IWatchlistSource watchlist, string barsDirectory) =>
            FeedHistory is null && RecordedDayWatchlist.TryLoad(barsDirectory, watchlist) is { } recorded ? recorded : watchlist;
    }

    /// <summary>
    /// The factor table of <c>--adjustments</c>, or <c>null</c> without one. With it the previous close is the day's
    /// base price on the days the table covers (docs/holding-period.md 5.5), and a position carried over a split or
    /// rights day is adjusted (5.3).
    /// </summary>
    private static PriceAdjustments? LoadAdjustments(string? path, TextWriter output)
    {
        if (path is null)
        {
            return null;
        }

        if (!File.Exists(path))
        {
            throw new UsageException($"--adjustments 파일 '{path}'가 없습니다.");
        }

        PriceAdjustments adjustments;
        try
        {
            adjustments = PriceAdjustments.Load(path);
        }
        catch (PriceAdjustmentFormatException ex)
        {
            throw new InvalidOperationException($"--adjustments 파일을 쓸 수 없습니다: {ex.Message}", ex);
        }

        output.WriteLine(
            $"가격 조정 계수 표: {path} ({adjustments.Count:N0}행, {adjustments.LastDate:yyyy-MM-dd}까지). 전일 종가는 그 날까지 기준가이고, " +
            "날을 넘긴 보유는 계수 날에 수량·평균 매수가를 고칩니다 (단주는 기준가로 현금 정산).");
        return adjustments;
    }

    /// <summary>
    /// The daily bars of <c>--daily</c> (docs/holding-period.md 5.7, 7.1): the data.go.kr files of the folder
    /// (<c>mf-history daily-bars</c>), and for a day without one the regular-session minute bars of the price folder.
    /// The server's Toss daily close is not used: it reflects trades after the regular session (issue #85). Read when a rule first looks, adjusted to each morning by the factor table.
    /// </summary>
    private static DailyBarHistory LoadDailyBars(string minuteData, string dailyFolder, PriceAdjustments? adjustments, TextWriter output)
    {
        var sources = new DailyBarSources(minuteData, dailyFolder);
        var dates = new DailyBarStore(dailyFolder, DailyBarFile.SourceDataGoKr).ListDates().ToHashSet();
        if (Directory.Exists(minuteData))
        {
            // A day data.go.kr does not have yet is folded from that day's regular-session minute bars.
            foreach (var date in new MinuteBarStore(minuteData).ListDates())
            {
                dates.Add(date);
            }
        }

        output.WriteLine(
            $"일봉(정규장 종가): {dailyFolder} 와, 그 날이 없으면 시세 폴더의 정규장 분봉, {dates.Count:N0}일. 규칙은 그날 아침 기준으로 고친 어제까지의 일봉을 봅니다" +
            (adjustments is null ? " (--adjustments 가 없어 분할·배당을 고치지 않습니다)." : "."));
        return new DailyBarHistory(
            dates,
            date => sources.Read(date).ToDictionary(p => p.Key, p => p.Value.Bar, StringComparer.Ordinal),
            adjustments);
    }

    /// <summary>
    /// Searches the numbers of the known rule types, ranks them by days the search did
    /// not see, and writes the ranking and a recipe (docs/rule-search.md). Every
    /// candidate is an ordinary backtest with the same settings <c>run</c> would use.
    /// </summary>
    private static async Task<int> SearchAsync(Options options, TextWriter output, CancellationToken cancellationToken)
    {
        var baseChoice = options.Value("base") ?? "minute";
        if (baseChoice is not ("minute" or "daily"))
        {
            throw new UsageException($"--base 는 minute 또는 daily 입니다 (받은 값 '{baseChoice}').");
        }

        var dailyBase = baseChoice == "daily";
        var dataPath = dailyBase ? options.Value("data") : options.Required("data");
        var outDirectory = options.Required("out");
        var cash = options.RequiredDecimal("cash");
        var from = options.Date("from");
        var to = options.Date("to");
        var common = CommonOptions.Read(options);
        var defaults = new SearchSettings();
        var cpu = CpuBudget.Detect();
        var threadsGiven = options.Value("threads") is not null;
        var noResume = OnOff(options, "resume") == false;
        var typesText = options.Value("types");
        var addonTypesText = options.Value("addon-types");
        var adjustmentsPath = options.Value("adjustments");
        var dailyPath = options.Value("daily");
        var gateLongDaily = options.Value("gate-long-daily");
        var gateSynthetic = options.Value("gate-synthetic");
        var holding = OnOff(options, "holding") ?? false;
        var blocksGiven = OnOff(options, "blocks");
        if (holding && blocksGiven == false)
        {
            throw new UsageException("--holding on 은 블록 조합을 찾습니다. --blocks off 와 함께 쓸 수 없습니다.");
        }

        if (dailyBase && !holding)
        {
            throw new UsageException("--base daily 는 --holding on 과 함께 씁니다 (docs/daily-base-search.md D5).");
        }

        if (addonTypesText is not null && (!dailyBase || dataPath is null))
        {
            throw new UsageException("--addon-types 는 --base daily 와 --data <분봉 폴더> 를 함께 줄 때만 씁니다 (docs/daily-base-search.md D6).");
        }

        if (dailyBase && adjustmentsPath is not null)
        {
            throw new UsageException("--base daily 는 탐색용 일봉 폴더(--daily) 안의 factors.csv 를 씁니다. --adjustments 는 주지 마십시오.");
        }

        if (gateSynthetic is not null && gateLongDaily is null)
        {
            throw new UsageException("--gate-synthetic 은 --gate-long-daily 와 함께 씁니다 (docs/daily-base-search.md D7).");
        }

        if (gateLongDaily is not null && !holding)
        {
            throw new UsageException("--gate-long-daily 는 --holding on 과 함께 씁니다 (긴 과거 관문은 여러 날 보유 일봉 후보만 잽니다).");
        }

        var search = new SearchSettings
        {
            Seed = options.Int("seed") ?? defaults.Seed,
            Population = options.Int("population") ?? defaults.Population,
            Generations = options.Int("generations") ?? defaults.Generations,
            Folds = options.Int("folds") ?? defaults.Folds,
            CheckShare = options.Decimal("check-share") ?? defaults.CheckShare,
            HoldoutShare = options.Decimal("holdout-share") ?? defaults.HoldoutShare,
            MinTrades = options.Int("min-trades") ?? defaults.MinTrades,
            MinTradedDays = options.Int("min-traded-days") ?? defaults.MinTradedDays,
            MinTradedSymbols = options.Int("min-traded-symbols") ?? defaults.MinTradedSymbols,
            TimeLimit = TimeLimitOption(options, defaults.TimeLimit),
            KeepPerType = options.Int("keep") ?? defaults.KeepPerType,
            StallGenerations = StallOption(options) ?? defaults.StallGenerations,
            Threads = options.Int("threads") ?? cpu.Threads,
            RuleTypes = typesText is null ? null : SplitList(typesText),
            AddonTypes = addonTypesText is null ? null : SplitList(addonTypesText),
            Blocks = blocksGiven ?? (holding || defaults.Blocks),
            MaxEntryBlocks = options.Int("max-entry-blocks") ?? defaults.MaxEntryBlocks,
            RecipeFormat = options.Int("recipe-format"),
            Holding = holding,
            DailyBase = dailyBase,
            HoldoutMonths = options.Int("holdout-months") ?? (dailyBase ? SearchSettings.DefaultDailyHoldoutMonths : defaults.HoldoutMonths),
            BaselineTopN = common.TopN
        };
        var recipeId = options.Value("recipe-id");
        var validFrom = options.Date("valid-from");
        var validTo = options.Date("valid-to");
        options.RejectUnknown();
        common.Validate();

        if (!search.Blocks && options.Value("max-entry-blocks") is not null)
        {
            throw new UsageException("--max-entry-blocks 는 --blocks on 과 함께 씁니다.");
        }

        if (!holding && (dailyPath is not null || options.Value("holdout-months") is not null))
        {
            throw new UsageException("--daily 와 --holdout-months 는 --holding on 과 함께 씁니다.");
        }

        if (holding && options.Value("holdout-share") is not null)
        {
            throw new UsageException("--holding on 은 남겨 둔 기간을 달로 정합니다 (--holdout-months). --holdout-share 는 쓰지 않습니다.");
        }

        if (holding && dailyPath is null)
        {
            throw new UsageException(dailyBase
                ? "--base daily 는 long-daily join 으로 만든 탐색용 일봉 폴더(--daily <폴더>)가 필요합니다."
                : "--holding on 은 --daily <일봉 폴더> 가 필요합니다 (일봉 블록, 날을 넘기는 청산, 빠른 판).");
        }

        if (dailyPath is not null && !Directory.Exists(dailyPath))
        {
            throw new UsageException($"--daily 폴더 '{dailyPath}'가 없습니다.");
        }

        if (gateLongDaily is not null && !Directory.Exists(gateLongDaily))
        {
            throw new UsageException($"--gate-long-daily 폴더 '{gateLongDaily}'가 없습니다 (long-daily build 로 만듭니다).");
        }

        if (gateSynthetic is not null && !Directory.Exists(gateSynthetic))
        {
            throw new UsageException($"--gate-synthetic 폴더 '{gateSynthetic}'가 없습니다 (long-daily synthetic 으로 만듭니다).");
        }

        if (gateLongDaily is not null)
        {
            // Validate long-daily and optional synthetic metadata before loading bars so wrong folders fail fast.
            var gateMeta = LongDailyBuild.ReadMeta(gateLongDaily);
            if (gateSynthetic is not null)
            {
                var synMeta = SyntheticDelisted.ReadMeta(gateSynthetic);
                if (!string.Equals(synMeta.LongDataVersion, gateMeta.DataVersion, StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        "가상 일봉 폴더가 다른 긴 일봉 폴더로 만든 것입니다 (자료의 판이 다름). 이 긴 일봉 폴더로 long-daily synthetic을 다시 돌리십시오.");
                }
            }
        }

        if (dailyBase)
        {
            if (File.Exists(Path.Combine(dailyPath!, SyntheticDelisted.MetaFile)))
            {
                throw new UsageException($"'{dailyPath}'는 가짜 시세 폴더({SyntheticDelisted.MetaFile})입니다. --base daily 는 long-daily join 으로 만든 탐색용 일봉 폴더만 받습니다.");
            }

            if (!SearchDailyJoin.IsSearchFolder(dailyPath!))
            {
                if (File.Exists(Path.Combine(dailyPath!, LongDailyBuild.MetaFile)))
                {
                    throw new UsageException($"'{dailyPath}'는 구간 A가 섞인 관문용 긴 일봉 폴더({LongDailyBuild.MetaFile})입니다. --base daily 는 long-daily join 으로 만든 탐색용 일봉 폴더({SearchDailyJoin.MetaFile})만 받습니다.");
                }

                throw new UsageException($"'{dailyPath}'에 {SearchDailyJoin.MetaFile}이 없습니다. --base daily 는 long-daily join 으로 만든 탐색용 일봉 폴더만 받습니다.");
            }
        }

        if (recipeId is not null && !RecipeIdPattern().IsMatch(recipeId))
        {
            throw new UsageException("--recipe-id 는 영문자, 숫자, '.', '_', '-' 1~64자여야 합니다.");
        }

        if (dataPath is not null && !Directory.Exists(dataPath) && !File.Exists(dataPath))
        {
            throw new UsageException($"시세 폴더나 묶음 파일 '{dataPath}'가 없습니다.");
        }

        var risk = common.LoadRisk();
        BacktestSettings settings;
        try
        {
            settings = common.Settings(cash, risk, from, to);
            search.Validate();
            FoldPlan.CheckOptions(search.Folds, search.CheckShare, search.HoldoutShare);
            if (holding && common.FeedHistory is null)
            {
                output.WriteLine("주의: --feed-history 가 없어 피드 순위가 없습니다. mf-rank 블록과 기준 후보(사서 들고 있기 등)는 사지 않습니다.");
            }
        }
        catch (ArgumentException ex)
        {
            throw new UsageException(ex.Message);
        }

        var rawWatchlist = await common.LoadWatchlistAsync(risk, cancellationToken).ConfigureAwait(false);
        var watchlist = rawWatchlist;
        using var data = dataPath is null ? null : OpenedData.Open(dataPath, output);
        PreloadedMinuteBarSource? bars = null;
        FrozenWatchlist frozen;
        PriceAdjustments? adjustments;
        DailyBarHistory? dailyBars;
        SearchDelistings? delistings = null;
        SearchDailyInfo? dailyInfo = null;

        if (dailyBase)
        {
            var loading = System.Diagnostics.Stopwatch.StartNew();
            var (_, allDates) = SearchDailyFolder.Inspect(dailyPath!);
            var (_, activeDates, lookbackDates) = RuleSearch.SplitDailyDates(allDates, from, to);
            SearchPlan dailyPlan;
            try
            {
                dailyPlan = FoldPlan.PlanByMonths(activeDates, search.Folds, search.CheckShare, search.HoldoutMonths);
            }
            catch (ArgumentException ex)
            {
                throw new InvalidOperationException("기간이 탐색에 너무 짧습니다: " + ex.Message, ex);
            }

            // Narrow daily bars in memory to symbols that ever appear in the watchlist (docs/daily-base-search.md 6.2);
            // SearchDelistings is still built from every symbol in the folder.
            HashSet<string>? keepSymbols = null;
            if (common.FeedHistory is not null || common.Symbols is not null)
            {
                keepSymbols = new HashSet<string>(StringComparer.Ordinal);
                foreach (var date in activeDates)
                {
                    foreach (var symbol in watchlist.GetWatchlist(date, []).Symbols)
                    {
                        keepSymbols.Add(symbol);
                    }
                }
            }

            var loaded = SearchDailyFolder.Load(dailyPath!, keepSymbols);
            frozen = FrozenWatchlist.Freeze(watchlist, loaded.DailyBars, activeDates);
            if (data is not null)
            {
                // D6 minute-addon stage: load minute bars for the active daily period and validate fold/holdout coverage early.
                bars = PreloadedMinuteBarSource.Load(new FileMinuteBarSource(new MinuteBarStore(data.BarsDirectory)), activeDates[0], activeDates[^1]);
                var minuteDates = bars.ListDates();
                var addonRankingDates = minuteDates.Where(d => d >= activeDates[0] && d <= dailyPlan.RankingEnd).ToList();
                var addonHoldoutDates = minuteDates.Where(d => d >= dailyPlan.HoldoutFrom && d <= dailyPlan.HoldoutTo).ToList();
                try
                {
                    FoldPlan.PlanFoldsByMonths(addonRankingDates, search.Folds, search.CheckShare);
                }
                catch (ArgumentException ex)
                {
                    throw new InvalidOperationException("분봉 덧붙이기 단계(D6) 기간이 너무 짧습니다: " + ex.Message, ex);
                }

                if (addonHoldoutDates.Count < FoldPlan.MinHoldoutDays)
                {
                    throw new InvalidOperationException(
                        $"분봉 덧붙이기 단계(D6): 남겨 둔 기간({dailyPlan.HoldoutFrom:yyyy-MM-dd}~{dailyPlan.HoldoutTo:yyyy-MM-dd})의 분봉 거래일이 {addonHoldoutDates.Count}일뿐입니다 (최소 {FoldPlan.MinHoldoutDays}일 필요).");
                }
            }

            var heapMb = GC.GetTotalMemory(forceFullCollection: true) / (1024.0 * 1024.0);
            output.WriteLine(
                $"일봉을 메모리에 올렸습니다 (일봉 기본 탐색 D5): {loaded.Meta.Days.ToString(Invariant)}일 " +
                $"({loaded.Meta.From.ToString("yyyy-MM-dd", Invariant)} ~ {loaded.Meta.To.ToString("yyyy-MM-dd", Invariant)}), " +
                $"종목 {loaded.LoadedSymbols.ToString("N0", Invariant)} / {loaded.TotalFolderSymbols.ToString("N0", Invariant)}개" +
                (keepSymbols is not null ? " (감시 종목만 올림)" : "") +
                $", 봉 {loaded.BarCount.ToString("N0", Invariant)}개, 힙 {heapMb.ToString("0", Invariant)}MB " +
                $"({loading.Elapsed.TotalSeconds.ToString("0.0", Invariant)}초). 동시에 돌리는 검증 {search.Threads.ToString(Invariant)}개 " +
                (threadsGiven ? "(--threads)." : $"({cpu.Reason}. 다르게 하려면 --threads)."));
            if (bars is not null)
            {
                output.WriteLine(
                    $"분봉 덧붙이기 단계(D6) 시세를 메모리에 올렸습니다: 파일 {bars.FileCount.ToString(Invariant)}개 (구조체 배열 {bars.PackedFileCount.ToString(Invariant)}개), " +
                    $"봉 {bars.BarCount.ToString("N0", Invariant)}개, 쓸 분봉 블록 {string.Join(", ", search.AddonBlocks().Select(b => b.Name))}.");
            }

            if (lookbackDates.Count > 0)
            {
                output.WriteLine(
                    $"되돌아보기만 (매매하지 않음): {lookbackDates[0].ToString("yyyy-MM-dd", Invariant)} ~ {lookbackDates[^1].ToString("yyyy-MM-dd", Invariant)} " +
                    $"({lookbackDates.Count.ToString(Invariant)}거래일). 매매 시작일: {activeDates[0].ToString("yyyy-MM-dd", Invariant)}.");
            }

            var adjLastText = loaded.Adjustments.LastDate is { } adjLast ? $", {adjLast.ToString("yyyy-MM-dd", Invariant)}까지" : "";
            output.WriteLine(
                $"가격 조정 계수 표: {Path.Combine(dailyPath!, LongDailyBuild.FactorsFile)} ({loaded.Adjustments.Count.ToString("N0", Invariant)}행{adjLastText}). " +
                $"상장폐지 0원 대상 종목(D4): {loaded.Delistings.Delisted.Count.ToString("N0", Invariant)}개.");
            output.WriteLine($"감시 종목: {frozen.Describe()}");

            dailyBars = loaded.DailyBars;
            adjustments = loaded.Adjustments;
            delistings = loaded.Delistings;
            dailyInfo = new SearchDailyInfo(
                loaded.Meta.DataVersion,
                loaded.Meta.CashDividendFrom,
                loaded.Meta.Segments,
                loaded.LoadedSymbols,
                loaded.TotalFolderSymbols);
        }
        else
        {
            watchlist = common.WithRecordedDays(watchlist, data!.BarsDirectory);
            adjustments = LoadAdjustments(adjustmentsPath, output);
            dailyBars = dailyPath is null ? null : LoadDailyBars(data.BarsDirectory, dailyPath, adjustments, output);

            // The bars are read once; every backtest of the search reads them from memory.
            var loading = System.Diagnostics.Stopwatch.StartNew();
            bars = PreloadedMinuteBarSource.Load(new FileMinuteBarSource(new MinuteBarStore(data.BarsDirectory)), from, to);
            frozen = FrozenWatchlist.Freeze(watchlist, bars);
            // The managed heap after loading (a full collection first): the bars are held as struct arrays (issue #129).
            var heapMb = GC.GetTotalMemory(forceFullCollection: true) / (1024.0 * 1024.0);
            output.WriteLine(
                $"시세를 메모리에 올렸습니다: 파일 {bars.FileCount.ToString(Invariant)}개 (구조체 배열 {bars.PackedFileCount.ToString(Invariant)}개), " +
                $"봉 {bars.BarCount.ToString(Invariant)}개, 힙 {heapMb.ToString("0", Invariant)}MB " +
                $"({loading.Elapsed.TotalSeconds.ToString("0.0", Invariant)}초). 동시에 돌리는 검증 {search.Threads.ToString(Invariant)}개 " +
                (threadsGiven ? "(--threads)." : $"({cpu.Reason}. 다르게 하려면 --threads)."));
            output.WriteLine($"감시 종목: {frozen.Describe()}");

            var periodDays = bars.ListDates().Where(d => (from is null || d >= from) && (to is null || d <= to)).ToList();
            try
            {
                if (holding)
                {
                    FoldPlan.PlanByMonths(periodDays, search.Folds, search.CheckShare, search.HoldoutMonths);
                }
                else
                {
                    FoldPlan.Plan(periodDays, search.Folds, search.CheckShare, search.HoldoutShare);
                }
            }
            catch (ArgumentException ex)
            {
                throw new InvalidOperationException("기간이 탐색에 너무 짧습니다: " + ex.Message, ex);
            }
        }

        // The trial ledger: every search written to this folder on the same held-back stretch raises N (docs/rule-blocks.md 3.1),
        // and the long-history gate (docs/long-history.md 4.2, D7) records its reads in the same ledger.
        var ledgerPath = Path.Combine(outDirectory, TrialLedger.FileName);
        TrialLedger ledger;
        try
        {
            ledger = TrialLedger.Open(ledgerPath);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidOperationException(
                $"시도 장부 {ledgerPath}를 읽을 수 없어 멈춥니다 ({ex.Message}). 장부 없이 돌면 시도한 후보 수 N을 0부터 세게 되므로 " +
                "그냥 지나가지 않습니다. 파일을 고치거나, 그 기간의 이전 탐색을 세지 않아도 된다면 지우고 다시 돌리십시오.",
                ex);
        }

        var gateOutDirectory = Path.Combine(outDirectory, "gate");
        IChosenCandidateGate? gate = gateLongDaily is null
            ? null
            : new LongHistoryCandidateGate(gateLongDaily, ledger, settings, rawWatchlist, gateOutDirectory, gateSynthetic);

        // Resume: the finished backtests of an earlier run of the same search are not run again.
        var checkpointPath = Path.Combine(outDirectory, SearchCheckpoint.FileName);
        var fingerprint = new RuleSearch(bars, frozen, settings, search, adjustments: adjustments, dailyBars: dailyBars, gate: gate, delistings: delistings, dailyInfo: dailyInfo).Fingerprint();
        var start = CheckpointStart.Fresh;
        var checkpoint = noResume
            ? SearchCheckpoint.Create(checkpointPath, fingerprint)
            : SearchCheckpoint.Open(checkpointPath, fingerprint, out start);

        output.WriteLine(start switch
        {
            CheckpointStart.Resumed =>
                $"이어 하기: 같은 설정, 같은 시세로 끝낸 검증 {checkpoint.Count.ToString(Invariant)}개가 {checkpointPath}에 있어 이어서 돕니다. " +
                "끝낸 세대의 줄은 다시 돌지 않고 바로 찍힙니다.",
            CheckpointStart.Mismatch =>
                $"이어 하지 않습니다: {checkpointPath}는 다른 설정이나 다른 시세(또는 다른 판의 도구)로 돈 것입니다. 처음부터 돌고, 그 파일은 새 상태로 바뀝니다.",
            CheckpointStart.Unreadable =>
                $"이어 하지 않습니다: {checkpointPath}를 읽을 수 없습니다. 처음부터 돌고, 그 파일은 새 상태로 바뀝니다.",
            _ when noResume => $"이어 하지 않습니다 (--resume off). 처음부터 돌고, 상태는 {checkpointPath}에 새로 씁니다.",
            _ => $"상태를 세대마다 {checkpointPath}에 씁니다. 끊기면 같은 명령을 다시 돌리면 이어서 돕니다."
        });

        output.WriteLine(dailyBase
            ? $"시도 장부: {ledgerPath} (이전 탐색 {ledger.Count.ToString(Invariant)}번이 있습니다. 같은 남겨 둔 기간·{TrialLedger.StageDaily} 단계의 탐색이 시도한 후보는 모두 N₁에 들어갑니다)."
            : $"시도 장부: {ledgerPath} (이전 탐색 {ledger.Count.ToString(Invariant)}번이 있습니다. 같은 남겨 둔 기간의 탐색이 시도한 후보는 모두 N에 들어갑니다).");
        if (gate is not null)
        {
            output.WriteLine(
                $"긴 과거 관문(D7): {gateLongDaily} ({LongHistoryRules.GateFrom.ToString("yyyy-MM-dd", Invariant)} ~ {LongHistoryRules.GateTo.ToString("yyyy-MM-dd", Invariant)}, 기준 판 {LongHistoryRules.CriteriaVersion})" +
                (gateSynthetic is not null ? $", 가상 상장폐지 종목: {gateSynthetic}" : string.Empty) +
                ". 남겨 둔 기간을 넘은 1등(분봉 덧붙이기 채택 시 일봉 부분 R)에 한 번 겁니다.");
        }

        output.WriteLine(search.TimeLimit is { } limit
            ? $"탐색 시간 한도: {SearchReportWriter.Duration(limit)} (닿으면 새 세대를 시작하지 않고 그때까지 찾은 것으로 끝냅니다. 이어 하기 전의 탐색 시간도 셉니다)."
            : "탐색 시간 한도: 없음 (--time-limit off).");
        output.WriteLine();

        var runner = new RuleSearch(bars, frozen, settings, search, checkpoint, ledger, adjustments: adjustments, dailyBars: dailyBars, gate: gate, delistings: delistings, dailyInfo: dailyInfo);
        var outcome = await runner
            .RunAsync(e => output.WriteLine(e.Message), cancellationToken)
            .ConfigureAwait(false);
        if (runner.BacktestsReused > 0)
        {
            output.WriteLine($"이어 하기로 다시 돌지 않은 검증 {runner.BacktestsReused.ToString(Invariant)}번 (결과에는 돌린 것으로 셉니다).");
        }

        var firstDay = validFrom ?? RecipeStamp.NextWeekday(outcome.To);
        var lastDay = validTo ?? firstDay.AddDays(RecipeStamp.DefaultValidCalendarDays - 1);
        if (lastDay < firstDay)
        {
            throw new UsageException("--valid-to 가 --valid-from(또는 기본값인 기간 끝 다음 평일)보다 이릅니다.");
        }

        var zone = MarketTimeZone.Resolve(risk.MarketSession.TimeZoneId);
        var stamp = new RecipeStamp(
            recipeId ?? $"search-{outcome.To.ToString("yyyyMMdd", Invariant)}-seed{search.Seed.ToString(Invariant)}",
            TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone),
            firstDay,
            lastDay);
        var report = SearchReportWriter.WriteAll(outDirectory, outcome, stamp);
        output.WriteLine();
        output.Write(report);
        output.WriteLine();
        output.WriteLine($"결과 폴더: {outDirectory}");
        var gateFiles = outcome.Gate is not null && File.Exists(Path.Combine(gateOutDirectory, LongHistoryGate.ReportFile))
            ? $", gate/{LongHistoryGate.ReportFile}, gate/{LongHistoryGate.JsonFile}"
            : string.Empty;
        output.WriteLine($"  {SearchReportWriter.ReportFile}, {SearchReportWriter.RankingFile}, {SearchReportWriter.RecipeFileName}, {SearchReportWriter.DailyFile}{gateFiles}");

        // The server logs this hash and puts it in each virtual day's result: the same
        // hash there means the very file written here (docs/recipes.md).
        var recipeBytes = File.ReadAllBytes(Path.Combine(outDirectory, SearchReportWriter.RecipeFileName));
        output.WriteLine($"  {SearchReportWriter.RecipeFileName} sha256={Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(recipeBytes))}");
        return ExitOk;
    }

    /// <summary>
    /// <c>--time-limit</c>: <c>off</c>, or a time such as <c>6h</c>, <c>90m</c> or <c>30s</c> (a bare number is hours).
    /// </summary>
    private static TimeSpan? TimeLimitOption(Options options, TimeSpan? fallback)
    {
        var text = options.Value("time-limit");
        if (text is null)
        {
            return fallback;
        }

        if (text == "off")
        {
            return null;
        }

        var (number, unit) = text.Length > 0 && char.IsLetter(text[^1]) ? (text[..^1], text[^1]) : (text, 'h');
        if (!decimal.TryParse(number, NumberStyles.Number, Invariant, out var value) || value <= 0m || value > 10_000m)
        {
            throw new UsageException($"--time-limit 은 off 나 6h, 90m, 30s 꼴의 시간입니다 (받은 값 '{text}').");
        }

        return unit switch
        {
            'h' => TimeSpan.FromHours((double)value),
            'm' => TimeSpan.FromMinutes((double)value),
            's' => TimeSpan.FromSeconds((double)value),
            _ => throw new UsageException($"--time-limit 의 단위는 h, m, s 입니다 (받은 값 '{text}').")
        };
    }

    /// <summary><c>--stall-generations</c>: a number, or <c>off</c> (0) to always run every generation.</summary>
    private static int? StallOption(Options options) =>
        options.Value("stall-generations") is "off" ? 0 : options.Int("stall-generations");

    private static bool? OnOff(Options options, string key) => options.Value(key) switch
    {
        null => null,
        "on" => true,
        "off" => false,
        var other => throw new UsageException($"--{key} 는 on 이나 off 입니다 (받은 값 '{other}').")
    };

    [System.Text.RegularExpressions.GeneratedRegex("^[A-Za-z0-9._-]{1,64}$")]
    private static partial System.Text.RegularExpressions.Regex RecipeIdPattern();

    private static int VerifyBundle(Options options, TextWriter output)
    {
        var bundlePath = options.Required("bundle");
        options.RejectUnknown();
        if (!Directory.Exists(bundlePath) && !File.Exists(bundlePath))
        {
            throw new UsageException($"묶음 '{bundlePath}'가 없습니다.");
        }

        using var data = OpenedData.Open(bundlePath, output);
        if (data.Manifest is null)
        {
            throw new MinuteBarBundleException($"'{bundlePath}'에는 {MinuteBarBundle.ManifestName}이 없습니다. 묶음이 아닙니다.");
        }

        output.WriteLine("묶음이 온전합니다.");
        return ExitOk;
    }

    private static int ImportDays(Options options, TextWriter output)
    {
        var archives = options.Required("archives");
        var dataDirectory = options.Required("data");
        options.RejectUnknown();
        if (!Directory.Exists(archives))
        {
            throw new UsageException($"묶음 폴더 '{archives}'가 없습니다.");
        }

        return ImportDays(archives, dataDirectory, closes: null, output);
    }

    /// <summary>
    /// <c>import-days</c>: the daily archives, then the extra archives of <c>&lt;archives&gt;/extra/</c>, checked
    /// against <paramref name="closes"/> (<c>stonk-research sync</c> gives the data.go.kr closes; without them no
    /// extra file is added).
    /// </summary>
    public static int ImportDays(string archives, string dataDirectory, ExtraCloseLookup? closes, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var result = DailyArchiveImporter.Import(archives, dataDirectory, closes);
        foreach (var item in result.Results.Where(r => r.Outcome != DailyArchiveOutcome.Unchanged))
        {
            var label = item.Outcome switch
            {
                DailyArchiveOutcome.Added => "더함",
                DailyArchiveOutcome.Updated => "바꿈",
                DailyArchiveOutcome.Kept => "둠",
                DailyArchiveOutcome.SideFilesAdded => "일봉만 더함",
                _ => "거절"
            };
            output.WriteLine($"  {label}  {item.FileName}: {item.Detail}");
        }

        output.WriteLine(
            $"묶음 {result.Results.Count}개: 더함 {result.Count(DailyArchiveOutcome.Added)}, 바꿈 {result.Count(DailyArchiveOutcome.Updated)}, " +
            $"이미 있음 {result.Count(DailyArchiveOutcome.Unchanged)}, 둠 {result.Count(DailyArchiveOutcome.Kept)}, " +
            $"일봉만 더함 {result.Count(DailyArchiveOutcome.SideFilesAdded)}, 거절 {result.Count(DailyArchiveOutcome.Refused)}.");
        output.WriteLine(result.LocalDays.Count == 0
            ? $"시세 폴더 '{dataDirectory}'에 거래일이 없습니다."
            : $"시세 폴더 '{dataDirectory}': 거래일 {result.LocalDays.Count}일 ({result.LocalDays[0].ToString("yyyy-MM-dd", Invariant)} ~ {result.LocalDays[^1].ToString("yyyy-MM-dd", Invariant)}).");
        output.WriteLine(result.MissingTradingDays.Count == 0
            ? "빠진 거래일: 없음 (서버의 장 운영 정보가 거래일이라고 한 날 가운데)."
            : $"빠진 거래일 {result.MissingTradingDays.Count}일: {FormatDates(result.MissingTradingDays)}");
        if (result.UnknownWeekdays.Count > 0)
        {
            output.WriteLine(
                $"시세가 없고 휴장일인지 모르는 평일 {result.UnknownWeekdays.Count}일 (휴장일이거나 서버가 기록하지 못한 날): {FormatDates(result.UnknownWeekdays)}");
        }

        if (result.Extras is { } extras)
        {
            foreach (var item in extras.Results.Where(r => r.Refused || r.Added.Count > 0 || r.Mismatched.Count > 0 || r.NoClosingBar.Count > 0 || r.LeftAlone > 0))
            {
                output.WriteLine($"  {(item.Refused ? "거절" : item.LeftAlone > 0 ? "둠" : "더함")}  {item.FileName}: {item.Detail}");
            }

            output.WriteLine(
                $"더하는 묶음 {extras.Archives}개: 종목·날 {extras.Added}개 더함, 이미 있음 {extras.AlreadyThere}, 거절 {extras.Refused}, 종가 어긋남 {extras.Mismatched}." +
                (extras.LeftAlone > 0 ? $" 묶음에서 오지 않은 날이라 둔 것 {extras.LeftAlone}." : string.Empty));
            if (extras.Replaced > 0)
            {
                output.WriteLine(
                    $"  더한 것 가운데 {extras.Replaced}개는 수능 날(16:30 마감)의 15:30에서 끊긴 파일을 그날 끝까지 담은 파일로 바꾼 것입니다 (docs/market-data.md).");
            }

            if (extras.NoClosingBar > 0)
            {
                output.WriteLine(
                    $"  마감 봉이 없어 더하지 않은 종목·날 {extras.NoClosingBar}개: 정규장이 15:30 뒤에 끝나는 날(수능 날 16:30, docs/market-data.md)인데 " +
                    "파일이 그 전에 끝납니다 (예전 서버가 15:30까지만 받음). 그날을 끝까지 담은 묶음이 오면 다음 가져오기에서 더합니다 ('mf-history bars-request'가 그 쌍을 다시 넣음).");
            }
            if (extras.NoClose > 0)
            {
                output.WriteLine(closes is null
                    ? $"  종가를 대조할 시세가 없어 더하지 않은 종목·날 {extras.NoClose}개: 더하는 묶음은 data.go.kr 종가와 대조한 뒤에만 넣습니다. " +
                      "'stonk-research sync' 로 가져오십시오 (설정 파일의 \"mfHistory\" 폴더의 받아 둔 시세를 씁니다)."
                    : $"  그날 data.go.kr 종가가 없어 더하지 않은 종목·날 {extras.NoClose}개: 'stonk-research mf-history fetch --datago' 뒤에 다시 가져오면 더합니다.");
            }
        }

        if (result.Count(DailyArchiveOutcome.Refused) > 0 || result.Extras is { Refused: > 0 })
        {
            output.WriteLine("거절한 묶음은 시세 폴더를 바꾸지 않았습니다. 다시 받아 같은 명령을 돌리십시오.");
            return ExitFailed;
        }

        return ExitOk;
    }

    private static string FormatDates(IReadOnlyList<DateOnly> dates)
    {
        const int shown = 30;
        var text = string.Join(", ", dates.Take(shown).Select(d => d.ToString("yyyy-MM-dd", Invariant)));
        return dates.Count > shown ? $"{text} 외 {dates.Count - shown}일" : text;
    }

    /// <summary>
    /// The folder of bars to run on, from a plain folder, an unpacked bundle, or a
    /// bundle file. A bundle file is unpacked into a temporary folder that is removed afterwards.
    /// </summary>
    private sealed class OpenedData : IDisposable
    {
        private readonly string? _temporary;

        private OpenedData(string barsDirectory, MinuteBarBundleManifest? manifest, string? temporary)
        {
            BarsDirectory = barsDirectory;
            Manifest = manifest;
            _temporary = temporary;
        }

        public string BarsDirectory { get; }

        public MinuteBarBundleManifest? Manifest { get; }

        public static OpenedData Open(string path, TextWriter output)
        {
            if (File.Exists(path))
            {
                var temporary = Path.Combine(Path.GetTempPath(), $"stonk-bars-{Guid.NewGuid():N}");
                try
                {
                    var manifest = MinuteBarBundle.Extract(path, temporary);
                    Describe(manifest, output);
                    return new OpenedData(Path.Combine(temporary, MinuteBarBundle.BarsFolder), manifest, temporary);
                }
                catch
                {
                    DeleteQuietly(temporary);
                    throw;
                }
            }

            if (MinuteBarBundle.IsExtractedBundle(path))
            {
                var manifest = MinuteBarBundle.VerifyDirectory(path);
                Describe(manifest, output);
                return new OpenedData(Path.Combine(path, MinuteBarBundle.BarsFolder), manifest, temporary: null);
            }

            return new OpenedData(path, manifest: null, temporary: null);
        }

        public void Dispose()
        {
            if (_temporary is not null)
            {
                DeleteQuietly(_temporary);
            }
        }

        private static void Describe(MinuteBarBundleManifest manifest, TextWriter output)
        {
            var range = manifest.FirstDate is null
                ? "시세 없음"
                : $"{manifest.FirstDate.Value.ToString("yyyy-MM-dd", Invariant)} ~ {manifest.LastDate!.Value.ToString("yyyy-MM-dd", Invariant)}";
            output.WriteLine(
                $"묶음 확인: 날짜 {manifest.DateCount.ToString(Invariant)}일 ({range}), 종목 {manifest.SymbolCount.ToString(Invariant)}개, " +
                $"파일 {manifest.FileCount.ToString(Invariant)}개, 봉 {manifest.BarCount.ToString(Invariant)}개. " +
                "빠지거나 깨진 파일이 없고 해시가 모두 맞습니다.");
            output.WriteLine();
        }

        private static void DeleteQuietly(string directory)
        {
            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A leftover temporary folder is not worth failing the run for.
            }
        }
    }

    private static int GenerateSynthetic(Options options, TextWriter output)
    {
        var outDirectory = options.Required("out");
        var symbols = SplitList(options.Required("symbols"));
        var from = options.Date("from") ?? throw new UsageException("--from YYYY-MM-DD 가 필요합니다.");
        var days = options.Int("days") ?? throw new UsageException("--days <거래일 수> 가 필요합니다.");
        var seed = options.Int("seed") ?? throw new UsageException("--seed <정수> 가 필요합니다.");
        options.RejectUnknown();

        if (days <= 0)
        {
            throw new UsageException("--days 는 1 이상이어야 합니다.");
        }

        var invalid = symbols.FirstOrDefault(s => !MinuteBarFile.IsValidSymbol(s));
        if (invalid is not null || symbols.Count == 0)
        {
            throw new UsageException($"--symbols 의 '{invalid}'는 6자리 종목 코드가 아닙니다.");
        }

        var settings = new SyntheticDataSettings { Seed = seed, Symbols = symbols, From = from, Days = days };
        var store = new MinuteBarStore(outDirectory);

        // Never write made-up bars over bars that came from somewhere else.
        foreach (var (date, symbol, _) in SyntheticBarGenerator.Generate(settings))
        {
            if (store.Exists(date, symbol) && store.TryRead(date, symbol)!.Source != MinuteBarFile.SourceSynthetic)
            {
                throw new InvalidOperationException(
                    $"'{store.GetPath(date, symbol)}'에 가짜가 아닌 시세가 이미 있습니다. 가짜 시세로 덮어쓰지 않습니다. 다른 폴더를 쓰십시오.");
            }
        }

        var files = SyntheticBarGenerator.WriteTo(store, settings);
        output.WriteLine(ReportWriter.SyntheticWarning);
        output.WriteLine($"가짜 시세 파일 {files}개를 '{outDirectory}'에 썼습니다 (씨앗 {seed.ToString(Invariant)}, source=synthetic).");
        return ExitOk;
    }

    private static void ListStrategies(StrategyRegistry registry, TextWriter output)
    {
        foreach (var registration in registry.All)
        {
            output.WriteLine(registration.Name);
            output.WriteLine("  " + registration.Description);
        }
    }

    private static FixedWatchlist CreateFixedWatchlist(string symbols)
    {
        try
        {
            var list = new FixedWatchlist(SplitList(symbols));
            return list;
        }
        catch (ArgumentException ex)
        {
            throw new UsageException("--symbols: " + ex.Message);
        }
    }

    /// <summary>Reads the <c>Risk</c> section of an appsettings-style JSON file: the worker's own limits.</summary>
    private static RiskConfig LoadRiskConfig(string path)
    {
        if (!File.Exists(path))
        {
            throw new UsageException($"--risk-settings 파일 '{path}'가 없습니다.");
        }

        using var document = JsonDocument.Parse(
            File.ReadAllText(path),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty(RiskConfig.SectionName, out var section))
        {
            throw new UsageException($"--risk-settings 파일에 \"{RiskConfig.SectionName}\" 항목이 없습니다.");
        }

        return section.Deserialize<RiskConfig>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
               ?? throw new UsageException($"--risk-settings 파일의 \"{RiskConfig.SectionName}\" 항목이 비어 있습니다.");
    }

    private static List<string> SplitList(string text) =>
        text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static TimeOnly ParseTime(string text, string option) =>
        TimeOnly.TryParseExact(text, "HH\\:mm", Invariant, DateTimeStyles.None, out var time)
            ? time
            : throw new UsageException($"--{option} 는 HH:mm 이어야 합니다 (받은 값 '{text}').");

    private sealed class UsageException(string message) : Exception(message);

    private sealed class Options
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _parameters = new(StringComparer.Ordinal);
        private readonly HashSet<string> _read = new(StringComparer.Ordinal);

        public static Options Parse(IEnumerable<string> args)
        {
            var options = new Options();
            using var enumerator = args.GetEnumerator();
            while (enumerator.MoveNext())
            {
                var name = enumerator.Current;
                if (!name.StartsWith("--", StringComparison.Ordinal) || name.Length == 2)
                {
                    throw new UsageException($"'{name}'은(는) 옵션이 아닙니다. 옵션은 --이름 값 꼴입니다.");
                }

                if (!enumerator.MoveNext())
                {
                    throw new UsageException($"{name} 에 값이 없습니다.");
                }

                var key = name[2..];
                var value = enumerator.Current;
                if (key == "param")
                {
                    var equals = value.IndexOf('=');
                    if (equals <= 0)
                    {
                        throw new UsageException($"--param 은 이름=값 꼴입니다 (받은 값 '{value}').");
                    }

                    options._parameters[value[..equals]] = value[(equals + 1)..];
                }
                else if (!options._values.TryAdd(key, value))
                {
                    throw new UsageException($"{name} 가 두 번 나왔습니다.");
                }
            }

            return options;
        }

        public string? Value(string key)
        {
            _read.Add(key);
            return _values.GetValueOrDefault(key);
        }

        public string Required(string key) =>
            Value(key) ?? throw new UsageException($"--{key} 가 필요합니다.");

        public decimal? Decimal(string key)
        {
            var text = Value(key);
            if (text is null)
            {
                return null;
            }

            return decimal.TryParse(text, NumberStyles.AllowDecimalPoint, Invariant, out var value)
                ? value
                : throw new UsageException($"--{key} 는 0 이상의 수여야 합니다 (받은 값 '{text}').");
        }

        public decimal RequiredDecimal(string key) =>
            Decimal(key) ?? throw new UsageException($"--{key} 가 필요합니다.");

        public int? Int(string key)
        {
            var text = Value(key);
            if (text is null)
            {
                return null;
            }

            return int.TryParse(text, NumberStyles.AllowLeadingSign, Invariant, out var value)
                ? value
                : throw new UsageException($"--{key} 는 정수여야 합니다 (받은 값 '{text}').");
        }

        public DateOnly? Date(string key)
        {
            var text = Value(key);
            if (text is null)
            {
                return null;
            }

            return DateOnly.TryParseExact(text, "yyyy-MM-dd", Invariant, DateTimeStyles.None, out var value)
                ? value
                : throw new UsageException($"--{key} 는 YYYY-MM-DD 여야 합니다 (받은 값 '{text}').");
        }

        public T? Choice<T>(string key, Dictionary<string, T> choices)
            where T : struct
        {
            var text = Value(key);
            if (text is null)
            {
                return null;
            }

            return choices.TryGetValue(text, out var value)
                ? value
                : throw new UsageException($"--{key} 는 {string.Join(" | ", choices.Keys)} 중 하나여야 합니다 (받은 값 '{text}').");
        }

        public IReadOnlyDictionary<string, string> Parameters() => _parameters;

        public void RejectUnknown()
        {
            var unknown = _values.Keys.Where(k => !_read.Contains(k)).Order(StringComparer.Ordinal).ToList();
            if (unknown.Count > 0)
            {
                throw new UsageException("모르는 옵션: " + string.Join(", ", unknown.Select(k => "--" + k)));
            }
        }
    }

    public const string HelpText = """
        stonk-backtest: 분 단위 시세 파일로 매매 규칙을 돌려 보는 도구.
        파일만 읽고 씁니다. 증권사 API에 접속하지 않습니다.

        명령:
          run                 규칙을 돌리고 보고서를 씁니다.
          search              알려진 규칙 종류의 숫자를 찾고, 찾는 데 쓰지 않은 뒤 기간의 성적으로
                              순위를 매겨, 1등(또는 no-trade)을 레시피로 씁니다 (docs/rule-search.md).
          verify-bundle       서버에서 가져온 시세 묶음이 빠지거나 깨지지 않았는지 확인합니다.
                              --bundle <묶음 파일 또는 푼 폴더>
          import-days         서버가 올린 하루 묶음(stonk-day-YYYY-MM-DD.tar.gz)들을 시세 폴더에
                              더합니다. 목록과 해시를 확인하고, 없는 날만 풀고, 깨진 묶음은
                              거절하며(시세 폴더는 그대로), 아직 빠진 거래일을 알려 줍니다.
                              --archives <받은 묶음 폴더> --data <시세 폴더>
                              (docs/data-sync.md)
          generate-synthetic  가짜 시세 파일을 만듭니다 (도구가 도는지 볼 때만 씁니다).
          strategies          쓸 수 있는 규칙 이름을 보여 줍니다.

        run 의 옵션:
          --data <경로>              시세가 있는 곳. 필수. 셋 중 하나:
                                     서버에서 가져온 묶음 파일(.tar.gz), 그 묶음을 푼 폴더,
                                     또는 시세 폴더(<폴더>/YYYY-MM-DD/<종목>.csv).
                                     묶음은 목록(manifest.json)과 해시를 먼저 확인합니다.
          --out <폴더>               보고서를 쓸 폴더. 필수.
          --strategy <이름>          규칙 이름 (strategies 명령으로 확인). --recipe 와 둘 중 하나.
          --recipe <파일>            레시피 파일 (docs/recipes.md). 워커와 같은 검사로 읽고 같은 규칙
                                     클래스를 돌립니다. 레시피의 유효 기간은 보지 않습니다. 형식 3(보유 방식,
                                     docs/holding-period.md 4.1)도 읽습니다 (서버는 아직 읽지 않음, H8).
          --cash <원>                시작 금액. 필수.
          --from, --to <YYYY-MM-DD>  돌릴 기간 (없으면 시세가 있는 모든 날).
          --symbols <a,b,c>          고정 감시 종목.
          --feed-history <폴더>      날짜별 말파이트 피드(*.json) 폴더. 날마다 그날 장 시작 전에
                                     만들어진 가장 새 피드를 씁니다. --symbols 를 함께 주면 피드가
                                     없는 날에 그 목록을 씁니다.
                                     --feed-history 가 없고 시세 폴더에 서버가 기록한 그날의 감시
                                     종목(day.json, import-days 가 넣음)이 있으면 그것을 씁니다.
                                     모두 없으면 그날 시세 파일이 있는 모든 종목을 봅니다.
          --top-n <N>                피드에서 볼 상위 종목 수 (기본 30).
          --commission-rate <비율>   매수·매도 수수료율 (기본 0.0005 = 0.05%).
          --sell-tax-rate <비율>     매도 금액의 거래세율 (기본 0.002 = 0.20%).
          --cost-rounding <방식>     원 미만 처리: ceiling(올림, 기본) | floor(버림).
          --spread-ticks <N>         호가 차이로 잃는 틱 수 (기본 1).
          --slippage-ticks <N>       미끄러짐으로 더 잃는 틱 수 (기본 0).
          --flatten-at <HH:mm|off>   이 시각부터 규칙을 부르지 않고 당일 보유를 전량 매도. off 면 넘깁니다.
                                     형식 3 레시피의 여러 날 보유(days, rebalance, open)는 팔지 않고 넘깁니다.
                                     없으면 --risk-settings 의 Risk:MarketSession:FlattenTime (기본 15:15) 을 씁니다.
          --proceeds <방식>          판 돈을 다시 쓰는 때: same-day(기본) | next-day.
          --daily <폴더>             일봉 폴더(mf-history daily-bars 의 derived/daily). 시세 폴더에 서버 일봉
                                     (YYYY-MM-DD/daily.csv)이 있으면 그 종목은 그것을 씁니다. 규칙은 날마다
                                     어제까지의 끝난 일봉을 그날 아침 기준으로 고쳐 봅니다 (일봉 블록, 날을 넘기는
                                     청산, docs/holding-period.md 4.2·4.3). 없으면 일봉이 없습니다.
          --engine <minute|daily|compare>
                                     minute(기본): 분봉 엔진. daily: 일봉만으로 도는 빠른 판 (일봉 블록만 쓰고
                                     보유 방식이 당일이 아닌 형식 3 레시피, --daily 필요; 그날 시가에서 1틱 더
                                     불리하게 체결). compare: 분봉 엔진을 돌리고 같은 기간에 빠른 판도 돌려
                                     신호가 같은지와 체결 차이를 fast-compare.txt 에 씁니다 (docs/holding-period.md 7.3).
          --fast-extra-ticks <N>     빠른 판이 분봉 엔진보다 더 불리하게 체결하는 틱 수 (기본 1).
          --adjustments <파일>       가격 조정 계수 표(factors.csv, mf-history adjustments). 표가 덮는 날
                                     (마지막 줄의 날까지)은 전일 종가가 그날 기준가입니다. 날을 넘긴
                                     보유를 계수 날(분할·권리락)에 고칩니다: 수량 ÷ r, 평균 매수가 × r,
                                     단주는 기준가로 현금 정산. 없거나 표 밖의 날은 앞 기록일의 종가를
                                     쓰고, 그날 시가가 거기서 ±30% 밖이면 전일 종가를 주지 않습니다.
          --target-daily-return <비율>  견줄 하루 수익률 잣대 (기본 0.01 = 1%).
          --risk-settings <파일>     "Risk" 항목이 든 JSON (워커의 appsettings.json 과 같은 꼴).
                                     없으면 워커의 코드 기본값을 씁니다.
          --param <이름=값>          규칙에 넘길 값 (여러 번 쓸 수 있음). --recipe 와 함께 쓰지 않습니다.

        search 의 옵션 (run 의 --data --cash --from --to --symbols --feed-history --top-n, --adjustments,
        비용·체결·정리·--risk-settings 옵션을 그대로 받습니다. --strategy, --recipe, --param 은 없습니다):
          --out <폴더>               search-report.txt, search-ranking.json, recipe.json 을 쓸 폴더. 필수.
                                     시도 장부 search-ledger.json 도 여기에 쌓입니다: 같은 남겨 둔 기간을 다시 탐색할수록
                                     시도한 후보 수 N이 커져 deflated Sharpe의 기준선이 올라갑니다.
          --seed <정수>              탐색의 씨앗 (기본 1). 같은 씨앗, 같은 시세, 같은 옵션이면 같은 순위.
          --population <N>           세대마다 후보 수 (규칙 종류마다, 접기마다; 기본 40. --blocks on 이면 접기마다 한 집단).
          --generations <N>          세대 수 (기본 15).
          --folds <N>                앞뒤 기간 나눔(접기) 수 (기본 3. 기간이 짧으면 줄입니다).
          --holdout-share <비율>     기간의 맨 끝에 남겨 두는 몫 (기본 0.2). 탐색도 순위도 읽지 않고,
                                     고른 후보 하나만 고른 뒤에 한 번 돌립니다. 여기서 0보다 낫지 않으면 no-trade.
          --check-share <비율>       남겨 둔 기간 앞의 날들 가운데 끝에서 확인에만 쓰는 몫 (기본 0.3).
          --min-trades <N>           찾는 기간, 확인 기간, 남겨 둔 기간 각각에 필요한 최소 거래 수 (기본 30).
          --min-traded-days <N>      레시피를 내려면 확인 기간과 남겨 둔 기간 각각에서 거래가 있었던 서로 다른 날 (기본 5).
          --min-traded-symbols <N>   레시피를 내려면 확인 기간과 남겨 둔 기간 각각에서 거래한 서로 다른 종목 (기본 3).
                                     레시피는 이 기준과 deflated Sharpe 0.95 이상을 확인 기간과 남겨 둔 기간 모두에서
                                     만족해야 나옵니다 (docs/rule-blocks.md 3.3). 0.95는 바꿀 수 없습니다.
          --time-limit <시간|off>    탐색 시간 한도 (기본 6h. 예: 90m, 30s). 닿으면 새 세대를 시작하지 않고 그때까지 찾은
                                     것에 같은 기준을 적용합니다. 이어 하기 전의 탐색 시간도 셉니다. 더 크게 주고 같은 명령을
                                     다시 돌리면 이어서 더 찾습니다.
          --keep <N>                 접기마다 규칙 종류마다(--blocks on 이면 진입 구조마다) 확인으로 넘기는 후보 수 (기본 5).
          --stall-generations <N|off>  1등의 성적이 N세대 동안 나아지지 않으면 그 규칙 종류의 탐색을 멈춥니다 (기본 3). off 면 모든 세대.
          --threads <N>              동시에 돌리는 검증 수 (기본: 쓸 수 있는 CPU 수. 리눅스 cgroup 할당을 따릅니다).
          --resume <on|off>          --out 의 search-checkpoint.json 으로 이어 하기 (기본 on). 같은 설정, 같은 시세일 때만
                                     이어서 돕니다. off 면 처음부터 돌고 그 파일을 새로 씁니다.
          --types <a,b>              찾을 규칙 종류 (기본 숫자가 있는 모든 종류). --blocks on 이면 쓸 진입 블록 (기본 모든 블록).
          --blocks <on|off>          블록 조합의 구조와 숫자를 함께 찾습니다 (기본 off. docs/rule-blocks.md).
                                     on 이면 레시피를 형식 2(블록 조합)로 씁니다. 서버가 v0.14.0 이상이어야 읽습니다.
          --recipe-format <1|2|3>    레시피 형식 (기본: --holding on 이면 위의 2 또는 3, --blocks on 이면 2, 아니면 1). 1 이면 1등이
                                     옛 종류와 같은 조합이 아닐 때 no-trade, 2 면 옛 종류도 같은 이름의 블록 하나로 씁니다 (보유 방식이
                                     있는 1등은 no-trade). 3 은 --holding on 에서만, 1등을 언제나 형식 3으로 씁니다.
          --max-entry-blocks <N>     --blocks on 일 때 진입 블록을 몇 개까지 AND로 묶을지 (1~3, 기본 2).
          --holding <on|off>         보유 방식도 함께 찾습니다 (기본 off. docs/holding-period.md 8, H10). on 이면 --blocks on 이고,
                                     후보마다 보유 방식(same-day, days, rebalance, open)과 그 숫자, 날을 넘기는 청산,
                                     positionWeightPercent 를 찾으며 일봉 블록도 씁니다. 첫 세대에 기준 후보(사서 들고 있기,
                                     달마다 다시 맞추기, 마법공식 레시피; --top-n 의 순위)를 심고, 기간은 달 단위로 접으며,
                                     모든 후보를 날마다의 청산 가치로 재고, 거래 수 대신 보유 구간으로 기준을 봅니다.
                                     일봉 블록만 쓰는 여러 날 후보는 빠른 판, 나머지는 분봉 엔진으로 잽니다 (같은 날들).
                                     1등이 당일이고 분봉 블록만 쓰면 형식 2, 아니면 형식 3 레시피를 씁니다. --daily 필요.
          --base <minute|daily>      탐색의 바탕 시세 (기본 minute). daily 는 --holding on 에서만 쓰며 --adjustments 없이
                                     long-daily join 으로 만든 탐색용 일봉 폴더(--daily)만으로 돕니다 (docs/daily-base-search.md D5).
                                     일봉 진입 블록과 여러 날 보유 방식(days, rebalance, open) 및 기준 후보만 빠른 판으로 재고,
                                     상장폐지 0원 규칙(D4)을 자동 적용합니다. --from 이 없고 폴더가 2011-01-03 앞부터 있으면
                                     2011-01-03부터 매매하며 앞 구간은 되돌아보기만 씁니다. 시도 장부는 단계 daily 로 따로 쌓고,
                                     1등의 2020년 폭락·2022년 하락장 성적을 참고용으로 함께 적습니다.
                                     여기에 --data <분봉 폴더/묶음> 을 함께 주면 일봉 1등 R에 분봉 진입 블록 1개와 decisionMinute 를
                                     덧붙이는 단계(D6, 장부 단계 addon)까지 이어 돕니다. 차이 d 의 deflated Sharpe >= 0.95 와
                                     R+A 자체 기준을 확인·남겨 둔 기간 모두에서 넘을 때만 R+A를 레시피로 쓰고, 못 넘으면 R만 씁니다.
          --addon-types <a,b>        --base daily --data 와 함께 쓸 때 분봉 덧붙이기 단계(D6)에 쓸 분봉 진입 블록
                                     (기본 분봉 블록 9개 모두).
          --daily <폴더>             --holding on 의 일봉 폴더 (--base minute 은 run 의 --daily 와 같음,
                                     --base daily 는 long-daily join 으로 만든 탐색용 일봉 폴더).
          --gate-long-daily <폴더>   긴 과거 관문(docs/long-history.md L7, docs/daily-base-search.md D7): long-daily build
                                     폴더를 주면 남겨 둔 기간을 넘은 1등(분봉 덧붙이기 채택 시 일봉 부분 R)에 관문(2000-01-04
                                     ~ 2009-12-30)을 한 번 걸고, 불합격이면 no-trade 레시피를 씁니다 (--holding on 필요).
                                     결과는 <out>/gate/gate-report.md, gate.json 과 recipe.json 의 evidence 에 적습니다.
          --gate-synthetic <폴더>    --gate-long-daily 와 함께 쓸 때 구간 A 가상 상장폐지 종목(long-daily synthetic)을
                                     더해 관문을 한 번 더 재고, 둘 다 넘어야 합격입니다.
          --holdout-months <N>       --holding on 일 때 끝에서 남겨 두는 달 수 (기본: --base minute 은 6, 6 이상;
                                     --base daily 는 12, 12 이상).
          --recipe-id <id>           레시피 id (기본 search-<기간 끝 YYYYMMDD>-seed<씨앗>).
          --valid-from, --valid-to <YYYY-MM-DD>
                                     레시피를 쓸 수 있는 날 (기본: 기간 끝 다음 평일부터 14일).

        generate-synthetic 의 옵션 (모두 필수):
          --out <폴더> --symbols <a,b,c> --from <YYYY-MM-DD> --days <거래일 수> --seed <정수>

        가짜 시세로 나온 수익률은 아무 뜻이 없습니다.
        끝 코드: 0 성공, 1 실패, 2 사용법 오류.

        """;
}
