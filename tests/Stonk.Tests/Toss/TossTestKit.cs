using System.Net;
using System.Text;
using Microsoft.Extensions.Options;
using Stonk.Broker.Toss;
using Stonk.Core.Trading;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.Toss;

/// <summary>
/// A stand-in for the Toss API that lives inside the test process. No test here
/// opens a network connection. It behaves like the documented API in the one way
/// that matters most for the token tests: one valid access token per client, and
/// a newly issued token revokes the one before.
///
/// Every value is either an example from the official OpenAPI document or plainly
/// fake ("test-...").
/// </summary>
internal sealed class FakeTossServer
{
    public const string ClientId = "test-client-id";
    public const string ClientSecret = "test-client-secret-never-log";
    public const string TokenPrefix = "test-access-token-";

    private readonly object _gate = new();
    private readonly List<Request> _requests = [];
    private readonly Dictionary<string, Func<Request, HttpResponseMessage>> _routes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _issuedTokens = new(StringComparer.Ordinal);

    public FakeTossServer()
    {
        Handler = new StubHttpMessageHandler(HandleAsync);
    }

    public sealed record Request(string Method, string Path, string Query, string? Bearer, string? Account, string? Body);

    public StubHttpMessageHandler Handler { get; }

    public int TokensIssued { get; private set; }

    public string? CurrentToken { get; private set; }

    public long ExpiresIn { get; set; } = 86_400;

    /// <summary>When set, the token endpoint answers with this instead of issuing.</summary>
    public Func<HttpResponseMessage>? TokenAnswer { get; set; }

    /// <summary>The time the server says it is (the Date header), when a test needs one.</summary>
    public Func<DateTimeOffset>? ServerClock { get; set; }

    public IReadOnlyList<Request> Requests
    {
        get
        {
            lock (_gate)
            {
                return _requests.ToArray();
            }
        }
    }

    /// <summary>Requests other than token requests.</summary>
    public IReadOnlyList<Request> ApiRequests => Requests.Where(r => r.Path != "/oauth2/token").ToList();

    public IReadOnlyList<Request> RequestsTo(string method, string path) =>
        Requests.Where(r => r.Method == method && r.Path == path).ToList();

    public HttpClient CreateClient() => new(Handler, disposeHandler: false);

    public FakeTossServer On(string method, string path, Func<Request, HttpResponseMessage> answer)
    {
        _routes[$"{method} {path}"] = answer;
        return this;
    }

    public FakeTossServer On(string method, string path, string resultJson) =>
        On(method, path, _ => Result(resultJson));

