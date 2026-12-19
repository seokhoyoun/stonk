using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Stonk.Core.MarketData;
using Stonk.Core.Models;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>
/// How many calls each API may still take today (<c>state/budget.json</c>, docs/magic-formula-history.md, 4).
/// The day is the Korean date; a file from another day counts as nothing used. The share is set a little
/// under the provider's daily limit (DART 18,000 of 20,000, data.go.kr 8,000 of 10,000 per service) and can be changed in the
/// config file. <see cref="Take"/> writes the file before the call is made, so a crash never under-counts.
/// </summary>
public sealed class DailyBudget
{
    public const string FileName = "budget.json";
    public const int DefaultDartCalls = 18_000;
    public const int DefaultDataGoCalls = 8_000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly MfHistoryStore _store;
    private readonly Dictionary<MfApi, int> _limits;
    private readonly Dictionary<MfApi, ApiUse> _used;

    private DailyBudget(MfHistoryStore store, DateOnly day, Dictionary<MfApi, int> limits, Dictionary<MfApi, ApiUse> used)
    {
        _store = store;
        Day = day;
        _limits = limits;
        _used = used;
    }

    /// <summary>The Korean date this budget counts.</summary>
    public DateOnly Day { get; }

    public static DateOnly KoreanToday(TimeProvider time) =>
        DateOnly.FromDateTime(
            TimeZoneInfo.ConvertTime(time.GetUtcNow(), MarketTimeZone.Resolve(new RiskConfig().MarketSession.TimeZoneId)).DateTime);

    /// <summary>Reads today's use. Nothing is written until a call is taken.</summary>
    public static DailyBudget Load(MfHistoryStore store, TimeProvider time, int dartCalls, int dataGoCalls)
    {
        if (dartCalls < 0 || dataGoCalls < 0)
        {
            throw new InvalidOperationException("하루 호출 몫은 0 이상이어야 합니다.");
        }

        var today = KoreanToday(time);
        var limits = new Dictionary<MfApi, int> { [MfApi.Dart] = dartCalls, [MfApi.DataGo] = dataGoCalls };
        var used = new Dictionary<MfApi, ApiUse> { [MfApi.Dart] = new(), [MfApi.DataGo] = new() };

        var path = store.BudgetPath;
        if (File.Exists(path))
        {
            BudgetFile? file;
            try
            {
                file = JsonSerializer.Deserialize<BudgetFile>(File.ReadAllBytes(path), JsonOptions);
            }
            catch (JsonException ex)
            {
                // Not reset silently: starting from zero could run past the provider's limit.
                throw new InvalidOperationException(
                    $"'{path}'를 읽을 수 없습니다 ({ex.Message}). 오늘 아무것도 받지 않았다면 지우고 다시 하십시오.", ex);
            }

            if (file is not null
                && DateOnly.TryParseExact(file.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                && day == today)
            {
                used[MfApi.Dart] = file.Dart ?? new ApiUse();
                used[MfApi.DataGo] = file.DataGo ?? new ApiUse();
            }
        }

        return new DailyBudget(store, today, limits, used);
    }

    public int Limit(MfApi api) => _limits[api];

    public int Used(MfApi api) => _used[api].Calls;

    /// <summary>True once the provider refused for its own limit today (DART 020, data.go.kr 22); no more calls today.</summary>
    public bool StoppedByProvider(MfApi api) => _used[api].StoppedByProvider;

    public int Remaining(MfApi api) => StoppedByProvider(api) ? 0 : Math.Max(0, Limit(api) - Used(api));

    /// <summary>Takes one call from today's share and records it. False (nothing recorded) when none is left.</summary>
    public bool Take(MfApi api)
    {
        if (Remaining(api) <= 0)
        {
            return false;
        }

        _used[api].Calls++;
        Save();
        return true;
    }

    /// <summary>The provider said its limit is reached: count the day as used up and do not knock again.</summary>
    public void MarkStoppedByProvider(MfApi api)
    {
        _used[api].StoppedByProvider = true;
        Save();
    }

    private void Save()
    {
        var file = new BudgetFile
        {
            Day = Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Dart = _used[MfApi.Dart],
            DataGo = _used[MfApi.DataGo]
        };
        _store.WriteAtomic(Path.Combine(MfHistoryStore.State, FileName), JsonSerializer.SerializeToUtf8Bytes(file, JsonOptions));
    }

    private sealed class BudgetFile
    {
        public string? Day { get; init; }
        public ApiUse? Dart { get; init; }
        public ApiUse? DataGo { get; init; }
    }

    public sealed class ApiUse
    {
        public int Calls { get; set; }
        public bool StoppedByProvider { get; set; }
    }
}
