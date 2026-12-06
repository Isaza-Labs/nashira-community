using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Ai.Tools.Handlers;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Inventory;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Net;
using nashira_backend.Services.Notifications;
using nashira_backend.Services.Security;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Handlers;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Mapping = nashira_backend.Tests.RedirectRefusalMappingTests;

namespace nashira_backend.Tests.Security.Integrations;

// Hybrid P0, fix round 1.
//
// Item 8 (Gemini SF-3): a refusal by the pinned transport is final. Every caller that used to treat
// it as a transient transport error (and retry it) now reports egress_refused once, without retry,
// with fixed text. The refusals here are real: the real pinned clients, a resolver that answers with
// loopback, and the transport's own wrapping. Each attempt is one lookup, so the resolver's call
// count is the number of attempts.
//
// Item 10 (Codex should-fix 2): each caller asks for the client that matches its own network policy
// flag, "name" or "name+private", for both values of the flag. A recording factory sits in front of
// the real one.
public class EgressRefusalHandlingAndPolicySelectionTests
{
    // ── doubles ────────────────────────────────────────────────────────────

    // The real guarded transport, every lookup answered with loopback (always refused), names and
    // request URIs recorded. Each client is built exactly as AddGuardedHttpClients builds it (the
    // pinned handler for the policy the name selects, behind the redirect handler), with a
    // recording handler in front.
    private sealed class RefusingClients : IHttpClientFactory, IDisposable
    {
        private readonly ServiceProvider _provider;
        public ScriptedResolver Resolver { get; } = new([IPAddress.Loopback]);
        public List<string> Names { get; } = [];
        public List<Uri> Requests { get; } = [];   // every request any client was asked to send
        public int Attempts => Resolver.Calls;

        public RefusingClients() => _provider = EgressTestKit.Provider(Resolver, new ForwardingConnector(1));

        public HttpClient CreateClient(string name)
        {
            lock (Names) Names.Add(name);
            var policy = name.EndsWith(EgressClients.PrivateSuffix, StringComparison.Ordinal) ? EgressPolicy.Private : EgressPolicy.Public;
            var pinned = GuardedHttpClients.CreatePinnedHandler(_provider, policy, insecure: name.Contains("insecure", StringComparison.Ordinal));
            var redirect = new RejectRedirectHandler(_provider.GetRequiredService<IUrlGuard>()) { InnerHandler = pinned };
            return new HttpClient(new Recording(Requests) { InnerHandler = redirect });
        }

        public void Dispose() => _provider.Dispose();

