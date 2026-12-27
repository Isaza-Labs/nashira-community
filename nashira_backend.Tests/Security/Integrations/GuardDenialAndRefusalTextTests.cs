using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.RestExecutor;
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

// What a refused destination looks like to whoever reads the result: a URL-check denial or a
// transport refusal is reported with fixed text and the egress_refused code, as a final (not
// retryable) failure. The host, the resolved address and the URL never reach a stored error, a
// tool or step result, the model's context or a log line; logs carry a reason category and an id.
//
// The URL guard here is the real UrlGuard with a scripted resolver; transport refusals come from
// the real pinned clients with a resolver that answers loopback.
public class GuardDenialAndRefusalTextTests
{
    // ── shared fixtures ────────────────────────────────────────────────────

    private const string DnsFailHost = "dns-fails.example.test";

    // The real guard: private.example.test resolves to a private address, DnsFailHost fails to
    // resolve (with a lookup error that names the host), everything else is public.
    private static (UrlGuard Guard, RedirectTargetRefusalTests.CapturingLogger<UrlGuard> Log) RealGuard()
    {
        var log = new RedirectTargetRefusalTests.CapturingLogger<UrlGuard>();
        var guard = new UrlGuard(new ConfigurationBuilder().Build(), log, host => host switch
        {
            "private.example.test" => [IPAddress.Parse("10.20.30.40")],
            DnsFailHost => throw new SocketException((int)SocketError.HostNotFound, $"No such host is known ({DnsFailHost})"),
            _ => [EgressTestKit.PublicTestAddress],
        });
        return (guard, log);
    }

    // Each kind of denial, with the text that must not appear anywhere and the reason the refusal carries.
    public static TheoryData<string, string, string> Denials => new()
    {
        { "http://10.20.30.40:8080/api", "10.20.30.40", "private address" },
        { "http://private.example.test/api", "private.example.test", "private address" },
        { "http://localhost:9000/api", "localhost", EgressRefusedException.BlockedHostnameReason },
        { $"https://{DnsFailHost}/api", DnsFailHost, EgressRefusedException.DnsResolutionFailedReason },
        { "gopher://internal.example.test/x", "internal.example.test", EgressRefusedException.InvalidUrlReason },
    };

    // The same, for paths whose URL comes from a base URL plus a path (no invalid-scheme case).
    public static TheoryData<string, string, string> BaseUrlDenials => new()
    {
        { "http://10.20.30.40:8080", "10.20.30.40", "private address" },
        { "http://private.example.test", "private.example.test", "private address" },
        { "http://localhost:9000", "localhost", EgressRefusedException.BlockedHostnameReason },
        { $"https://{DnsFailHost}", DnsFailHost, EgressRefusedException.DnsResolutionFailedReason },
    };

    private static void AssertHostFree(string? text, string secret)
    {
        Assert.NotNull(text);
        Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("10.20.30.40", text);
        Assert.DoesNotContain("127.0.0.1", text);
        Assert.DoesNotContain("SSRF blocked", text);
    }

    private static string ExpectedText(string reason) =>
        reason == EgressRefusedException.DnsResolutionFailedReason ? EgressRefusedException.DnsMessage : EgressRefusedException.FinalMessage;

