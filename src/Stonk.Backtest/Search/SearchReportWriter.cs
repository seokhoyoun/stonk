using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Stonk.Backtest.LongHistory;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;

namespace Stonk.Backtest.Search;

/// <summary>What a search's recipe carries (<see cref="SearchReportWriter.RuleToWrite(SearchOutcome)"/>).</summary>
/// <param name="FormatVersion">1 (a rule type and its numbers) or 2 (a block combination).</param>
/// <param name="Numbers">For format 2 the combination's numbers flat, as the server logs them.</param>
/// <param name="Blocks">The block combination of a format 2 recipe; <c>null</c> for format 1.</param>
public sealed record RecipeRule(int FormatVersion, string RuleType, IReadOnlyDictionary<string, decimal> Numbers, BlockRuleSetting? Blocks);

/// <summary>The recipe's own fields that do not come from the search.</summary>
/// <param name="ValidFrom">First trading day the server may use it (inclusive).</param>
/// <param name="ValidTo">Last trading day the server may use it (inclusive).</param>
public sealed record RecipeStamp(string Id, DateTimeOffset CreatedAt, DateOnly ValidFrom, DateOnly ValidTo)
{
    /// <summary>Days a recipe stays valid when no end is given: two weeks from its first day.</summary>
    public const int DefaultValidCalendarDays = 14;

    /// <summary>The first weekday after <paramref name="lastDataDay"/>: the next day the market may open.</summary>
    public static DateOnly NextWeekday(DateOnly lastDataDay)
    {
        var day = lastDataDay.AddDays(1);
        while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            day = day.AddDays(1);
        }

        return day;
    }
}

/// <summary>
/// Writes a search's outcome: a readable report, the ranking as JSON, and the chosen
/// candidate (or <c>no-trade</c>) as a recipe file <see cref="RecipeFile"/> accepts.
/// </summary>
public static class SearchReportWriter
{
    public const string ReportFile = "search-report.txt";
    public const string RankingFile = "search-ranking.json";
    public const string RecipeFileName = "recipe.json";
    public const string DailyFile = "daily.csv";

    /// <summary>Said in the report, the JSON and the recipe's evidence.</summary>
    public const string NoPromise =
        "A good result on past days is not a promise of any result on later days. " +
        "The ranking only says how these numbers did on days the search did not fit them on.";

    public const string NoPromiseKorean =
        "과거의 좋은 성적은 앞으로의 성적을 약속하지 않습니다. 이 순위는 탐색이 숫자를 맞추지 않은 날들에서 " +
        "그 숫자가 어땠는지를 말할 뿐입니다. 그 날들도 지나간 날이고, 후보를 여럿 확인할수록 그중 1등은 운으로 좋아 보이기 쉽습니다.";

    /// <summary>Said next to the held-back result in the recipe's evidence and the ranking JSON.</summary>
    public const string TrustMost =
        "holdout: the one run of the chosen candidate on the held-back last stretch, after the choice was made. " +
        "The check result also chose the winner and so flatters it; the search result flatters it more.";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    /// <summary>
    /// Writes the files and returns the report text for the console: the report file's, but of the holdings that could
    /// not be sold only the counts (their codes and dates stay in the file, docs/daily-base-search.md D4).
    /// </summary>
    public static string WriteAll(string directory, SearchOutcome outcome, RecipeStamp stamp)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(stamp);
        Directory.CreateDirectory(directory);

        var recipe = FormatRecipe(outcome, stamp);
        var check = RecipeFile.Parse(recipe, acceptHoldingFormat: outcome.Settings.Holding);
        if (check.Recipe is null)
        {
            // Never leave a recipe behind that the worker would refuse.
            throw new InvalidOperationException($"The search made a recipe RecipeFile refuses: {check.Problem}");
        }

