using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Stonk.Backtest.Search;
using Stonk.Core.Models;
using Stonk.Core.Rules;
using Stonk.Core.Rules.Blocks;

namespace Stonk.Backtest.LongHistory;

/// <summary>
/// Connects <see cref="RuleSearch"/> to <see cref="LongHistoryGate"/> (docs/long-history.md 7 L7,
/// docs/daily-base-search.md 2.2 &amp; D7): runs the long-history gate (2000-01-04 ~ 2009-12-30) once after the held-back
/// stretch on the daily recipe <c>R</c> (even when D6 accepted <c>R+A</c>), writes <c>gate-report.md</c> and
/// <c>gate.json</c>, records the read in the shared <see cref="TrialLedger"/> before reading any bar, and returns a
/// deterministic <see cref="GateVerdict"/> for the search report and recipe <c>evidence</c>.
/// </summary>
public sealed class LongHistoryCandidateGate : IChosenCandidateGate
{
    public const string GateName = "long-history";

    private readonly string _longDailyFolder;
    private readonly string? _syntheticFolder;
    private readonly TrialLedger _ledger;
    private readonly BacktestSettings _settings;
    private readonly IWatchlistSource _watchlist;
    private readonly string _outFolder;
    private readonly IReadOnlyList<GateCandidate>? _baselines;
    private readonly Func<DateOnly, IReadOnlyDictionary<string, DailyBar>?, IReadOnlyDictionary<string, DailyBar>?>? _onRead;

    /// <param name="longDailyFolder">Folder built by <c>long-daily build</c>; validated immediately before the search starts.</param>
    /// <param name="ledger">The search's trial ledger (shared <c>search-ledger.json</c>).</param>
    /// <param name="settings">Cash, costs, fills and risk; the gate sets its own 2000–2009 date bounds.</param>
    /// <param name="watchlist">Raw (unfrozen) watchlist so 2000–2009 dates are resolved accurately.</param>
    /// <param name="outFolder">Where <c>gate-report.md</c> and <c>gate.json</c> are written.</param>
    /// <param name="syntheticFolder">Optional folder built by <c>long-daily synthetic</c> for <paramref name="longDailyFolder"/>.</param>
    /// <param name="baselines">Optional explicit baselines; when <c>null</c> and holding search is on, uses <see cref="SearchBaselines"/>.</param>
    /// <param name="onRead">Optional read hook (used by tests to inspect every date read by the gate).</param>
    public LongHistoryCandidateGate(
        string longDailyFolder,
        TrialLedger ledger,
        BacktestSettings settings,
        IWatchlistSource watchlist,
        string outFolder,
        string? syntheticFolder = null,
        IReadOnlyList<GateCandidate>? baselines = null,
        Func<DateOnly, IReadOnlyDictionary<string, DailyBar>?, IReadOnlyDictionary<string, DailyBar>?>? onRead = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(longDailyFolder);
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(watchlist);
        ArgumentException.ThrowIfNullOrWhiteSpace(outFolder);

        var longMeta = LongDailyBuild.ReadMeta(longDailyFolder);
        SyntheticMeta? syntheticMeta = null;
        if (syntheticFolder is not null)
        {
            syntheticMeta = SyntheticDelisted.ReadMeta(syntheticFolder);
            if (!string.Equals(syntheticMeta.LongDataVersion, longMeta.DataVersion, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    "가상 일봉 폴더가 다른 긴 일봉 폴더로 만든 것입니다 (자료의 판이 다름). 이 긴 일봉 폴더로 long-daily synthetic을 다시 돌리십시오.");
            }
        }

        _longDailyFolder = longDailyFolder;
        _syntheticFolder = syntheticFolder;
        _ledger = ledger;
        _settings = settings;
        _watchlist = watchlist;
        _outFolder = outFolder;
        _baselines = baselines;
        _onRead = onRead;

        DataVersion = syntheticMeta is null
            ? longMeta.DataVersion
            : $"{longMeta.DataVersion}+synthetic.{syntheticMeta.DataVersion}";
        FingerprintToken = string.Create(
            CultureInfo.InvariantCulture,
            $"long-history-gate data={DataVersion} criteria={LongHistoryRules.CriteriaVersion} from={LongHistoryRules.GateFrom:yyyyMMdd} to={LongHistoryRules.GateTo:yyyyMMdd}");
    }

    public string Name => GateName;

    /// <summary>Combined data version of the long-daily folder (and optional synthetic folder).</summary>
    public string DataVersion { get; }

    /// <summary>Deterministic identity folded into <see cref="RuleSearch.Fingerprint"/> (docs/long-history.md L7).</summary>
    public string? FingerprintToken { get; }

    /// <summary>Last full <see cref="GateReport"/> written by <see cref="RunAsync"/>, or <c>null</c> if not called.</summary>
    public GateReport? LastReport { get; private set; }

