using AiChatApp.Middleware;
using Microsoft.AspNetCore.Http;

namespace AiChatApp.Tests;

public class OriginCsrfMiddlewareTests
{
    private static HttpRequest Req(string method, string host, string? origin = null, string? referer = null, bool cookie = true)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        ctx.Request.Host = HostString.FromUriComponent(host);
        if (cookie) ctx.Request.Headers.Cookie = ".AspNetCore.Cookies=x";
        if (origin != null) ctx.Request.Headers.Origin = origin;
        if (referer != null) ctx.Request.Headers.Referer = referer;
        return ctx.Request;
    }

    private static readonly HashSet<string> None = new(StringComparer.OrdinalIgnoreCase);

    [Theory]
    [InlineData("POST", "0101.click", "https://0101.click", true)]            // behind Caddy, TLS terminated
    [InlineData("POST", "localhost:5000", "http://localhost:5000", true)]
    [InlineData("POST", "0101.click", "https://evil.example", false)]
    [InlineData("DELETE", "0101.click", "https://0101.click.evil.example", false)]
    [InlineData("POST", "localhost:5000", "http://localhost:3000", false)]   // other port on same host
    [InlineData("POST", "0101.click", "https://0101.click:8443", false)]
    [InlineData("POST", "0101.click", "null", false)]
    [InlineData("GET", "0101.click", "https://evil.example", true)]           // safe method
    public void Origin_Header(string method, string host, string origin, bool expected) =>
        Assert.Equal(expected, OriginCsrfMiddleware.IsAllowed(Req(method, host, origin), None, out _));

    [Fact]
    public void Referer_UsedWhenOriginMissing()
    {
        Assert.True(OriginCsrfMiddleware.IsAllowed(Req("POST", "0101.click", referer: "https://0101.click/index.html"), None, out _));
        Assert.False(OriginCsrfMiddleware.IsAllowed(Req("POST", "0101.click", referer: "https://evil.example/x"), None, out _));
    }

    [Fact]
    public void NoOriginNoReferer_AllowedAsNonBrowserClient() =>
        Assert.True(OriginCsrfMiddleware.IsAllowed(Req("POST", "0101.click"), None, out _));

    [Fact]
    public void NoCookie_Allowed() =>
        Assert.True(OriginCsrfMiddleware.IsAllowed(Req("POST", "0101.click", "https://evil.example", cookie: false), None, out _));

    [Fact]
    public void AllowList_Honored()
    {
        var allow = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "https://app.partner.example" };
        Assert.True(OriginCsrfMiddleware.IsAllowed(Req("POST", "0101.click", "https://app.partner.example"), allow, out _));
    }
}
