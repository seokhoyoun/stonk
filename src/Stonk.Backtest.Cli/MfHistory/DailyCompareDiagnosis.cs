using System.Globalization;
using System.Text;
using Stonk.Backtest.Data;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// What tells the causes of a Toss ↔ data.go.kr close difference apart (issue #85), in counts only so the lines can be
/// pasted into a public issue (no price, no amount):
/// <list type="bullet">
/// <item>the Toss day moved one trading day back or forward: a date read in the wrong time zone matches far better
/// shifted than as it is;</item>
/// <item>the size of each difference in KRX ticks and in percent: an after-market trade is a few ticks, a wrong field or
/// unit is not;</item>
/// <item>Toss's volume against data.go.kr's (KRX only): Toss's daily volume is KRX and NXT together, so a larger Toss
/// volume says the symbol traded outside KRX's regular book that day (NXT, as far as can be told from these files); a
/// symbol whose volumes are equal should have equal closes;</item>
/// <item>for data.go.kr ↔ the last minute bar, how many days and symbols carry the differences and whether the last
/// minute bar ended at the close.</item>
/// </list>
/// </summary>
public sealed class DailyCompareDiagnosis
{
    /// <summary>
    /// The minute the regular session's last bar starts on <paramref name="date"/> (the closing auction's single price):
    /// 15:30, on a CSAT day 16:30 (<see cref="KrxSessionDays"/>).
    /// </summary>
    public static TimeOnly LastRegularMinute(DateOnly date) => KrxSessionDays.For(date).Close;

    /// <summary>Upper bounds (inclusive) of the tick buckets; the last bucket is everything above.</summary>
    public static readonly int[] TickBounds = [1, 2, 5, 10, 30];

    /// <summary>Upper bounds (exclusive, in percent) of the percent buckets; the last bucket is everything at or above.</summary>
    public static readonly decimal[] PercentBounds = [0.1m, 0.5m, 1m, 2m, 5m];

    /// <summary>The Toss close against data.go.kr's close of the trading day <see cref="Offset"/> away.</summary>
    public sealed class Shift(int offset)
    {
        public int Offset { get; } = offset;

        public int Pairs { get; set; }

        public int Equal { get; set; }
    }

    /// <summary>The closes of the pairs whose Toss ÷ data.go.kr volume falls in one class.</summary>
    public sealed class VolumeClass(string name)
    {
        public string Name { get; } = name;

        public int Pairs { get; set; }

        public int CloseEqual { get; set; }
    }

    public Shift[] Shifts { get; } = [new(-1), new(0), new(1)];

    public VolumeClass VolumeLess { get; } = new("토스가 적음");

    public VolumeClass VolumeEqual { get; } = new("같음");

    public VolumeClass VolumeUpTo5 { get; } = new("1.05배까지");

    public VolumeClass VolumeUpTo50 { get; } = new("1.05~1.5배");

    public VolumeClass VolumeAbove50 { get; } = new("1.5배 넘음");

    public IEnumerable<VolumeClass> VolumeClasses => [VolumeEqual, VolumeLess, VolumeUpTo5, VolumeUpTo50, VolumeAbove50];

    /// <summary>Per symbol: Toss ↔ data.go.kr pairs, of them with a different close, and days Toss's volume was larger.</summary>
    public Dictionary<string, (int Pairs, int Differ, int MoreVolume)> Symbols { get; } = new(StringComparer.Ordinal);

    /// <summary>data.go.kr ↔ last minute differences whose last minute bar did not start at the day's close (15:30, on a CSAT day 16:30).</summary>
    public int DataGoVsMinuteNotAtClose { get; set; }

    /// <summary>Notes one Toss ↔ data.go.kr pair of the same day.</summary>
    public void NoteSameDay(DailyBar toss, DailyBar official)
    {
        var equal = toss.Close == official.Close;
        var volume = toss.Volume == official.Volume ? VolumeEqual
            : toss.Volume < official.Volume ? VolumeLess
            : official.Volume > 0 && toss.Volume <= official.Volume * 1.05m ? VolumeUpTo5
            : official.Volume > 0 && toss.Volume <= official.Volume * 1.5m ? VolumeUpTo50
            : VolumeAbove50;
        volume.Pairs++;
        if (equal)
        {
            volume.CloseEqual++;
        }

        _pairs.Add(new Pair(toss.Symbol, toss.Volume == official.Volume,
            toss.Open == official.Open, toss.High == official.High, toss.Low == official.Low, equal,
            toss.Close == official.Open, toss.Close == official.High, toss.Close == official.Low,
            toss.Close > official.High, toss.Close < official.Low, toss.High > official.High, toss.Low < official.Low));

        var (pairs, differ, more) = Symbols.GetValueOrDefault(toss.Symbol);
        Symbols[toss.Symbol] = (pairs + 1, differ + (equal ? 0 : 1), more + (toss.Volume > official.Volume ? 1 : 0));
    }

