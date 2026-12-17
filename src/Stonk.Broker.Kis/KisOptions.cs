using Stonk.Core.Models;

namespace Stonk.Broker.Kis;

public sealed class KisOptions
{
    public const string SectionName = "Kis";

    /// <summary>Safe default: use KIS VTS paper-trading environment.</summary>
    public bool IsPaper { get; set; } = true;

    /// <summary>Safe default: intercept orders locally without sending order HTTP requests.</summary>
    public bool DryRun { get; set; } = true;

    public string AppKey { get; set; } = string.Empty;

    public string AppSecret { get; set; } = string.Empty;

    /// <summary>8-digit KIS account number (CANO).</summary>
    public string AccountNo { get; set; } = string.Empty;

    /// <summary>2-digit KIS account product code (ACNT_PRDT_CD), typically "01".</summary>
    public string AccountProductCode { get; set; } = "01";

    public string PaperBaseUrl { get; set; } = "https://openapivts.koreainvestment.com:29443";

    public string LiveBaseUrl { get; set; } = "https://openapi.koreainvestment.com:9443";

    public string PaperWebSocketUrl { get; set; } = "ws://ops.koreainvestment.com:31000";

    public string LiveWebSocketUrl { get; set; } = "ws://ops.koreainvestment.com:21000";

    /// <summary>Proactively refresh OAuth2 access token this far ahead of expiry.</summary>
    public TimeSpan TokenRefreshBuffer { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Shortest time between two minute-bar queries (after-close and backfill fetches).
    /// One second by default: slow on purpose, these fetches are never urgent.
    /// </summary>
    public TimeSpan MinuteBarRequestInterval { get; set; } = TimeSpan.FromSeconds(1);

    public string BaseUrl => IsPaper ? PaperBaseUrl : LiveBaseUrl;

    public string WebSocketUrl => IsPaper ? PaperWebSocketUrl : LiveWebSocketUrl;

    public string CurrentPriceTrId => "FHKST01010100";

    /// <summary>주식당일분봉조회. The same TR ID for real and paper accounts.</summary>
    public string TodayMinuteBarsTrId => "FHKST03010200";

    /// <summary>주식일별분봉조회 (minute bars of past dates).</summary>
    public string DailyMinuteBarsTrId => "FHKST03010230";

    public string AccountBalanceTrId => IsPaper ? "VTTC8434R" : "TTTC8434R";

    public string BuyOrderTrId => IsPaper ? "VTTC0802U" : "TTTC0802U";

    public string SellOrderTrId => IsPaper ? "VTTC0801U" : "TTTC0801U";

    public string GetOrderTrId(OrderSide side) => side == OrderSide.Buy ? BuyOrderTrId : SellOrderTrId;

    public bool HasApiCredentials =>
        !string.IsNullOrWhiteSpace(AppKey) &&
        !string.IsNullOrWhiteSpace(AppSecret);

    public bool HasAccountCredentials =>
        HasApiCredentials &&
        !string.IsNullOrWhiteSpace(AccountNo) &&
        !string.IsNullOrWhiteSpace(AccountProductCode);

    public void EnsureApiCredentials()
    {
        if (!HasApiCredentials)
        {
            throw new InvalidOperationException(
                "KIS API credentials are missing. Configure KIS_APP_KEY and KIS_APP_SECRET via environment variables.");
        }
    }

    public void EnsureAccountCredentials()
    {
        EnsureApiCredentials();
        if (string.IsNullOrWhiteSpace(AccountNo) || string.IsNullOrWhiteSpace(AccountProductCode))
        {
            throw new InvalidOperationException(
                "KIS account settings are missing. Configure KIS_ACCOUNT_NO and KIS_ACCOUNT_PRODUCT_CODE via environment variables.");
        }
    }
}
