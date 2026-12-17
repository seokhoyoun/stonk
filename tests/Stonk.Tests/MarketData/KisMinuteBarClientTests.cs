using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using Microsoft.Extensions.Options;
using Stonk.Broker.Kis;
using Stonk.Core.Models;
using Stonk.Tests.TestDoubles;

namespace Stonk.Tests.MarketData;

/// <summary>
/// The KIS minute-bar client against a stub of the two queries. No test here (or
/// anywhere in this repository) contacts KIS.
/// </summary>
public sealed class KisMinuteBarClientTests
{
    private const string Symbol = "005930";
    private static readonly DateOnly Today = new(2026, 12, 16);
    private static readonly DateOnly Yesterday = new(2026, 12, 15);

    private sealed class StubTokenManager : IKisTokenManager
    {
        public Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult("stub-access-token");

        public void InvalidateToken()
        {
        }
    }

    /// <summary>A day of bars: one per minute from 09:00 to 15:19, then the 15:30 closing print.</summary>
    private static List<MinuteBar> FullDay(DateOnly date)
    {
        var bars = new List<MinuteBar>();
        for (var time = new TimeOnly(9, 0); time < new TimeOnly(15, 20); time = time.AddMinutes(1))
        {
            var price = 70_000m + (time.Hour * 60 + time.Minute) % 7 * 100m;
            bars.Add(new MinuteBar(Symbol, date, time, price, price + 100m, price - 100m, price, 1_000 + time.Minute));
        }

        bars.Add(new MinuteBar(Symbol, date, new TimeOnly(15, 30), 70_500m, 70_500m, 70_500m, 70_500m, 50_000));
        return bars;
    }

