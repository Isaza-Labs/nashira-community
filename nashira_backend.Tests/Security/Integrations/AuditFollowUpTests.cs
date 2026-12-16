using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Net;
using nashira_backend.Services.Workflow;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;

namespace nashira_backend.Tests.Security.Integrations;

// Follow-ups from the security review of the Hybrid P0/P1 work: one test (or a few) per finding, each named for
// what it holds.
public class AuditFollowUpTests
{
    // ── A1: a triggered run that executes content someone else wrote acts for others ──

    private static async Task<(Data.Db.AppDbContext Db, Guid Owner)> WithUsersAsync(params (Guid Id, string Role)[] users)
    {
        var db = Kit.NewDb();
        foreach (var (id, role) in users)
            db.Users.Add(new User { UserId = id, Username = $"u-{id:N}"[..12], Role = role, IsActive = true });
        await db.SaveChangesAsync();
        return (db, users[0].Id);
    }

    [Fact]
    public async Task A_run_reaching_content_another_user_wrote_acts_for_others_and_one_with_its_own_content_does_not()
    {
        var admin = Guid.NewGuid();
        var operatorId = Guid.NewGuid();
        var (db, _) = await WithUsersAsync((admin, "admin"), (operatorId, "operator"));
        await using var _db = db;

        var own = new MutableCurrentUser();
        own.Bind(admin, "admin", ["admin"]);
        var ownRun = new RunAuthority(db, own, NullLogger<RunAuthority>.Instance);
        ownRun.Arm();
        await ownRun.ApplyAuthorAsync(admin, "workflow:own", default);
        Assert.False(own.ActsForOthers);

        var borrowed = new MutableCurrentUser();
        borrowed.Bind(admin, "admin", ["admin"]);
        var borrowedRun = new RunAuthority(db, borrowed, NullLogger<RunAuthority>.Instance);
        borrowedRun.Arm();
        await borrowedRun.ApplyAuthorAsync(operatorId, "snippet:edited", default);
        Assert.True(borrowed.ActsForOthers);
        Assert.Equal(admin, borrowed.UserId);
        // The role is lowered as before, and stays lowered when a later row is the bound user's own.
        await borrowedRun.ApplyAuthorAsync(admin, "workflow:own", default);
        Assert.True(borrowed.ActsForOthers);
        Assert.Equal(["operator"], borrowed.Roles);
    }

    [Fact]
    public async Task A_run_acting_for_others_sees_no_owner_only_connection_of_the_bound_user_and_no_personal_grant()
    {
        var owner = Guid.NewGuid();
        await using var db = Kit.NewDb();
        var mine = new Integration
        {
            IntegrationId = Guid.NewGuid(), Name = "mine", Slug = "mine", Type = "rest", BaseUrl = "https://api.example.test",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = owner, Visibility = ConnectionVisibility.OwnerOnly,
        };
        var server = new McpServer
        {
            McpServerId = Guid.NewGuid(), Name = "mine", Url = "https://mcp.example.test/mcp", IsActive = true, Enabled = true,
            Origin = ConnectionOrigin.Hub, OwnerUserId = owner, Visibility = ConnectionVisibility.OwnerOnly,
        };
        db.Integrations.Add(mine);
        db.McpServers.Add(server);
        await db.SaveChangesAsync();

        var self = new MutableCurrentUser();
        self.Bind(owner, "owner", ["admin"]);
        Assert.Single(await db.Integrations.VisibleTo(self).ToListAsync());
        Assert.Single(await db.McpServers.VisibleTo(self).ToListAsync());
        Assert.False(await db.IntegrationHiddenFromAsync(mine.IntegrationId, self, default));

        self.MarkActingForOthers();
        Assert.Empty(await db.Integrations.VisibleTo(self).ToListAsync());
        Assert.Empty(await db.McpServers.VisibleTo(self).ToListAsync());
        Assert.True(await db.IntegrationHiddenFromAsync(mine.IntegrationId, self, default));
        Assert.True(server.HiddenFrom(self));
        Assert.Null(ConnectionAccess.OwnerIdentity(self));
    }

    // ── A2: the approval card shows the whole call ──

    [Theory]
    [InlineData("author")]
    [InlineData("keywords")]
    [InlineData("bypass")]
    [InlineData("private_repo")]
    [InlineData("auth_note")]
    [InlineData("sort_key")]
    [InlineData("issue_key")]
    public void Keys_that_only_contain_a_secret_word_are_shown(string key)
    {
        var preview = ArgsPreview.For(JsonSerializer.SerializeToElement(new Dictionary<string, string> { [key] = "visible-value" }));
        Assert.Contains("visible-value", preview);
    }