    /// <summary>Answers in order; the last answer repeats.</summary>
    public FakeTossServer OnSequence(string method, string path, params Func<Request, HttpResponseMessage>[] answers)
    {
        var index = 0;
        return On(method, path, request =>
        {
            var answer = answers[Math.Min(index, answers.Length - 1)];
            index++;
            return answer(request);
        });
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    public static HttpResponseMessage Result(string resultJson) => Json(HttpStatusCode.OK, $"{{\"result\":{resultJson}}}");

    /// <summary>The API's error envelope, with the request id the official examples use.</summary>
    public static HttpResponseMessage Error(HttpStatusCode status, string code, string message = "test message") =>
        Json(status, $"{{\"error\":{{\"requestId\":\"01HXYZABCDEFG123456789\",\"code\":\"{code}\",\"message\":\"{message}\"}}}}");

    public static HttpResponseMessage RateLimited(int? retryAfterSeconds)
    {
        var response = Error(HttpStatusCode.TooManyRequests, "rate-limit-exceeded", "요청 한도를 초과했습니다. 잠시 후 다시 시도해 주세요.");
        if (retryAfterSeconds is { } seconds)
        {
            response.Headers.TryAddWithoutValidation("Retry-After", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return response;
    }

    private async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage message, CancellationToken cancellationToken)
    {
        var body = message.Content is null ? null : await message.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var request = new Request(
            message.Method.Method,
            message.RequestUri!.AbsolutePath,
            message.RequestUri.Query.TrimStart('?'),
            message.Headers.Authorization?.Scheme == "Bearer" ? message.Headers.Authorization.Parameter : null,
            message.Headers.TryGetValues("X-Tossinvest-Account", out var account) ? string.Join(",", account) : null,
            body);

        HttpResponseMessage response;
        lock (_gate)
        {
            _requests.Add(request);
            response = Answer(request);
        }

        if (ServerClock is not null)
        {
            response.Headers.Date = ServerClock();
        }

        return response;
    }

    private HttpResponseMessage Answer(Request request)
    {
        if (request.Path == "/oauth2/token")
        {
            if (TokenAnswer is not null)
            {
                return TokenAnswer();
            }

            var form = ParseForm(request.Body);
            if (form.GetValueOrDefault("grant_type") != "client_credentials"
                || form.GetValueOrDefault("client_id") != ClientId
                || form.GetValueOrDefault("client_secret") != ClientSecret)
            {
                return Json(HttpStatusCode.Unauthorized, """{"error":"invalid_client","error_description":"Client authentication failed."}""");
            }

            TokensIssued++;
            CurrentToken = TokenPrefix + TokensIssued;
            _issuedTokens.Add(CurrentToken);
            return Json(HttpStatusCode.OK, $"{{\"access_token\":\"{CurrentToken}\",\"token_type\":\"Bearer\",\"expires_in\":{ExpiresIn}}}");
        }

        // One valid token per client: an older token of ours is revoked, anything else is invalid.
        if (request.Bearer != CurrentToken)
        {
            return request.Bearer is not null && _issuedTokens.Contains(request.Bearer)
                ? Error(HttpStatusCode.Unauthorized, "token-revoked", "새로 발급된 토큰으로 대체되어 더 이상 유효하지 않은 토큰입니다. 최신 토큰으로 다시 시도해 주세요.")
                : Error(HttpStatusCode.Unauthorized, "invalid-token", "유효하지 않은 토큰입니다.");
        }

        return _routes.TryGetValue($"{request.Method} {request.Path}", out var route)
            ? route(request)
            : Error(HttpStatusCode.NotFound, "not-found", "no such route in the fake server");
    }

    public static Dictionary<string, string> ParseForm(string? body) =>
        (body ?? string.Empty)
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => p.Length > 1 ? Uri.UnescapeDataString(p[1].Replace('+', ' ')) : string.Empty);
}

/// <summary>The adapter's parts on a fake server, a test clock that never really waits, and a temporary state folder.</summary>
internal sealed class TossHarness : IDisposable
{
    public TossHarness(bool createStateFolder = true, long? accountSeq = 1)
    {
        Root = Path.Combine(Path.GetTempPath(), $"stonk-toss-tests-{Guid.NewGuid():N}");
        StateFolder = Path.Combine(Root, "stonk-worker");
        if (createStateFolder)
        {
            Directory.CreateDirectory(StateFolder);
        }

        Options = new TossOptions
        {
            ClientId = FakeTossServer.ClientId,
            ClientSecret = FakeTossServer.ClientSecret,
            AccountSeq = accountSeq,
            TokenFilePath = Path.Combine(StateFolder, "toss", "token.json")
        };
        Time = AutoAdvanceTimeProvider.FromKst(2026, 12, 16, 10, 0, 0); // a Wednesday, market open
    }

    public string Root { get; }

    public string StateFolder { get; }

    public TossOptions Options { get; }

    public AutoAdvanceTimeProvider Time { get; }

    public FakeTossServer Server { get; } = new();

    public LogCollector Logs { get; } = new();

    public TossRateLimiter Limiter => _limiter ??= new TossRateLimiter(Time, Options.RateLimitShare);

    public TossTokenManager Tokens => _tokens ??= NewTokenManager();

    internal TossApiClient Api => _api ??= new TossApiClient(Server.CreateClient(), Tokens, Limiter, Wrap(Options), Logs.For<TossApiClient>());

    internal TossAccountResolver Accounts => _accounts ??= new TossAccountResolver(Api, Wrap(Options), Logs.For<TossAccountResolver>());

    private TossRateLimiter? _limiter;
    private TossTokenManager? _tokens;
    private TossApiClient? _api;
    private TossAccountResolver? _accounts;

    /// <summary>A token manager of its own, as another process on the same server would have.</summary>
    public TossTokenManager NewTokenManager(TossOptions? options = null) => new(
        Server.CreateClient(),
        Wrap(options ?? Options),
        new TossRateLimiter(Time, Options.RateLimitShare),
        Logs.For<TossTokenManager>(),
        Time);