    private static AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"guard-denial-{Guid.NewGuid()}").Options);

    private sealed class PlainProtector : ISecretProtector
    {
        public byte[]? Encrypt(string? plaintext) => plaintext is null ? null : Encoding.UTF8.GetBytes(plaintext);
        public string? Decrypt(byte[]? ciphertext) => ciphertext is null ? null : Encoding.UTF8.GetString(ciphertext);
    }

    // The real pinned clients, every lookup answered with loopback (always refused); requests recorded.
    private sealed class RefusingClients : IHttpClientFactory, IDisposable
    {
        private readonly ServiceProvider _provider;
        public ScriptedResolver Resolver { get; } = new([IPAddress.Loopback]);
        public List<Uri> Requests { get; } = [];
        public int Attempts => Resolver.Calls;

        public RefusingClients() => _provider = EgressTestKit.Provider(Resolver, new ForwardingConnector(1));

        public HttpClient CreateClient(string name)
        {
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

    // Records every request; never expected to be reached in the guard-denial tests.
    private sealed class NeverClients : IHttpClientFactory
    {
        public int Requests;
        public HttpClient CreateClient(string name) => new(new Never(this));
        private sealed class Never(NeverClients owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Interlocked.Increment(ref owner.Requests);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
            }
        }
    }

    // ── the guard itself ───────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(Denials))]
    public void The_guard_denial_is_host_free_typed_and_logged_by_category(string url, string secret, string reason)
    {
        var (guard, log) = RealGuard();

        var error = Assert.Throws<InvalidOperationException>(() => guard.EnsureSafe(url));

        AssertHostFree(error.Message, secret);
        AssertHostFree(error.ToString(), secret);   // the whole chain, inner exceptions included
        var refusal = EgressRefusedException.FromGuardDenial(error);
        Assert.Equal(reason, refusal.Reason);
        Assert.Same(refusal, EgressRefusedException.Find(error));
        Assert.Equal(ExpectedText(reason), refusal.PublicMessage);
        Assert.Contains("net.url_guard.blocked reason=" + reason.Replace(' ', '_'), log.Text);
        AssertHostFree(log.Text, secret);
    }

    [Fact]
    public void A_dns_failure_has_its_own_wording_and_is_still_a_refusal()
    {
        var dns = new EgressRefusedException(EgressRefusedException.DnsResolutionFailedReason);
        var policy = new EgressRefusedException("private address");

        Assert.Equal(EgressRefusedException.DnsMessage, dns.PublicMessage);
        Assert.Contains("could not be resolved", dns.Message);
        Assert.DoesNotContain("not allowed", dns.Message);
        Assert.Equal(EgressRefusedException.FinalMessage, policy.PublicMessage);
        Assert.Contains("not allowed", policy.Message);
    }

    // ── callers: tool and step results ─────────────────────────────────────

    [Theory]
    [MemberData(nameof(Denials))]
    public async Task Rest_call_raw_form_reports_a_guard_denial_as_final_and_host_free(string url, string secret, string reason)
    {
        _ = reason;
        var (guard, _) = RealGuard();
        var never = new NeverClients();
        var handler = new RestCallSnippetHandler(new Mapping.UnusedExecutor(), guard, new Mapping.PassthroughSecrets(), never);

        var result = await handler.ExecuteAsync(Mapping.Request(Snippet.TypeRestCall, new { url, method = "GET" }), default);

        Assert.False(result.Success);
        Assert.False(result.Retryable);
        if (url.StartsWith("gopher", StringComparison.Ordinal))
        {
            Assert.Equal("bad_input", result.ErrorCode); // refused before the guard: not an http(s) URL
        }
        else
        {
            Assert.Equal(EgressRefusedException.Code, result.ErrorCode);
            Assert.Equal(ExpectedText(reason), result.Error);
        }
        AssertHostFree(result.Error, secret);
        Assert.Equal(0, never.Requests);
    }

    [Theory]
    [MemberData(nameof(BaseUrlDenials))]
    public async Task The_rest_executor_and_its_chat_tool_report_a_guard_denial_as_final(string baseUrl, string secret, string reason)
    {
        await using var db = NewDb();
        db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "example-api", Content = "openapi: 3.0.0", OperationCount = 1,
            BaseUrl = baseUrl, AuthType = "none", IsActive = true, AllowPrivateNetwork = false,
        });
        await db.SaveChangesAsync();
        var (guard, log) = RealGuard();
        var never = new NeverClients();
        var executorLog = new RedirectTargetRefusalTests.CapturingLogger<RestOperationExecutor>();
        var executor = new RestOperationExecutor(db, new Mapping.OneOperationIndex(), new Mapping.PassthroughSecrets(), guard,
            new HardeningTestUser(), never, new Mapping.NoAuth(), new ConfigurationBuilder().Build(), executorLog);

        var empty = JsonSerializer.SerializeToElement(new { });
        var result = await executor.ExecuteAsync("get_status", empty, empty, default, CancellationToken.None);

        Assert.Equal(EgressRefusedException.Code, result.ErrorCode);
        Assert.Equal(ExpectedText(reason), result.Error);
        AssertHostFree(result.Error, secret);

        // The chat tool's output (what the model reads) carries the code and the fixed text.
        var tool = await new ExecuteOperationHandler(executor).ExecuteAsync(
            JsonSerializer.SerializeToElement(new { operation_id = "get_status" }), default);
        Assert.Equal(EgressRefusedException.Code, tool.GetProperty("error_code").GetString());
        AssertHostFree(tool.ToString(), secret);

        Assert.Contains("rest.executor.url_refused", executorLog.Text);
        AssertHostFree(executorLog.Text, secret);
        AssertHostFree(log.Text, secret);
        Assert.Equal(0, never.Requests);
    }

    private static async Task<AppDbContext> DbWithIntegration(string baseUrl)
    {
        var db = NewDb();
        var integrationId = Guid.NewGuid();
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = integrationId, Name = "example-api", Slug = "example-api", Type = "generic",
            BaseUrl = baseUrl, IsActive = true, Enabled = true,
        });
        db.IntegrationActions.Add(new IntegrationAction
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = integrationId, OperationId = "get_status",
            Name = "get-status", Method = "GET", Path = "/status", ReadOnly = true,
        });
        await db.SaveChangesAsync();
        return db;
    }

    [Theory]
    [MemberData(nameof(BaseUrlDenials))]
    public async Task An_integration_action_reports_a_guard_denial_as_final(string baseUrl, string secret, string reason)
    {
        await using var db = await DbWithIntegration(baseUrl);
        var (guard, _) = RealGuard();
        var never = new NeverClients();
        var log = new RedirectTargetRefusalTests.CapturingLogger<IntegrationActionSnippetHandler>();
        var handler = new IntegrationActionSnippetHandler(db, new Mapping.NoAuth(), new Mapping.PassthroughSecrets(), guard, never, log);

        var result = await handler.ExecuteAsync(
            Mapping.Request(Snippet.TypeIntegrationAction, new { integration = "example-api", action = "get_status" }), default);

        Assert.False(result.Success);
        Assert.False(result.Retryable);
        Assert.Equal(EgressRefusedException.Code, result.ErrorCode);
        Assert.Equal(ExpectedText(reason), result.Error);
        AssertHostFree(result.Error, secret);
        AssertHostFree(log.Text, secret);
        Assert.Equal(0, never.Requests);
    }

    [Theory]
    [MemberData(nameof(BaseUrlDenials))]
    public async Task A_health_check_stores_a_guard_denial_as_fixed_text(string baseUrl, string secret, string reason)
    {
        await using var db = await DbWithIntegration(baseUrl);
        var (guard, _) = RealGuard();
        var never = new NeverClients();
        var log = new RedirectTargetRefusalTests.CapturingLogger<IntegrationHealthChecker>();

        var health = await new IntegrationHealthChecker(new Mapping.NoAuth(), new Mapping.PassthroughSecrets(), guard, never, log)
            .CheckAsync(await db.Integrations.SingleAsync(), default);

        Assert.Equal(IntegrationEntity.StatusUnreachable, health.Status);
        Assert.Equal(ExpectedText(reason), health.Error);
        AssertHostFree(log.Text, secret);
        Assert.Equal(0, never.Requests);
    }

    [Theory]
    [MemberData(nameof(Denials))]
    public async Task A_notification_guard_denial_is_one_attempt_with_fixed_text(string url, string secret, string reason)
    {
        await using var db = NewDb();
        var protector = new PlainProtector();
        var channelId = Guid.NewGuid();
        db.NotificationChannels.Add(new NotificationChannel
        {
            NotificationChannelId = channelId, Name = "example-channel", Slug = "example-channel",
            Kind = NotificationChannel.KindWebhook, WebhookUrlEncrypted = protector.Encrypt(url + "?token=hook-secret"),
            Enabled = true,
        });
        await db.SaveChangesAsync();
        var (guard, _) = RealGuard();
        var never = new NeverClients();
        var log = new RedirectTargetRefusalTests.CapturingLogger<NotificationDispatcher>();

        var result = await new NotificationDispatcher(db, protector, guard, never, log).SendAsync(channelId, "hello", null, default);

        Assert.False(result.Success);
        Assert.Equal(1, result.Attempts);
        Assert.Equal(ExpectedText(reason), result.Error);
        AssertHostFree(result.Error, secret);
        Assert.DoesNotContain("hook-secret", result.Error);
        AssertHostFree(log.Text, secret);
        Assert.Equal(0, never.Requests);
    }

    [Theory]
    [MemberData(nameof(BaseUrlDenials))]
    public async Task A_netbox_sync_guard_denial_is_a_coded_validation_error(string baseUrl, string secret, string reason)
    {
        await using var db = NewDb();
        var (guard, _) = RealGuard();
        var never = new NeverClients();
        var log = new RedirectTargetRefusalTests.CapturingLogger<NetBoxSyncService>();
        var service = new NetBoxSyncService(db, new HardeningTestUser(), new Mapping.PassthroughSecrets(), guard, never, log);

        var error = await Assert.ThrowsAsync<ValidationException>(() => service.SyncAsync(
            new InventorySource { Name = "example-netbox", BaseUrl = baseUrl }, dryRun: true, default));

        Assert.Equal(EgressRefusedException.Code, error.Code);
        Assert.EndsWith(ExpectedText(reason), error.Message);
        AssertHostFree(error.Message, secret);
        AssertHostFree(log.Text, secret);
        Assert.Equal(0, never.Requests);
    }

    [Theory]
    [MemberData(nameof(BaseUrlDenials))]
    public async Task An_integration_oauth_token_url_denial_carries_the_refusal_and_no_host(string baseUrl, string secret, string reason)
    {
        var services = new ServiceCollection();
        services.AddSingleton<nashira_backend.Services.Ai.Secrets.ISecretResolver>(new Mapping.PassthroughSecrets());
        using var provider = services.BuildServiceProvider();
        var (guard, _) = RealGuard();
        var never = new NeverClients();
        var tokens = new IntegrationOAuthTokenService(provider.GetRequiredService<IServiceScopeFactory>(), guard, never,
            NullLogger<IntegrationOAuthTokenService>.Instance);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => tokens.GetAccessTokenAsync(
            new IntegrationEntity { IntegrationId = Guid.NewGuid(), Name = "example-api", Slug = "example-api", Type = "generic", BaseUrl = "https://api.example.test" },
            new IntegrationAuthConfig
            {
                Method = IntegrationAuthConfig.MethodOAuthClientCredentials,
                TokenUrl = baseUrl + "/token", ClientId = "cid", ClientSecret = "secret",
            }, new HardeningTestUser(authenticated: false), default));

        // Every caller of the token service recovers the refusal with Find (and reports it as final).
        Assert.Equal(reason, EgressRefusedException.Find(error)?.Reason);
        AssertHostFree(error.ToString(), secret);
        Assert.Equal(0, never.Requests);
    }

    [Theory]
    [MemberData(nameof(BaseUrlDenials))]
    public async Task The_github_client_reports_a_guard_denial_as_a_coded_validation_error(string baseUrl, string secret, string reason)
    {
        await using var db = NewDb();
        var (guard, _) = RealGuard();
        var never = new NeverClients();
        var log = new RedirectTargetRefusalTests.CapturingLogger<nashira_backend.Services.Git.GitHubService>();
        var config = new ConfigurationBuilder().AddInMemoryCollection([new("GitHub:ApiBaseUrl", baseUrl)]).Build();
        var protector = new PlainProtector();
        var credentialId = Guid.NewGuid();
        db.Credentials.Add(new Credential
        {
            CredentialId = credentialId, Name = "example-git", Type = "git_token",
            AuthMethod = Credential.AuthMethodToken, EncryptedToken = protector.Encrypt("ghp_x"), IsActive = true,
        });
        await db.SaveChangesAsync();
        var github = new nashira_backend.Services.Git.GitHubService(db, protector, guard, never, config, log);

        var error = await Assert.ThrowsAsync<ValidationException>(() => github.CreateRepoAsync(
            new nashira_backend.Services.Git.GitHubCreateRepoRequest { CredentialId = credentialId, Name = "example-repo" }, default));

        Assert.Equal(EgressRefusedException.Code, error.Code);
        Assert.EndsWith(ExpectedText(reason), error.Message);
        AssertHostFree(error.Message, secret);
        AssertHostFree(log.Text, secret);
        Assert.Equal(0, never.Requests);
    }

    // ── MCP: guard denials (final now, not retryable) ──────────────────────

    private static McpServerService RealGuardMcp(AppDbContext db, IUrlGuard guard, IHttpClientFactory http)
    {
        var protector = new PlainProtector();
        var scopes = new ServiceCollection().AddSingleton(db).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var oauth = new McpOAuthService(http, guard, NullLogger<McpOAuthService>.Instance);
        var tokens = new McpTokenService(scopes, protector, guard, http, oauth, NullLogger<McpTokenService>.Instance);
        var connections = new McpConnectionFactory(protector, guard, tokens, db, NullLogger<McpConnectionFactory>.Instance);
        return new McpServerService(db, new McpClient(connections, http, NullLoggerFactory.Instance, TimeSpan.FromSeconds(20)),
            NullLogger<McpServerService>.Instance);
    }

    [Theory]
    [MemberData(nameof(BaseUrlDenials))]
    public async Task An_mcp_step_and_chat_tool_report_a_guard_denial_as_final(string baseUrl, string secret, string reason)
    {
        _ = reason;
        await using var db = NewDb();
        var serverId = Guid.NewGuid();
        db.McpServers.Add(new McpServer { McpServerId = serverId, Name = "srv", Url = baseUrl + "/mcp", IsActive = true, Enabled = true });
        db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = serverId, Name = "t", Enabled = true, IsActive = true, InputSchemaJson = "{}" });
        await db.SaveChangesAsync();
        var (guard, _) = RealGuard();
        var never = new NeverClients();
        var mcp = RealGuardMcp(db, guard, never);

        var step = await new McpCallSnippetHandler(db, mcp).ExecuteAsync(
            Mapping.Request(Snippet.TypeMcpCall, new { server = "srv", tool = "t" }), default);
        Assert.False(step.Success);
        Assert.Equal(EgressRefusedException.Code, step.ErrorCode);
        Assert.False(step.Retryable);
        AssertHostFree(step.Error, secret);

        var tool = await new McpCallHandler(db, new HardeningTestUser(), mcp, NullLogger<McpCallHandler>.Instance).ExecuteAsync(
            JsonSerializer.SerializeToElement(new { server = "srv", tool = "t", arguments = new { } }), default);
        Assert.Equal(EgressRefusedException.Code, tool.GetProperty("error_code").GetString());
        AssertHostFree(tool.ToString(), secret);
        Assert.Equal(0, never.Requests);
    }

    // ── MCP sync / check / OAuth flow: refusals are stored and returned fixed ─

    [Fact]
    public async Task Mcp_sync_and_check_store_a_transport_refusal_as_fixed_text_after_one_attempt()
    {
        await using var db = NewDb();
        var serverId = Guid.NewGuid();
        db.McpServers.Add(new McpServer
        {
            McpServerId = serverId, Name = "srv", Url = "https://mcp.example.test:8443/mcp", IsActive = true, Enabled = true,
            Status = IntegrationEntity.StatusHealthy,
        });
        await db.SaveChangesAsync();
        using var clients = new RefusingClients();
        var mcp = RealGuardMcp(db, new PermissiveGuard(), clients);

        var sync = await Assert.ThrowsAsync<ValidationException>(() => mcp.SyncToolsAsync(serverId, default));
        Assert.Equal(EgressRefusedException.Code, sync.Code);
        Assert.EndsWith(EgressRefusedException.FinalMessage, sync.Message);
        var stored = await db.McpServers.AsNoTracking().SingleAsync();
        Assert.Equal(EgressRefusedException.FinalMessage, stored.LastCheckError);
        Assert.Equal(IntegrationEntity.StatusUnreachable, stored.Status);
        Assert.Equal(1, clients.Attempts);

        var check = await mcp.CheckAsync(serverId, default);
        Assert.Equal(EgressRefusedException.FinalMessage, check.Error);
        Assert.Equal(IntegrationEntity.StatusUnreachable, check.Status);
        stored = await db.McpServers.AsNoTracking().SingleAsync();
        Assert.Equal(EgressRefusedException.FinalMessage, stored.LastCheckError);
        Assert.NotEqual(McpServer.StatusNeedsAuthorization, stored.Status);
        Assert.Equal(2, clients.Attempts); // one per operation

        foreach (var text in new[] { sync.Message, check.Error!, stored.LastCheckError! })
        {
            Assert.DoesNotContain("mcp.example.test", text);
            Assert.DoesNotContain("8443", text);
            Assert.DoesNotContain("127.0.0.1", text);
        }
    }

    private static McpOAuthFlowService Flow(AppDbContext db, IHttpClientFactory http, IDataProtectionProvider? dp = null) =>
        new(db, new McpOAuthService(http, new PermissiveGuard(), NullLogger<McpOAuthService>.Instance), new PlainProtector(),
            dp ?? new EphemeralDataProtectionProvider(), new ConfigurationBuilder().Build(), NullLogger<McpOAuthFlowService>.Instance);

    private static McpServer OAuthServer(McpAuthConfig auth) => new()
    {
        McpServerId = Guid.NewGuid(), Name = "srv", Url = "https://mcp.example.test:8443/mcp", IsActive = true, Enabled = true,
        AuthType = McpServer.AuthOAuthAuthorizationCode, Status = IntegrationEntity.StatusHealthy,
        AuthConfigEncrypted = McpAuthConfigCodec.Encrypt(auth, new PlainProtector()),
    };

    [Fact]
    public async Task Authorize_start_reports_a_refused_discovery_as_final_with_the_code()
    {
        await using var db = NewDb();
        var server = OAuthServer(new McpAuthConfig());
        db.McpServers.Add(server);
        await db.SaveChangesAsync();
        using var clients = new RefusingClients();

        var result = await Flow(db, clients).StartAsync(server.McpServerId, OAuthInitiator.AdminId, "https://app.example.test/callback", default);

        Assert.Null(result.AuthorizationUrl);
        Assert.Equal(EgressRefusedException.FinalMessage, result.Error);
        Assert.Equal(EgressRefusedException.Code, result.ErrorCode);
        Assert.Equal(1, clients.Attempts);
        Assert.Equal(IntegrationEntity.StatusHealthy, (await db.McpServers.AsNoTracking().SingleAsync()).Status);
    }

    // Discovery answers (with a registration endpoint); the registration request is refused by the
    // transport, wrapped the way the .NET connect path wraps it (naming host:port).
    private sealed class RegistrationRefusedTransport : HttpMessageHandler
    {
        public int RegistrationAttempts;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.RequestUri.Host == "reg.example.test")
            {
                Interlocked.Increment(ref RegistrationAttempts);
                throw new HttpRequestException("Connection refused (reg.example.test:443)", new EgressRefusedException("loopback"));
            }
            if (path == "/.well-known/oauth-authorization-server")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {"issuer":"https://mcp.example.test:8443","authorization_endpoint":"https://as.example.test/authorize","token_endpoint":"https://as.example.test/token",
                         "registration_endpoint":"https://reg.example.test/register"}
                        """, Encoding.UTF8, "application/json"),
                });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class HandlerClients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    [Fact]
    public async Task Authorize_start_reports_a_refused_registration_as_final_with_the_code()
    {
        await using var db = NewDb();
        var server = OAuthServer(new McpAuthConfig());
        db.McpServers.Add(server);
        await db.SaveChangesAsync();
        var transport = new RegistrationRefusedTransport();

        var result = await Flow(db, new HandlerClients(transport)).StartAsync(server.McpServerId, OAuthInitiator.AdminId, "https://app.example.test/callback", default);

        Assert.Equal(EgressRefusedException.FinalMessage, result.Error);
        Assert.Equal(EgressRefusedException.Code, result.ErrorCode);
        Assert.DoesNotContain("reg.example.test", result.Error);
        Assert.Equal(1, transport.RegistrationAttempts);
    }

    [Fact]
    public async Task A_refused_code_exchange_is_its_own_outcome_and_not_needs_authorization()
    {
        await using var db = NewDb();
        var server = OAuthServer(new McpAuthConfig
        {
            ClientId = "cid", TokenUrl = "https://as.example.test/token", AuthorizationEndpoint = "https://as.example.test/authorize",
            CodeVerifier = "verifier", StateNonce = "nonce", RedirectUri = "https://app.example.test/callback",
                PendingInitiatedBy = OAuthInitiator.AdminId,
        });
        OAuthInitiator.Bind(server, new PlainProtector());
        OAuthInitiator.AddAdmin(db);
        db.McpServers.Add(server);
        await db.SaveChangesAsync();
        using var clients = new RefusingClients();
        var dp = new EphemeralDataProtectionProvider();
        var state = dp.CreateProtector("nashira.mcp.oauth-state").ToTimeLimitedDataProtector()
            .Protect(JsonSerializer.Serialize(new { s = server.McpServerId.ToString(), n = "nonce" }), TimeSpan.FromMinutes(5));

        var redirect = await Flow(db, clients, dp).HandleCallbackAsync(server.McpServerId, "code", state, null, "https://app.example.test/callback", default);

        Assert.EndsWith("mcp_error=" + EgressRefusedException.Code, redirect);
        Assert.Equal(1, clients.Attempts);
        var stored = await db.McpServers.AsNoTracking().SingleAsync();
        Assert.Equal(IntegrationEntity.StatusHealthy, stored.Status);   // not needs_authorization
    }

    // A failed token response keeps the standard OAuth error code only, never the body's other text.
    private sealed class FailingTokenTransport : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":"invalid_grant","error_description":"refresh token for admin@corp at 10.9.8.7 revoked"}""",
                    Encoding.UTF8, "application/json"),
            });
    }

    [Fact]
    public async Task A_failed_token_response_keeps_the_error_code_and_drops_the_body()
    {
        var server = OAuthServer(new McpAuthConfig());
        var oauth = new McpOAuthService(new HandlerClients(new FailingTokenTransport()), new PermissiveGuard(), NullLogger<McpOAuthService>.Instance);

        var error = await Assert.ThrowsAsync<McpOAuthFailedException>(() => oauth.RefreshAsync(
            server, new McpOAuthMetadata(null, "https://as.example.test/token", null, []), new McpAuthConfig { ClientId = "cid" }, "r", default));

        Assert.Equal("token endpoint returned HTTP 400, error=invalid_grant", error.Message);
        Assert.Equal("", McpOAuthService.OAuthErrorSuffix("""{"error":"Invalid Grant <script>"}"""));
        Assert.Equal("", McpOAuthService.OAuthErrorSuffix("<html>10.9.8.7</html>"));
    }
}