    /// <summary>One Toss ↔ data.go.kr pair of the same day, as which fields are equal (no price kept).</summary>
    private sealed record Pair(
        string Symbol, bool VolumeEqual,
        bool Open, bool High, bool Low, bool Close,
        bool CloseIsOpen, bool CloseIsHigh, bool CloseIsLow,
        bool CloseAboveHigh, bool CloseBelowLow, bool HighAbove, bool LowBelow);

    private readonly List<Pair> _pairs = [];

    /// <summary>Per minute of the day (the bar's start): Toss ↔ minute pairs that had that bar, and of them equal closes.</summary>
    private readonly Dictionary<TimeOnly, (int Pairs, int Equal)> _closeByMinute = [];

    /// <summary>Toss ↔ minute pairs (a Toss bar with at least one minute bar that day).</summary>
    public int MinutePairs { get; private set; }

    /// <summary>Pairs whose Toss close equals the close of at least one minute bar of the day.</summary>
    public int CloseOfAnyMinute { get; private set; }

    /// <summary>Pairs whose Toss close lies within the day's minute bars' lowest low and highest high.</summary>
    public int CloseWithinMinuteRange { get; private set; }

    /// <summary>Pairs with a minute bar starting at the day's close (15:30, on a CSAT day 16:30), and of them those whose open equals the Toss close.</summary>
    public (int Pairs, int Equal) OpenOfLastRegularMinute { get; private set; }

    /// <summary>Notes the Toss close against every minute bar of the same day (the bars of one symbol).</summary>
    public void NoteMinutes(DailyBar toss, IReadOnlyList<MinuteBar> bars)
    {
        MinutePairs++;
        var closeMinute = LastRegularMinute(toss.Date);
        var any = false;
        decimal low = decimal.MaxValue, high = decimal.MinValue;
        foreach (var bar in bars)
        {
            var equal = bar.Close == toss.Close;
            any |= equal;
            low = Math.Min(low, bar.Low);
            high = Math.Max(high, bar.High);
            var (pairs, hits) = _closeByMinute.GetValueOrDefault(bar.Time);
            _closeByMinute[bar.Time] = (pairs + 1, hits + (equal ? 1 : 0));
            if (bar.Time == closeMinute)
            {
                var (p, e) = OpenOfLastRegularMinute;
                OpenOfLastRegularMinute = (p + 1, e + (bar.Open == toss.Close ? 1 : 0));
            }
        }

        CloseOfAnyMinute += any ? 1 : 0;
        CloseWithinMinuteRange += toss.Close >= low && toss.Close <= high ? 1 : 0;
    }

    /// <summary>The minutes whose close most often equals the Toss close, best first (ties by time).</summary>
    public IReadOnlyList<(TimeOnly Time, int Pairs, int Equal)> BestMinutes(int count) =>
        _closeByMinute.Select(m => (Time: m.Key, m.Value.Pairs, m.Value.Equal))
            .OrderByDescending(m => m.Equal).ThenBy(m => m.Time).Take(count).ToList();

    /// <summary>Notes the Toss close against data.go.kr's close <paramref name="offset"/> trading days away.</summary>
    public void NoteShift(int offset, decimal tossClose, decimal officialClose)
    {
        var shift = Shifts.Single(s => s.Offset == offset);
        shift.Pairs++;
        if (tossClose == officialClose)
        {
            shift.Equal++;
        }
    }

    /// <summary>How big the differences are: counts per tick bucket and per percent bucket, and which side is higher.</summary>
    public sealed record Sizes(int[] Ticks, int[] Percent, int LeftHigher, int LeftLower, int Days, int SymbolCount, int MostOnOneDay);