    public async Task<GateVerdict> RunAsync(SearchCandidate chosen, SearchOutcome outcome, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(chosen);
        ArgumentNullException.ThrowIfNull(outcome);

        var measuredOnDailyBaseOnly = outcome.Addon is { Accepted: true };
        var label = measuredOnDailyBaseOnly ? "1등 (일봉 부분 R)" : "1등";
        var pick = ToCandidate(chosen, label);
        var baselines = _baselines ?? (outcome.Settings.Holding ? DefaultBaselines(outcome.Settings.BaselineTopN) : []);
        var report = await LongHistoryGate.RunAsync(
                pick,
                baselines,
                _longDailyFolder,
                _ledger,
                outcome.SearchFingerprint,
                _settings,
                _watchlist,
                _outFolder,
                _onRead,
                cancellationToken,
                _syntheticFolder)
            .ConfigureAwait(false);
        LastReport = report;

        var hasSurvivorBias = report.Applicable
            ? report.Coverage.Any(s => !s.IncludesDelisted) || report.Verdict == LongHistoryGate.VerdictPassWithBias
            : (bool?)null;

        return new GateVerdict(
            GateName,
            report.Passed,
            Summarize(report, _syntheticFolder is not null, measuredOnDailyBaseOnly),
            Applicable: report.Applicable,
            Verdict: report.Verdict,
            GateFrom: report.GateFrom,
            GateTo: report.GateTo,
            ReadFrom: report.ReadFrom,
            ReadTo: report.ReadTo,
            HasSurvivorBias: hasSurvivorBias,
            GateReads: report.GateReads,
            DataVersion: report.DataVersion,
            CriteriaVersion: report.CriteriaVersion,
            AlreadyRead: report.AlreadyRead,
            UsedSynthetic: _syntheticFolder is not null,
            MeasuredOnDailyBaseOnly: measuredOnDailyBaseOnly,
            ReportDirectory: _outFolder);
    }

    private static GateCandidate ToCandidate(SearchCandidate candidate, string label)
    {
        var sha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(candidate.Key)));
        var stamp = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var validFrom = LongHistoryRules.GateFrom;
        var validTo = LongHistoryRules.GateTo;
        Recipe recipe;
        if (candidate.Blocks is { } blocks)
        {
            var format = blocks.Holding is not null ? RecipeFile.HoldingFormatVersion : RecipeFile.BlocksFormatVersion;
            recipe = new Recipe(format, "search-gate-pick", stamp, validFrom, validTo, BlockCatalog.RuleType, candidate.Numbers, null, sha)
            {
                Blocks = blocks
            };
        }
        else
        {
            recipe = new Recipe(RecipeFile.FormatVersion, "search-gate-pick", stamp, validFrom, validTo, candidate.RuleType, candidate.Numbers, null, sha);
        }

        return new GateCandidate(label, recipe, sha);
    }

    private static IReadOnlyList<GateCandidate> DefaultBaselines(int topN)
    {
        var stamp = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var list = new List<GateCandidate>();
        foreach (var (name, setting) in SearchBaselines.Settings(topN))
        {
            var key = RuleSearch.KeyOf(setting);
            var sha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
            var recipe = new Recipe(
                RecipeFile.HoldingFormatVersion,
                "baseline-" + name,
                stamp,
                LongHistoryRules.GateFrom,
                LongHistoryRules.GateTo,
                BlockCatalog.RuleType,
                new Dictionary<string, decimal>(StringComparer.Ordinal),
                null,
                sha)
            {
                Blocks = setting
            };
            list.Add(new GateCandidate(SearchBaselines.Korean(name), recipe, sha));
        }

        return list;
    }

    private static string Summarize(GateReport report, bool usedSynthetic, bool measuredOnDailyBaseOnly)
    {
        var period = string.Create(CultureInfo.InvariantCulture, $"{report.GateFrom:yyyy-MM-dd}~{report.GateTo:yyyy-MM-dd}");
        if (!report.Applicable)
        {
            return $"{report.Verdict}: {report.NotApplicableReason} (기간 {period}, 판 {report.CriteriaVersion})";
        }

        var parts = new List<string>
        {
            $"{report.Verdict}",
            $"기간 {period}"
        };
        if (report.AlreadyRead)
        {
            parts.Add("이미 읽은 관문(장부 판정)");
        }
        else if (report.Whole is { } whole)
        {
            parts.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"연 환산 {whole.AnnualizedReturn:0.00%}, 최대 낙폭 {whole.MaxDrawdown:0.00%}, 보유 구간 {whole.HoldingIntervals}"));
            var failed = report.Criteria.Where(c => !c.Passed).Select(c => c.Key).ToList();
            if (failed.Count > 0)
            {
                parts.Add("미달 " + string.Join(",", failed));
            }
        }

        if (report.Synthetic is { } syn)
        {
            parts.Add(syn.Passed ? "가상 상장폐지 통과" : "가상 상장폐지 불합격");
        }
        else if (usedSynthetic && report.AlreadyRead)
        {
            parts.Add("가상 상장폐지 포함");
        }

        if (measuredOnDailyBaseOnly)
        {
            parts.Add("일봉 부분 R 기준");
        }

        parts.Add(string.Create(CultureInfo.InvariantCulture, $"K={report.GateReads}, 판 {report.CriteriaVersion}"));
        return string.Join("; ", parts);
    }
}
