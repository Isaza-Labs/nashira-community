using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Security;

namespace nashira_backend.Tests.Security.Integrations;

// The OAuth start hands the browser a URL built from the authorization endpoint, and the admin page
// assigns it to window.location.href. The endpoint comes from the configured auth or from discovery
// metadata the server chooses, so a javascript:, data: or vbscript: value (in any case, behind
// whitespace or control characters), a relative or scheme-relative value, plain http, or https with
// user information is refused from either source, before anything is registered or stored. The
// refusal is fixed text with its own code, and neither it nor the log line repeats the value. A
// valid https endpoint still works, and the URL is built from the checked URI.
public class AuthorizationEndpointTests
{
    private sealed class PlainProtector : ISecretProtector
    {
        public byte[]? Encrypt(string? plaintext) => plaintext is null ? null : Encoding.UTF8.GetBytes(plaintext);
        public string? Decrypt(byte[]? ciphertext) => ciphertext is null ? null : Encoding.UTF8.GetString(ciphertext);
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("no request is expected");
    }

    private static readonly PlainProtector Crypto = new();

    // Every value carries "evil" or "alert" (or user information), so a test can tell it was not repeated.
    public static TheoryData<string> Refused() => new()
    {
        "javascript:alert(document.domain)//",
        "JAVASCRIPT:alert(1)//",
        "JavaScript:alert(1)",
        "data:text/html,<script>alert(1)</script>",
        "vbscript:msgbox(\"evil\")",
        "/evil/authorize",
        "evil/authorize",
        "//evil.example/authorize",
        "http://evil.example/authorize",
        "http://127.0.0.1/evil/authorize",
        "https://user:secretpw@evil.example/authorize",
        "https://user@evil.example/authorize",
        " javascript:alert(1)//",
        "\tjavascript:alert(1)//",
        "\n javascript:alert(1)//",
        "java\tscript:alert(1)//",
        "java\nscript:alert(1)//",
        "\u0001javascript:alert(1)//",
        "\u00a0https://evil.example/authorize",
        "https://evil.example/authorize\u0000",
        "https://evil.example/authorize\u0085",
        "https://evil.example/auth orize",
        "https:\\\\evil.example\\authorize",
        "https://evil.example\\authorize",
        "https://good.example\\@evil.example/authorize",
        "https://evil.example/authorize\\x",
        "https://evil.example/authorize?alert=a\\b",
        "https://@evil.example/authorize",
        "https://evil.example/authorize\u007f",
        "https://evil.example/authorize\u0080",
        "https:evil.example/authorize",
        "https:/evil.example/authorize",
        "https:///evil.example/authorize",
        "https://evil.example/authorize#alert",
        "https://",
    };

    private static readonly string[] ValueMarkers = ["evil", "alert", "secretpw", "user@", "script", "msgbox"];