        File.WriteAllText(Path.Combine(directory, ReportFile), FormatReport(outcome, stamp, listStuckHoldings: true), Utf8NoBom);
        File.WriteAllText(Path.Combine(directory, RankingFile), FormatRanking(outcome), Utf8NoBom);
        File.WriteAllBytes(Path.Combine(directory, RecipeFileName), recipe);
        File.WriteAllText(Path.Combine(directory, DailyFile), FormatDaily(outcome), Utf8NoBom);
        return FormatReport(outcome, stamp);
    }

    /// <summary>Why a chosen block combination is not written when the search was told to write format 1 only.</summary>
    public const string NeedsFormat2 =
        "the chosen candidate is a block combination that only a format 2 recipe can carry, and the search was told to write format 1 recipes only (--recipe-format 1)";

    /// <summary>Why a chosen candidate is not written when it cannot be put as a block combination (not expected to happen).</summary>
    public const string NotABlockCombination =
        "the chosen candidate cannot be written as a block combination the server accepts";

    /// <summary>
    /// The candidate as a format 1 rule: an old rule type as it is, a block combination of
    /// one old rule type's block and no optional exit as that type (the same rule, docs/rule-blocks.md 1.5).
    /// <c>null</c> for any other combination.
    /// </summary>
    public static (string RuleType, IReadOnlyDictionary<string, decimal> Numbers)? FormatOneRule(SearchCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (candidate.Blocks is not { } blocks)
        {
            return (candidate.RuleType, candidate.Numbers);
        }

        if (blocks.Entry.Count != 1 || blocks.OptionalExits.Count != 0 || !RuleCatalog.TryGet(blocks.Entry[0].Block, out var type))
        {
            return null;
        }

        var numbers = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var (name, value) in blocks.Entry[0].Numbers.Concat(blocks.ExitNumbers))
        {
            numbers[name] = value;
        }

        return type.Check(numbers) is null ? (type.Name, numbers) : null;
    }

    /// <summary>
    /// The candidate as a format 2 rule: a block combination as it is, an old rule type as
    /// its own block (docs/rule-blocks.md 1.5). <c>null</c> when that is not a combination
    /// <see cref="BlockCatalog.Check"/> accepts.
    /// </summary>
    public static BlockRuleSetting? FormatTwoRule(SearchCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var blocks = candidate.Blocks ?? BlockCatalog.FromRuleType(candidate.RuleType, candidate.Numbers);
        return blocks is not null && BlockCatalog.Check(blocks) is null ? blocks : null;
    }

    /// <summary>
    /// What the recipe carries, in the format the search writes
    /// (<see cref="SearchSettings.WrittenRecipeFormat"/>); <c>null</c> for no-trade. The one
    /// place that chooses the format: a later format (docs/holding-period.md, format 3) is
    /// chosen here too.
    /// </summary>
    public static RecipeRule? RuleToWrite(SearchOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        return outcome.Chosen is { } chosen ? RuleToWrite(chosen, outcome.Settings) : null;
    }

    /// <summary>
    /// What a recipe of <paramref name="chosen"/> carries when a search with <paramref name="settings"/> writes it;
    /// <c>null</c> when that format cannot carry it. <see cref="RuleToWrite(SearchOutcome)"/> for the search's own
    /// choice, and <c>stonk-research recipe from-ranking</c> for a candidate that did not pass (docs/recipes.md).
    /// </summary>
    public static RecipeRule? RuleToWrite(SearchCandidate chosen, SearchSettings settings)
    {
        ArgumentNullException.ThrowIfNull(chosen);
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Holding && chosen.Blocks is { } chosenBlocks && settings.WrittenRecipeFormat != RecipeFile.FormatVersion)
        {
            // docs/holding-period.md 10, step 9: a same-day combination of minute blocks is format 2 (unless format 3
            // was asked for), any other format 3; told to write format 2, a combination with a holding is no-trade.
            // Format 3 is the default with the holding dimension; only --recipe-format 3 asks for it.
            var asked = settings.RecipeFormat;
            if (chosenBlocks.Holding is null && asked != RecipeFile.HoldingFormatVersion)
            {
                return BlockCatalog.Check(chosenBlocks) is null
                    ? new RecipeRule(RecipeFile.BlocksFormatVersion, BlockCatalog.RuleType, RuleSearch.FlatNumbers(chosenBlocks), chosenBlocks)
                    : null;
            }

            if (settings.WrittenRecipeFormat != RecipeFile.HoldingFormatVersion)
            {
                return null;
            }

            var withHolding = chosenBlocks.Holding is null
                ? chosenBlocks with { Holding = new HoldingSetting(Stonk.Core.Models.HoldingStyle.SameDay, new Dictionary<string, decimal>()) }
                : chosenBlocks;
            return BlockCatalog.Check(withHolding) is null
                ? new RecipeRule(RecipeFile.HoldingFormatVersion, BlockCatalog.RuleType, RuleSearch.FlatNumbers(withHolding), withHolding)
                : null;
        }

        if (settings.WrittenRecipeFormat == RecipeFile.BlocksFormatVersion)
        {
            return FormatTwoRule(chosen) is { } blocks
                ? new RecipeRule(RecipeFile.BlocksFormatVersion, BlockCatalog.RuleType, RuleSearch.FlatNumbers(blocks), blocks)
                : null;
        }

        return FormatOneRule(chosen) is { } rule ? new RecipeRule(RecipeFile.FormatVersion, rule.RuleType, rule.Numbers, null) : null;
    }

    public static byte[] FormatRecipe(SearchOutcome outcome, RecipeStamp stamp)
    {
        var rule = RuleToWrite(outcome);
        using var stream = new MemoryStream();
        using (var json = NewRecipeWriter(stream))
        {
            json.WriteStartObject();
            WriteHead(json, rule, stamp);
            WriteRule(json, rule);
            json.WriteStartObject("evidence");
            json.WriteString("note", NoPromise);
            json.WriteString(
                "method",
                (outcome.Settings.DailyBase
                    ? "daily-base genetic search of multi-day daily-block combinations (entry structure, holding style and numbers) on the search part"
                    : outcome.Settings.Blocks
                        ? "genetic search of block combinations (entry structure and numbers) on the search part"
                        : "genetic search of the rule numbers on the search part") +
                ", ranked only by the later check part (walk-forward), " +
                "then the chosen candidate run once on a held-back last stretch that neither the search nor the ranking read");
            json.WriteBoolean("syntheticData", outcome.UsesSyntheticData);
            WritePeriod(json, "period", outcome.From, outcome.To);
            json.WriteNumber("candidatesTried", outcome.CandidatesTried);
            json.WriteNumber("rankedCandidates", outcome.Ranked.Count);
            json.WriteNumber("minTrades", outcome.Settings.MinTrades);
            json.WriteNumber("seed", outcome.Settings.Seed);
            WritePeriod(json, "holdoutPeriod", outcome.HoldoutFrom, outcome.HoldoutTo);
            WriteOverfitting(json, outcome);
            WriteTimeLimit(json, outcome);
            if (outcome.Settings.Holding)
            {
                WriteHoldingEvidence(json, outcome);
            }

            if (outcome.Chosen is { } chosen && rule is not null)
            {
                json.WriteString("trustMost", TrustMost);
                WritePart(json, "holdout", outcome.Holdout!);
                json.WriteNumber("fold", chosen.Fold);
                WritePart(json, "search", chosen.Search);
                WritePart(json, "check", chosen.Check!);
            }
            else
            {
                json.WriteString("reason", NoTradeReason(outcome));
                WriteCriteriaNotMet(json, outcome);
                if (outcome.Picked is { } pick)
                {
                    WritePart(json, "holdout", outcome.Holdout!);
                    json.WritePropertyName("picked");
                    WriteCandidate(json, pick, rank: 1);
                }
                else if (outcome.Ranked.FirstOrDefault() is { } best)
                {
                    json.WritePropertyName("bestRanked");
                    WriteCandidate(json, best, rank: 1);
                }
            }

            json.WriteEndObject();
            json.WriteEndObject();
        }

        stream.WriteByte((byte)'\n');
        return stream.ToArray();
    }

    /// <summary>The JSON writer every recipe is written with: indented, non-ASCII text as it is.</summary>
    public static Utf8JsonWriter NewRecipeWriter(Stream stream) =>
        new(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    /// <summary>A recipe's first fields: kind, the format of <paramref name="rule"/> (1 for no-trade), id, created and valid dates.</summary>
    public static void WriteHead(Utf8JsonWriter json, RecipeRule? rule, RecipeStamp stamp)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(stamp);
        json.WriteString("kind", RecipeFile.Kind);
        json.WriteNumber("formatVersion", rule?.FormatVersion ?? RecipeFile.FormatVersion);
        json.WriteString("id", stamp.Id);
        json.WriteString("createdAt", stamp.CreatedAt.ToString("yyyy-MM-dd'T'HH:mm:sszzz", Invariant));
        json.WriteString("validFrom", Day(stamp.ValidFrom));
        json.WriteString("validTo", Day(stamp.ValidTo));
    }

    /// <summary>A recipe's <c>rule</c>: a block combination (formats 2 and 3), a rule type and its numbers (format 1), or <c>no-trade</c> for <c>null</c>.</summary>
    public static void WriteRule(Utf8JsonWriter json, RecipeRule? rule)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (rule?.Blocks is { } blocks)
        {
            WriteBlocksRule(json, blocks);
            return;
        }

        json.WriteStartObject("rule");
        json.WriteString("type", rule?.RuleType ?? RuleCatalog.NoTrade);
        json.WriteStartObject("numbers");
        foreach (var (name, value) in rule?.Numbers ?? new Dictionary<string, decimal>())
        {
            json.WriteNumber(name, value);
        }

        json.WriteEndObject();
        json.WriteEndObject();
    }

    /// <summary>
    /// The <c>rule</c> of a format 2 recipe (docs/recipes.md): the entry blocks in the
    /// combination's order, each block's numbers and the exit numbers in the catalog's
    /// order, and both optional exits written out as true or false.
    /// </summary>
    private static void WriteBlocksRule(Utf8JsonWriter json, BlockRuleSetting blocks)
    {
        json.WriteStartObject("rule");
        json.WriteString("type", BlockCatalog.RuleType);
        if (blocks.Holding is { } holding)
        {
            json.WriteStartObject("holding");
            json.WriteString("kind", HoldingCatalog.NameOf(holding.Kind));
            if (holding.Rebalance is { } cadence)
            {
                json.WriteString("rebalance", HoldingCatalog.NameOf(cadence));
            }

            if (holding.Numbers.Count > 0)
            {
                json.WriteStartObject("numbers");
                foreach (var number in new[] { HoldingCatalog.MaxHoldDays, HoldingCatalog.DecisionMinute, HoldingCatalog.TargetPositions, HoldingCatalog.PositionWeightPercent })
                {
                    if (holding.Numbers.TryGetValue(number.Name, out var value))
                    {
                        json.WriteNumber(number.Name, value);
                    }
                }

                json.WriteEndObject();
            }

            json.WriteEndObject();
        }

        json.WriteStartArray("entry");
        foreach (var entry in blocks.Entry)
        {
            BlockCatalog.TryGetAnyEntry(entry.Block, out var type);
            json.WriteStartObject();
            json.WriteString("block", entry.Block);
            json.WriteStartObject("numbers");
            foreach (var number in type!.Numbers)
            {
                json.WriteNumber(number.Name, entry.Numbers[number.Name]);
            }

            json.WriteEndObject();
            json.WriteEndObject();
        }

        json.WriteEndArray();
        if (blocks.Holding is { IsMultiDay: true })
        {
            // A multi-day exit is all optional (4.3): no exit object when none is on.
            if (blocks.ExitNumbers.Count > 0)
            {
                json.WriteStartObject("exit");
                json.WriteStartObject("numbers");
                foreach (var number in HoldingCatalog.MultiDayExitNumbers)
                {
                    if (blocks.ExitNumbers.TryGetValue(number.Name, out var value))
                    {
                        json.WriteNumber(number.Name, value);
                    }
                }

                json.WriteEndObject();
                json.WriteEndObject();
            }

            json.WriteEndObject();
            return;
        }

        json.WriteStartObject("exit");
        json.WriteStartObject("numbers");
        foreach (var number in BlockCatalog.ExitNumbers)
        {
            json.WriteNumber(number.Name, blocks.ExitNumbers[number.Name]);
        }

        json.WriteEndObject();
        json.WriteBoolean("previousCloseTarget", blocks.OptionalExits.Contains(BlockCatalog.PreviousCloseTarget, StringComparer.Ordinal));
        json.WriteBoolean("vwapTarget", blocks.OptionalExits.Contains(BlockCatalog.VwapTarget, StringComparer.Ordinal));
        json.WriteEndObject();
        json.WriteEndObject();
    }

    /// <summary>
    /// What the holding search adds to the recipe's evidence (docs/holding-period.md 8): the month-cut period, the
    /// server's weight limit the candidates without their own ran with, the baselines and the long-history gate.
    /// </summary>
    private static void WriteHoldingEvidence(Utf8JsonWriter json, SearchOutcome outcome)
    {
        json.WriteStartObject("holding");
        json.WriteNumber("holdoutMonths", outcome.Settings.HoldoutMonths);
        json.WriteNumber("serverMaxPositionWeightPercent", outcome.Backtest.Risk.MaxPositionWeightPercent);
        json.WriteString("scoredOn", "daily liquidation value after costs, tax and dividends");
        json.WriteNumber("goalAnnualReturnRate", HoldingPeriodSummary.GoalAnnualReturn);
        json.WriteNumber("goalMaxDrawdownRate", HoldingPeriodSummary.GoalMaxDrawdown);
        if (outcome.Settings.DailyBase)
        {
            json.WriteString("base", "daily");
            json.WriteString("ledgerStage", TrialLedger.StageDaily);
            if (outcome.LookbackDays > 0 && outcome.LookbackFrom is { } lbFrom && outcome.LookbackTo is { } lbTo)
            {
                WritePeriod(json, "lookbackPeriod", lbFrom, lbTo);
                json.WriteNumber("lookbackDays", outcome.LookbackDays);
            }

            if (outcome.DailyInfo is { } info)
            {
                json.WriteString("dailyDataVersion", info.DataVersion);
                if (info.CashDividendFrom is { } divFrom)
                {
                    json.WriteString("cashDividendFrom", Day(divFrom));
                }
            }
        }

        json.WriteEndObject();
        WriteBaselines(json, outcome);
        WriteGate(json, outcome);
        if (outcome.Settings.DailyBase && outcome.Regimes.Count > 0)
        {
            WriteRegimes(json, outcome.Regimes);
        }

        if (outcome.Addon is { } addon)
        {
            WriteMinuteAddon(json, addon, includeRankingLists: false);
        }
    }

    private static void WriteBaselines(Utf8JsonWriter json, SearchOutcome outcome)
    {
        json.WriteStartArray("baselines");
        json.WriteStartObject();
        json.WriteString("name", SearchBaselines.Cash);
        json.WriteString("rule", RuleCatalog.NoTrade);
        json.WriteNumber("totalReturnRate", 0);
        json.WriteNumber("maxDrawdownRate", 0);
        json.WriteBoolean("meetsGoal", false);
        json.WriteEndObject();
        foreach (var baseline in outcome.Baselines)
        {
            json.WriteStartObject();
            json.WriteString("name", baseline.Name);
            json.WriteString("key", baseline.Key);
            json.WriteNumber("fold", baseline.Fold);
            if (baseline.Rank is { } rank)
            {
                json.WriteNumber("rank", rank);
            }
            else
            {
                json.WriteNull("rank");
            }

            WritePart(json, "search", baseline.Search);
            if (baseline.Check is { } check)
            {
                WritePart(json, "check", check);
            }

            json.WriteEndObject();
        }

        json.WriteEndArray();
    }

    /// <summary>The long-history gate (docs/long-history.md 7 L7, docs/daily-base-search.md D7): its verdict, or that none is attached.</summary>
    private static void WriteGate(Utf8JsonWriter json, SearchOutcome outcome)
    {
        json.WriteStartObject("longHistoryGate");
        if (outcome.Gate is { } gate)
        {
            json.WriteString("name", gate.Name);
            if (!gate.Applicable)
            {
                json.WriteBoolean("applicable", false);
                json.WriteNull("passed");
            }
            else
            {
                json.WriteBoolean("passed", gate.Passed);
            }

            if (gate.Verdict is not null)
            {
                json.WriteString("verdict", gate.Verdict);
            }

            if (gate.GateFrom is { } gateFrom && gate.GateTo is { } gateTo)
            {
                WritePeriod(json, "period", gateFrom, gateTo);
            }

            if (gate.ReadFrom is { } readFrom && gate.ReadTo is { } readTo)
            {
                WritePeriod(json, "readPeriod", readFrom, readTo);
            }

            if (gate.HasSurvivorBias is { } bias)
            {
                json.WriteBoolean("survivorBias", bias);
                if (bias)
                {
                    json.WriteString("survivorLabel", LongHistory.LongHistoryRules.SurvivorLabel);
                }
            }

            if (gate.GateReads is { } reads)
            {
                json.WriteNumber("gateReads", reads);
            }

            if (gate.DataVersion is not null)
            {
                json.WriteString("dataVersion", gate.DataVersion);
            }

            if (gate.CriteriaVersion is not null)
            {
                json.WriteString("criteriaVersion", gate.CriteriaVersion);
            }

            if (gate.AlreadyRead is { } alreadyRead)
            {
                json.WriteBoolean("alreadyRead", alreadyRead);
            }

            if (gate.UsedSynthetic is { } usedSynthetic)
            {
                json.WriteBoolean("syntheticDelisted", usedSynthetic);
            }

            if (gate.MeasuredOnDailyBaseOnly == true)
            {
                json.WriteBoolean("measuredOnDailyBaseOnly", true);
            }

            json.WriteString("summary", gate.Summary);
        }
        else
        {
            json.WriteNull("passed");
            json.WriteString("summary", outcome.PassedHoldout is null ? "not run: nothing passed the held-back stretch" : "not run: the search does not call the gate yet (docs/long-history.md L7); run stonk-research gate on recipe.json (L6)");
        }

        json.WriteEndObject();
    }

    public static string FormatRanking(SearchOutcome outcome)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartObject();
            json.WriteString("kind", "stonk-rule-search");
            json.WriteString("note", NoPromise);
            json.WriteBoolean("syntheticData", outcome.UsesSyntheticData);
            WritePeriod(json, "period", outcome.From, outcome.To);
            json.WriteNumber("tradingDays", outcome.TradingDays);
            json.WriteStartObject("settings");
            json.WriteNumber("seed", outcome.Settings.Seed);
            json.WriteNumber("population", outcome.Settings.Population);
            json.WriteNumber("generations", outcome.Settings.Generations);
            json.WriteNumber("stallGenerations", outcome.Settings.StallGenerations);
            json.WriteNumber("foldsWanted", outcome.Settings.Folds);
            json.WriteNumber("checkShare", outcome.Settings.CheckShare);
            json.WriteNumber("holdoutShare", outcome.Settings.HoldoutShare);
            json.WriteNumber("minTrades", outcome.Settings.MinTrades);
            json.WriteNumber("minTradedDays", outcome.Settings.MinTradedDays);
            json.WriteNumber("minTradedSymbols", outcome.Settings.MinTradedSymbols);
            json.WriteNumber("deflatedSharpeThreshold", DeflatedSharpe.Threshold);
            if (outcome.Settings.TimeLimit is { } limit)
            {
                json.WriteNumber("timeLimitHours", Math.Round(limit.TotalHours, 4));
            }
            else
            {
                json.WriteNull("timeLimitHours");
            }

            json.WriteNumber("keepPerType", outcome.Settings.KeepPerType);
            if (outcome.Settings.Blocks)
            {
                // Only with the structure search, so the old search's file stays as it was.
                json.WriteBoolean("blocks", true);
                json.WriteNumber("maxEntryBlocks", outcome.Settings.MaxEntryBlocks);
                json.WriteStartArray("entryBlocks");
                foreach (var block in outcome.Settings.EntryBlocks())
                {
                    json.WriteStringValue(block.Name);
                }

                json.WriteEndArray();
            }

            if (outcome.Settings.Holding)
            {
                json.WriteBoolean("holding", true);
                json.WriteNumber("holdoutMonths", outcome.Settings.HoldoutMonths);
                json.WriteNumber("baselineTopN", outcome.Settings.BaselineTopN);
                json.WriteNumber("serverMaxPositionWeightPercent", outcome.Backtest.Risk.MaxPositionWeightPercent);
                if (outcome.Settings.DailyBase)
                {
                    json.WriteString("base", "daily");
                    json.WriteString("ledgerStage", TrialLedger.StageDaily);
                    if (outcome.Addon is not null)
                    {
                        json.WriteStartArray("addonBlocks");
                        foreach (var block in outcome.Settings.AddonBlocks())
                        {
                            json.WriteStringValue(block.Name);
                        }

                        json.WriteEndArray();
                    }
                }
            }

            json.WriteNumber("initialCash", outcome.Backtest.InitialCash);
            json.WriteNumber("budgetPerBuy", outcome.Backtest.Risk.MaxSingleOrderAmount);
            json.WriteEndObject();
            json.WriteString("watchlist", outcome.WatchlistDescription);
            json.WriteStartArray("folds");
            foreach (var fold in outcome.Folds)
            {
                json.WriteStartObject();
                json.WriteNumber("fold", fold.Number);
                WritePeriod(json, "searchPeriod", fold.SearchFrom, fold.SearchTo);
                json.WriteNumber("searchDays", fold.SearchDays);
                WritePeriod(json, "checkPeriod", fold.CheckFrom, fold.CheckTo);
                json.WriteNumber("checkDays", fold.CheckDays);
                json.WriteEndObject();
            }

            json.WriteEndArray();
            WritePeriod(json, "holdoutPeriod", outcome.HoldoutFrom, outcome.HoldoutTo);
            json.WriteNumber("holdoutDays", outcome.HoldoutDays);
            json.WriteNumber("candidatesTried", outcome.CandidatesTried);
            json.WriteNumber("backtestsRun", outcome.BacktestsRun);
            json.WriteStartArray("searchByFoldAndType");
            foreach (var item in outcome.FoldTypes)
            {
                json.WriteStartObject();
                json.WriteNumber("fold", item.Fold);
                json.WriteString("ruleType", item.RuleType);
                json.WriteNumber("tried", item.Evaluated);
                json.WriteNumber("keptForCheck", item.KeptForCheck);
                json.WriteNumber("generations", item.Generations);
                if (item.StoppedBy is { } stoppedBy)
                {
                    json.WriteString("stoppedBy", stoppedBy);
                }

                if (item.BestSearchReturnRate is { } best)
                {
                    json.WriteNumber("bestSearchTotalReturnRate", Math.Round(best, 6));
                }

                json.WriteEndObject();
            }

            json.WriteEndArray();
            WriteTimeLimit(json, outcome);
            if (outcome.Settings.Blocks)
            {
                json.WriteStartArray("searchByFoldAndStructure");
                foreach (var item in outcome.FoldStructures)
                {
                    json.WriteStartObject();
                    json.WriteNumber("fold", item.Fold);
                    json.WriteString("structure", item.Structure);
                    json.WriteNumber("tried", item.Evaluated);
                    json.WriteNumber("keptForCheck", item.KeptForCheck);
                    if (item.BestSearchReturnRate is { } best)
                    {
                        json.WriteNumber("bestSearchTotalReturnRate", Math.Round(best, 6));
                    }

                    json.WriteEndObject();
                }

                json.WriteEndArray();
            }

            WriteOverfitting(json, outcome);
            json.WriteStartArray("criteria");
            foreach (var criterion in outcome.Criteria)
            {
                WriteCriterion(json, criterion);
            }

            json.WriteEndArray();
            WriteCriteriaNotMet(json, outcome);
            json.WriteString("picked", outcome.Picked?.Key);
            if (outcome.Holdout is { } holdout)
            {
                json.WriteString("trustMost", TrustMost);
                WritePart(json, "holdout", holdout);
            }

            // What the recipe says: a choice it cannot carry (a block combination with --recipe-format 1) is no-trade there too.
            var written = RuleToWrite(outcome) is not null ? outcome.Chosen : null;
            json.WriteString("chosen", written?.Key ?? RuleCatalog.NoTrade);
            if (written is null)
            {
                json.WriteString("noTradeReason", NoTradeReason(outcome));
            }

            if (outcome.Settings.Holding)
            {
                WriteBaselines(json, outcome);
                WriteGate(json, outcome);
                if (outcome.Settings.DailyBase)
                {
                    if (outcome.LookbackDays > 0 && outcome.LookbackFrom is { } lbFrom && outcome.LookbackTo is { } lbTo)
                    {
                        WritePeriod(json, "lookbackPeriod", lbFrom, lbTo);
                        json.WriteNumber("lookbackDays", outcome.LookbackDays);
                    }

                    if (outcome.DailyInfo is { } info)
                    {
                        WriteDailyInfo(json, info);
                    }

                    if (outcome.Regimes.Count > 0)
                    {
                        WriteRegimes(json, outcome.Regimes);
                    }

                    if (outcome.Addon is { } addon)
                    {
                        WriteMinuteAddon(json, addon, includeRankingLists: true);
                    }
                }
            }

            json.WriteStartArray("ranked");
            for (var i = 0; i < outcome.Ranked.Count; i++)
            {
                WriteCandidate(json, outcome.Ranked[i], i + 1);
            }

            json.WriteEndArray();
            json.WriteStartArray("excluded");
            foreach (var candidate in outcome.Excluded)
            {
                WriteCandidate(json, candidate, rank: null);
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        return Utf8NoBom.GetString(stream.ToArray()) + "\n";
    }

    /// <summary>
    /// One row per day of the period: the watched symbols, how many had bars, and where
    /// the list came from (the same three columns as the backtest's <c>daily.csv</c>).
    /// </summary>
    public static string FormatDaily(SearchOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        var csv = new Reporting.ReportWriter.CsvBuilder("date", "watched_symbols", "watched_symbols_with_data", "watchlist_origin");
        foreach (var day in outcome.WatchlistDays)
        {
            csv.Row(Day(day.Date), day.Watched.ToString(Invariant), day.WithData.ToString(Invariant), day.Origin);
        }

        return csv.ToString();
    }

    /// <param name="listStuckHoldings">
    /// Whether to list the top candidate's holdings that could not be sold, with codes and dates: only for the report
    /// file on the research PC. Otherwise only their counts are written.
    /// </param>
    public static string FormatReport(SearchOutcome outcome, RecipeStamp stamp, bool listStuckHoldings = false)
    {
        var b = new StringBuilder();
        b.AppendLine("규칙 탐색 결과");
        b.AppendLine("==============");
        b.AppendLine();
        b.AppendLine("주의: " + NoPromiseKorean);
        if (outcome.UsesSyntheticData)
        {
            b.AppendLine("주의: 가짜 시세(source=synthetic)로 돌렸습니다. 이 결과는 도구가 도는지만 보여 주며 아무 뜻이 없습니다.");
        }

        b.AppendLine();
        b.AppendLine($"기간: {Day(outcome.From)} ~ {Day(outcome.To)} (거래일 {outcome.TradingDays}일)");
        if (outcome.Settings.DailyBase && outcome.LookbackDays > 0 && outcome.LookbackFrom is { } lbFrom && outcome.LookbackTo is { } lbTo)
        {
            b.AppendLine($"되돌아보기만 (매매하지 않음): {Day(lbFrom)} ~ {Day(lbTo)} (거래일 {outcome.LookbackDays}일)");
        }

        b.AppendLine($"감시 종목: {outcome.WatchlistDescription}");
        b.AppendLine(WatchlistCoverage.Of(outcome.WatchlistDays).Describe());
        b.AppendLine(Inv($"시작 금액 {outcome.Backtest.InitialCash:N0}원, 매수 한 번의 한도 {outcome.Backtest.Risk.MaxSingleOrderAmount:N0}원 (탐색이 바꾸지 않습니다)."));
        b.AppendLine(outcome.Settings.Blocks
            ? Inv(
                $"탐색: 씨앗 {outcome.Settings.Seed}, 세대마다 {outcome.Settings.Population}개, {outcome.Settings.Generations}세대{StallText(outcome)}, 블록 조합(구조와 숫자): 진입 블록 1~{outcome.Settings.MaxEntryBlocks}개, 쓸 수 있는 블록 {string.Join(", ", outcome.Settings.EntryBlocks().Select(t => t.Name))}.")
            : Inv(
                $"탐색: 씨앗 {outcome.Settings.Seed}, 세대마다 {outcome.Settings.Population}개, {outcome.Settings.Generations}세대{StallText(outcome)}, 규칙 종류 {string.Join(", ", outcome.Settings.Types().Select(t => t.Name))}."));
        b.AppendLine(Inv(
            $"시도한 후보 {outcome.CandidatesTried}개 (모든 접기를 합해, 서로 다른 규칙과 숫자), 돌린 검증 {outcome.BacktestsRun}번, 걸린 시간 {outcome.Elapsed.TotalSeconds:0.0}초."));
        b.AppendLine(TimeText(outcome));
        if (outcome.Settings.Holding)
        {
            if (outcome.Settings.DailyBase)
            {
                b.AppendLine(
                    "일봉 기본 탐색 (docs/daily-base-search.md D5): 분봉 없이 일봉 폴더만으로, 일봉 진입 블록과 여러 날 보유 방식(N일·리밸런싱·기한 없음) 조합 및 기준 후보만 빠른 판(일봉만)으로 잽니다. " +
                    "모든 후보는 날마다의 청산 가치(비용·거래세·배당세·상장폐지 0원 처리 뒤)로 잽니다. 시도 장부 단계: daily (N₁·K₁은 같은 남겨 둔 기간의 daily 탐색만 합침).");
                if (outcome.DailyInfo is { } dailyInfo)
                {
                    var segs = string.Join(", ", dailyInfo.Segments.Select(s => $"{s.Source} {Day(s.From)}~{Day(s.To)}({s.Days}일)"));
                    b.AppendLine(Inv($"일봉 자료 판: {dailyInfo.DataVersion}, 메모리에 올린 종목 {dailyInfo.LoadedSymbols:N0} / 전체 {dailyInfo.TotalFolderSymbols:N0}개 ({segs})."));
                    if (dailyInfo.CashDividendFrom is { } divFrom && outcome.From < divFrom)
                    {
                        b.AppendLine($"주의: 현금 배당은 {Day(divFrom)}부터만 들어 있습니다. 그 앞 구간은 배당이 빠진 보수적 성적입니다.");
                    }
                }

                if (outcome.From < new DateOnly(2015, 1, 1))
                {
                    b.AppendLine("주의: 2010~2014년 재무 피드는 연간 결산 기준 TTM입니다 (분기 결산은 2015년부터).");
                }
            }
            else
            {
                b.AppendLine(
                    "보유 방식 차원 (docs/holding-period.md 8): 후보마다 보유 방식(당일·N일·리밸런싱·기한 없음)도 함께 찾고, 모든 후보를 날마다의 청산 가치(비용·거래세·배당세 뒤)로 잽니다. " +
                    "일봉 블록만 쓰고 여러 날 보유인 후보는 빠른 판(일봉만)으로, 나머지는 분봉 엔진으로 잽니다. N은 모든 보유 방식을 합친 하나입니다.");
            }

            b.AppendLine(Inv(
                $"보유 구간이 {outcome.Settings.MinTrades}개보다 적은 후보는 순위에서 뺍니다 (찾는 기간과 확인 기간 각각). 종목 비중 한도가 없는 후보는 서버 값 Risk:MaxPositionWeightPercent {outcome.Backtest.Risk.MaxPositionWeightPercent}%로 돌았습니다."));
        }
        else
        {
            b.AppendLine(Inv($"거래가 {outcome.Settings.MinTrades}번보다 적은 후보는 순위에서 뺍니다 (찾는 기간과 확인 기간 각각)."));
        }
        if (outcome.Settings.Blocks)
        {
            var structures = outcome.FoldStructures.Select(f => f.Structure).Distinct(StringComparer.Ordinal).Count();
            var keptStructures = outcome.FoldStructures.Where(f => f.KeptForCheck > 0).Select(f => f.Structure).Distinct(StringComparer.Ordinal).Count();
            b.AppendLine(Inv(
                $"진입 구조(진입 블록의 묶음) {structures}가지를 시도했고, 그 가운데 {keptStructures}가지에서 후보가 확인 기간으로 갔습니다 (접기마다, 구조마다 많아야 {outcome.Settings.KeepPerType}개") +
                (outcome.Settings.Holding ? ", 기준을 넘은 기준 후보는 그 밖에 언제나" : "") + ").");
        }

        b.AppendLine();
        b.AppendLine(outcome.Settings.Holding
            ? "접기 (달 단위. 찾는 기간 -> 확인 기간; 확인 기간은 그 접기의 탐색이 보지 않은 날들):"
            : "접기 (찾는 기간 -> 확인 기간; 확인 기간은 그 접기의 탐색이 보지 않은 날들):");
        foreach (var fold in outcome.Folds)
        {
            b.AppendLine(
                $"  {fold.Number}: {Day(fold.SearchFrom)} ~ {Day(fold.SearchTo)} ({fold.SearchDays}일) -> " +
                $"{Day(fold.CheckFrom)} ~ {Day(fold.CheckTo)} ({fold.CheckDays}일)");
        }

        b.AppendLine(
            $"남겨 둔 기간: {Day(outcome.HoldoutFrom)} ~ {Day(outcome.HoldoutTo)} ({outcome.HoldoutDays}일{(outcome.Settings.Holding ? Inv($", 마지막 {outcome.Settings.HoldoutMonths}달") : "")}). " +
            "탐색도 순위도 이 날들을 읽지 않습니다. 고른 후보 하나만, 고른 뒤에 한 번 돌립니다.");

        b.AppendLine();
        b.AppendLine(Inv(
            $"목표: 비용·세금·배당 뺀 연 {HoldingPeriodSummary.GoalAnnualReturn:P0} 이상, 최대 낙폭 {HoldingPeriodSummary.GoalMaxDrawdown:P0} 이내. 후보마다 기간의 연 환산 수익과 최대 낙폭으로 충족/미달을 적습니다 (짧은 기간의 연 환산은 크게 부풉니다). 레시피를 내는 기준은 아닙니다."));
        if (outcome.Settings.Holding)
        {
            AppendBaselines(b, outcome);
        }

        b.AppendLine();
        b.AppendLine(outcome.Settings.Holding
            ? "순위 (확인 기간의 청산 가치로 센 하루 평균 세후 수익률 순):"
            : "순위 (확인 기간의 하루 평균 세후 수익률 순):");
        if (outcome.Ranked.Count == 0)
        {
            b.AppendLine("  순위에 든 후보가 없습니다.");
        }

        const int shown = 20;
        for (var i = 0; i < Math.Min(shown, outcome.Ranked.Count); i++)
        {
            AppendCandidate(b, outcome.Ranked[i], (i + 1).ToString(Invariant));
        }

        if (outcome.Ranked.Count > shown)
        {
            b.AppendLine($"  ... 외 {outcome.Ranked.Count - shown}개 ({RankingFile}에 모두 있습니다)");
        }

        if (outcome.Excluded.Count > 0)
        {
            b.AppendLine();
            b.AppendLine($"확인 기간의 거래가 적어 뺀 후보 {outcome.Excluded.Count}개 ({RankingFile}의 excluded).");
        }

        b.AppendLine();
        if (outcome.Picked is { } picked && outcome.Holdout is { } held)
        {
            b.AppendLine($"남겨 둔 기간의 결과 (가장 믿을 만한 숫자): {Describe(picked)}");
            b.AppendLine(Inv(
                $"       {Day(held.From)}~{Day(held.To)}: 하루 평균 {held.AverageDailyReturnRate:P3}, 합계 {held.TotalReturnRate:P2}, 최대 낙폭 {held.MaxDrawdownRate:P2}, 거래 {held.Trades}번, 이긴 비율 {held.WinRate:P0}{IntervalsText(held)}"));
            b.AppendLine("       " + GoalText(held));
            b.AppendLine("       확인 기간의 성적은 1등을 고르는 데도 썼으므로 그 1등에게 좋게 나옵니다. 이 숫자는 고른 뒤에 처음 본 날들의 것입니다.");
            b.AppendLine();
        }

        AppendStuckHoldings(b, outcome, listStuckHoldings);
        if (outcome.Settings.DailyBase && outcome.Regimes.Count > 0)
        {
            AppendRegimes(b, outcome.Regimes);
        }

        AppendCriteria(b, outcome);
        if (outcome.Addon is { } addon)
        {
            AppendMinuteAddon(b, addon);
        }

        if (outcome.Settings.Holding)
        {
            var gateNote = outcome.Addon is { Accepted: true } ? " (관문은 분봉 블록을 뺀 일봉 부분 R로 잽니다)" : "";
            b.AppendLine(outcome.Gate is { } gate
                ? !gate.Applicable
                    ? $"긴 과거 관문 ({gate.Name}): {gate.Verdict ?? "해당 없음"} (레시피 유지). {gate.Summary}"
                    : $"긴 과거 관문 ({gate.Name}): {(gate.Passed ? gate.Verdict ?? "통과" : "불합격, no-trade")}. {gate.Summary}{gateNote}"
                : outcome.PassedHoldout is null
                    ? "긴 과거 관문 (docs/long-history.md): 남겨 둔 기간을 넘은 후보가 없어 걸지 않았습니다."
                    : $"긴 과거 관문 (docs/long-history.md): --gate-long-daily 를 주지 않아 부르지 않았습니다. 이 1등을 관문에 걸려면 --gate-long-daily 를 주거나 recipe.json으로 `stonk-research gate`를 따로 돌립니다{gateNote}.");
        }

        b.AppendLine();
        if (outcome.Chosen is { } chosen && RuleToWrite(outcome) is { } rule)
        {
            var addonTag = outcome.Addon is { Accepted: true }
                ? " (일봉 1등 R + 분봉 덧붙이기 받음: 확인 기간과 남겨 둔 기간 모두에서 R+A가 R보다 나았습니다)"
                : " (1등. 확인 기간과 남겨 둔 기간 모두에서 내보내는 기준을 모두 만족했습니다)";
            b.AppendLine(rule.Blocks is { } blocks
                ? $"레시피 (형식 {rule.FormatVersion}, 블록 조합): {DescribeBlocks(blocks)}{addonTag}."
                : $"레시피: {rule.RuleType} {Numbers(rule.Numbers)}{addonTag}.");
        }
        else if (outcome.Gate is { Applicable: true, Passed: false })
        {
            b.AppendLine("레시피: no-trade (매매하지 않음). 1등이 긴 과거 관문을 넘지 못했습니다 (2등을 걸지 않습니다).");
        }
        else if (outcome.Chosen is { } combination)
        {
            b.AppendLine($"레시피: no-trade (매매하지 않음). 1등 {Describe(combination)}은 내보내는 기준을 모두 만족했지만,");
            b.AppendLine(outcome.Settings.WrittenRecipeFormat == RecipeFile.FormatVersion
                ? "  블록 조합은 레시피 형식 2로만 쓸 수 있는데 --recipe-format 1로 형식 1만 쓰게 했습니다 (docs/rule-blocks.md 4.4)."
                : "  서버가 받는 블록 조합으로 쓸 수 없습니다.");
        }
        else if (outcome.Picked is not null)
        {
            b.AppendLine("레시피: no-trade (매매하지 않음). 1등이 남겨 둔 기간에서 기준을 모두 만족하지 못했습니다 (위의 못 미친 기준).");
        }
        else if (outcome.Ranked.Count > 0)
        {
            b.AppendLine("레시피: no-trade (매매하지 않음). 1등이 확인 기간에서 기준을 모두 만족하지 못해 남겨 둔 기간을 읽지 않았습니다 (위의 못 미친 기준).");
        }
        else
        {
            b.AppendLine("레시피: no-trade (매매하지 않음). 순위에 든 후보가 없습니다.");
        }

        b.AppendLine($"  id {stamp.Id}, 쓸 수 있는 날 {Day(stamp.ValidFrom)} ~ {Day(stamp.ValidTo)}.");
        b.AppendLine("  레시피는 가상 체결(DryRun)에서만 씁니다. 실제 주문에 쓰는 승인 절차는 아직 없습니다 (docs/recipes.md).");
        b.AppendLine();
        b.AppendLine("주의: " + NoPromiseKorean);
        return b.ToString();
    }

    private static string NoTradeReason(SearchOutcome outcome) =>
        outcome.Gate is { Applicable: true, Passed: false } gate
            ? $"the top candidate passed the held-back stretch but not the long-history gate ({gate.Name}): {gate.Summary}"
            : outcome.Chosen is not null
            ? outcome.Settings.WrittenRecipeFormat == RecipeFile.FormatVersion ? NeedsFormat2 : NotABlockCombination
            : outcome.Picked is not null
            ? "the top ranked candidate did not meet every condition on the held-back last stretch: " + NotMetText(outcome)
            : outcome.Ranked.Count == 0
                ? outcome.Settings.Holding
                    ? "no candidate had enough holding intervals and made money on its search part and had enough holding intervals on its check part"
                    : "no candidate had enough trades and made money on its search part and had enough trades on its check part"
                : "the top ranked candidate did not meet every condition on its check part, so the held-back last stretch was not read: " + NotMetText(outcome);

    private static string NotMetText(SearchOutcome outcome) =>
        string.Join("; ", outcome.Criteria.Where(c => c.Met == false).Select(c => $"{c.Name} {c.Actual} (needs {c.Required})"));

    /// <summary>The trial count, the bar and the deflated Sharpe ratios (docs/rule-blocks.md 3.1).</summary>
    private static void WriteOverfitting(Utf8JsonWriter json, SearchOutcome outcome)
    {
        json.WriteStartObject("deflatedSharpe");
        json.WriteNumber("threshold", DeflatedSharpe.Threshold);
        json.WriteNumber("trialsThisSearch", outcome.CandidatesTried);
        json.WriteNumber("trialsEarlierSearches", outcome.EarlierTrials);
        json.WriteNumber("earlierSearches", outcome.EarlierSearches);
        json.WriteNumber("triedSharpeVariance", Math.Round(outcome.TrialSharpeVariance, 4));
        WriteDeflated(json, "check", outcome.CheckDeflatedSharpe);
        WriteDeflated(json, "holdout", outcome.HoldoutDeflatedSharpe);
        json.WriteEndObject();
    }

    private static void WriteDeflated(Utf8JsonWriter json, string name, DeflatedSharpeResult? result)
    {
        if (result is null)
        {
            json.WriteNull(name);
            return;
        }

        json.WriteStartObject(name);
        json.WriteNumber("trials", result.Trials);
        json.WriteNumber("noEdgeSharpeVariance", Math.Round(result.SharpeVariance, 6));
        json.WriteNumber("expectedMaxSharpe", Math.Round(result.ExpectedMaxSharpe, 4));
        json.WriteNumber("dailySharpe", Math.Round(result.Sharpe, 4));
        json.WriteNumber("probability", Math.Round(result.Probability, 4));
        json.WriteBoolean("passes", result.Passes);
        json.WriteEndObject();
    }

    private static void WriteCriterion(Utf8JsonWriter json, ExportCriterion criterion)
    {
        json.WriteStartObject();
        json.WriteString("name", criterion.Name);
        if (criterion.Met is { } met)
        {
            json.WriteBoolean("met", met);
            json.WriteString("actual", criterion.Actual);
        }
        else
        {
            json.WriteNull("met");
            json.WriteString("notLookedAt", criterion.Actual);
        }

        json.WriteString("required", criterion.Required);
        json.WriteEndObject();
    }

    /// <summary>The conditions not met, with the value found (docs/rule-blocks.md 3.3); those not looked at are not listed.</summary>
    private static void WriteCriteriaNotMet(Utf8JsonWriter json, SearchOutcome outcome)
    {
        json.WriteStartArray("criteriaNotMet");
        foreach (var criterion in outcome.Criteria.Where(c => c.Met == false))
        {
            WriteCriterion(json, criterion);
        }

        json.WriteEndArray();
    }

    /// <summary>Whether the time limit stopped the search, and then how far each fold and rule type got (docs/rule-blocks.md 5.4).</summary>
    private static void WriteTimeLimit(Utf8JsonWriter json, SearchOutcome outcome)
    {
        json.WriteBoolean("stoppedByTimeLimit", outcome.TimeLimitReached);
        if (!outcome.TimeLimitReached)
        {
            return;
        }

        json.WriteStartArray("generationsAtTimeLimit");
        foreach (var item in outcome.FoldTypes)
        {
            json.WriteStartObject();
            json.WriteNumber("fold", item.Fold);
            json.WriteString("ruleType", item.RuleType);
            json.WriteNumber("generations", item.Generations);
            json.WriteEndObject();
        }

        json.WriteEndArray();
    }

    /// <summary>Search time against the limit, and how far each fold got when the limit stopped it.</summary>
    private static string TimeText(SearchOutcome outcome)
    {
        var limit = outcome.Settings.TimeLimit is { } l ? "한도 " + Duration(l) : "한도 없음 (--time-limit off)";
        if (!outcome.TimeLimitReached)
        {
            return $"탐색 시간 {Duration(outcome.SearchTime)} ({limit}. 이어 하기 전의 탐색 시간을 포함하고, 확인·남겨 둔 기간·보고서 시간은 세지 않습니다).";
        }

        var reached = string.Join(", ", outcome.FoldTypes.Select(f => Inv($"접기 {f.Fold} {f.RuleType} {f.Generations}세대")));
        return $"주의: 탐색 시간이 {limit}에 닿아 멈췄습니다 (탐색 시간 {Duration(outcome.SearchTime)}). 그때까지 찾은 것에 같은 기준을 적용했습니다. 돈 세대: {reached} " +
            Inv($"(설정 {outcome.Settings.Generations}세대).");
    }

    /// <summary>A time as hours, minutes or seconds, whichever reads best (the time limit and the search time).</summary>
    public static string Duration(TimeSpan time) =>
        time.TotalHours >= 1d ? Inv($"{time.TotalHours:0.##}시간") : time.TotalMinutes >= 1d ? Inv($"{time.TotalMinutes:0.#}분") : Inv($"{time.TotalSeconds:0.#}초");

    private static void WriteDailyInfo(Utf8JsonWriter json, SearchDailyInfo info)
    {
        json.WriteStartObject("dailyData");
        json.WriteString("dataVersion", info.DataVersion);
        if (info.CashDividendFrom is { } divFrom)
        {
            json.WriteString("cashDividendFrom", Day(divFrom));
        }
        else
        {
            json.WriteNull("cashDividendFrom");
        }

        json.WriteNumber("loadedSymbols", info.LoadedSymbols);
        json.WriteNumber("totalFolderSymbols", info.TotalFolderSymbols);
        json.WriteStartArray("segments");
        foreach (var s in info.Segments)
        {
            json.WriteStartObject();
            json.WriteString("source", s.Source);
            WritePeriod(json, "period", s.From, s.To);
            json.WriteNumber("days", s.Days);
            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteEndObject();
    }

    private static void WriteRegimes(Utf8JsonWriter json, IReadOnlyList<SearchRegimeResult> regimes)
    {
        json.WriteStartArray("regimes");
        foreach (var r in regimes)
        {
            json.WriteStartObject();
            json.WriteString("key", r.Key);
            json.WriteString("name", r.Name);
            json.WriteBoolean("referenceOnly", true);
            WritePeriod(json, "period", r.From, r.To);
            json.WriteString("scope", r.Scope);
            json.WriteNumber("tradingDays", r.TradingDays);
            if (r.CoveredFrom is { } cf && r.CoveredTo is { } ct)
            {
                WritePeriod(json, "coveredPeriod", cf, ct);
            }
            else
            {
                json.WriteNull("coveredPeriod");
            }

            if (r.NotAvailable is { } na)
            {
                json.WriteString("notAvailable", na);
            }
            else
            {
                json.WriteNumber("totalReturnRate", Math.Round(r.TotalReturnRate, 6));
                json.WriteNumber("annualizedReturnRate", Math.Round(r.AnnualizedReturnRate, 6));
                json.WriteNumber("maxDrawdownRate", Math.Round(r.MaxDrawdownRate, 6));
                if (r.DrawdownPeak is { } peak)
                {
                    json.WriteString("drawdownPeak", Day(peak));
                }
                else
                {
                    json.WriteNull("drawdownPeak");
                }

                if (r.DrawdownTrough is { } trough)
                {
                    json.WriteString("drawdownTrough", Day(trough));
                }
                else
                {
                    json.WriteNull("drawdownTrough");
                }

                json.WriteNumber("holdingIntervals", r.HoldingIntervals);
                json.WriteNumber("daysWithFills", r.DaysWithFills);
            }

            json.WriteEndObject();
        }

        json.WriteEndArray();
    }

    private static void AppendRegimes(StringBuilder b, IReadOnlyList<SearchRegimeResult> regimes)
    {
        b.AppendLine("국면 구간 (1등 참고용, 순위·기준에 쓰지 않으며 남겨 둔 기간을 읽지 않음. docs/daily-base-search.md 2.2):");
        foreach (var r in regimes)
        {
            if (r.NotAvailable is { } na)
            {
                b.AppendLine($"  {r.Name} ({Day(r.From)}~{Day(r.To)}): 해당 없음 ({na})");
                continue;
            }

            var covered = r.CoveredFrom is { } cf && r.CoveredTo is { } ct && (cf > r.From || ct < r.To)
                ? $"실제 {Day(cf)}~{Day(ct)}, "
                : "";
            var scope = string.IsNullOrEmpty(r.Scope) ? "" : $"{r.Scope}, ";
            var ddRange = r.DrawdownPeak is { } peak && r.DrawdownTrough is { } trough
                ? $" ({Day(peak)}->{Day(trough)})"
                : "";
            b.AppendLine(Inv(
                $"  {r.Name} ({Day(r.From)}~{Day(r.To)}, {covered}{scope}{r.TradingDays}거래일): 합계 {r.TotalReturnRate:P2}, 연 환산 {r.AnnualizedReturnRate:P2}, 최대 낙폭 {r.MaxDrawdownRate:P2}{ddRange}, 보유 구간 {r.HoldingIntervals}개, 체결일 {r.DaysWithFills}일"));
        }

        b.AppendLine();
    }

    /// <summary>The D6 minute-addon stage verdict, N₂/K₂, diff deflated Sharpe and holdout comparison (docs/daily-base-search.md 3, D6).</summary>
    private static void WriteMinuteAddon(Utf8JsonWriter json, MinuteAddonOutcome addon, bool includeRankingLists)
    {
        json.WriteStartObject("minuteAddon");
        json.WriteString("baseRule", addon.BaseKey);
        json.WriteBoolean("accepted", addon.Accepted);
        json.WriteString("reason", addon.DecisionReason);
        json.WriteString("ledgerStage", TrialLedger.StageAddon);
        WritePeriod(json, "period", addon.From, addon.To);
        json.WriteNumber("tradingDays", addon.TradingDays);
        WritePeriod(json, "holdoutPeriod", addon.HoldoutFrom, addon.HoldoutTo);
        json.WriteNumber("holdoutDays", addon.HoldoutDays);
        json.WriteNumber("trialsThisSearch", addon.CandidatesTried);
        json.WriteNumber("trialsEarlierSearches", addon.EarlierTrials);
        json.WriteNumber("earlierSearches", addon.EarlierSearches);
        json.WriteNumber("totalTrials", addon.CandidatesTried + addon.EarlierTrials);
        json.WriteNumber("holdoutReads", addon.HoldoutReads);
        json.WriteNumber("backtestsRun", addon.BacktestsRun);
        WriteDeflated(json, "checkDiffDeflatedSharpe", addon.CheckDiffDeflatedSharpe);
        WriteDeflated(json, "holdoutDiffDeflatedSharpe", addon.HoldoutDiffDeflatedSharpe);
        WriteDeflated(json, "holdoutSelfDeflatedSharpe", addon.HoldoutSelfDeflatedSharpe);
        if (addon.BaseCheck is { } baseCheck)
        {
            WritePart(json, "baseCheck", baseCheck);
        }

        if (addon.Ranked.FirstOrDefault()?.Check is { } addonCheck)
        {
            WritePart(json, "addonCheck", addonCheck);
        }

        if (addon.BaseHoldout is { } baseHoldout)
        {
            WritePart(json, "baseHoldout", baseHoldout);
        }

        if (addon.AddonHoldout is { } addonHoldout)
        {
            WritePart(json, "addonHoldout", addonHoldout);
        }

        json.WriteString("picked", addon.Picked?.Key);
        json.WriteString("chosen", addon.Chosen?.Key);
        json.WriteStartArray("criteriaNotMet");
        foreach (var criterion in addon.Criteria.Where(c => c.Met == false))
        {
            WriteCriterion(json, criterion);
        }

        json.WriteEndArray();
        if (includeRankingLists)
        {
            json.WriteStartArray("folds");
            foreach (var fold in addon.Folds)
            {
                json.WriteStartObject();
                json.WriteNumber("fold", fold.Number);
                WritePeriod(json, "searchPeriod", fold.SearchFrom, fold.SearchTo);
                json.WriteNumber("searchDays", fold.SearchDays);
                WritePeriod(json, "checkPeriod", fold.CheckFrom, fold.CheckTo);
                json.WriteNumber("checkDays", fold.CheckDays);
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteStartArray("criteria");
            foreach (var criterion in addon.Criteria)
            {
                WriteCriterion(json, criterion);
            }

            json.WriteEndArray();
            json.WriteStartArray("ranked");
            for (var i = 0; i < addon.Ranked.Count; i++)
            {
                WriteCandidate(json, addon.Ranked[i], i + 1);
            }

            json.WriteEndArray();
            json.WriteStartArray("excluded");
            foreach (var candidate in addon.Excluded)
            {
                WriteCandidate(json, candidate, rank: null);
            }

            json.WriteEndArray();
        }

        json.WriteEndObject();
    }

    private static void AppendMinuteAddon(StringBuilder b, MinuteAddonOutcome addon)
    {
        b.AppendLine();
        b.AppendLine("분봉 덧붙이기 단계 (docs/daily-base-search.md 3절, D6):");
        b.AppendLine($"  기준 일봉 1등 R: {addon.BaseKey}");
        b.AppendLine($"  분봉 기간: {Day(addon.From)} ~ {Day(addon.To)} (거래일 {addon.TradingDays}일, 남겨 둔 기간 {Day(addon.HoldoutFrom)} ~ {Day(addon.HoldoutTo)} {addon.HoldoutDays}일)");
        foreach (var fold in addon.Folds)
        {
            b.AppendLine(
                $"    접기 {fold.Number}: {Day(fold.SearchFrom)} ~ {Day(fold.SearchTo)} ({fold.SearchDays}일) -> " +
                $"{Day(fold.CheckFrom)} ~ {Day(fold.CheckTo)} ({fold.CheckDays}일)");
        }

        var totalN2 = addon.CandidatesTried + addon.EarlierTrials;
        b.AppendLine(addon.EarlierSearches > 0
            ? Inv($"  시도한 덧붙이기 후보 N₂ = 이번 탐색 {addon.CandidatesTried}개 + 같은 남겨 둔 기간·{TrialLedger.StageAddon} 단계의 이전 탐색 {addon.EarlierSearches}번의 {addon.EarlierTrials}개 = {totalN2}개 (시도 장부 {TrialLedger.FileName}).")
            : Inv($"  시도한 덧붙이기 후보 N₂ = {totalN2}개 (시도 장부 {TrialLedger.FileName}에 같은 남겨 둔 기간·{TrialLedger.StageAddon} 단계의 이전 탐색이 없습니다)."));
        if (addon.BaseCheck is { } baseCheck)
        {
            b.AppendLine(Inv(
                $"  확인 기간 기준선 R (분봉 엔진, {Day(baseCheck.From)}~{Day(baseCheck.To)}): 하루 평균 {baseCheck.AverageDailyReturnRate:P3}, 합계 {baseCheck.TotalReturnRate:P2}, 최대 낙폭 {baseCheck.MaxDrawdownRate:P2}{IntervalsText(baseCheck)}"));
        }

        if (addon.Ranked.Count == 0)
        {
            b.AppendLine("  덧붙이기 순위에 든 후보가 없습니다.");
        }
        else
        {
            const int shown = 10;
            for (var i = 0; i < Math.Min(shown, addon.Ranked.Count); i++)
            {
                var c = addon.Ranked[i];
                var chk = c.Check!;
                b.AppendLine(Inv(
                    $"  {i + 1,3}. {Describe(c)} (접기 {c.Fold}): 차이 d 하루 평균 {chk.DiffAverageDailyReturnRate:P3}, R+A 합계 {chk.TotalReturnRate:P2}, 최대 낙폭 {chk.MaxDrawdownRate:P2}{IntervalsText(chk)}"));
            }
        }

        if (addon.CheckDiffDeflatedSharpe is { } checkDiff)
        {
            b.AppendLine(Inv(
                $"  확인 기간 차이 d: 하루 Sharpe {checkDiff.Sharpe:0.###}, 기준선(N₂={checkDiff.Trials}) {checkDiff.ExpectedMaxSharpe:0.###}, deflated Sharpe {checkDiff.Probability:0.0000}."));
        }

        if (addon.BaseHoldout is { } baseHeld && addon.AddonHoldout is { } addonHeld && addon.HoldoutDiffDeflatedSharpe is { } heldDiff)
        {
            b.AppendLine(Inv(
                $"  남겨 둔 기간 (K₂={addon.HoldoutReads}, {Day(addonHeld.From)}~{Day(addonHeld.To)}): R(분봉) 합계 {baseHeld.TotalReturnRate:P2} vs R+A 합계 {addonHeld.TotalReturnRate:P2}, 차이 d 하루 평균 {addonHeld.DiffAverageDailyReturnRate:P3}, 차이 deflated Sharpe {heldDiff.Probability:0.0000}, R+A deflated Sharpe {addon.HoldoutSelfDeflatedSharpe!.Probability:0.0000}."));
        }

        foreach (var criterion in addon.Criteria)
        {
            var mark = criterion.Met switch
            {
                true => "[만족]",
                false => "[못 미침]",
                null => "[보지 않음]"
            };
            b.AppendLine($"  {mark} {criterion.Korean}: {criterion.Actual} (기준 {criterion.Required})");
        }

        b.AppendLine($"  덧붙이기 판정: {(addon.Accepted ? "받음 (R+A)" : "못 받음 (R만)")}. {addon.DecisionReason}.");
    }

    /// <summary>The conditions of docs/rule-blocks.md 3.3, each met, not met or not looked at, and the deflated Sharpe ratios behind them.</summary>
    private static void AppendCriteria(StringBuilder b, SearchOutcome outcome)
    {
        b.AppendLine("레시피를 내보내는 기준 (모두 만족해야 합니다. docs/rule-blocks.md 3.3):");
        var trials = outcome.CandidatesTried + outcome.EarlierTrials;
        var stageText = outcome.Settings.DailyBase ? $"·{TrialLedger.StageDaily} 단계" : "";
        b.AppendLine(outcome.EarlierSearches > 0
            ? Inv($"  시도한 후보 N = 이번 탐색 {outcome.CandidatesTried}개 + 같은 남겨 둔 기간{stageText}의 이전 탐색 {outcome.EarlierSearches}번의 {outcome.EarlierTrials}개 = {trials}개 (시도 장부 {TrialLedger.FileName}).")
            : Inv($"  시도한 후보 N = {trials}개 (시도 장부 {TrialLedger.FileName}에 같은 남겨 둔 기간{stageText}의 이전 탐색이 없습니다)."));
        if (outcome.CheckDeflatedSharpe is { } check)
        {
            b.AppendLine(Inv(
                $"  확인 기간: 1등의 하루 Sharpe {check.Sharpe:0.###}, 기준선(아무 힘 없는 후보 N개 중 최고의 기대 Sharpe) {check.ExpectedMaxSharpe:0.###}, deflated Sharpe {check.Probability:0.0000}."));
        }

        if (outcome.HoldoutDeflatedSharpe is { } held)
        {
            b.AppendLine(Inv(
                $"  남겨 둔 기간: N = 이 기간을 읽은 횟수 {held.Trials}번, 하루 Sharpe {held.Sharpe:0.###}, 기준선 {held.ExpectedMaxSharpe:0.###}, deflated Sharpe {held.Probability:0.0000}."));
        }

        foreach (var criterion in outcome.Criteria)
        {
            var mark = criterion.Met switch
            {
                true => "[만족]",
                false => "[못 미침]",
                null => "[보지 않음]"
            };
            b.AppendLine($"  {mark} {criterion.Korean}: {criterion.Actual} (기준 {criterion.Required})");
        }

        var notMet = outcome.Criteria.Where(c => c.Met == false).ToList();
        b.AppendLine(notMet.Count == 0
            ? outcome.Chosen is null && outcome.Ranked.Count == 0 ? "  순위에 든 후보가 없어 기준을 볼 후보가 없습니다." : "  못 미친 기준: 없음."
            : "  못 미친 기준: " + string.Join(", ", notMet.Select(c => $"{c.Korean} ({c.Name})")) + ".");
    }

    private static void AppendCandidate(StringBuilder b, SearchCandidate c, string rank)
    {
        var check = c.Check!;
        b.AppendLine($"  {rank,3}. {Describe(c)} (접기 {c.Fold})");
        b.AppendLine(Inv(
            $"       확인 {Day(check.From)}~{Day(check.To)}: 하루 평균 {check.AverageDailyReturnRate:P3}, 합계 {check.TotalReturnRate:P2}, 최대 낙폭 {check.MaxDrawdownRate:P2}, 거래 {check.Trades}번{(check.Liquidation ? "(끝난 매도만)" : "")}, 이긴 비율 {check.WinRate:P0}{IntervalsText(check)}"));
        b.AppendLine("       " + GoalText(check));
        b.AppendLine(Inv(
            $"       찾기 {Day(c.Search.From)}~{Day(c.Search.To)}: 하루 평균 {c.Search.AverageDailyReturnRate:P3}, 합계 {c.Search.TotalReturnRate:P2}, 최대 낙폭 {c.Search.MaxDrawdownRate:P2}, 거래 {c.Search.Trades}번"));
    }

    /// <summary>The annualized return, the drawdown and the goal (연 20% 이상, 최대 낙폭 30% 이내) of one stretch.</summary>
    private static string GoalText(PartResult part) =>
        Inv($"연 환산 {part.AnnualizedReturnRate:P2} ({part.Days}거래일), 최대 낙폭 {part.MaxDrawdownRate:P2}, 목표 {(part.MeetsGoal ? "충족" : "미달")}") +
        // Where the result came from (docs/holding-period.md 8.1, 알고 쓸 한계): the market over night or the day's moves.
        (part.Liquidation ? Inv($"; 손익 밤 몫(갭) {part.GapPnL:#,0}원, 장중·비용 몫 {part.IntradayPnL:#,0}원, 배당 {part.DividendNet:#,0}원") : "");

    private static string IntervalsText(PartResult part) =>
        part.Liquidation
            ? Inv($", 보유 구간 {part.HoldingIntervals}개(끝난 {part.HoldingIntervals - part.OpenIntervals}개·보유 중 {part.OpenIntervals}개; 최소 수는 보유 구간으로 셈)·종목 {part.HeldSymbols}개·보유한 날 {part.HeldDays}일, {(part.Engine == "daily" ? "빠른 판" : "분봉 엔진")}")
            : "";

    /// <summary>
    /// The top candidate's holdings that could not be sold to the end of the check part and of the held-back stretch
    /// (docs/daily-base-search.md D4). Nothing without the delisting rule.
    /// </summary>
    private static void AppendStuckHoldings(StringBuilder b, SearchOutcome outcome, bool list)
    {
        if (outcome.Ranked.FirstOrDefault()?.Check is not { StuckHoldings: not null } check)
        {
            return;
        }

        b.AppendLine("1등의 끝까지 못 판 보유 (기간 마지막 날에 일봉이 없는 보유. docs/daily-base-search.md 5절):");
        b.AppendLine($"  규칙: {DelistedHoldings.RuleForSearch}. 매매 판단은 이것을 모르고, 묶인 돈과 보유 자리는 그대로 찹니다.");
        foreach (var (name, part) in new[] { ("확인 기간", check), ("남겨 둔 기간", outcome.Holdout) })
        {
            if (part?.StuckHoldings is not { } stuck)
            {
                continue;
            }

            var (kind, noKind, halted) = CountStuck(stuck);
            b.AppendLine(Inv($"  {name}: {stuck.Count}개 = 상장폐지 0원 {kind + noKind}개 (KIND 기록 있음 {kind}개, KIND 기록 없음 {noKind}개) + 거래 정지 {halted}개"));
            if (!list || stuck.Count == 0)
            {
                continue;
            }

            b.AppendLine("    종목코드 | 구분 | 산 날 | 마지막 일봉 | KIND 폐지일 | 마지막 종가로 본 값");
            foreach (var s in stuck)
            {
                var what = !s.Delisted ? "거래 정지 (마지막 종가)" : s.DelistedOn is null ? "상장폐지 0원 (KIND 기록 없음)" : "상장폐지 0원";
                b.AppendLine(Inv(
                    $"    {s.Symbol} | {what} | {(s.BoughtOn is { } bought ? Day(bought) : "-")} | {Day(s.LastBar)} | {(s.DelistedOn is { } on ? Day(on) : "-")} | {s.LiquidationValue:#,0}원"));
            }

            b.AppendLine("    이 표는 연구용 PC에만 둡니다.");
        }

        b.AppendLine();
    }

    private static (int Kind, int NoKind, int Halted) CountStuck(IReadOnlyList<StuckHolding> stuck) =>
        (stuck.Count(s => s.Delisted && s.DelistedOn is not null), stuck.Count(s => s.Delisted && s.DelistedOn is null), stuck.Count(s => !s.Delisted));

    /// <summary>The planted baselines next to the ranking (docs/holding-period.md 8.1, decision 15).</summary>
    private static void AppendBaselines(StringBuilder b, SearchOutcome outcome)
    {
        b.AppendLine();
        b.AppendLine("기준 후보 (탐색에 심은 후보. 같은 잣대, 같은 N. 시장 몫만으로 버는 것과 견주십시오):");
        b.AppendLine($"  {SearchBaselines.Korean(SearchBaselines.Cash)}: 날마다 수익률 0, 연 환산 0.00%, 최대 낙폭 0.00%, 목표 미달. 기준을 넘는 후보가 없으면 레시피는 이것입니다.");
        foreach (var baseline in outcome.Baselines)
        {
            var rank = baseline.Rank is { } r ? Inv($"순위 {r}") : "순위 밖";
            b.AppendLine($"  {SearchBaselines.Korean(baseline.Name)} ({rank}, 접기 {baseline.Fold}): {baseline.Key}");
            if (baseline.Check is { } check)
            {
                b.AppendLine(Inv(
                    $"       확인 {Day(check.From)}~{Day(check.To)}: 하루 평균 {check.AverageDailyReturnRate:P3}, 합계 {check.TotalReturnRate:P2}{IntervalsText(check)}"));
                b.AppendLine("       " + GoalText(check));
            }
        }
    }

    private static void WriteCandidate(Utf8JsonWriter json, SearchCandidate candidate, int? rank)
    {
        json.WriteStartObject();
        if (rank is { } r)
        {
            json.WriteNumber("rank", r);
        }

        json.WriteString("ruleType", candidate.RuleType);
        json.WriteStartObject("numbers");
        foreach (var (name, value) in candidate.Numbers)
        {
            json.WriteNumber(name, value);
        }

        json.WriteEndObject();
        if (candidate.Blocks is { } blocks)
        {
            json.WriteString("structure", candidate.Structure);
            if (blocks.Holding is { } holding)
            {
                json.WriteString("holding", HoldingCatalog.NameOf(holding.Kind));
                if (holding.Rebalance is { } cadence)
                {
                    json.WriteString("rebalance", HoldingCatalog.NameOf(cadence));
                }
            }

            if (candidate.Baseline is { } baseline)
            {
                json.WriteString("baseline", baseline);
            }

            json.WriteStartArray("optionalExits");
            foreach (var name in blocks.OptionalExits)
            {
                json.WriteStringValue(name);
            }

            json.WriteEndArray();
        }

        json.WriteNumber("fold", candidate.Fold);
        WritePart(json, "search", candidate.Search);
        if (candidate.Check is { } check)
        {
            WritePart(json, "check", check);
        }

        if (candidate.Excluded is { } reason)
        {
            json.WriteString("excluded", reason);
        }

        json.WriteEndObject();
    }

    private static void WritePart(Utf8JsonWriter json, string name, PartResult part)
    {
        json.WriteStartObject(name);
        WritePeriod(json, "period", part.From, part.To);
        json.WriteNumber("days", part.Days);
        json.WriteNumber("totalReturnRate", Math.Round(part.TotalReturnRate, 6));
        json.WriteNumber("averageDailyReturnRate", Math.Round(part.AverageDailyReturnRate, 6));
        json.WriteNumber("netPnL", Math.Round(part.NetPnL, 0));
        json.WriteNumber("maxDrawdownRate", Math.Round(part.MaxDrawdownRate, 6));
        json.WriteNumber("trades", part.Trades);
        json.WriteNumber("winRate", Math.Round(part.WinRate, 4));
        if (part.Liquidation)
        {
            // Only with the holding dimension, so the search without it writes what it wrote before.
            json.WriteString("engine", part.Engine);
            json.WriteNumber("holdingIntervals", part.HoldingIntervals);
            json.WriteNumber("openIntervals", part.OpenIntervals);
            json.WriteNumber("heldDays", part.HeldDays);
            json.WriteNumber("heldSymbols", part.HeldSymbols);
            json.WriteNumber("gapPnL", Math.Round(part.GapPnL, 0));
            json.WriteNumber("intradayPnL", Math.Round(part.IntradayPnL, 0));
            json.WriteNumber("dividendNet", Math.Round(part.DividendNet, 0));
            json.WriteNumber("annualizedReturnRate", Math.Round(part.AnnualizedReturnRate, 6));
            json.WriteBoolean("meetsGoal", part.MeetsGoal);
            if (part.DiffAverageDailyReturnRate is { } diffMean)
            {
                json.WriteNumber("diffAverageDailyReturnRate", Math.Round(diffMean, 6));
            }

            if (part.StuckHoldings is { } stuck)
            {
                // Counts only: the ranking and the recipe leave the research PC, the codes do not.
                var (kind, noKind, halted) = CountStuck(stuck);
                json.WriteStartObject("stuckHoldings");
                json.WriteNumber("delistedWithKindRecord", kind);
                json.WriteNumber("delistedWithoutKindRecord", noKind);
                json.WriteNumber("halted", halted);
                json.WriteEndObject();
            }
        }

        json.WriteEndObject();
    }

    private static void WritePeriod(Utf8JsonWriter json, string name, DateOnly from, DateOnly to)
    {
        json.WriteStartArray(name);
        json.WriteStringValue(Day(from));
        json.WriteStringValue(Day(to));
        json.WriteEndArray();
    }

    /// <summary>The rule type and numbers; for a block combination also the optional exits that are on.</summary>
    private static string Describe(SearchCandidate c)
    {
        var text = c.Blocks is { OptionalExits.Count: > 0 } blocks
            ? $"{c.RuleType} {Numbers(c.Numbers)} + {string.Join(", ", blocks.OptionalExits)}"
            : $"{c.RuleType} {Numbers(c.Numbers)}";
        if (c.Blocks?.Holding is { } holding)
        {
            text += $" 보유 {HoldingCatalog.NameOf(holding.Kind)}{(holding.Rebalance is { } cadence ? "/" + HoldingCatalog.NameOf(cadence) : "")}";
        }

        return c.Baseline is { } baseline ? $"{text} [기준 후보: {SearchBaselines.Korean(baseline)}]" : text;
    }

    /// <summary>A format 2 recipe's rule in one line: the entry blocks with their numbers, the exit numbers and the optional exits.</summary>
    private static string DescribeBlocks(BlockRuleSetting blocks)
    {
        var entry = string.Join(" & ", blocks.Entry.Select(e => $"{e.Block} {Numbers(e.Numbers)}"));
        var exits = blocks.OptionalExits.Count == 0 ? "" : " + " + string.Join(", ", blocks.OptionalExits);
        var holding = blocks.Holding is { } h
            ? $", 보유 {HoldingCatalog.NameOf(h.Kind)}{(h.Rebalance is { } cadence ? "/" + HoldingCatalog.NameOf(cadence) : "")} {Numbers(h.Numbers)}"
            : "";
        return $"{entry}, 청산 {Numbers(blocks.ExitNumbers)}{exits}{holding}";
    }

    private static string Numbers(IReadOnlyDictionary<string, decimal> numbers) =>
        "[" + string.Join(", ", numbers.Select(n => $"{n.Key}={n.Value.ToString("0.###", Invariant)}")) + "]";

    /// <summary>How the early stop went: the setting, and how many of the fold and type searches it cut short.</summary>
    private static string StallText(SearchOutcome outcome)
    {
        if (outcome.Settings.StallGenerations == 0)
        {
            return " (일찍 멈추지 않음)";
        }

        var stopped = outcome.FoldTypes.Count(f => f.StoppedBy == FoldTypeSummary.StoppedByStall);
        return Inv($" (1등의 성적이 {outcome.Settings.StallGenerations}세대 동안 나아지지 않으면 멈춤: {outcome.FoldTypes.Count}개 가운데 {stopped}개가 일찍 멈춤)");
    }

    private static string Day(DateOnly date) => date.ToString("yyyy-MM-dd", Invariant);

    private static string Inv(FormattableString text) => text.ToString(Invariant);
}
