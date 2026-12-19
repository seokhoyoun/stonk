using System.Net;
using System.Net.Http.Headers;

namespace Stonk.Tests.TestDoubles;

/// <summary>
/// What the real OpenDART does that a made-up one must do too (issue #56): a request without a User-Agent is
/// answered <c>302 Found</c> to <c>/error1.html</c> with an empty body, whatever the operation; the company list
/// (<c>corpCode.xml</c>) comes as <c>application/x-msdownload</c> with a <c>Content-Disposition</c> whose value
/// starts with a stray colon (<c>": attachment; filename=CORPCODE.zip"</c>).
/// </summary>
public static class OpenDartShape
{
    /// <summary>The real refusal of a request without a User-Agent, or null when the request has one.</summary>
    public static HttpResponseMessage? RefuseWithoutUserAgent(HttpRequestMessage request)
    {
        if (request.Headers.UserAgent.Count > 0 || request.Headers.Contains("User-Agent"))
        {
            return null;
        }

        var refusal = new HttpResponseMessage(HttpStatusCode.Found) { Content = new ByteArrayContent([]) };
        refusal.Headers.Location = new Uri("https://opendart.fss.or.kr/error1.html");
        refusal.Headers.ConnectionClose = true;
        return refusal;
    }

    /// <summary>The company list zip with the headers the real server sends with it.</summary>
    public static HttpResponseMessage CorpCodeZip(byte[] zip)
    {
        var content = new ByteArrayContent(zip);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/x-msdownload;charset=UTF-8");
        content.Headers.TryAddWithoutValidation("Content-Disposition", ": attachment; filename=CORPCODE.zip");
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        response.Headers.TryAddWithoutValidation("Content-Transfer-Encoding", "binary");
        response.Headers.CacheControl = CacheControlHeaderValue.Parse("no-cache, no-store");
        return response;
    }
}