        private sealed class Recording(List<Uri> requests) : DelegatingHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                lock (requests) requests.Add(request.RequestUri!);
                return base.SendAsync(request, ct);
            }
        }
    }

    // Records names and answers 200 with a small JSON body (a token response where one is expected).
    private sealed class RecordingClients : IHttpClientFactory
    {
        public List<string> Names { get; } = [];
        public HttpClient CreateClient(string name)
        {
            lock (Names) Names.Add(name);
            return new HttpClient(new Ok());
        }

        private sealed class Ok : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"at","token_type":"Bearer","expires_in":3600,"results":[],"next":null}""",
                        Encoding.UTF8, "application/json"),
                });
        }
    }

    private static AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"egress-final-{Guid.NewGuid()}").Options);

    private static void AssertFinal(SnippetResult result)
    {
        Assert.False(result.Success);
        Assert.Equal(EgressRefusedException.Code, result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.DoesNotContain("127.0.0.1", result.Error);
    }

    private static async Task<(AppDbContext Db, Guid IntegrationId)> IntegrationWithAction(bool allowPrivate, bool verifySsl = true)
    {
        var db = NewDb();
        var integrationId = Guid.NewGuid();
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = integrationId, Name = "example-api", Slug = "example-api", Type = "generic",
            BaseUrl = "https://api.example.test", AllowPrivateNetwork = allowPrivate, VerifySsl = verifySsl, IsActive = true, Enabled = true,
        });
        db.IntegrationActions.Add(new IntegrationAction
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = integrationId, OperationId = "get_status",
            Name = "get-status", Method = "GET", Path = "/status", ReadOnly = true,
        });
        await db.SaveChangesAsync();
        return (db, integrationId);
    }

    // ── item 8: refusals are final ─────────────────────────────────────────

    [Fact]
    public async Task Rest_call_raw_form_reports_a_refusal_once_without_retry()
    {
        using var clients = new RefusingClients();
        var handler = new RestCallSnippetHandler(new Mapping.UnusedExecutor(), new Mapping.AllowAllGuard(), new Mapping.PassthroughSecrets(), clients);

        var result = await handler.ExecuteAsync(
            Mapping.Request(Snippet.TypeRestCall, new { url = "https://api.example.test/status", method = "GET" }), default);

        AssertFinal(result);
        Assert.Equal(1, clients.Attempts);
    }

    [Fact]
    public async Task Rest_call_catalogued_form_and_the_chat_tool_report_a_refusal_as_final()
    {
        using var db = Mapping.NewDb();
        using var clients = new RefusingClients();
        var executor = await Mapping.NewExecutorAsync(db, clients);
        // A host name, so the pinned resolver (which answers loopback) is consulted.
        (await db.AiApiSpecs.SingleAsync()).BaseUrl = "https://api.example.test";
        await db.SaveChangesAsync();

        var step = await new RestCallSnippetHandler(executor, new Mapping.AllowAllGuard(), new Mapping.PassthroughSecrets(), clients)
            .ExecuteAsync(Mapping.Request(Snippet.TypeRestCall, new { operation_id = "get_status" }), default);
        AssertFinal(step);

        var tool = await new ExecuteOperationHandler(executor).ExecuteAsync(
            JsonSerializer.SerializeToElement(new { operation_id = "get_status" }), default);
        Assert.Equal(EgressRefusedException.Code, tool.GetProperty("error_code").GetString());

        Assert.Equal(2, clients.Attempts); // one per call, no retry inside either
    }

    [Fact]
    public async Task An_integration_action_reports_a_refusal_once_without_retry()
    {
        var (db, _) = await IntegrationWithAction(allowPrivate: false);
        await using var _db = db;
        using var clients = new RefusingClients();
        var handler = new IntegrationActionSnippetHandler(
            db, new Mapping.NoAuth(), new Mapping.PassthroughSecrets(), new Mapping.AllowAllGuard(), clients,
            NullLogger<IntegrationActionSnippetHandler>.Instance);

        var result = await handler.ExecuteAsync(
            Mapping.Request(Snippet.TypeIntegrationAction, new { integration = "example-api", action = "get_status" }), default);

        AssertFinal(result);
        Assert.Equal(1, clients.Attempts);
    }

    // Fix round 2 (Gemini NEW-7): a refusal at the AUTH stage (the integration's OAuth token request,
    // before the API is called) is final too, in the REST executor and in integration actions.
    private sealed class RefusingAuth : IIntegrationAuthApplier
    {
        public int Calls;
        public Task ApplyAsync(HttpRequestMessage request, IntegrationEntity integration, CancellationToken ct)
        {
            Calls++;
            throw new HttpRequestException("token request failed (token-host.example.test:443)", new EgressRefusedException("loopback"));
        }
    }

    [Fact]
    public async Task An_auth_stage_refusal_in_the_rest_executor_is_final()
    {
        await using var db = NewDb();
        var integrationId = Guid.NewGuid();
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = integrationId, Name = "example-api", Slug = "example-api", Type = "generic",
            BaseUrl = "https://api.example.test", IsActive = true, Enabled = true,
        });
        db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "example-api", Content = "openapi: 3.0.0", OperationCount = 1,
            BaseUrl = null, IntegrationId = integrationId, AuthType = "none", IsActive = true,
        });
        await db.SaveChangesAsync();
        using var clients = new RefusingClients();
        var auth = new RefusingAuth();
        var executor = new RestOperationExecutor(db, new Mapping.OneOperationIndex(), new Mapping.PassthroughSecrets(),
            new Mapping.AllowAllGuard(), new HardeningTestUser(), clients, auth, new ConfigurationBuilder().Build(),
            NullLogger<RestOperationExecutor>.Instance);

        var empty = JsonSerializer.SerializeToElement(new { });
        var result = await executor.ExecuteAsync("get_status", empty, empty, default, CancellationToken.None);

        Assert.Equal(EgressRefusedException.Code, result.ErrorCode);
        Assert.DoesNotContain("token-host", result.Error);
        Assert.Equal(1, auth.Calls);
        Assert.Equal(0, clients.Attempts); // the API was never called
    }

    [Fact]
    public async Task An_auth_stage_refusal_in_an_integration_action_is_final()
    {
        var (db, _) = await IntegrationWithAction(allowPrivate: false);
        await using var _db = db;
        using var clients = new RefusingClients();
        var auth = new RefusingAuth();
        var handler = new IntegrationActionSnippetHandler(
            db, auth, new Mapping.PassthroughSecrets(), new Mapping.AllowAllGuard(), clients,
            NullLogger<IntegrationActionSnippetHandler>.Instance);

        var result = await handler.ExecuteAsync(
            Mapping.Request(Snippet.TypeIntegrationAction, new { integration = "example-api", action = "get_status" }), default);

        AssertFinal(result);
        Assert.DoesNotContain("token-host", result.Error);
        Assert.Equal(1, auth.Calls);
        Assert.Equal(0, clients.Attempts);
    }

    [Fact]
    public async Task A_notification_refusal_is_one_attempt_not_three()
    {
        await using var db = NewDb();
        var protector = new PlainProtector();
        var channelId = Guid.NewGuid();
        db.NotificationChannels.Add(new NotificationChannel
        {
            NotificationChannelId = channelId, Name = "example-channel", Slug = "example-channel",
            Kind = NotificationChannel.KindWebhook, WebhookUrlEncrypted = protector.Encrypt("https://hooks.example.test/secret-token"),
            Enabled = true,
        });
        await db.SaveChangesAsync();
        using var clients = new RefusingClients();
        var dispatcher = new NotificationDispatcher(db, protector, new Mapping.AllowAllGuard(), clients, NullLogger<NotificationDispatcher>.Instance);

        var result = await dispatcher.SendAsync(channelId, "hello", null, default);

        Assert.False(result.Success);
        Assert.Equal(1, clients.Attempts);
        Assert.Equal(EgressRefusedException.FinalMessage, result.Error);
        Assert.DoesNotContain("secret-token", result.Error);
    }

    [Fact]
    public async Task A_netbox_sync_refusal_is_a_validation_error_with_the_code()
    {
        await using var db = NewDb();
        using var clients = new RefusingClients();
        var service = new NetBoxSyncService(db, new HardeningTestUser(), new Mapping.PassthroughSecrets(), new Mapping.AllowAllGuard(), clients,
            NullLogger<NetBoxSyncService>.Instance);

        var error = await Assert.ThrowsAsync<ValidationException>(() => service.SyncAsync(
            new InventorySource { Name = "example-netbox", BaseUrl = "https://netbox.example.test" }, dryRun: true, default));

        Assert.Equal(EgressRefusedException.Code, error.Code);
        Assert.Equal(1, clients.Attempts);
    }

    [Fact]
    public async Task An_mcp_step_and_the_mcp_chat_tool_report_a_refusal_as_final()
    {
        await using var db = NewDb();
        db.McpServers.Add(new McpServer { McpServerId = Guid.NewGuid(), Name = "srv", Url = "https://mcp.example.test/mcp", IsActive = true, Enabled = true });
        await db.SaveChangesAsync();
        var mcp = new RefusingMcp();

        var step = await new McpCallSnippetHandler(db, mcp).ExecuteAsync(
            Mapping.Request(Snippet.TypeMcpCall, new { server = "srv", tool = "t" }), default);
        AssertFinal(step);

        var tool = await new McpCallHandler(db, new HardeningTestUser(), mcp, NullLogger<McpCallHandler>.Instance).ExecuteAsync(
            JsonSerializer.SerializeToElement(new { server = "srv", tool = "t", arguments = new { } }), default);
        Assert.Equal(EgressRefusedException.Code, tool.GetProperty("error_code").GetString());
    }

    // The MCP SDK wraps transport failures; the refusal is found inside whatever wraps it.
    private sealed class RefusingMcp : IMcpServerService
    {
        public Task<McpSyncResult> SyncToolsAsync(Guid serverId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IntegrationHealthLike> CheckAsync(Guid serverId, CancellationToken ct) => throw new NotSupportedException();
        public Task<McpCallResult> CallAsync(Guid serverId, string toolName, JsonElement arguments, CancellationToken ct) =>
            throw new InvalidOperationException("transport failed",
                new HttpRequestException("send failed", new EgressRefusedException("loopback")));
    }

    // A refused token or metadata endpoint is not an expired grant. Fix round 2 (Codex #2, Gemini
    // NEW-2): exercised through the authorization-code REFRESH path (expired access token, refresh
    // token present), the real McpTokenService, McpOAuthService, McpConnectionFactory and McpClient,
    // and real refusals. Before the fix, a refused discovery probe became "could not discover", the
    // server was marked needs_authorization and the MCP request went out WITHOUT a bearer.
    [Theory]
    [InlineData(null)]                              // no token_url: discovery is refused
    [InlineData("https://as.example.test/token")]   // token_url set: the token endpoint is refused
    public async Task A_refused_oauth_endpoint_during_refresh_is_final_and_sends_no_mcp_request(string? tokenUrl)
    {
        var protector = new PlainProtector();
        await using var db = NewDb();
        var server = new McpServer
        {
            McpServerId = Guid.NewGuid(), Name = "srv", Url = "https://mcp.example.test/mcp", IsActive = true, Enabled = true,
            AuthType = McpServer.AuthOAuthAuthorizationCode, Status = IntegrationEntity.StatusHealthy,
            AuthConfigEncrypted = McpAuthConfigCodec.Encrypt(new McpAuthConfig
            {
                ClientId = "cid", TokenUrl = tokenUrl,
                AccessToken = "expired", RefreshToken = "refresh-token", ExpiresAt = DateTime.UtcNow.AddHours(-1),
            }, protector),
        };
        db.McpServers.Add(server);
        await db.SaveChangesAsync();
        using var clients = new RefusingClients();
        var scopes = new ServiceCollection().AddSingleton(db).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var oauth = new McpOAuthService(clients, new PermissiveGuard(), NullLogger<McpOAuthService>.Instance);
        var tokens = new McpTokenService(scopes, protector, new PermissiveGuard(), clients, oauth, NullLogger<McpTokenService>.Instance);
        var connections = new McpConnectionFactory(protector, new PermissiveGuard(), tokens, db, NullLogger<McpConnectionFactory>.Instance);
        var client = new McpClient(connections, clients, NullLoggerFactory.Instance, TimeSpan.FromSeconds(20));

        var error = await Record.ExceptionAsync(() => client.ListToolsAsync(server, default));

        Assert.NotNull(EgressRefusedException.Find(error));
        Assert.Equal(1, clients.Attempts);                                        // one probe or one token request, no retries
        Assert.DoesNotContain(clients.Requests, u => u.AbsolutePath == "/mcp");   // the MCP request was never sent
        Assert.Equal(IntegrationEntity.StatusHealthy, (await db.McpServers.AsNoTracking().SingleAsync()).Status);
        Assert.DoesNotContain("example.test", error!.Message);
    }

    // Fix round 3 (Codex final #2): the same, when the REAL URL guard denies the OAuth URL before any
    // request (its denial is an InvalidOperationException that names the host). The guard resolves
    // the MCP server's host to a public address and the denied host to loopback; the transport is a
    // recording fake that answers the first discovery probe with an authorization server on the
    // denied host.
    [Theory]
    [InlineData(null)]                               // discovery: the protected-resource metadata names a denied AS
    [InlineData("https://as-denied.test/token")]     // token_url on the denied host
    public async Task A_url_guard_denial_during_refresh_is_final_and_sends_no_mcp_request(string? tokenUrl)
    {
        var protector = new PlainProtector();
        await using var db = NewDb();
        var server = new McpServer
        {
            McpServerId = Guid.NewGuid(), Name = "srv", Url = "https://mcp.example.test/mcp", IsActive = true, Enabled = true,
            AuthType = McpServer.AuthOAuthAuthorizationCode, Status = IntegrationEntity.StatusHealthy,
            AuthConfigEncrypted = McpAuthConfigCodec.Encrypt(new McpAuthConfig
            {
                ClientId = "cid", TokenUrl = tokenUrl,
                AccessToken = "expired", RefreshToken = "refresh-token", ExpiresAt = DateTime.UtcNow.AddHours(-1),
            }, protector),
        };
        db.McpServers.Add(server);
        await db.SaveChangesAsync();

        var deniedLookups = 0;
        var guard = new UrlGuard(new ConfigurationBuilder().Build(), NullLogger<UrlGuard>.Instance, host =>
        {
            if (host == "as-denied.test") { Interlocked.Increment(ref deniedLookups); return [IPAddress.Loopback]; }
            return [EgressTestKit.PublicTestAddress];
        });
        var transport = new DiscoveryTransport();
        var http = new TransportClients(transport);
        var scopes = new ServiceCollection().AddSingleton(db).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var oauth = new McpOAuthService(http, guard, NullLogger<McpOAuthService>.Instance);
        var tokens = new McpTokenService(scopes, protector, guard, http, oauth, NullLogger<McpTokenService>.Instance);
        var connections = new McpConnectionFactory(protector, guard, tokens, db, NullLogger<McpConnectionFactory>.Instance);
        var client = new McpClient(connections, http, NullLoggerFactory.Instance, TimeSpan.FromSeconds(20));

        var error = await Record.ExceptionAsync(() => client.ListToolsAsync(server, default));

        Assert.Equal("loopback", EgressRefusedException.Find(error)?.Reason);           // the guard's reason category
        Assert.Equal(1, deniedLookups);                                              // one attempt at the denied host
        Assert.DoesNotContain(transport.Requests, u => u.Host == "as-denied.test");   // nothing was sent there
        Assert.DoesNotContain(transport.Requests, u => u.AbsolutePath == "/mcp");     // no MCP request at all
        Assert.Equal(tokenUrl is null ? 1 : 0, transport.Requests.Count);            // only the allowed discovery probe
        Assert.Equal(IntegrationEntity.StatusHealthy, (await db.McpServers.AsNoTracking().SingleAsync()).Status);
        Assert.DoesNotContain("as-denied", error!.ToString());
        Assert.DoesNotContain("example.test", error.Message);
    }

    // Answers the protected-resource probe with an authorization server on the denied host; anything
    // else would be a request that must not happen (it is recorded, and answered 500).
    private sealed class DiscoveryTransport : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Requests) Requests.Add(request.RequestUri!);
            if (request.RequestUri!.AbsolutePath == "/.well-known/oauth-protected-resource")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"authorization_servers":["https://as-denied.test"]}""", Encoding.UTF8, "application/json"),
                });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        }
    }

    private sealed class TransportClients(HttpMessageHandler transport) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(transport, disposeHandler: false);
    }

    // The MCP step and chat tool see that refusal as final too.
    [Fact]
    public async Task A_refused_discovery_reaches_the_mcp_step_as_final()
    {
        var protector = new PlainProtector();
        await using var db = NewDb();
        var serverId = Guid.NewGuid();
        db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = serverId, Name = "t", Enabled = true, IsActive = true, InputSchemaJson = "{}" });
        db.McpServers.Add(new McpServer
        {
            McpServerId = serverId, Name = "srv", Url = "https://mcp.example.test/mcp", IsActive = true, Enabled = true,
            AuthType = McpServer.AuthOAuthAuthorizationCode, Status = IntegrationEntity.StatusHealthy,
            AuthConfigEncrypted = McpAuthConfigCodec.Encrypt(new McpAuthConfig
            {
                ClientId = "cid", AccessToken = "expired", RefreshToken = "r", ExpiresAt = DateTime.UtcNow.AddHours(-1),
            }, protector),
        });
        await db.SaveChangesAsync();
        using var clients = new RefusingClients();
        var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        var oauth = new McpOAuthService(clients, new PermissiveGuard(), NullLogger<McpOAuthService>.Instance);
        var tokens = new McpTokenService(services.GetRequiredService<IServiceScopeFactory>(), protector, new PermissiveGuard(), clients, oauth,
            NullLogger<McpTokenService>.Instance);
        var connections = new McpConnectionFactory(protector, new PermissiveGuard(), tokens, db, NullLogger<McpConnectionFactory>.Instance);
        var mcp = new McpServerService(db, new McpClient(connections, clients, NullLoggerFactory.Instance), NullLogger<McpServerService>.Instance);

        var step = await new McpCallSnippetHandler(db, mcp).ExecuteAsync(
            Mapping.Request(Snippet.TypeMcpCall, new { server = "srv", tool = "t" }), default);

        Assert.False(step.Success);
        Assert.Equal(EgressRefusedException.Code, step.ErrorCode);
        Assert.False(step.Retryable);
        Assert.Equal(1, clients.Attempts);
        Assert.DoesNotContain(clients.Requests, u => u.AbsolutePath == "/mcp");
    }

    [Fact]
    public void The_finder_looks_through_aggregates_and_says_absent_only_when_it_searched_everything()
    {
        var refusal = new EgressRefusedException("loopback");
        Assert.Same(refusal, EgressRefusedException.Find(new AggregateException(new IOException("x"), new HttpRequestException("y", refusal))));
        Assert.Null(EgressRefusedException.Find(new HttpRequestException("plain")));
        Assert.Null(EgressRefusedException.Find(new AggregateException(Enumerable.Range(0, 10).Select(i => new IOException($"e{i}")))));

        Exception within = new IOException("leaf");
        for (var i = 0; i < EgressRefusedException.MaxSearchDepth - 1; i++) within = new InvalidOperationException("wrap", within);
        Assert.Null(EgressRefusedException.Find(within));      // fully searched within the depth bound: absent
    }

    // Fix round 2 (Codex #3): every limit, when it stops the search, fails closed: the answer is a
    // refusal with the incomplete reason, never "absent".
    [Fact]
    public void A_search_stopped_by_depth_fails_closed()
    {
        Exception deep = new IOException("leaf, no refusal");
        for (var i = 0; i < 20; i++) deep = new InvalidOperationException("wrap", deep);
        Assert.Equal(EgressRefusedException.IncompleteReason, EgressRefusedException.Find(deep)?.Reason);
    }

    [Fact]
    public void A_very_wide_aggregate_is_bounded_by_the_link_budget_and_fails_closed()
    {
        var wide = new AggregateException(Enumerable.Range(0, 100_000).Select(i => new IOException($"e{i}")));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = EgressRefusedException.Find(wide);
        Assert.Equal(EgressRefusedException.IncompleteReason, result?.Reason);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"took {clock.Elapsed}");
    }

    [Fact]
    public void Repeated_references_to_one_exception_are_bounded_by_links_not_by_distinct_nodes()
    {
        var same = new IOException("repeated");
        var repeated = new AggregateException(Enumerable.Repeat<Exception>(same, 10_000));
        Assert.Equal(EgressRefusedException.IncompleteReason, EgressRefusedException.Find(repeated)?.Reason);

        // A few repeats stay well inside the budget: fully searched, absent.
        Assert.Null(EgressRefusedException.Find(new AggregateException(Enumerable.Repeat<Exception>(same, 10))));
    }

    [Fact]
    public void A_search_stopped_by_the_node_budget_fails_closed()
    {
        // 80 distinct exceptions, each with one child, two levels: within the link budget, over the node budget.
        var many = new AggregateException(Enumerable.Range(0, 80).Select(i => new InvalidOperationException($"w{i}", new IOException($"e{i}"))));
        Assert.Equal(EgressRefusedException.IncompleteReason, EgressRefusedException.Find(many)?.Reason);
    }

    // The MCP handlers keep their existing answer for a graph that cannot be inspected
    // (failure_unclassified, also final); FindConclusive gives them only a refusal that is really there.
    [Fact]
    public void Find_conclusive_returns_only_a_refusal_present_in_the_graph()
    {
        var wide = new AggregateException(Enumerable.Range(0, 1000).Select(i => new IOException($"e{i}")));
        Assert.Null(EgressRefusedException.FindConclusive(wide));
        Assert.Equal(EgressRefusedException.IncompleteReason, EgressRefusedException.Find(wide)?.Reason);

        var real = new EgressRefusedException("loopback");
        Assert.Same(real, EgressRefusedException.FindConclusive(new HttpRequestException("x", real)));
        // A refusal raised elsewhere with the incomplete reason, found intact, is still a real refusal.
        var propagated = new EgressRefusedException(EgressRefusedException.IncompleteReason);
        Assert.Same(propagated, EgressRefusedException.FindConclusive(new HttpRequestException("x", propagated)));
    }

    // A caller sees an incomplete search as a final refusal: one attempt, egress_refused, not retryable.
    [Fact]
    public async Task A_caller_treats_an_incomplete_search_as_final()
    {
        var handler = new RestCallSnippetHandler(new Mapping.UnusedExecutor(), new Mapping.AllowAllGuard(), new Mapping.PassthroughSecrets(),
            new ThrowingClients(() => new HttpRequestException("send failed",
                new AggregateException(Enumerable.Range(0, 1000).Select(i => new IOException($"e{i}"))))));

        var result = await handler.ExecuteAsync(
            Mapping.Request(Snippet.TypeRestCall, new { url = "https://api.example.test/status", method = "GET" }), default);

        AssertFinal(result);
    }

    private sealed class ThrowingClients(Func<Exception> error) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Throwing(error));
        private sealed class Throwing(Func<Exception> error) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => throw error();
        }
    }

    // ── item 10: each caller selects the client its policy flag says ──────

    [Theory]
    [InlineData(false, "rest_call")]
    [InlineData(true, "rest_call+private")]
    public async Task NetBox_sync_selects_the_source_policy_client(bool allowPrivate, string expected)
    {
        await using var db = NewDb();
        var clients = new RecordingClients();
        var service = new NetBoxSyncService(db, new HardeningTestUser(), new Mapping.PassthroughSecrets(), new Mapping.AllowAllGuard(), clients,
            NullLogger<NetBoxSyncService>.Instance);

        await service.SyncAsync(new InventorySource
        {
            Name = "example-netbox", BaseUrl = "https://netbox.example.test", AllowPrivateNetwork = allowPrivate,
        }, dryRun: true, default);

        Assert.Equal([expected], clients.Names.Distinct());
    }

    [Theory]
    [InlineData(false, true, "rest_call")]
    [InlineData(true, true, "rest_call+private")]
    [InlineData(false, false, "rest_call_insecure")]
    [InlineData(true, false, "rest_call_insecure+private")]
    public async Task Rest_call_raw_form_selects_the_input_policy_client(bool allowPrivate, bool verifySsl, string expected)
    {
        var clients = new RecordingClients();
        var handler = new RestCallSnippetHandler(new Mapping.UnusedExecutor(), new Mapping.AllowAllGuard(), new Mapping.PassthroughSecrets(), clients);

        await handler.ExecuteAsync(Mapping.Request(Snippet.TypeRestCall, new
        {
            url = "https://api.example.test/status", method = "GET", allow_private_network = allowPrivate, verify_ssl = verifySsl,
        }), default);

        Assert.Equal([expected], clients.Names);
    }

    [Theory]
    [InlineData(false, true, "integration")]
    [InlineData(true, true, "integration+private")]
    [InlineData(true, false, "integration-insecure+private")]
    public async Task Integration_actions_and_health_checks_select_the_integration_policy_client(bool allowPrivate, bool verifySsl, string expected)
    {
        var (db, integrationId) = await IntegrationWithAction(allowPrivate, verifySsl);
        await using var _db = db;

        var actions = new RecordingClients();
        await new IntegrationActionSnippetHandler(
                db, new Mapping.NoAuth(), new Mapping.PassthroughSecrets(), new Mapping.AllowAllGuard(), actions,
                NullLogger<IntegrationActionSnippetHandler>.Instance)
            .ExecuteAsync(Mapping.Request(Snippet.TypeIntegrationAction, new { integration = "example-api", action = "get_status" }), default);
        Assert.Equal([expected], actions.Names);

        var checks = new RecordingClients();
        await new IntegrationHealthChecker(new Mapping.NoAuth(), new Mapping.PassthroughSecrets(), new Mapping.AllowAllGuard(), checks,
                NullLogger<IntegrationHealthChecker>.Instance)
            .CheckAsync(await db.Integrations.SingleAsync(i => i.IntegrationId == integrationId), default);
        Assert.Equal([expected], checks.Names);
    }

    [Theory]
    [InlineData(false, "integration")]
    [InlineData(true, "integration+private")]
    public async Task Integration_oauth_token_requests_select_the_integration_policy_client(bool allowPrivate, string expected)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ISecretResolver>(new Mapping.PassthroughSecrets());
        using var provider = services.BuildServiceProvider();
        var clients = new RecordingClients();
        var tokens = new IntegrationOAuthTokenService(
            provider.GetRequiredService<IServiceScopeFactory>(), new Mapping.AllowAllGuard(), clients,
            NullLogger<IntegrationOAuthTokenService>.Instance);
        var integration = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "example-api", Slug = "example-api", Type = "generic",
            BaseUrl = "https://api.example.test", AllowPrivateNetwork = allowPrivate, VerifySsl = true,
        };

        var token = await tokens.GetAccessTokenAsync(integration, new IntegrationAuthConfig
        {
            Method = IntegrationAuthConfig.MethodOAuthClientCredentials,
            TokenUrl = "https://as.example.test/token", ClientId = "cid", ClientSecret = "secret",
        }, new HardeningTestUser(authenticated: false), default);

        Assert.Equal("at", token);
        Assert.Equal([expected], clients.Names);
    }

    [Theory]
    [InlineData(false, "notifications")]
    [InlineData(true, "notifications+private")]
    public async Task Notifications_select_the_channel_policy_client(bool allowPrivate, string expected)
    {
        await using var db = NewDb();
        var protector = new PlainProtector();
        var channelId = Guid.NewGuid();
        db.NotificationChannels.Add(new NotificationChannel
        {
            NotificationChannelId = channelId, Name = "example-channel", Slug = "example-channel",
            Kind = NotificationChannel.KindWebhook, WebhookUrlEncrypted = protector.Encrypt("https://hooks.example.test/x"),
            Enabled = true, AllowPrivateNetwork = allowPrivate,
        });
        await db.SaveChangesAsync();
        var clients = new RecordingClients();

        await new NotificationDispatcher(db, protector, new Mapping.AllowAllGuard(), clients, NullLogger<NotificationDispatcher>.Instance)
            .SendAsync(channelId, "hello", null, default);

        Assert.Equal([expected], clients.Names);
    }

    // The MCP connection carries the server's flag to the transport.
    [Theory]
    [InlineData(false, false, "mcp")]
    [InlineData(true, false, "mcp+private")]
    [InlineData(true, true, "mcp-insecure+private")]
    public async Task The_mcp_connection_hands_the_server_policy_to_the_transport(bool allowPrivate, bool skipVerify, string expected)
    {
        await using var db = NewDb();
        var server = new McpServer
        {
            McpServerId = Guid.NewGuid(), Name = "srv", Url = "https://mcp.example.test/mcp", IsActive = true, Enabled = true,
            AllowPrivateNetwork = allowPrivate, TlsSkipVerify = skipVerify,
        };
        var connections = new McpConnectionFactory(new PlainProtector(), new Mapping.AllowAllGuard(), new NoTokens(), db,
            NullLogger<McpConnectionFactory>.Instance);

        var connection = await connections.CreateAsync(server, default);
        Assert.Equal(allowPrivate, connection.AllowPrivateNetwork);

        var clients = new RecordingClients();
        await Record.ExceptionAsync(() => new McpClient(connections, clients, NullLoggerFactory.Instance, TimeSpan.FromSeconds(5))
            .ListToolsAsync(server, default));
        Assert.Equal(expected, clients.Names.First());
    }

    private sealed class NoTokens : IMcpTokenService
    {
        public Task<string?> GetValidAccessTokenAsync(McpServer server, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public byte[]? Encrypt(string? plaintext) => plaintext is null ? null : Encoding.UTF8.GetBytes(plaintext);
        public string? Decrypt(byte[]? ciphertext) => ciphertext is null ? null : Encoding.UTF8.GetString(ciphertext);
    }
}