    /// <summary>Options of a program that uses the same client but another token file (it cannot share).</summary>
    public TossOptions OptionsWithTokenFile(string path) => new()
    {
        ClientId = Options.ClientId,
        ClientSecret = Options.ClientSecret,
        AccountSeq = Options.AccountSeq,
        TokenFilePath = path
    };

    public TossBrokerClient Broker(OrderSubmissionGate gate) =>
        new(Api, Accounts, gate, Wrap(Options), Logs.For<TossBrokerClient>(), Time);

    public TossOrderManagementClient OrderManagement(OrderSubmissionGate gate) =>
        new(Api, Accounts, gate, Logs.For<TossOrderManagementClient>());

    public TossMinuteBarClient Bars() => new(Api, Wrap(Options), Logs.For<TossMinuteBarClient>(), Time);

    public TossMarketCalendar Calendar() => new(Api, Wrap(Options), Logs.For<TossMarketCalendar>(), Time);

    /// <summary>Fails the test when anything secret shows up in what was logged.</summary>
    public void AssertNothingSecretWasLogged(params string[] alsoForbidden)
    {
        var text = Logs.AllText;
        Assert.DoesNotContain(FakeTossServer.ClientSecret, text, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeTossServer.ClientId, text, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeTossServer.TokenPrefix, text, StringComparison.Ordinal);
        Assert.DoesNotContain("Bearer", text, StringComparison.Ordinal);
        foreach (var forbidden in alsoForbidden)
        {
            Assert.DoesNotContain(forbidden, text, StringComparison.Ordinal);
        }
    }

    public void Dispose()
    {
        _tokens?.Dispose();
        if (Directory.Exists(Root))
        {
            Directory.Delete(Root, recursive: true);
        }
    }

    private static IOptions<TossOptions> Wrap(TossOptions options) => Microsoft.Extensions.Options.Options.Create(options);
}

/// <summary>Answers copied from the examples of the official OpenAPI document (version 1.2.32).</summary>
internal static class TossExamples
{
    public const string Prices = """[{"symbol":"005930","timestamp":"2026-03-25T09:30:00.123+09:00","lastPrice":"72000","currency":"KRW"}]""";

    /// <summary>accountNo 12345678901 and accountSeq 1 are the document's own example values.</summary>
    public const string OneAccount = """[{"accountNo":"12345678901","accountSeq":1,"accountType":"BROKERAGE"}]""";

    public const string ExampleAccountNo = "12345678901";

    public const string Holdings = """
        {"totalPurchaseAmount":{"krw":"6500000","usd":"1553"},"marketValue":{"amount":{"krw":"7200000","usd":"1785"},"amountAfterCost":{"krw":"7050000","usd":"1771.43"}},"profitLoss":{"amount":{"krw":"700000","usd":"232"},"amountAfterCost":{"krw":"550000","usd":"218.43"},"rate":"0.1179","rateAfterCost":"0.0983"},"dailyProfitLoss":{"amount":{"krw":"100000","usd":"25"},"rate":"0.0141"},"items":[{"symbol":"005930","name":"삼성전자","marketCountry":"KR","currency":"KRW","quantity":"100","lastPrice":"72000","averagePurchasePrice":"65000","marketValue":{"purchaseAmount":"6500000","amount":"7200000","amountAfterCost":"7050000"},"profitLoss":{"amount":"700000","amountAfterCost":"550000","rate":"0.1077","rateAfterCost":"0.0846"},"dailyProfitLoss":{"amount":"100000","rate":"0.0141"},"cost":{"commission":"14400","tax":"135600"}},{"symbol":"AAPL","name":"Apple Inc.","marketCountry":"US","currency":"USD","quantity":"10","lastPrice":"178.5","averagePurchasePrice":"155.3","marketValue":{"purchaseAmount":"1553","amount":"1785","amountAfterCost":"1771.43"},"profitLoss":{"amount":"232","amountAfterCost":"218.43","rate":"0.1494","rateAfterCost":"0.1406"},"dailyProfitLoss":{"amount":"25","rate":"0.0142"},"cost":{"commission":"3.57","tax":"10"}}]}
        """;