    [Theory]
    [InlineData("password")]
    [InlineData("userPw")]
    [InlineData("password1")]
    [InlineData("api_key")]
    [InlineData("x-api-key")]
    [InlineData("apiKey")]
    [InlineData("client_secret")]
    [InlineData("session_id")]
    [InlineData("private_key")]
    [InlineData("key")]
    [InlineData("auth_token")]
    public void Secret_keys_are_hidden(string key)
    {
        var preview = ArgsPreview.For(JsonSerializer.SerializeToElement(new Dictionary<string, string> { [key] = "v-HIDDEN-42" }));
        Assert.DoesNotContain("HIDDEN", preview);
        Assert.Contains(ArgsPreview.Redacted, preview);
    }

    [Fact]
    public void Arguments_too_large_to_show_in_full_are_not_approvable_and_a_short_preview_is_whole()
    {
        var fields = Enumerable.Range(0, 1500).ToDictionary(i => $"field{i:D4}", i => $"ordinary value {i}");
        fields["to"] = "someone@example.test";
        Assert.False(ArgsPreview.TryForApproval(JsonSerializer.SerializeToElement(fields), out _));

        var small = JsonSerializer.SerializeToElement(new { body = new string('a', 3000), to = "someone@example.test" });
        Assert.True(ArgsPreview.TryForApproval(small, out var whole));
        Assert.Contains("someone@example.test", whole);
    }

    [Fact]
    public void The_informational_preview_is_never_cut_through_a_surrogate_pair()
    {
        // {"t":" is 6 characters: the pair straddles the cut when the text before it is MaxInformationalChars - 7 long.
        var text = new string('a', ArgsPreview.MaxInformationalChars - 7) + "\U0001F600" + new string('b', 50);
        var preview = ArgsPreview.For(JsonSerializer.SerializeToElement(new { t = text }));
        var body = preview.TrimEnd('…');
        Assert.False(char.IsHighSurrogate(body[^1]));
    }

    [Fact]
    public async Task A_call_whose_preview_cannot_be_shown_in_full_is_refused_with_its_own_code()
    {
        Assert.Contains(ToolCallRefusal.ApprovalPreviewTooLarge, ToolCallRefusal.HostCodes);
        Assert.DoesNotContain("argument", ToolCallRefusal.Message(ToolCallRefusal.ApprovalPreviewTooLarge).Replace("arguments", ""));
        await Task.CompletedTask;
    }

    // ── M2: OAuth discovery ──

    [Theory]
    [InlineData("https://as.example.test/token", true)]
    [InlineData("http://as.example.test/token", false)]
    [InlineData("http://mcp.example.test:8080/token", true)] // the configured server's own origin
    [InlineData("http://mcp.example.test:9090/token", false)]
    [InlineData("https://user:pw@as.example.test/token", false)]
    [InlineData("not a url", false)]
    public void Discovered_endpoints_must_be_https_or_on_the_servers_own_origin(string url, bool allowed) =>
        Assert.Equal(allowed, McpOAuthService.DiscoveredEndpointAllowed(url, new Uri("http://mcp.example.test:8080/mcp")));

    private sealed class NoHttp : IHttpClientFactory
    {
        public int Created;
        public HttpClient CreateClient(string name)
        {
            Created++;
            throw new InvalidOperationException("nothing may be sent");
        }
    }

    [Fact]
    public async Task A_configured_client_secret_is_never_sent_to_a_discovered_token_endpoint()
    {
        var http = new NoHttp();
        var oauth = new McpOAuthService(http, new RedirectRefusalMappingTests.AllowAllGuard(), NullLogger<McpOAuthService>.Instance);
        var server = new McpServer { McpServerId = Guid.NewGuid(), Name = "srv", Url = "https://mcp.example.test/mcp" };

        var error = await Assert.ThrowsAsync<McpOAuthFailedException>(() => oauth.ResolveMetadataAsync(server,
            new McpAuthConfig { ClientId = "cid", ClientSecret = "configured-secret" }, default));

        Assert.Contains("token_url", error.Message);
        Assert.Equal(0, http.Created);
    }

    // ── M3: response size ──

    private sealed class Answer(HttpContent content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }

    private sealed class Unsized(byte[] data) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(data).AsTask();
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    private static HttpClient Capped(HttpContent content, long max) =>
        new(new ResponseSizeLimitHandler(max) { InnerHandler = new Answer(content) });

    [Fact]
    public async Task A_declared_length_over_the_cap_is_refused_before_the_body_is_read()
    {
        using var http = Capped(new ByteArrayContent(new byte[2048]), 1024);
        await Assert.ThrowsAsync<ResponseTooLargeException>(() => http.GetAsync("https://example.test/", HttpCompletionOption.ResponseHeadersRead));
    }

    [Fact]
    public async Task An_unsized_body_over_the_cap_is_refused_as_it_is_read_and_a_bounded_read_under_it_is_not()
    {
        using (var http = Capped(new Unsized(new byte[4096]), 1024))
        {
            var response = await http.GetAsync("https://example.test/", HttpCompletionOption.ResponseHeadersRead);
            await Assert.ThrowsAsync<ResponseTooLargeException>(() => response.Content.ReadAsStringAsync());
        }
        using (var http = Capped(new Unsized(new byte[4096]), 1024))
        {
            var response = await http.GetAsync("https://example.test/", HttpCompletionOption.ResponseHeadersRead);
            await using var stream = await response.Content.ReadAsStreamAsync();
            var buffer = new byte[512];
            Assert.Equal(512, await stream.ReadAtLeastAsync(buffer, 512));
        }
        using (var http = Capped(new Unsized(Encoding.UTF8.GetBytes("small")), 1024))
            Assert.Equal("small", await http.GetStringAsync("https://example.test/"));
    }

