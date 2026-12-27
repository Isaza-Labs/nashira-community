using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using nashira_backend.Services.Auth;
using nashira_backend.Services.Security;

namespace nashira_backend.Tests.Security.DefenseInDepth;

// Backend security headers: nosniff, frame denial, no-referrer, a permissions policy and a content security
// policy on every response (the strictest one for API responses, a scoped one for the Development API docs),
// and Strict-Transport-Security only over HTTPS, directly or as reported by a trusted proxy. The headers are
// written when the response starts, so error responses from the exception handler carry them too, and
// streaming responses are not buffered by them.
public sealed class SecurityHeadersTests
{
    private static HttpContext Context(string path, string scheme = "http")
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Path = path;
        ctx.Request.Scheme = scheme;
        return ctx;
    }

    [Fact]
    public void Api_responses_get_every_header_and_the_strict_policy()
    {
        var ctx = Context("/api/devices");
        SecurityHeaders.Apply(ctx);
        var h = ctx.Response.Headers;
        Assert.Equal("nosniff", h["X-Content-Type-Options"]);
        Assert.Equal("DENY", h["X-Frame-Options"]);
        Assert.Equal("no-referrer", h["Referrer-Policy"]);
        Assert.Equal("camera=(), microphone=(), geolocation=()", h["Permissions-Policy"]);
        Assert.Equal(SecurityHeaders.ApiContentSecurityPolicy, h["Content-Security-Policy"]);
        Assert.Contains("default-src 'none'", h["Content-Security-Policy"].ToString());
        Assert.Contains("frame-ancestors 'none'", h["Content-Security-Policy"].ToString());
        Assert.False(h.ContainsKey("Strict-Transport-Security"));
    }

    [Fact]
    public void Hsts_only_over_https()
    {
        var https = Context("/api/devices", "https");
        SecurityHeaders.Apply(https);
        Assert.Equal("max-age=31536000", https.Response.Headers["Strict-Transport-Security"]);

        var off = Context("/api/devices", "https");
        SecurityHeaders.Apply(off, hstsMaxAgeSeconds: 0);
        Assert.False(off.Response.Headers.ContainsKey("Strict-Transport-Security"));
    }

    [Theory]
    [InlineData(null, 31536000)]
    [InlineData("", 31536000)]
    [InlineData("  ", 31536000)]
    [InlineData("120", 120)]
    [InlineData(" 120 ", 120)]
    [InlineData("0", 0)]
    [InlineData("-5", 31536000)]
    [InlineData("1.5", 31536000)]
    [InlineData("a year", 31536000)]
    // The same table as frontend/scripts/check-headers.mjs (strict decimal parity).
    [InlineData("\t120\n", 120)]
    [InlineData("00", 0)]
    [InlineData("0120", 120)]
    [InlineData("+5", 31536000)]
    [InlineData("0.0", 31536000)]
    [InlineData("0x0", 31536000)]
    [InlineData("0x10", 31536000)]
    [InlineData("1e3", 31536000)]
    [InlineData("1_000", 31536000)]
    [InlineData("12 0", 31536000)]
    [InlineData("2147483647", 2147483647)]
    [InlineData("2147483648", 31536000)]
    [InlineData("99999999999999999999", 31536000)]
    [InlineData("\u0661\u0662\u0660", 31536000)]
    [InlineData("\u00a0120", 31536000)]
    [InlineData("\uff11\uff12\uff10", 31536000)]
    public void The_hsts_setting_is_read_like_the_frontend_reads_it(string? configured, int expected)
    {
        // The same rules as frontend/security-headers.js (hstsMaxAge): unset or empty is the default, 0 is off,
        // and anything but plain decimal digits within Int32 is the default, never an error and never HSTS off on
        // one side only.
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [SecurityHeaders.HstsMaxAgeKey] = configured })
            .Build();
        Assert.Equal(expected, SecurityHeaders.HstsMaxAge(config));
    }

    [Fact]
    public void The_docs_page_gets_a_scoped_policy_without_unsafe_eval()
    {
        var ctx = Context("/scalar/v1");
        SecurityHeaders.Apply(ctx);
        var csp = ctx.Response.Headers["Content-Security-Policy"].ToString();
        Assert.Equal(SecurityHeaders.DocsContentSecurityPolicy, csp);
        Assert.DoesNotContain("unsafe-eval", csp);
        Assert.Contains("frame-ancestors 'none'", csp);
        Assert.DoesNotContain("unsafe-eval", SecurityHeaders.ApiContentSecurityPolicy);
    }

    [Fact]
    public void A_header_a_handler_already_set_is_not_replaced_or_duplicated()
    {
        var ctx = Context("/api/x");
        ctx.Response.Headers["Content-Security-Policy"] = "sandbox";
        SecurityHeaders.Apply(ctx);
        Assert.Equal("sandbox", ctx.Response.Headers["Content-Security-Policy"]);
        Assert.Single(ctx.Response.Headers["X-Frame-Options"].ToArray());
    }

    // ── a real host ────────────────────────────────────────────────────────

    // Released by the stream test once it has read the first event; the handler holds the second until then.
    private readonly TaskCompletionSource _secondEvent = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task<(WebApplication App, HttpClient Client)> HostAsync(string? trustedProxies)
    {
        var settings = new Dictionary<string, string?>();
        if (trustedProxies is not null) settings[ForwardedHeadersConfiguration.ConfigKey] = trustedProxies;
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddForwardedHeadersFromConfig(config);
        var app = builder.Build();
        app.UseForwardedHeaders();
        app.UseNashiraSecurityHeaders(config);
        app.UseExceptionHandler(e => e.Run(ctx =>
        {
            ctx.Response.StatusCode = 500;
            return Task.CompletedTask;
        }));
        app.MapGet("/api/ok", () => Results.Ok(new { ok = true }));
        app.MapGet("/api/boom", (Func<IResult>)(() => throw new InvalidOperationException("boom")));
        app.MapGet("/api/stream", async (HttpContext ctx) =>
        {
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync("data: one\n\n");
            await ctx.Response.Body.FlushAsync();
            await _secondEvent.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await ctx.Response.WriteAsync("data: two\n\n");
        });
        app.MapGet("/api/download", () => Results.File("hello"u8.ToArray(), "application/octet-stream", "x.bin"));
        app.MapPost("/api/auth/cookie", (HttpContext ctx) =>
        {
            RefreshCookie.Set(ctx.Response, ctx.Request, "t", DateTimeOffset.UtcNow.AddDays(1));
            return Results.NoContent();
        });
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return (app, new HttpClient { BaseAddress = new Uri(address) });
    }

    [Fact]
    public async Task Hsts_and_a_secure_cookie_follow_x_forwarded_proto_only_from_a_trusted_proxy()
    {
        var (trusted, trustedClient) = await HostAsync("127.0.0.1");
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get, "/api/ok");
            req.Headers.Add("X-Forwarded-Proto", "https");
            var res = await trustedClient.SendAsync(req);
            Assert.True(res.Headers.Contains("Strict-Transport-Security"));

            var cookieReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/cookie");
            cookieReq.Headers.Add("X-Forwarded-Proto", "https");
            var cookieRes = await trustedClient.SendAsync(cookieReq);
            Assert.Contains("secure", cookieRes.Headers.GetValues("Set-Cookie").Single().ToLowerInvariant());

            var plain = await trustedClient.GetAsync("/api/ok");
            Assert.False(plain.Headers.Contains("Strict-Transport-Security"));
        }
        finally
        {
            await trusted.DisposeAsync();
        }

        var (untrusted, untrustedClient) = await HostAsync(null);
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get, "/api/ok");
            req.Headers.Add("X-Forwarded-Proto", "https");
            var res = await untrustedClient.SendAsync(req);
            Assert.False(res.Headers.Contains("Strict-Transport-Security"));

            var cookieReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/cookie");
            cookieReq.Headers.Add("X-Forwarded-Proto", "https");
            var cookieRes = await untrustedClient.SendAsync(cookieReq);
            Assert.DoesNotContain("secure", cookieRes.Headers.GetValues("Set-Cookie").Single().ToLowerInvariant());
        }
        finally
        {
            await untrusted.DisposeAsync();
        }
    }

    [Fact]
    public async Task Error_responses_downloads_and_streams_carry_the_headers_and_streams_are_not_buffered()
    {
        var (app, client) = await HostAsync(null);
        try
        {
            var boom = await client.GetAsync("/api/boom");
            Assert.Equal(HttpStatusCode.InternalServerError, boom.StatusCode);
            Assert.Equal("nosniff", boom.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Single(boom.Headers.GetValues("Content-Security-Policy"));

            var download = await client.GetAsync("/api/download");
            Assert.Equal("hello", await download.Content.ReadAsStringAsync());
            Assert.Equal("x.bin", download.Content.Headers.ContentDisposition?.FileName);
            Assert.Equal("DENY", download.Headers.GetValues("X-Frame-Options").Single());

            using var stream = await client.GetAsync("/api/stream", HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal("no-referrer", stream.Headers.GetValues("Referrer-Policy").Single());
            await using var body = await stream.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(body);
            // The handler is holding the second event until this test releases it: reading the first one now
            // proves nothing buffers the stream.
            var first = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("data: one", first);
            Assert.False(_secondEvent.Task.IsCompleted);
            _secondEvent.SetResult();
            await reader.ReadLineAsync();
            Assert.Equal("data: two", await reader.ReadLineAsync());
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}