    public static Sizes SizesOf(DailyBarsBuild.Comparison comparison)
    {
        var ticks = new int[TickBounds.Length + 1];
        var percent = new int[PercentBounds.Length + 1];
        int higher = 0, lower = 0;
        foreach (var (_, _, left, right) in comparison.Differences)
        {
            var gap = Math.Abs(left - right);
            var tickCount = (int)Math.Min(int.MaxValue, decimal.Ceiling(gap / KrxTickSize.At(Math.Min(left, right))));
            var t = Array.FindIndex(TickBounds, bound => tickCount <= bound);
            ticks[t < 0 ? TickBounds.Length : t]++;
            var pct = gap / right * 100m;
            var p = Array.FindIndex(PercentBounds, bound => pct < bound);
            percent[p < 0 ? PercentBounds.Length : p]++;
            if (left > right)
            {
                higher++;
            }
            else
            {
                lower++;
            }
        }

        var byDay = comparison.Differences.GroupBy(d => d.Date).Select(g => g.Count()).ToList();
        return new Sizes(ticks, percent, higher, lower, byDay.Count,
            comparison.Differences.Select(d => d.Symbol).Distinct(StringComparer.Ordinal).Count(), byDay.Count == 0 ? 0 : byDay.Max());
    }

    public static string TickLine(Sizes s) =>
        string.Create(CultureInfo.InvariantCulture,
            $"1틱 {s.Ticks[0]:N0}, 2틱 {s.Ticks[1]:N0}, 3~5틱 {s.Ticks[2]:N0}, 6~10틱 {s.Ticks[3]:N0}, 11~30틱 {s.Ticks[4]:N0}, 30틱 넘음 {s.Ticks[5]:N0}");

    public static string PercentLine(Sizes s) =>
        string.Create(CultureInfo.InvariantCulture,
            $"0.1% 미만 {s.Percent[0]:N0}, 0.1~0.5% {s.Percent[1]:N0}, 0.5~1% {s.Percent[2]:N0}, 1~2% {s.Percent[3]:N0}, 2~5% {s.Percent[4]:N0}, 5% 이상 {s.Percent[5]:N0}");

    private static string Rate(int part, int whole) =>
        whole == 0 ? "-" : string.Create(CultureInfo.InvariantCulture, $"{part:N0}/{whole:N0} ({100m * part / whole:0.0}%)");

    /// <summary>The lines for the terminal and the report: counts and shares only.</summary>
    public IReadOnlyList<string> Lines(DailyBarsBuild.CompareResult result)
    {
        var lines = new List<string>();
        var shifted = string.Join(", ", Shifts.Select(s =>
            $"{(s.Offset < 0 ? "하루 앞 날(-1)" : s.Offset > 0 ? "하루 뒤 날(+1)" : "같은 날(0)")} 같음 {Rate(s.Equal, s.Pairs)}"));
        lines.Add($"토스 날짜를 거래일 하나씩 옮겨 공공데이터포털 종가와 견줌: {shifted}");

        var toss = SizesOf(result.TossVsDataGo);
        lines.Add(string.Create(CultureInfo.InvariantCulture,
            $"토스 ↔ 공공데이터포털 종가 어긋남 크기(호가 단위): {TickLine(toss)}"));
        lines.Add($"토스 ↔ 공공데이터포털 종가 어긋남 크기(%): {PercentLine(toss)}");
        lines.Add(string.Create(CultureInfo.InvariantCulture, $"토스 종가가 높음 {toss.LeftHigher:N0}, 낮음 {toss.LeftLower:N0}"));
        lines.Add("거래량(토스 ÷ 공공데이터포털)별 종가 같음: "
                  + string.Join(", ", VolumeClasses.Select(v => $"{v.Name} {Rate(v.CloseEqual, v.Pairs)}")));

        var more = Symbols.Count(s => s.Value.MoreVolume > 0);
        var neverMore = Symbols.Where(s => s.Value.MoreVolume == 0).ToList();
        lines.Add(string.Create(CultureInfo.InvariantCulture,
            $"토스 거래량이 더 많은 날이 있는 종목(NXT로 보임) {more:N0}/{Symbols.Count:N0}, 그런 날이 없는 종목 {neverMore.Count:N0} (그 종목들의 종가 같음 {Rate(neverMore.Sum(s => s.Value.Pairs - s.Value.Differ), neverMore.Sum(s => s.Value.Pairs))})"));

        var share = new int[5];
        foreach (var (pairs, differ, _) in Symbols.Values)
        {
            var pct = 100m * differ / pairs;
            share[pct == 0m ? 0 : pct <= 25m ? 1 : pct <= 50m ? 2 : pct <= 75m ? 3 : 4]++;
        }

        lines.Add(string.Create(CultureInfo.InvariantCulture,
            $"종목별 종가가 어긋난 날의 비율: 0% {share[0]:N0}, 25%까지 {share[1]:N0}, 25~50% {share[2]:N0}, 50~75% {share[3]:N0}, 75% 넘음 {share[4]:N0}"));

        lines.AddRange(FieldLines(neverMore.Select(s => s.Key).ToHashSet(StringComparer.Ordinal)));
        lines.AddRange(MinuteLines());

        var minute = SizesOf(result.DataGoVsMinute);
        lines.Add(string.Create(CultureInfo.InvariantCulture,
            $"공공데이터포털 ↔ 분봉 어긋남: 날 {minute.Days:N0}, 종목 {minute.SymbolCount:N0}, 한 날 가장 많이 {minute.MostOnOneDay:N0}, 마지막 봉이 마감 봉이 아님 {DataGoVsMinuteNotAtClose:N0}"));
        lines.Add($"공공데이터포털 ↔ 분봉 어긋남 크기(호가 단위): {TickLine(minute)}");
        lines.AddRange(DataGoVsMinuteDayLines(result));
        return lines;
    }