    public const string EmptyHoldings = """
        {"totalPurchaseAmount":{"krw":"0","usd":null},"marketValue":{"amount":{"krw":"0","usd":null},"amountAfterCost":{"krw":"0","usd":null}},"profitLoss":{"amount":{"krw":"0","usd":null},"amountAfterCost":{"krw":"0","usd":null},"rate":"0","rateAfterCost":"0"},"dailyProfitLoss":{"amount":{"krw":"0","usd":null},"rate":"0"},"items":[]}
        """;

    public const string BuyingPower = """{"currency":"KRW","cashBuyingPower":"5000000"}""";

    public const string Commissions = """[{"marketCountry":"KR","commissionRate":"0.00015","startDate":"2026-01-01","endDate":"2026-12-31"},{"marketCountry":"US","commissionRate":"0.001","startDate":null,"endDate":"2026-06-30"}]""";

    public const string OrderCreated = """{"orderId":"0d5QIHjmtksbsmM-hBRAgP-ExI8iodGm9fAR5txelPfnMM8XQ_swoJdwL5RpGWMo","clientOrderId":"my-order-001"}""";

    public const string ExampleOrderId = "0d5QIHjmtksbsmM-hBRAgP-ExI8iodGm9fAR5txelPfnMM8XQ_swoJdwL5RpGWMo";

    /// <summary>The request body of the document's "krLimitBuy" example.</summary>
    public const string KrLimitBuyBody = """{"clientOrderId":"my-order-001","symbol":"005930","side":"BUY","orderType":"LIMIT","quantity":"10","price":"70000"}""";

    public const string MinuteCandles = """
        {"candles":[{"timestamp":"2026-03-25T09:32:00+09:00","openPrice":"72000","highPrice":"72100","lowPrice":"71950","closePrice":"72050","volume":"15200","currency":"KRW"},{"timestamp":"2026-03-25T09:31:00+09:00","openPrice":"71950","highPrice":"72050","lowPrice":"71900","closePrice":"72000","volume":"18400","currency":"KRW"}],"nextBefore":"2026-03-25T09:31:00+09:00"}
        """;

    /// <summary>One day object of the calendar answer, shaped as in the document's examples.</summary>
    public static string CalendarDay(string date, bool regularSession = true, string open = "09:00:00", string close = "15:30:00")
    {
        if (!regularSession)
        {
            return "{\"date\":\"" + date + "\",\"integrated\":null}";
        }

        return """{"date":"DATE","integrated":{"preMarket":{"startTime":"DATET08:00:00+09:00","singlePriceAuctionStartTime":"DATET08:50:00+09:00","endTime":"DATET09:00:00+09:00"},"regularMarket":{"startTime":"DATETOPEN+09:00","singlePriceAuctionStartTime":"DATET15:20:00+09:00","endTime":"DATETCLOSE+09:00"},"afterMarket":{"startTime":"DATET15:30:00+09:00","singlePriceAuctionEndTime":"DATET15:40:00+09:00","endTime":"DATET20:00:00+09:00"}}}"""
            .Replace("OPEN", open, StringComparison.Ordinal)
            .Replace("CLOSE", close, StringComparison.Ordinal)
            .Replace("DATE", date, StringComparison.Ordinal);
    }

    public static string CalendarAnswer(string today, string previous, string next) =>
        "{\"today\":" + today + ",\"previousBusinessDay\":" + previous + ",\"nextBusinessDay\":" + next + "}";

    /// <summary>The document's "businessDay" example (2026-03-25).</summary>
    public static string BusinessDay =>
        CalendarAnswer(CalendarDay("2026-03-25"), CalendarDay("2026-03-24"), CalendarDay("2026-03-26"));

    /// <summary>The document's "holidayToday" example (2026-05-05, integrated null).</summary>
    public static string HolidayToday =>
        CalendarAnswer(CalendarDay("2026-05-05", regularSession: false), CalendarDay("2026-05-04"), CalendarDay("2026-05-06"));