    private static AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"authz-endpoint-{Guid.NewGuid()}").Options);

    private static (McpOAuthFlowService Flow, AppDbContext Db, Guid Id, RedirectTargetRefusalTests.CapturingLogger<McpOAuthFlowService> Log)
        Setup(McpAuthConfig auth, IMcpOAuthService oauth)
    {
        var db = NewDb();
        var id = Guid.NewGuid();
        db.McpServers.Add(new McpServer
        {
            McpServerId = id, Name = "srv", Url = "https://mcp.example.com", AuthType = McpServer.AuthOAuthAuthorizationCode,
            Enabled = true, IsActive = true, Status = Integration.StatusHealthy,
            AuthConfigEncrypted = McpAuthConfigCodec.Encrypt(auth, Crypto),
        });
        db.SaveChanges();
        var log = new RedirectTargetRefusalTests.CapturingLogger<McpOAuthFlowService>();
        var flow = new McpOAuthFlowService(db, oauth, Crypto, new EphemeralDataProtectionProvider(), new ConfigurationBuilder().Build(), log);
        return (flow, db, id, log);
    }

    private static async Task AssertRefusedAsync(McpOAuthStartResult result, AppDbContext db, string log, McpAuthConfig before)
    {
        Assert.Null(result.AuthorizationUrl);
        Assert.Equal(AuthorizationEndpointPolicy.RefusedCode, result.ErrorCode);
        Assert.Equal(AuthorizationEndpointPolicy.RefusedMessage, result.Error);
        foreach (var marker in ValueMarkers)
        {
            Assert.DoesNotContain(marker, result.Error!, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(marker, log, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Contains("mcp.oauth.start_authorization_endpoint_refused", log);

        // Nothing was stored: no verifier, no nonce, the status kept.
        var row = await db.McpServers.AsNoTracking().SingleAsync();
        Assert.Equal(Integration.StatusHealthy, row.Status);
        var stored = McpAuthConfigCodec.Decrypt(row.AuthConfigEncrypted, Crypto);
        Assert.Null(stored.CodeVerifier);
        Assert.Null(stored.StateNonce);
        Assert.Equal(before.ClientId, stored.ClientId);
    }

    // Discovery metadata (what the server chooses) carries the value.
    [Theory]
    [MemberData(nameof(Refused))]
    public async Task A_discovered_authorization_endpoint_that_is_not_plain_https_is_refused(string endpoint)
    {
        var auth = new McpAuthConfig { ClientId = "cid" };
        var oauth = new StubMcpOAuthService { Metadata = new McpOAuthMetadata(endpoint, "https://as.example/token", null, null) };
        var (flow, db, id, log) = Setup(auth, oauth);
        await using var _ = db;

        var result = await flow.StartAsync(id, OAuthInitiator.AdminId, "https://backend.example/cb");

        await AssertRefusedAsync(result, db, log.Text, auth);
    }

    // The configured auth carries the value, through the real OAuth service (token_url configured, so no
    // discovery and no request).
    [Theory]
    [MemberData(nameof(Refused))]
    public async Task A_configured_authorization_endpoint_that_is_not_plain_https_is_refused(string endpoint)
    {
        var auth = new McpAuthConfig { ClientId = "cid", TokenUrl = "https://as.example/token", AuthorizationEndpoint = endpoint };
        var oauth = new McpOAuthService(new NoHttp(), new PermissiveGuard(), NullLogger<McpOAuthService>.Instance);
        var (flow, db, id, log) = Setup(auth, oauth);
        await using var _ = db;

        var result = await flow.StartAsync(id, OAuthInitiator.AdminId, "https://backend.example/cb");

        await AssertRefusedAsync(result, db, log.Text, auth);
    }

    // A bad configured value cannot hide behind a good discovered one: the merge would keep it.
    [Theory]
    [InlineData("javascript:alert(1)//")]
    [InlineData("http://evil.example/authorize")]
    public async Task A_bad_configured_endpoint_is_refused_even_when_discovery_offers_a_good_one(string configured)
    {
        var auth = new McpAuthConfig { ClientId = "cid", AuthorizationEndpoint = configured };
        var oauth = new StubMcpOAuthService { Metadata = new McpOAuthMetadata("https://as.example/authorize", "https://as.example/token", null, null) };
        var (flow, db, id, log) = Setup(auth, oauth);
        await using var _ = db;

        var result = await flow.StartAsync(id, OAuthInitiator.AdminId, "https://backend.example/cb");

        await AssertRefusedAsync(result, db, log.Text, auth);
    }

    // A refused endpoint stops the start before dynamic client registration.
    [Fact]
    public async Task A_refused_endpoint_registers_no_client()
    {
        var auth = new McpAuthConfig();
        var oauth = new StubMcpOAuthService
        {
            Metadata = new McpOAuthMetadata("javascript:alert(1)//", "https://as.example/token", "https://as.example/register", null),
        };
        var (flow, db, id, log) = Setup(auth, oauth);
        await using var _ = db;

        var result = await flow.StartAsync(id, OAuthInitiator.AdminId, "https://backend.example/cb");

        await AssertRefusedAsync(result, db, log.Text, auth);
        Assert.Equal(0, oauth.RegisterCalls);
        Assert.Null(McpAuthConfigCodec.Decrypt((await db.McpServers.AsNoTracking().SingleAsync()).AuthConfigEncrypted, Crypto).ClientId);
    }

    [Theory]
    [InlineData("https://as.example/authorize", "https://as.example/authorize?response_type=code&")]
    [InlineData("https://as.example/authorize?tenant=t1", "https://as.example/authorize?tenant=t1&response_type=code&")]
    [InlineData("HTTPS://AS.Example:8443/authorize", "https://as.example:8443/authorize?response_type=code&")]
    public async Task A_valid_https_endpoint_still_starts_the_flow_with_the_checked_url(string endpoint, string expectedPrefix)
    {
        var auth = new McpAuthConfig { ClientId = "cid" };
        var oauth = new StubMcpOAuthService { Metadata = new McpOAuthMetadata(endpoint, "https://as.example/token", null, null) };
        var (flow, db, id, _) = Setup(auth, oauth);
        await using var __ = db;

        var result = await flow.StartAsync(id, OAuthInitiator.AdminId, "https://backend.example/cb");

        Assert.Null(result.Error);
        Assert.StartsWith(expectedPrefix, result.AuthorizationUrl);
        Assert.Equal("cid", Regex.Match(result.AuthorizationUrl!, "[?&]client_id=([^&]+)").Groups[1].Value);
        Assert.Equal(McpServer.StatusNeedsAuthorization, (await db.McpServers.AsNoTracking().SingleAsync()).Status);
    }
}