    /// <summary>The most days listed one by one for data.go.kr ↔ the last minute bar.</summary>
    public const int MaxDaysListed = 20;

    /// <summary>How many minutes of the day are listed by how often their close equals the Toss close.</summary>
    public const int BestMinutesListed = 5;

    /// <summary>
    /// Which field of data.go.kr the Toss close equals, and which Toss fields equal data.go.kr's same field, for all pairs,
    /// for pairs with equal volumes, and for the symbols that never had a larger Toss volume.
    /// </summary>
    private IEnumerable<string> FieldLines(HashSet<string> neverMore)
    {
        var all = _pairs;
        yield return "토스 종가가 공공데이터포털의 어느 값과 같은가: "
                     + $"시가(mkp) {Rate(all.Count(p => p.CloseIsOpen), all.Count)}, 고가(hipr) {Rate(all.Count(p => p.CloseIsHigh), all.Count)}, "
                     + $"저가(lopr) {Rate(all.Count(p => p.CloseIsLow), all.Count)}, 종가(clpr) {Rate(all.Count(p => p.Close), all.Count)}";
        yield return "토스 종가가 공공데이터포털 저가~고가 밖: "
                     + $"고가보다 높음 {Rate(all.Count(p => p.CloseAboveHigh), all.Count)}, 저가보다 낮음 {Rate(all.Count(p => p.CloseBelowLow), all.Count)}; "
                     + $"토스 고가가 더 높음 {Rate(all.Count(p => p.HighAbove), all.Count)}, 토스 저가가 더 낮음 {Rate(all.Count(p => p.LowBelow), all.Count)}";
        foreach (var (name, group) in new (string, List<Pair>)[]
                 {
                     ("전체", all),
                     ("거래량 같은 쌍", all.Where(p => p.VolumeEqual).ToList()),
                     ("NXT로 안 보이는 종목", all.Where(p => neverMore.Contains(p.Symbol)).ToList())
                 })
        {
            yield return $"토스 ↔ 공공데이터포털 같은 칸 같음 ({name}): "
                         + $"시가 {Rate(group.Count(p => p.Open), group.Count)}, 고가 {Rate(group.Count(p => p.High), group.Count)}, "
                         + $"저가 {Rate(group.Count(p => p.Low), group.Count)}, 종가 {Rate(group.Count(p => p.Close), group.Count)}, "
                         + $"시가·고가·저가 모두 {Rate(group.Count(p => p.Open && p.High && p.Low), group.Count)}, "
                         + $"시가·고가·저가는 같고 종가만 다름 {Rate(group.Count(p => p.Open && p.High && p.Low && !p.Close), group.Count)}";
        }
    }

    /// <summary>The Toss close against the minute bars of its day.</summary>
    private IEnumerable<string> MinuteLines()
    {
        yield return "토스 종가 ↔ 그날 분봉: "
                     + $"어느 분봉 종가와 같음 {Rate(CloseOfAnyMinute, MinutePairs)}, 분봉 저가~고가 안 {Rate(CloseWithinMinuteRange, MinutePairs)}, "
                     + $"마감 봉 시가와 같음 {Rate(OpenOfLastRegularMinute.Equal, OpenOfLastRegularMinute.Pairs)}";
        var best = BestMinutes(BestMinutesListed);
        yield return "토스 종가와 종가가 같은 분봉이 많은 시각: "
                     + (best.Count == 0
                         ? "-"
                         : string.Join(", ", best.Select(m => $"{m.Time.ToString("HH:mm", CultureInfo.InvariantCulture)} {Rate(m.Equal, m.Pairs)}")));
    }

