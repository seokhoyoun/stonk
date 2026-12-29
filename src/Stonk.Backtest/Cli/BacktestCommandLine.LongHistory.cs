using System.Security.Cryptography;
using Stonk.Backtest.LongHistory;
using Stonk.Backtest.Search;
using Stonk.Core.Rules;

namespace Stonk.Backtest.Cli;

/// <summary>
/// <c>long-daily build</c> and <c>gate</c> (docs/long-history.md L4–L6): the long daily folder from the server's Toss
/// history and data.go.kr's daily bars, and the long-history gate on it. Files only; no broker.
/// </summary>
public static partial class BacktestCommandLine
{
    private static int LongDaily(string? command, Options options, TextWriter output)
    {
        if (command == "join")
        {
            return LongDailyJoin(options, output);
        }

        if (command == "synthetic")
        {
            return LongDailySynthetic(options, output);
        }

        if (command != "build")
        {
            throw new UsageException($"long-daily 다음에는 build, join, synthetic, survivorship 가운데 하나가 옵니다 (받은 값 '{command}').");
        }

        var bundle = options.Required("toss-bundle");
        var dataGoDaily = options.Value("datago-daily");
        var dataGoFactors = options.Value("datago-factors");
        var krxDaily = options.Value("krx-daily");
        var kindDelisted = (options.Value("kind-delisted") ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        var manualFactors = options.Value("manual-factors");
        var outFolder = options.Required("out");
        options.RejectUnknown();
        if (!File.Exists(bundle))
        {
            throw new UsageException($"--toss-bundle 파일 '{bundle}'가 없습니다.");
        }

        if (dataGoFactors is not null && !File.Exists(dataGoFactors))
        {
            throw new UsageException($"--datago-factors 파일 '{dataGoFactors}'가 없습니다.");
        }

        if (krxDaily is not null && !Directory.Exists(krxDaily))
        {
            throw new UsageException($"--krx-daily 폴더 '{krxDaily}'가 없습니다 (그 아래 stk_bydd_trd/, ksq_bydd_trd/ 가 있어야 합니다).");
        }

        foreach (var file in kindDelisted.Where(f => !File.Exists(f)))
        {
            throw new UsageException($"--kind-delisted 파일 '{file}'가 없습니다.");
        }

        if (manualFactors is not null && !File.Exists(manualFactors))
        {
            throw new UsageException($"--manual-factors 파일 '{manualFactors}'가 없습니다.");
        }

        var result = LongDailyBuild.Build(bundle, dataGoDaily, dataGoFactors, outFolder, line => output.WriteLine("  " + line), krxDaily, kindDelisted, manualFactors);
        output.WriteLine($"긴 일봉 폴더: {Path.GetFullPath(outFolder)} ({result.Meta.From:yyyy-MM-dd} ~ {result.Meta.To:yyyy-MM-dd})");
        foreach (var segment in result.Meta.SegmentsOrDerived())
        {
            output.WriteLine($"  구간 {segment.Part} {segment.Source}: {segment.From:yyyy-MM-dd} ~ {segment.To:yyyy-MM-dd} ({segment.Days}일, {(segment.IncludesDelisted ? "상장폐지 포함" : "지금 상장 종목만")})");
        }

        output.WriteLine($"  보고서: {Path.Combine(outFolder, LongDailyBuild.ReportFile)}. 구간 B 대조: 맞음 {result.Overlap.Matched}, 공공데이터포털에만 {result.Overlap.OnlyDataGo}, 토스 비에만 {result.Overlap.OnlyEstimated}; 가격제한폭 밖 갭 {result.GapsOverLimitCount}.");
        if (result.Review is { } review)
        {
            output.WriteLine($"  계수 검토 (수만, 종목·날은 {Path.Combine(outFolder, FactorReview.File)}: 연구용 PC에만, 이슈에 붙이지 않음):");
            output.WriteLine($"    토스 비에만 {review.TossOnly.Count}: {FactorReview.CountsByClass(review.TossOnly)}");
            output.WriteLine($"    갭 구간 A {review.GapsA.Count}: {FactorReview.CountsByClass(review.GapsA)}");
            output.WriteLine($"    갭 구간 B {review.GapsB.Count}: {FactorReview.CountsByClass(review.GapsB)}");
            if (manualFactors is not null)
            {
                output.WriteLine($"    보정 파일: {review.ManualRows}행 (자동 계수를 바꾼 것 {review.ManualReplaced})");
            }
        }

        return ExitOk;
    }

    /// <summary><c>long-daily join</c>: the search's daily folder (docs/daily-base-search.md D2). Counts only on the console.</summary>
    private static int LongDailyJoin(Options options, TextWriter output)
    {
        var longDaily = options.Required("long-daily");
        var daily = options.Required("datago-daily");
        var factors = options.Required("datago-factors");
        var outFolder = options.Required("out");
        options.RejectUnknown();
        if (!Directory.Exists(longDaily))
        {
            throw new UsageException($"--long-daily 폴더 '{longDaily}'가 없습니다 (long-daily build 로 만듭니다).");
        }

        if (!Directory.Exists(daily))
        {
            throw new UsageException($"--datago-daily 폴더 '{daily}'가 없습니다.");
        }

        if (!File.Exists(factors))
        {
            throw new UsageException($"--datago-factors 파일 '{factors}'가 없습니다.");
        }

        var result = SearchDailyJoin.Join(longDaily, daily, factors, outFolder, line => output.WriteLine("  " + line));
        output.WriteLine($"탐색용 일봉 폴더: {Path.GetFullPath(outFolder)}");
        foreach (var segment in result.Meta.Segments)
        {
            output.WriteLine($"  {segment.Input} {segment.Source}: {segment.From:yyyy-MM-dd} ~ {segment.To:yyyy-MM-dd} ({segment.Days}일)");
        }

        var (bars, rows, seam) = (result.Bars, result.Factors, result.Seam);
        output.WriteLine($"  겹친 날 {bars.Days}일: 같음 {bars.Same}, 종가 다름 {bars.OtherClose}, 다른 값 다름 {bars.OtherFields}, 긴 일봉 폴더에만 {bars.OnlyLong}, 지금의 일봉에만 {bars.OnlyNow}.");
        output.WriteLine($"  겹친 계수: 같음(한 번만 씀) {rows.Same}, 보정 행 {rows.ManualKept}, 긴 일봉 폴더에만 {rows.OnlyLongBeforeNow}, 쓰지 않은 지금 표의 행 {rows.NowOnKrxDays}.");
        output.WriteLine($"  경계 {SearchDailyJoin.SeamLast:yyyy-MM-dd}/{SearchDailyJoin.SeamNext:yyyy-MM-dd}: 이어진 종목 {seam.BothDays} (쉬었다 이어진 {seam.AfterPause}), 경계를 넘는 계수 {seam.FactorRows} (앞 종가 같음 {seam.FactorCloseSame}, 확인 못 함 {seam.FactorCloseUnknown}), 가격제한폭 밖 {seam.Gaps.Count}.");
        output.WriteLine($"  보고서: {Path.Combine(outFolder, SearchDailyJoin.ReportFile)} (수만). 종목·날은 {Path.Combine(outFolder, SearchDailyJoin.SeamReviewFile)}: 연구용 PC에만, 이슈에 붙이지 않음.");
        return ExitOk;
    }

    /// <summary><c>long-daily synthetic</c>: made-up bars for part A's failed companies (docs/long-history.md 2.6). Counts only on the console.</summary>
    private static int LongDailySynthetic(Options options, TextWriter output)
    {
        var longDaily = options.Required("long-daily");
        var kindDelisted = options.Required("kind-delisted")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        var daily = options.Required("datago-daily");
        var factors = options.Required("datago-factors");
        var outFolder = options.Required("out");
        options.RejectUnknown();
        if (kindDelisted.Count == 0)
        {
            throw new UsageException("--kind-delisted 에 KIND 상장폐지현황 파일이 하나 이상 있어야 합니다 (쉼표로 여럿).");
        }

        foreach (var (name, folder) in new[] { ("long-daily", longDaily), ("datago-daily", daily) })
        {
            if (!Directory.Exists(folder))
            {
                throw new UsageException($"--{name} 폴더 '{folder}'가 없습니다.");
            }
        }

        foreach (var file in kindDelisted.Append(factors).Where(f => !File.Exists(f)))
        {
            throw new UsageException($"파일 '{file}'가 없습니다 (--kind-delisted, --datago-factors).");
        }

        var meta = SyntheticDelisted.Build(longDaily, kindDelisted, daily, factors, outFolder, line => output.WriteLine("  " + line));
        output.WriteLine($"가상 상장폐지 종목 ({SyntheticDelisted.Notice}): {Path.GetFullPath(outFolder)}");
        output.WriteLine($"  만든 종목 {meta.Symbols} (해마다: {SyntheticDelisted.Join(meta.SymbolsByYear)}), 일봉 {meta.Bars:N0}개.");
        output.WriteLine($"  구간 A의 폐지 기록 {meta.ListRows}: 망해서 폐지 {meta.FailedByReason.Sum(c => c.Count)}, 망한 것이 아님 {meta.NotFailedByReason.Sum(c => c.Count)}, 모름 {meta.UnknownByReason.Sum(c => c.Count)}.");
        output.WriteLine($"  망한 것: {SyntheticDelisted.Join(meta.FailedByReason)}");
        output.WriteLine($"  뺀 것: {SyntheticDelisted.Join(meta.NotFailedByReason)}");
        output.WriteLine($"  모름: {SyntheticDelisted.Join(meta.UnknownByReason)}");
        output.WriteLine($"  망했지만 만들지 못한 것: {SyntheticDelisted.Join(meta.FailedNotMade)}");
        output.WriteLine($"  본: 쓴 것 {meta.Templates.Used} / 후보 {meta.Templates.Candidates}, 뺀 까닭: {SyntheticDelisted.Join(meta.Templates.Rejected)}");
        output.WriteLine($"  보고서: {Path.Combine(outFolder, SyntheticDelisted.ReportFile)} (수만). 종목·날은 {Path.Combine(outFolder, SyntheticDelisted.DetailFile)}: 연구용 PC에만, 이슈에 붙이지 않음.");
        return ExitOk;
    }

    private static async Task<int> GateAsync(Options options, TextWriter output, CancellationToken cancellationToken)
    {
        var recipePath = options.Required("recipe");
        var longDaily = options.Required("long-daily");
        var ledgerPath = options.Required("ledger");
        var outFolder = options.Required("out");
        var cash = options.RequiredDecimal("cash");
        var searchKey = options.Value("search-key");
        var baselinesText = options.Value("baselines");
        var synthetic = options.Value("synthetic");
        var common = CommonOptions.Read(options);
        options.RejectUnknown();
        common.Validate();
        if (!Directory.Exists(longDaily))
        {
            throw new UsageException($"--long-daily 폴더 '{longDaily}'가 없습니다 (long-daily build 로 만듭니다).");
        }

        if (synthetic is not null && !Directory.Exists(synthetic))
        {
            throw new UsageException($"--synthetic 폴더 '{synthetic}'가 없습니다 (long-daily synthetic 으로 만듭니다).");
        }

        var risk = common.LoadRisk();
        BacktestSettings settings;
        try
        {
            settings = common.Settings(cash, risk, null, null);
        }
        catch (ArgumentException ex)
        {
            throw new UsageException(ex.Message);
        }

        var pick = ReadCandidate(recipePath, "1등");
        var baselines = (baselinesText ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(path => ReadCandidate(path, Path.GetFileNameWithoutExtension(path)))
            .ToList();
        var watchlist = await common.LoadWatchlistAsync(risk, cancellationToken).ConfigureAwait(false);
        var ledger = TrialLedger.Open(ledgerPath);
        output.WriteLine($"관문: {pick.Recipe.Describe()}");
        output.WriteLine($"  기간 {LongHistoryRules.GateFrom:yyyy-MM-dd} ~ {LongHistoryRules.GateTo:yyyy-MM-dd}, 기준 G1 수익 > 0, G2 낙폭 ≤ 30%, G3 보유 구간 ≥ 30, G4 연 20% 이상 (판 {LongHistoryRules.CriteriaVersion}, 상수).");
        var report = await LongHistoryGate.RunAsync(pick, baselines, longDaily, ledger, searchKey, settings, watchlist, outFolder, syntheticFolder: synthetic, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        output.WriteLine($"판정: {report.Verdict}{(report.AlreadyRead ? " (이미 읽은 관문: 장부의 판정)" : string.Empty)}. 관문을 읽은 횟수 K = {report.GateReads}.");
        if (report.Synthetic is { } added)
        {
            output.WriteLine($"  지금 상장 종목만: {(added.ListedOnlyPassed ? "넘음" : "못 넘음")}, 가상 상장폐지 종목 {added.Made.Symbols}개를 더함: {(added.Passed ? "넘음" : "못 넘음")} ({added.Notice}). 둘 다 넘어야 합격입니다.");
            output.WriteLine(string.Create(Invariant, $"  차이: 연 환산 {added.AnnualizedDifference:0.00%}, 최대 낙폭 {added.DrawdownDifference:0.00%}; 가상 종목 보유 구간 {added.IntervalsOfSynthetic} (0원이 된 것 {added.StuckSynthetic})."));
        }

        foreach (var segment in report.Coverage)
        {
            output.WriteLine($"  구간 {segment.Part} {segment.From:yyyy-MM-dd} ~ {segment.To:yyyy-MM-dd}: {segment.Label}, {(segment.IncludesDelisted ? "상장폐지 포함" : "상장폐지 없음")}");
        }

        if (report.Delisting is { } delisting)
        {
            output.WriteLine($"  상장폐지 목록: {delisting.List}; 못 판 보유 {delisting.Holdings.Count} (0원으로 본 것 {delisting.Holdings.Count(h => h.Delisted)}).");
        }
        output.WriteLine($"  보고서: {Path.Combine(outFolder, LongHistoryGate.ReportFile)}, {Path.Combine(outFolder, LongHistoryGate.JsonFile)}");
        if (report.Applicable && !report.Passed)
        {
            output.WriteLine("  불합격: 이 탐색의 레시피는 no-trade 입니다. 2등을 관문에 걸지 않습니다 (docs/long-history.md 4.2).");
        }

        return ExitOk;
    }

    private static async Task<int> LongDailySurvivorshipAsync(Options options, TextWriter output, CancellationToken cancellationToken)
    {
        var recipesText = options.Required("recipe");
        var longDaily = options.Required("long-daily");
        var outFolder = options.Required("out");
        var cash = options.RequiredDecimal("cash");
        var common = CommonOptions.Read(options);
        options.RejectUnknown();
        common.Validate();
        if (!Directory.Exists(longDaily))
        {
            throw new UsageException($"--long-daily 폴더 '{longDaily}'가 없습니다 (long-daily build 로 만듭니다).");
        }

        var risk = common.LoadRisk();
        BacktestSettings settings;
        try
        {
            settings = common.Settings(cash, risk, null, null);
        }
        catch (ArgumentException ex)
        {
            throw new UsageException(ex.Message);
        }

        var recipes = recipesText
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(path => ReadCandidate(path, Path.GetFileNameWithoutExtension(path)))
            .ToList();
        if (recipes.Count == 0)
        {
            throw new UsageException("--recipe 에 레시피 파일이 하나 이상 있어야 합니다 (쉼표로 여럿).");
        }

        var watchlist = await common.LoadWatchlistAsync(risk, cancellationToken).ConfigureAwait(false);
        output.WriteLine($"생존 편향 재기: 레시피 {recipes.Count}개, 구간 B에서 (가) 전 종목 (나) 지금 상장 종목만. 장부에 적지 않습니다.");
        var report = await LongDailySurvivorship.RunAsync(recipes, longDaily, settings, watchlist, outFolder, cancellationToken).ConfigureAwait(false);
        output.WriteLine($"  기간 {report.From:yyyy-MM-dd} ~ {report.To:yyyy-MM-dd} ({report.TradingDays}거래일), 지금 상장 목록에 없는 종목·날 {report.MissingSymbolDays:N0} / {report.SymbolDays:N0}.");
        foreach (var recipe in report.Recipes)
        {
            output.WriteLine(recipe.NotApplicable is not null
                ? $"  {recipe.Label}: {recipe.NotApplicable}"
                : string.Create(Invariant, $"  {recipe.Label}: 연 환산 (가) {recipe.AllSymbols!.AnnualizedReturn:0.00%} (나) {recipe.SurvivorsOnly!.AnnualizedReturn:0.00%}, 낙폭 (가) {recipe.AllSymbols.MaxDrawdown:0.00%} (나) {recipe.SurvivorsOnly.MaxDrawdown:0.00%}, (가)의 상장폐지로 못 판 보유 {recipe.AllSymbols.Stuck.Count(s => s.Delisted)}"));
        }

        output.WriteLine($"  보고서: {Path.Combine(outFolder, LongDailySurvivorship.ReportFile)}, {Path.Combine(outFolder, LongDailySurvivorship.JsonFile)}");
        return ExitOk;
    }

    private static GateCandidate ReadCandidate(string path, string label)
    {
        if (!File.Exists(path))
        {
            throw new UsageException($"레시피 파일 '{path}'가 없습니다.");
        }

        var read = RecipeFile.Read(path, acceptHoldingFormat: true);
        var recipe = read.Recipe ?? throw new InvalidOperationException($"레시피를 쓸 수 없습니다 ({path}): {read.Problem}");
        var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        return new GateCandidate(label, recipe, sha);
    }

    private const string LongHistoryHelpText = """

        긴 과거 관문 (docs/long-history.md L4~L7, docs/daily-base-search.md D7):
          long-daily build    서버의 토스 긴 일봉 묶음(Stonk.Worker market-data daily-history pack)과 공공데이터포털
                              일봉으로 긴 일봉 폴더를 만듭니다. 2022-11-22 뒤의 날은 넣지 않습니다.
                              --toss-bundle <묶음> --out <새 폴더>
                              [--datago-daily <mf-history 의 derived/daily>] [--datago-factors <factors.csv>]
                              [--krx-daily <KRX 일별매매 폴더: stk_bydd_trd/, ksq_bydd_trd/>]
                              [--kind-delisted <KIND 상장폐지현황 .xls[,.xls]>]
                              [--manual-factors <보정 파일: symbol,date,factor,kind,note>]
                              구간 B(상장폐지 포함)는 KRX 일별매매(공공데이터포털 첫날 앞, 2010~2019)와 공공데이터포털.
                              같은 날은 공공데이터포털 > KRX > 토스. 구간 A(구간 B 첫날 앞)는 토스 일봉(지금 상장
                              종목만: 생존 편향)이고 계수는 토스 수정/원래 가격의 비로 추정합니다(estimated). KRX 날의
                              계수는 KRX 대비로 구합니다(krx). 보고서에 겹친 날 대조, 상장폐지 목록 대조와 그날
                              가격제한폭(2015-06-15 전 ±15%) 밖의 갭 수가 나옵니다. 토스 비에만 있는 계수와 갭의
                              종목·날·비·분류는 reports/factor-review.csv 에만 씁니다(연구용 PC에만). 보정 파일의
                              계수는 계수 표에 manual 표시로 들어갑니다(long-history.md 5.3).
          long-daily join     탐색용 일봉 폴더 (daily-base-search.md D2): 긴 일봉 폴더의 구간 B(2010-01-04 ~ 2022-11-22)와
                              지금의 공공데이터포털 일봉(2022-11-23부터)을 한 폴더와 계수 표 하나로 잇습니다.
                              --long-daily <긴 일봉 폴더> --datago-daily <mf-history 의 derived/daily>
                              --datago-factors <배당이 든 factors.csv (v2)> --out <새 폴더>
                              구간 A(2000~2009)는 넣지 않고, 관문은 이 폴더를 거절합니다. 겹친 날의 대조와 경계 검사가
                              보고서에 나옵니다. 입력이 모자라거나 서로 다르면 까닭을 적고 폴더를 만들지 않으며,
                              종목과 날은 <out>.problems.csv 에 씁니다(연구용 PC에만).
          long-daily synthetic
                              가상 상장폐지 종목 (long-history.md 2.6): 구간 A(2000~2009)에 없는, 망해서 폐지된 종목의
                              일봉을 2020년 뒤 실제 상장폐지 종목의 마지막 기간을 본으로 만듭니다. 가상 자료이며 실제
                              가격이 아닙니다. 관문만 읽고, 진짜 일봉과 다른 폴더에 둡니다.
                              --long-daily <긴 일봉 폴더> --kind-delisted <KIND 상장폐지현황 .xls[,.xls]>
                              --datago-daily <mf-history 의 derived/daily> --datago-factors <factors.csv> --out <새 폴더>
                              콘솔과 보고서에는 수만 나옵니다. 종목·날은 reports/synthetic-detail.csv 에만(연구용 PC에만).
          gate                탐색의 1등(또는 손으로 쓴 레시피)을 관문 기간(2000-01-04 ~ 2009-12-30, 구간 A)에서 빠른 판으로
                              한 번 잽니다. search 에 --gate-long-daily [--gate-synthetic] 을 주면 탐색이 남겨 둔 기간 뒤에
                              자동으로 부릅니다.
                              --recipe <형식 3 레시피> --long-daily <폴더> --ledger <search-ledger.json>
                              --cash <원> --out <폴더> [--search-key <탐색 확인값>] [--baselines <레시피,레시피>]
                              [--synthetic <long-daily synthetic 폴더>]
                              [run 의 --symbols --feed-history --top-n --risk-settings 와 비용·체결 옵션]
                              --synthetic 을 주면 가상 상장폐지 종목을 더해 한 번 더 재고, 둘 다 기준을 넘어야 합격입니다.
                              기준(상수, 넷 다): 세후 수익 > 0, 최대 낙폭 ≤ 30%, 보유 구간 ≥ 30, 연 환산 ≥ 20%.
                              끝까지 못 판 상장폐지 보유는 마지막 일봉 다음 거래일부터 0원으로 보고 판정합니다
                              (폴더에 KIND 목록이 있으면 그 목록, 없으면 지금 상장 목록으로 가름).
                              장부에 먼저 적고 읽습니다. 같은 탐색(같은 --search-key, 같은 자료·기준 판)은 다시 읽지 않습니다.
                              불합격이면 no-trade. gate-report.md 와 gate.json 을 씁니다.
          long-daily survivorship
                              생존 편향 재기 (long-history.md 7.2): 레시피마다 구간 B(2010-01-04 ~ 2022-11-22)를
                              (가) 전 종목(상장폐지 포함) (나) 지금 상장 종목만(토스 목록)으로 두 번 잽니다.
                              --long-daily <폴더> --recipe <레시피[,레시피...]> --cash <원> --out <폴더>
                              [run 의 --feed-history --top-n --symbols --risk-settings 와 비용·체결 옵션]
                              장부에 적지 않고 순위를 매기지 않습니다. survivorship.md 와 survivorship.json 을 씁니다.
        """;
}