    [Fact]
    public async Task Asking_the_capped_content_for_its_length_answers_without_recursing()
    {
        using (var http = Capped(new Unsized(new byte[16]), 1024))
        {
            var response = await http.GetAsync("https://example.test/", HttpCompletionOption.ResponseHeadersRead);
            Assert.Null(response.Content.Headers.ContentLength);
        }
        using (var http = Capped(new ByteArrayContent(new byte[16]), 1024))
        {
            var response = await http.GetAsync("https://example.test/", HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(16, response.Content.Headers.ContentLength);
        }
    }

    // ── M4: opaque tokens under key- or token-named fields ──

    [Fact]
    public void An_opaque_token_under_a_key_named_field_is_redacted_and_ordinary_keys_and_cursors_are_not()
    {
        var hex = string.Concat(Enumerable.Repeat("0123456789abcdef", 3))[..40];
        var result = ResultScreening.Sanitize(JsonSerializer.SerializeToElement(new
        {
            key = hex,
            api_token = Guid.NewGuid().ToString(),
            issue = new { key = "PROJ-1" },
            next_page_token = hex,
            jwt = "short",
        })).GetRawText();

        Assert.DoesNotContain(hex + "\",\"api", result);
        Assert.Contains("PROJ-1", result);
        Assert.Contains("\"next_page_token\":\"" + hex + "\"", result);
        Assert.DoesNotContain("short", result);
    }

    [Fact]
    public void Non_ascii_text_reaches_the_model_as_written()
    {
        var result = ResultScreening.Sanitize(JsonSerializer.SerializeToElement(new { name = "Señal ñandú 東京" })).GetRawText();
        Assert.Contains("Señal ñandú 東京", result);
    }

    // ── M5: the caller's own server wins over a shared one with its name ──

    [Fact]
    public async Task Own_server_wins_over_a_shared_one_with_its_name()
    {
        var me = Kit.NewUser();
        await using var db = Kit.NewDb();
        var shared = new McpServer
        {
            McpServerId = Guid.NewGuid(), Name = "Splunk", Url = "https://a.example.test/mcp", IsActive = true, Enabled = true,
            Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(), Visibility = ConnectionVisibility.Shared,
        };
        var own = new McpServer
        {
            McpServerId = Guid.NewGuid(), Name = "Splunk", Url = "https://b.example.test/mcp", IsActive = true, Enabled = true,
            Origin = ConnectionOrigin.Hub, OwnerUserId = me.UserId, Visibility = ConnectionVisibility.OwnerOnly,
        };
        db.McpServers.AddRange(shared, own);
        await db.SaveChangesAsync();

        var lookup = await ConnectionVisibilityFilters.LookupMcpServerAsync(db, me, "Splunk", default);
        Assert.False(lookup.Ambiguous);
        Assert.Equal(own.McpServerId, lookup.Server?.McpServerId);

        // Anyone else sees only the shared one.
        var other = await ConnectionVisibilityFilters.LookupMcpServerAsync(db, Kit.NewUser(), "Splunk", default);
        Assert.Equal(shared.McpServerId, other.Server?.McpServerId);
    }

    // ── B4: transport failures are described without the destination ──

    [Fact]
    public void A_transport_failure_is_described_without_its_host_or_port()
    {
        var ex = new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused (10.0.0.5:5432)");
        var text = TransportFailure.Describe(ex);
        Assert.DoesNotContain("10.0.0.5", text);
        Assert.DoesNotContain("5432", text);
        Assert.Equal("could not connect to the remote server", text);
    }

    // ── B6: a stored-secret reference never reaches a hub call ──

    [Theory]
    [InlineData("${secret:prod-db}")]
    [InlineData("prefix ${SECRET:x} suffix")]
    [InlineData("$​{secret:x}")]
    public void A_secret_reference_in_hub_arguments_is_refused(string value)
    {
        var verdict = ArgScreening.Check(JsonSerializer.SerializeToElement(new { q = value }), null, ToolRiskTier.Read, "api.example.test");
        Assert.True(verdict.Refuse);
    }

    // ── B9: tool names with format characters cannot be inspected (so never granted or run) ──

    [Theory]
    [InlineData("delete​vm")]
    [InlineData("list‮vms")]
    public void A_tool_name_with_format_characters_is_not_inspectable(string name)
    {
        ToolManifests.ToolSha256(name, "d", "{}", out var canonical);
        Assert.False(canonical);
        ToolManifests.ToolSha256("list_vms", "d", "{}", out var plain);
        Assert.True(plain);
    }
}