    /// <summary>Answers like the real queries are assumed to: newest first, ending at FID_INPUT_HOUR_1, at most pageSize rows.</summary>
    private static StubHttpMessageHandler Server(Func<DateOnly, List<MinuteBar>> barsOf, DateOnly today, int? pageSizeOverride = null)
    {
        return new StubHttpMessageHandler((request, _) =>
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            var isDaily = request.RequestUri.AbsolutePath.EndsWith("inquire-time-dailychartprice", StringComparison.Ordinal);
            var date = isDaily
                ? DateOnly.ParseExact(query["FID_INPUT_DATE_1"]!, "yyyyMMdd", CultureInfo.InvariantCulture)
                : today;
            var upTo = TimeOnly.ParseExact(query["FID_INPUT_HOUR_1"]!, "HHmmss", CultureInfo.InvariantCulture);
            var pageSize = pageSizeOverride ?? (isDaily ? 120 : 30);
            var rows = barsOf(date)
                .Where(b => b.Time <= upTo)
                .OrderByDescending(b => b.Time)
                .Take(pageSize)
                .Select(Row)
                .ToList();
            return Task.FromResult(Json(new { rt_cd = "0", msg_cd = "MCA00000", msg1 = "ok", output1 = new { }, output2 = rows }));
        });
    }

    private static object Row(MinuteBar bar) => new
    {
        stck_bsop_date = bar.Date.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
        stck_cntg_hour = bar.Time.ToString("HHmmss", CultureInfo.InvariantCulture),
        stck_prpr = bar.Close.ToString(CultureInfo.InvariantCulture),
        stck_oprc = bar.Open.ToString(CultureInfo.InvariantCulture),
        stck_hgpr = bar.High.ToString(CultureInfo.InvariantCulture),
        stck_lwpr = bar.Low.ToString(CultureInfo.InvariantCulture),
        cntg_vol = bar.Volume.ToString(CultureInfo.InvariantCulture),
        acml_tr_pbmn = "0"
    };

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
    };

    private static KisMinuteBarClient Client(
        StubHttpMessageHandler handler,
        TimeProvider time,
        bool isPaper = true,
        TimeSpan? interval = null) => new(
        new HttpClient(handler),
        new StubTokenManager(),
        Options.Create(new KisOptions
        {
            IsPaper = isPaper,
            AppKey = "test-app-key",
            AppSecret = "test-app-secret",
            MinuteBarRequestInterval = interval ?? TimeSpan.Zero
        }),
        new CapturingLogger<KisMinuteBarClient>(),
        time);

    private static AutoAdvanceTimeProvider AfterClose() => AutoAdvanceTimeProvider.FromKst(2026, 12, 16, 15, 45);

    [Fact]
    public async Task TodaysBars_ArePagedBackThirtyAtATime_AndReturnedOldestFirst()
    {
        var day = FullDay(Today);
        var handler = Server(_ => day, Today);

        var bars = await Client(handler, AfterClose()).GetMinuteBarsAsync(Symbol, Today, Today, TestContext.Current.CancellationToken);

        Assert.Equal(day, bars); // all 381 bars, oldest first
        Assert.Equal(13, handler.CallCount); // 381 bars / 30 per call
        Assert.All(handler.Requests, r =>
        {
            Assert.Equal(HttpMethod.Get, r.Method);
            Assert.Equal("/uapi/domestic-stock/v1/quotations/inquire-time-itemchartprice", r.RequestUri.AbsolutePath);
            Assert.Equal("FHKST03010200", r.Headers["tr_id"]);
            Assert.Equal("P", r.Headers["custtype"]);
            Assert.Equal("Bearer stub-access-token", r.Headers["Authorization"]);
            var query = HttpUtility.ParseQueryString(r.RequestUri.Query);
            Assert.Equal("J", query["FID_COND_MRKT_DIV_CODE"]);
            Assert.Equal(Symbol, query["FID_INPUT_ISCD"]);
            Assert.Equal("Y", query["FID_PW_DATA_INCU_YN"]);
            Assert.Null(query["FID_INPUT_DATE_1"]);
        });

        // Each page ends one minute before the oldest bar of the page before.
        var hours = handler.Requests.Select(r => HttpUtility.ParseQueryString(r.RequestUri.Query)["FID_INPUT_HOUR_1"]).ToList();
        Assert.Equal("153000", hours[0]);
        Assert.Equal("145000", hours[1]); // first page: 15:30 and 15:19 back to 14:51
        Assert.Equal("142000", hours[2]);
        Assert.Equal(hours.OrderByDescending(h => h), hours);
    }

    [Fact]
    public async Task PastBars_UseTheDailyQuery_WithTheDate_AndAHundredAndTwentyPerCall()
    {
        var day = FullDay(Yesterday);
        var handler = Server(_ => day, Today);

        var bars = await Client(handler, AfterClose(), isPaper: false).GetMinuteBarsAsync(Symbol, Yesterday, Today, TestContext.Current.CancellationToken);

        Assert.Equal(day, bars);
        Assert.Equal(4, handler.CallCount); // 381 bars / 120 per call
        Assert.All(handler.Requests, r =>
        {
            Assert.Equal("openapi.koreainvestment.com", r.RequestUri.Host);
            Assert.Equal("/uapi/domestic-stock/v1/quotations/inquire-time-dailychartprice", r.RequestUri.AbsolutePath);
            Assert.Equal("FHKST03010230", r.Headers["tr_id"]);
            var query = HttpUtility.ParseQueryString(r.RequestUri.Query);
            Assert.Equal("20261215", query["FID_INPUT_DATE_1"]);
            Assert.Equal("N", query["FID_PW_DATA_INCU_YN"]);
        });
    }

    [Fact]
    public async Task APaperAccount_AsksThePaperHost_WithTheSameTrIds()
    {
        var handler = Server(FullDay, Today);

        await Client(handler, AfterClose(), isPaper: true).GetMinuteBarsAsync(Symbol, Today, Today, TestContext.Current.CancellationToken);

        Assert.All(handler.Requests, r =>
        {
            Assert.Equal("openapivts.koreainvestment.com", r.RequestUri.Host);
            Assert.Equal("FHKST03010200", r.Headers["tr_id"]);
        });
    }

    [Fact]
    public async Task OnlyReadOnlyQuotationQueriesAreMade()
    {
        var handler = Server(FullDay, Today);
        var client = Client(handler, AfterClose());

        await client.GetMinuteBarsAsync(Symbol, Today, Today, TestContext.Current.CancellationToken);
        await client.GetMinuteBarsAsync(Symbol, Yesterday, Today, TestContext.Current.CancellationToken);

        Assert.All(handler.Requests, r =>
        {
            Assert.Equal(HttpMethod.Get, r.Method);
            Assert.StartsWith("/uapi/domestic-stock/v1/quotations/", r.RequestUri.AbsolutePath, StringComparison.Ordinal);
            Assert.Null(r.Body);
            Assert.DoesNotContain("CANO", r.RequestUri.Query, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task RowsOfAnotherDate_AreNotTakenForTheDayAskedFor()
    {
        // A holiday: the broker (in this stub) answers with the previous business day's bars.
        var handler = Server(_ => FullDay(new DateOnly(2026, 12, 14)), Today);

        var bars = await Client(handler, AfterClose()).GetMinuteBarsAsync(Symbol, Yesterday, Today, TestContext.Current.CancellationToken);

        Assert.Empty(bars);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task ADayWithNoBars_IsAnEmptyList_AfterOneQuery()
    {
        var handler = Server(_ => [], Today);

        var bars = await Client(handler, AfterClose()).GetMinuteBarsAsync(Symbol, Yesterday, Today, TestContext.Current.CancellationToken);

        Assert.Empty(bars);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task AFutureDate_IsNotAskedFor()
    {
        var handler = Server(FullDay, Today);

        var bars = await Client(handler, AfterClose()).GetMinuteBarsAsync(Symbol, Today.AddDays(1), Today, TestContext.Current.CancellationToken);

        Assert.Empty(bars);
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task DuringTheSession_TheMinuteStillTrading_IsLeftOut()
    {
        var day = FullDay(Today).Where(b => b.Time <= new TimeOnly(10, 30)).ToList();
        var handler = Server(_ => day, Today);
        var time = AutoAdvanceTimeProvider.FromKst(2026, 12, 16, 10, 30, 20);

        var bars = await Client(handler, time).GetMinuteBarsAsync(Symbol, Today, Today, TestContext.Current.CancellationToken);

        Assert.Equal(new TimeOnly(10, 29), bars[^1].Time);
        Assert.Equal(90, bars.Count); // 09:00 .. 10:29
    }

    [Fact]
    public async Task UnusableRows_AreSkipped()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(Json(new
        {
            rt_cd = "0",
            output2 = new object[]
            {
                new { stck_bsop_date = "20261215", stck_cntg_hour = "090200", stck_prpr = "70000", stck_oprc = "70000", stck_hgpr = "70100", stck_lwpr = "69900", cntg_vol = "10" },
                new { stck_bsop_date = "20261215", stck_cntg_hour = "090100", stck_prpr = "0", stck_oprc = "0", stck_hgpr = "0", stck_lwpr = "0", cntg_vol = "0" },
                new { stck_bsop_date = "20261215", stck_cntg_hour = "0900", stck_prpr = "70000", stck_oprc = "70000", stck_hgpr = "70000", stck_lwpr = "70000", cntg_vol = "5" },
                new { stck_bsop_date = "20261215", stck_cntg_hour = "090000", stck_prpr = "70000", stck_oprc = "70000", stck_hgpr = "69000", stck_lwpr = "70000", cntg_vol = "5" }
            }
        })));

        var bars = await Client(handler, AfterClose()).GetMinuteBarsAsync(Symbol, Yesterday, Today, TestContext.Current.CancellationToken);

        var bar = Assert.Single(bars);
        Assert.Equal(new MinuteBar(Symbol, Yesterday, new TimeOnly(9, 2), 70_000m, 70_100m, 69_900m, 70_000m, 10), bar);
    }

    [Fact]
    public async Task AnAnswerThatNeverMovesBackInTime_DoesNotLoopForever()
    {
        // Whatever is asked, the same latest 30 rows come back.
        var latest = FullDay(Yesterday).OrderByDescending(b => b.Time).Take(30).Select(Row).ToList();
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(Json(new { rt_cd = "0", output2 = latest })));

        var bars = await Client(handler, AfterClose()).GetMinuteBarsAsync(Symbol, Yesterday, Today, TestContext.Current.CancellationToken);

        Assert.Equal(30, bars.Count);
        Assert.InRange(handler.CallCount, 1, 3);
    }

    [Fact]
    public async Task AKisError_IsReportedWithItsCodeAndMessage()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(Json(new
        {
            rt_cd = "1",
            msg_cd = "EGW00201",
            msg1 = "초당 거래건수를 초과하였습니다."
        })));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Client(handler, AfterClose()).GetMinuteBarsAsync(Symbol, Yesterday, Today, TestContext.Current.CancellationToken));

        Assert.Contains("EGW00201", ex.Message, StringComparison.Ordinal);
        Assert.Contains("inquire-time-dailychartprice", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("test-app-secret", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnHttpError_IsThrown()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            Client(handler, AfterClose()).GetMinuteBarsAsync(Symbol, Yesterday, Today, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WithoutCredentials_NothingIsSent()
    {
        var handler = Server(FullDay, Today);
        var client = new KisMinuteBarClient(
            new HttpClient(handler), new StubTokenManager(), Options.Create(new KisOptions()),
            new CapturingLogger<KisMinuteBarClient>(), AfterClose());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.GetMinuteBarsAsync(Symbol, Yesterday, Today, TestContext.Current.CancellationToken));
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task Queries_AreSpacedByTheConfiguredInterval_AcrossCalls()
    {
        var handler = Server(FullDay, Today);
        var time = AfterClose();
        var client = Client(handler, time, interval: TimeSpan.FromSeconds(1));

        await client.GetMinuteBarsAsync(Symbol, Yesterday, Today, TestContext.Current.CancellationToken); // 4 queries
        await client.GetMinuteBarsAsync(Symbol, new DateOnly(2026, 12, 14), Today, TestContext.Current.CancellationToken); // 4 more

        // The first query goes at once; each of the other seven waits a full second.
        Assert.Equal(8, handler.CallCount);
        Assert.Equal(7, time.Waits.Count);
        Assert.All(time.Waits, w => Assert.Equal(TimeSpan.FromSeconds(1), w));
    }

    [Fact]
    public void TheDefaultInterval_IsOneSecond()
    {
        Assert.Equal(TimeSpan.FromSeconds(1), new KisOptions().MinuteBarRequestInterval);
    }
}