    /// <summary>The days data.go.kr ↔ the last minute bar differ on, most first, and whether Toss agrees with data.go.kr there.</summary>
    private static IEnumerable<string> DataGoVsMinuteDayLines(DailyBarsBuild.CompareResult result)
    {
        var differences = result.DataGoVsMinute.Differences;
        if (differences.Count == 0)
        {
            yield break;
        }

        var days = differences.GroupBy(d => d.Date).Select(g => (Day: g.Key, Count: g.Count()))
            .OrderByDescending(d => d.Count).ThenBy(d => d.Day).ToList();
        var listed = string.Join(", ", days.Take(MaxDaysListed).Select(d =>
            string.Create(CultureInfo.InvariantCulture, $"{d.Day:yyyy-MM-dd}({"일월화수목금토"[(int)d.Day.DayOfWeek]}) {d.Count:N0}")));
        yield return $"공공데이터포털 ↔ 분봉 어긋난 날(많은 순): {listed}{(days.Count > MaxDaysListed ? $" 외 {days.Count - MaxDaysListed}일" : string.Empty)}";

        var tossDiffers = result.TossVsDataGo.Differences.Select(d => (d.Date, d.Symbol)).ToHashSet();
        var tossEqual = differences.Count(d => !tossDiffers.Contains((d.Date, d.Symbol)));
        yield return $"그 어긋남 가운데 토스 종가가 공공데이터포털 종가와 같음 {Rate(tossEqual, differences.Count)} (분봉 쪽만 다른 것)";
    }

    /// <summary>How to read <see cref="Lines"/>, for the report.</summary>
    public static void AppendReading(StringBuilder text)
    {
        text.AppendLine("까닭 가르기 읽는 법:");
        text.AppendLine();
        text.AppendLine("- **날짜 밀림**: 토스 날짜를 읽는 시간대가 틀렸다면 `-1` 또는 `+1`의 같음 비율이 `0`보다 훨씬 높습니다. `0`이 가장 높으면 날짜는 맞습니다.");
        text.AppendLine("- **NXT 애프터마켓**: 차이가 대부분 몇 틱(1% 안팎)이고 위아래가 비슷하며, 토스 거래량이 공공데이터포털(KRX만)보다 많은 쌍에서만 어긋나고 거래량이 같은 쌍은 종가도 같으면 통합 마지막 체결가 차이입니다. 형식이나 서버의 잘못이 아닙니다.");
        text.AppendLine("- **다른 필드나 단위**: 차이가 수십 틱 이상이거나 한쪽으로만 쏠리고, 거래량이 같은 쌍에서도 어긋나면 받는 코드를 의심합니다.");
        text.AppendLine("- 호가 단위는 주식 표(KRX)로 셉니다. ETF처럼 다른 호가 단위를 쓰는 종목은 대략의 수입니다.");
        text.AppendLine("- **칸이 뒤바뀜**: 토스 종가가 공공데이터포털의 시가·고가·저가 중 하나와 거의 늘 같으면 받는 코드가 다른 칸을 종가로 읽은 것입니다.");
        text.AppendLine("- **장 마감 뒤 체결**: 토스 시가·고가·저가는 공공데이터포털과 같은데 종가만 다르면, 토스 종가는 정규장 종가가 아니라 장 마감 뒤(KRX 시간외 단일가 16:00~18:00, NXT 애프터마켓 ~20:00)의 마지막 체결가입니다. 이때 토스 종가가 정규장 저가~고가 밖인 경우도 조금 나오고, 그날 어느 분봉 종가와도 맞지 않는 경우가 많습니다. 거래량이 같은 쌍과 NXT로 안 보이는 종목에서도 그렇다면 NXT가 아니라 KRX 시간외 단일가입니다.");
        text.AppendLine("- **장중 스냅숏**: 토스 종가가 특정 시각(예: 15:19, 접속매매 마지막) 분봉 종가와 유독 잘 맞으면 그 시각의 가격을 종가로 받은 것입니다. 마감 봉(15:30, 수능 날 16:30)이 가장 잘 맞아야 정상입니다.");
        text.AppendLine("- **공공데이터포털 ↔ 분봉**: 어긋남이 몇 날에 몰려 있거나 마지막 봉이 마감 봉(15:30, 수능 날 16:30)이 아니면 그날 분봉이 덜 받힌 것입니다 (서버가 15:30까지만 받으므로 수능 날의 분봉은 16:30 마감 봉이 없습니다). 여러 날에 고루 1~2틱이면 종가 단일가와 마지막 분봉의 차이입니다.");
    }
}
