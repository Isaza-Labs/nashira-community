using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Configuration;
using nashira_backend.Services.Net;
using nashira_backend.Services.Security;

namespace nashira_backend.Tests.Security.Integrations;

// Extra Hybrid P0 regressions for the Production boot flag, the 413 body cap, and JCS.
public class GrokP0BootAndJcsTests
{
    [Theory]
    [InlineData("1")]
    [InlineData("yes")]
    [InlineData("on")]
    [InlineData(" TRUE ")]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData("0")]
    [InlineData("")]
    public void GrokP0_boot_and_urlguard_agree_on_the_allow_internal_flag(string value)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [EgressStartupCheck.AllowInternalUrlsKey] = value })
            .Build();

        var boot = Record.Exception(() => EgressStartupCheck.ValidateForBoot(config, "Production"));
        var constructed = Record.Exception(() =>
            _ = new UrlGuard(config, NullLogger<UrlGuard>.Instance, _ => [IPAddress.Parse("203.0.113.10")]));

        var readable = true;
        var flag = false;
        var read = Record.Exception(() => flag = config.GetValue<bool>(EgressStartupCheck.AllowInternalUrlsKey));
        if (read is not null) readable = false;

        if (!readable)
        {
            Assert.NotNull(boot);
            Assert.NotNull(constructed);
            return;
        }

        if (flag)
        {
            Assert.NotNull(boot);
            Assert.Contains("Security:AllowInternalUrls", boot!.Message);
            Assert.Contains("Refusing to start", boot.Message);
            Assert.Null(constructed);
            var guard = new UrlGuard(config, NullLogger<UrlGuard>.Instance, _ => [IPAddress.Parse("203.0.113.10")]);
            guard.EnsureSafe("http://169.254.169.254/latest/meta-data/");
            return;
        }

        Assert.Null(boot);
        Assert.Null(constructed);
        var closed = new UrlGuard(config, NullLogger<UrlGuard>.Instance, _ => [IPAddress.Parse("203.0.113.10")]);
        Assert.Throws<InvalidOperationException>(() => closed.EnsureSafe("http://127.0.0.1/"));
    }

    [Fact]
    public void GrokP0_an_escaped_duplicate_member_is_refused()
        => Assert.Throws<CanonicalJsonException>(() => CanonicalJson.Canonicalize("""{"\u0061":1,"a":2}"""));

    [Fact]
    public void GrokP0_nfc_and_nfd_member_names_hash_differently()
    {
        var nfc = CanonicalJson.Sha256Hex("{\"caf\u00e9\":1}");
        var nfd = CanonicalJson.Sha256Hex("{\"cafe\u0301\":1}");
        Assert.NotEqual(nfc, nfd);
        Assert.Matches("^[0-9a-f]{64}$", nfc);
        Assert.Matches("^[0-9a-f]{64}$", nfd);
    }

    [Fact]
    public void GrokP0_line_separator_stays_unescaped_and_a_short_escape_matches_its_character()
    {
        var line = CanonicalJson.Canonicalize("[\"\u2028\"]");
        Assert.Contains("\u2028", line);
        Assert.DoesNotContain("\\u2028", line);

        Assert.Equal(CanonicalJson.Sha256Hex("""["\u0041"]"""), CanonicalJson.Sha256Hex("""["A"]"""));
    }

    [Fact]
    public void GrokP0_the_size_limit_accepts_the_exact_byte_count()
    {
        const string json = "{\"k\":\"v\"}";
        var bytes = Encoding.UTF8.GetByteCount(json);
        Assert.Equal(json, CanonicalJson.Canonicalize(json, maxBytes: bytes));
        Assert.Throws<CanonicalJsonException>(() => CanonicalJson.Canonicalize(json, maxBytes: bytes - 1));
    }

    [Fact]
    public void GrokP0_nesting_at_the_documented_depth_is_accepted()
    {
        string Nested(int depth) => new string('[', depth) + "1" + new string(']', depth);
        Assert.Equal(Nested(CanonicalJson.MaxDepth), CanonicalJson.Canonicalize(Nested(CanonicalJson.MaxDepth)));
        Assert.Throws<CanonicalJsonException>(() => CanonicalJson.Canonicalize(Nested(CanonicalJson.MaxDepth + 1)));
    }

    [Fact]
    public void GrokP0_an_exact_binary64_integer_canonicalizes()
        => Assert.Equal("[9007199254740992]", CanonicalJson.Canonicalize("[9007199254740992]"));

    // 9007199254740993 is not an exact binary64 value. Rounding it makes the canonical text
    // identical to 9007199254740992, so two different argument sets would hash equal.
    [Fact]
    public void GrokP0_a_non_representable_integer_is_refused()
        => Assert.Throws<CanonicalJsonException>(() => CanonicalJson.Canonicalize("[9007199254740993]"));
}

public class GrokP0BodyLimitTests : IAsyncLifetime
{
    private const int Limit = 1024;
    private const string Secret = "GROKP0SECRET";

    private WebApplication? _app;
    private HttpClient? _http;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddControllers().AddApplicationPart(typeof(GrokP0BoundedProbeController).Assembly);
        _app = builder.Build();
        _app.MapControllers();
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri(_app.Urls.First()), Timeout = TimeSpan.FromSeconds(5) };
    }

    public async Task DisposeAsync()
    {
        _http?.Dispose();
        if (_app is not null) await _app.DisposeAsync();
    }

    [Fact]
    public async Task GrokP0_a_body_at_the_exact_limit_reaches_the_action()
    {
        GrokP0BoundedProbeController.Clear();
        var json = Body(Limit);
        using var response = await _http!.PostAsync("/grok-p0-probe/bounded", Json(json));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(GrokP0BoundedProbeController.Saw(json));
    }

    [Fact]
    public async Task GrokP0_one_byte_over_the_limit_is_413_and_the_action_does_not_run()
    {
        GrokP0BoundedProbeController.Clear();
        var json = Body(Limit + 1);
        using var response = await _http!.PostAsync("/grok-p0-probe/bounded", Json(json));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Contains("payload_too_large", body);
        Assert.DoesNotContain(Secret, body);
        Assert.False(GrokP0BoundedProbeController.Saw(Secret));
    }

    [Fact]
    public async Task GrokP0_an_oversize_body_does_not_echo_its_secret_in_the_413()
    {
        GrokP0BoundedProbeController.Clear();
        var json = Body(Limit + 200);
        using var response = await _http!.PostAsync("/grok-p0-probe/bounded", Json(json));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.DoesNotContain(Secret, body);
        Assert.False(GrokP0BoundedProbeController.Saw(Secret));
    }

    private static string Body(int length)
    {
        var prefix = "{\"p\":\"" + Secret;
        const string suffix = "\"}";
        var pad = length - prefix.Length - suffix.Length;
        Assert.True(pad >= 0);
        return prefix + new string('a', pad) + suffix;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");
}

[ApiController]
[Route("grok-p0-probe")]
public sealed class GrokP0BoundedProbeController : ControllerBase
{
    private static readonly List<string> Seen = [];

    public static void Clear()
    {
        lock (Seen) Seen.Clear();
    }

    public static bool Saw(string marker)
    {
        lock (Seen) return Seen.Any(body => body.Contains(marker, StringComparison.Ordinal));
    }

    [HttpPost("bounded")]
    [BoundedRequestBody(1024)]
    public IActionResult Bounded([FromBody] JsonElement body)
    {
        lock (Seen) Seen.Add(body.GetRawText());
        return Ok(new { received = true });
    }
}