    /// <summary>The document's "nxtPreMarketHoliday" example: no pre-market, regular session as usual.</summary>
    public const string NxtPreMarketHoliday = """
        {"today":{"date":"2026-03-25","integrated":{"preMarket":null,"regularMarket":{"startTime":"2026-03-25T09:00:00+09:00","singlePriceAuctionStartTime":"2026-03-25T15:20:00+09:00","endTime":"2026-03-25T15:30:00+09:00"},"afterMarket":{"startTime":"2026-03-25T15:30:00+09:00","singlePriceAuctionEndTime":"2026-03-25T15:40:00+09:00","endTime":"2026-03-25T20:00:00+09:00"}}},"previousBusinessDay":{"date":"2026-03-24","integrated":null},"nextBusinessDay":{"date":"2026-03-26","integrated":null}}
        """;

    /// <summary>The document's "pendingMixed" example of the open order list: a Korean limit buy waiting, a US sell partly filled.</summary>
    public const string OpenOrders = """
        {"orders":[{"orderId":"bAGzNvMOOTa5Uy0xVzYNbxDJ3Qpobwau4jDF3hyZZGWbpHm7wha8CFZc7aXVOWAl","symbol":"005930","side":"BUY","orderType":"LIMIT","timeInForce":"DAY","status":"PENDING","price":"70000","quantity":"10","orderAmount":null,"currency":"KRW","orderedAt":"2026-03-29T09:30:00+09:00","canceledAt":null,"execution":{"filledQuantity":"0","averageFilledPrice":null,"filledAmount":null,"commission":null,"tax":null,"filledAt":null,"settlementDate":null}},{"orderId":"RpP3_wtsiKe9btBvdendaHoBqOIY_Zb_xPkRfYaqCIvf2FXtMDv_mo7VnD7KB-ia","symbol":"AAPL","side":"SELL","orderType":"LIMIT","timeInForce":"DAY","status":"PARTIAL_FILLED","price":"185.5","quantity":"5","orderAmount":null,"currency":"USD","orderedAt":"2026-03-29T10:00:00+09:00","canceledAt":null,"execution":{"filledQuantity":"2","averageFilledPrice":"185.25","filledAmount":"370.5","commission":"0.66","tax":"0","filledAt":"2026-03-29T10:00:05+09:00","settlementDate":null}}],"nextCursor":null,"hasNext":false}
        """;

    public const string ExampleOpenOrderId = "bAGzNvMOOTa5Uy0xVzYNbxDJ3Qpobwau4jDF3hyZZGWbpHm7wha8CFZc7aXVOWAl";

    /// <summary>The document's "krLimitFilled" example of one order (also the only order of its "completedWithNextPage" list).</summary>
    public const string FilledOrder = """
        {"orderId":"0d5QIHjmtksbsmM-hBRAgP-ExI8iodGm9fAR5txelPfnMM8XQ_swoJdwL5RpGWMo","symbol":"005930","side":"BUY","orderType":"LIMIT","timeInForce":"DAY","status":"FILLED","price":"70000","quantity":"10","orderAmount":null,"currency":"KRW","orderedAt":"2026-03-28T09:30:00+09:00","canceledAt":null,"execution":{"filledQuantity":"10","averageFilledPrice":"70000","filledAmount":"700000","commission":"1400","tax":"0","filledAt":"2026-03-28T09:31:15+09:00","settlementDate":"2026-03-30"}}
        """;

    /// <summary>The cursor of the document's "completedWithNextPage" example.</summary>
    public const string ExampleCursor = "eyJvcmRlcmVkQXQiOiIyMDI2LTAzLTI4VDA5OjMwOjAwKzA5OjAwIiwib3JkZXJJZCI6Ik9SRDIwMjYwMzI4MDAxIn0=";

    /// <summary>The document's example answer to a cancel: the id of the cancel request, not of the order.</summary>
    public const string CancelAccepted = """{"orderId":"Kx9mTqR2vLwE7oPn3YhBjCf1dAsU6gZi8rNk4bWcXeJtMlSyDuQaHp5oVzI0FvRw"}""";

    public static string Candle(string endTimestamp, decimal open, decimal high, decimal low, decimal close, long volume) =>
        string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{{\"timestamp\":\"{endTimestamp}\",\"openPrice\":\"{open}\",\"highPrice\":\"{high}\",\"lowPrice\":\"{low}\",\"closePrice\":\"{close}\",\"volume\":\"{volume}\",\"currency\":\"KRW\"}}");
}
