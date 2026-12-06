using System.Net;
using System.Net.Sockets;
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
using nashira_backend.Services.Git;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Net;
using nashira_backend.Services.Notifications;
using nashira_backend.Services.Security;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Handlers;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Mapping = nashira_backend.Tests.RedirectRefusalMappingTests;

namespace nashira_backend.Tests.Security.Integrations;

// A redirect is final whatever its target. When the check of a redirect's target is cut off by a
// budget shorter than the caller's (an attempt budget, a per-request timeout, an HttpClient
// timeout, the MCP call deadline) while the caller's own token is live, every sender reports a
// final refusal: fixed host-free text, the redirect_refused code, no retry, and on the MCP token
// paths no request without a bearer. A cancelled caller still sees cancellation, and a plain
// timeout with no redirect still is a (retryable) timeout. Each sender goes through GuardedSend,
// the one place this is decided.
public class BudgetCutRedirectCheckTests
{
    private const string RedirectHost = "elsewhere.example.test";
    private const string ApiHost = "api.example.test";
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(20);

    // ── doubles ────────────────────────────────────────────────────────────

    // The redirect target's check never finishes on its own; it ends only when cancelled.
    private sealed class HangingTargetCheck : IUrlGuard
    {
        public int Checks;
        public void EnsureSafe(string url, bool allowPrivate = false) { }
        public async Task<bool> IsAllowedQuietlyAsync(string url, bool allowPrivate, CancellationToken ct)
        {
            Interlocked.Increment(ref Checks);
            await Task.Delay(Timeout.Infinite, ct);
            return true;
        }
    }

    // Records every request. Answers with a 302 (or, when Hang is set, never answers until cancelled).
    // The MCP endpoint is recorded and answered 500, so a request that should not happen is visible.
    private sealed class Transport(bool hang = false) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Requests) Requests.Add(request.RequestUri!);
            if (request.RequestUri!.AbsolutePath == "/mcp") return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            if (hang) await Task.Delay(Timeout.Infinite, ct);
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri($"https://{RedirectHost}/next");
            return response;
        }
    }

    // Every client is the production redirect handler in front of the transport.
    private sealed class Clients(IUrlGuard guard, HttpMessageHandler transport, TimeSpan? timeout = null) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            var client = new HttpClient(new RejectRedirectHandler(guard) { InnerHandler = new NonDisposing(transport) });
            if (timeout is { } t) client.Timeout = t;
            return client;
        }

        private sealed class NonDisposing(HttpMessageHandler inner) : DelegatingHandler(inner)
        {
            protected override void Dispose(bool disposing) { }
        }
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public byte[]? Encrypt(string? plaintext) => plaintext is null ? null : Encoding.UTF8.GetBytes(plaintext);
        public string? Decrypt(byte[]? ciphertext) => ciphertext is null ? null : Encoding.UTF8.GetString(ciphertext);
    }

    private static AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"budget-cut-{Guid.NewGuid()}").Options);

    private static SnippetRequest Request(string type, object input, int timeoutSeconds) => new()
    {
        NodeId = "step", WorkflowId = Guid.NewGuid(), SnippetId = Guid.NewGuid(), SnippetType = type,
        Input = JsonSerializer.SerializeToElement(input), TimeoutSeconds = timeoutSeconds,
    };

    private static RedirectRefusedException? FindRedirect(Exception? error) => RedirectRefusedException.Search(error).Refusal;

    private static void AssertFinalRedirect(SnippetResult result)
    {
        Assert.False(result.Success);
        Assert.False(result.Retryable);
        Assert.Equal(RedirectRefusedException.Code, result.ErrorCode);
        Assert.DoesNotContain("timed out", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(RedirectHost, result.Error);
        Assert.DoesNotContain(ApiHost, result.Error);
    }

    private static async Task AssertStaysCancellation(Func<CancellationToken, Task> run)
    {
        using var caller = new CancellationTokenSource(Short);
        var error = await Record.ExceptionAsync(() => run(caller.Token).WaitAsync(Watchdog));
        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Null(FindRedirect(error));
    }

    // ── raw rest_call ──────────────────────────────────────────────────────

    private static RestCallSnippetHandler RawHandler(IUrlGuard guard, HttpMessageHandler transport) =>
        new(new Mapping.UnusedExecutor(), guard, new Mapping.PassthroughSecrets(), new Clients(guard, transport));

    private static SnippetRequest RawRequest(int timeoutSeconds) =>
        Request(Snippet.TypeRestCall, new { url = $"https://{ApiHost}/secret-path", method = "GET" }, timeoutSeconds);

    [Fact]
    public async Task A_raw_rest_call_whose_redirect_check_hits_the_attempt_budget_is_final()
    {
        var guard = new HangingTargetCheck();
        var transport = new Transport();

        var result = await RawHandler(guard, transport).ExecuteAsync(RawRequest(1), CancellationToken.None).WaitAsync(Watchdog);

        AssertFinalRedirect(result);
        Assert.DoesNotContain(ApiHost, result.Output.GetRawText());
        Assert.Equal("/secret-path", Assert.Single(transport.Requests).AbsolutePath);
        Assert.Equal(1, guard.Checks);
    }

    [Fact]
    public async Task An_ordinary_timeout_on_a_raw_rest_call_is_still_a_retryable_timeout()
    {
        var result = await RawHandler(new PermissiveGuard(), new Transport(hang: true))
            .ExecuteAsync(RawRequest(1), CancellationToken.None).WaitAsync(Watchdog);

        Assert.False(result.Success);
        Assert.Equal("timeout", result.ErrorCode);
        Assert.True(result.Retryable);
    }

    [Fact]
    public Task A_cancelled_caller_of_a_raw_rest_call_still_sees_cancellation() =>
        AssertStaysCancellation(ct => RawHandler(new HangingTargetCheck(), new Transport()).ExecuteAsync(RawRequest(60), ct));

    // A guard denial on the raw form is final and names neither the host nor the port.
    [Fact]
    public async Task A_guard_denial_on_a_raw_rest_call_is_final_and_names_no_host_or_port()
    {
        var transport = new Transport();
        var deny = new DenyingGuard();
        var handler = new RestCallSnippetHandler(new Mapping.UnusedExecutor(), deny, new Mapping.PassthroughSecrets(), new Clients(deny, transport));

        var result = await handler.ExecuteAsync(
            Request(Snippet.TypeRestCall, new { url = $"https://{ApiHost}:8443/secret-path", method = "GET" }, 5), CancellationToken.None);

        Assert.False(result.Retryable);
        Assert.Equal(EgressRefusedException.Code, result.ErrorCode);
        Assert.Equal(EgressRefusedException.FinalMessage, result.Error);
        Assert.DoesNotContain(ApiHost, result.Error);
        Assert.DoesNotContain("8443", result.Error);
        Assert.Empty(transport.Requests);
    }

    private sealed class DenyingGuard : IUrlGuard
    {
        public void EnsureSafe(string url, bool allowPrivate = false) => throw EgressRefusedException.GuardDenial("private address");
    }

    // ── integration action ─────────────────────────────────────────────────

    private static async Task<AppDbContext> IntegrationDb()
    {
        var db = NewDb();
        var id = Guid.NewGuid();
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = id, Name = "example-api", Slug = "example-api", Type = "generic",
            BaseUrl = $"https://{ApiHost}", IsActive = true, Enabled = true,
        });
        db.IntegrationActions.Add(new IntegrationAction
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = id, OperationId = "get_status",
            Name = "get-status", Method = "GET", Path = "/status", ReadOnly = true,
        });
        await db.SaveChangesAsync();
        return db;
    }

    private static SnippetRequest ActionRequest(int timeoutSeconds) =>
        Request(Snippet.TypeIntegrationAction, new { integration = "example-api", action = "get_status" }, timeoutSeconds);

    private static IntegrationActionSnippetHandler ActionHandler(AppDbContext db, IUrlGuard guard, HttpMessageHandler transport,
        IIntegrationAuthApplier? auth = null) =>
        new(db, auth ?? new Mapping.NoAuth(), new Mapping.PassthroughSecrets(), guard, new Clients(guard, transport),
            NullLogger<IntegrationActionSnippetHandler>.Instance);

    [Fact]
    public async Task An_integration_action_whose_redirect_check_hits_the_attempt_budget_is_final()
    {
        await using var db = await IntegrationDb();
        var guard = new HangingTargetCheck();
        var transport = new Transport();

        var result = await ActionHandler(db, guard, transport).ExecuteAsync(ActionRequest(1), CancellationToken.None).WaitAsync(Watchdog);

        AssertFinalRedirect(result);
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task An_ordinary_timeout_on_an_integration_action_is_still_a_retryable_timeout()
    {
        await using var db = await IntegrationDb();
        var result = await ActionHandler(db, new PermissiveGuard(), new Transport(hang: true))
            .ExecuteAsync(ActionRequest(1), CancellationToken.None).WaitAsync(Watchdog);

        Assert.Equal("timeout", result.ErrorCode);
        Assert.True(result.Retryable);
    }

    [Fact]
    public async Task A_cancelled_caller_of_an_integration_action_still_sees_cancellation()
    {
        await using var db = await IntegrationDb();
        await AssertStaysCancellation(ct => ActionHandler(db, new HangingTargetCheck(), new Transport()).ExecuteAsync(ActionRequest(60), ct));
    }

    // ── integration OAuth token ────────────────────────────────────────────

    private static IntegrationOAuthTokenService IntegrationTokens(IUrlGuard guard, HttpMessageHandler transport, TimeSpan budget)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ISecretResolver>(new Mapping.PassthroughSecrets());
        var provider = services.BuildServiceProvider();
        return new IntegrationOAuthTokenService(provider.GetRequiredService<IServiceScopeFactory>(), guard,
            new Clients(guard, transport), NullLogger<IntegrationOAuthTokenService>.Instance) { RequestTimeout = budget };
    }

    private static readonly IntegrationAuthConfig ClientCredentials = new()
    {
        Method = IntegrationAuthConfig.MethodOAuthClientCredentials,
        TokenUrl = "https://as.example.test/token", ClientId = "cid", ClientSecret = "secret",
    };

    private static IntegrationEntity TokenIntegration() => new()
    {
        IntegrationId = Guid.NewGuid(), Name = "example-api", Slug = "example-api", Type = "generic", BaseUrl = $"https://{ApiHost}",
    };

    // Applies the integration's OAuth token from the real token service, as the production applier does.
    private sealed class TokenAuth(IntegrationOAuthTokenService tokens) : IIntegrationAuthApplier
    {
        public async Task ApplyAsync(HttpRequestMessage request, IntegrationEntity integration, CancellationToken ct)
        {
            var token = await tokens.GetAccessTokenAsync(integration, ClientCredentials, new HardeningTestUser(authenticated: false), ct);
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        }
    }

    [Fact]
    public async Task An_integration_oauth_token_request_whose_redirect_check_runs_out_of_budget_is_a_final_refusal()
    {
        var guard = new HangingTargetCheck();
        var transport = new Transport();
        var tokens = IntegrationTokens(guard, transport, Short);

        var error = await Record.ExceptionAsync(() => tokens.GetAccessTokenAsync(
            TokenIntegration(), ClientCredentials, new HardeningTestUser(authenticated: false), CancellationToken.None).WaitAsync(Watchdog));

        Assert.Equal(RedirectRefusalReason.TargetNotChecked, Assert.IsType<RedirectRefusedException>(error).Reason);
        Assert.Equal("/token", Assert.Single(transport.Requests).AbsolutePath);
    }

    [Fact]
    public async Task An_integration_action_whose_token_request_is_cut_off_reports_a_final_refusal_and_calls_no_api()
    {
        await using var db = await IntegrationDb();
        var guard = new HangingTargetCheck();
        var transport = new Transport();
        var auth = new TokenAuth(IntegrationTokens(guard, transport, Short));

        var result = await ActionHandler(db, guard, transport, auth).ExecuteAsync(ActionRequest(30), CancellationToken.None).WaitAsync(Watchdog);

        AssertFinalRedirect(result);
        Assert.Equal("/token", Assert.Single(transport.Requests).AbsolutePath); // the API was never called
    }

    [Fact]
    public Task A_cancelled_caller_of_an_integration_oauth_token_request_still_sees_cancellation() =>
        AssertStaysCancellation(ct => IntegrationTokens(new HangingTargetCheck(), new Transport(), TimeSpan.FromSeconds(30))
            .GetAccessTokenAsync(TokenIntegration(), ClientCredentials, new HardeningTestUser(authenticated: false), ct));

    // ── MCP client-credentials grant ───────────────────────────────────────

    private sealed record McpRig(AppDbContext Db, McpServer Server, Transport Transport, HangingTargetCheck Guard, McpClient Client,
        McpServerService Service, McpTokenService Tokens);

    private static async Task<McpRig> McpClientCredentials(TimeSpan grantBudget)
    {
        var protector = new PlainProtector();
        var db = NewDb();
        var server = new McpServer
        {
            McpServerId = Guid.NewGuid(), Name = "srv", Url = "https://mcp.example.test/mcp", IsActive = true, Enabled = true,
            AuthType = McpServer.AuthOAuthClientCredentials, Status = IntegrationEntity.StatusHealthy,
            AuthConfigEncrypted = McpAuthConfigCodec.Encrypt(new McpAuthConfig
            {
                ClientId = "cid", ClientSecret = "csec", TokenUrl = "https://as.example.test/token",
                AccessToken = "stale", ExpiresAt = DateTime.UtcNow.AddHours(-1),
            }, protector),
        };
        db.McpServers.Add(server);
        db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = server.McpServerId, Name = "t", Enabled = true, IsActive = true, InputSchemaJson = "{}" });
        await db.SaveChangesAsync();
        var guard = new HangingTargetCheck();
        var transport = new Transport();
        var http = new Clients(guard, transport, timeout: TimeSpan.FromMinutes(3));
        var scopes = new ServiceCollection().AddSingleton(db).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var oauth = new McpOAuthService(http, guard, NullLogger<McpOAuthService>.Instance);
        var tokens = new McpTokenService(scopes, protector, guard, http, oauth, NullLogger<McpTokenService>.Instance) { RequestTimeout = grantBudget };
        var connections = new McpConnectionFactory(protector, guard, tokens, db, NullLogger<McpConnectionFactory>.Instance);
        var client = new McpClient(connections, http, NullLoggerFactory.Instance, TimeSpan.FromSeconds(60));
        return new McpRig(db, server, transport, guard, client, new McpServerService(db, client, NullLogger<McpServerService>.Instance), tokens);
    }

    [Fact]
    public async Task An_mcp_client_credentials_grant_whose_redirect_check_runs_out_of_budget_is_final_and_sends_no_mcp_request()
    {
        var rig = await McpClientCredentials(Short);
        await using var _ = rig.Db;

        var error = await Record.ExceptionAsync(() => rig.Client.ListToolsAsync(rig.Server, CancellationToken.None).WaitAsync(Watchdog));

        Assert.Equal(RedirectRefusalReason.TargetNotChecked, FindRedirect(error)?.Reason);
        Assert.Equal("/token", Assert.Single(rig.Transport.Requests).AbsolutePath);
        Assert.DoesNotContain(rig.Transport.Requests, u => u.AbsolutePath == "/mcp"); // no bearer-less MCP request
        var text = error!.ToString();
        Assert.DoesNotContain("as.example.test", text);
        Assert.DoesNotContain(RedirectHost, text);
        Assert.DoesNotContain("mcp.example.test", text);
    }

    // The token service itself reports the cut-off grant as the refusal (any caller of it, not only
    // the MCP client, gets the final answer and no token).
    [Fact]
    public async Task The_mcp_token_service_reports_a_cut_off_grant_as_a_final_refusal()
    {
        var rig = await McpClientCredentials(Short);
        await using var _ = rig.Db;

        var error = await Record.ExceptionAsync(() => rig.Tokens.GetValidAccessTokenAsync(rig.Server, CancellationToken.None).WaitAsync(Watchdog));

        Assert.Equal(RedirectRefusalReason.TargetNotChecked, Assert.IsType<RedirectRefusedException>(error).Reason);
        Assert.Equal("/token", Assert.Single(rig.Transport.Requests).AbsolutePath);
    }

    [Fact]
    public async Task An_mcp_step_and_chat_tool_report_a_cut_off_grant_as_a_final_refusal()
    {
        var rig = await McpClientCredentials(Short);
        await using var _ = rig.Db;

        var step = await new McpCallSnippetHandler(rig.Db, rig.Service)
            .ExecuteAsync(Mapping.Request(Snippet.TypeMcpCall, new { server = "srv", tool = "t" }), CancellationToken.None).WaitAsync(Watchdog);
        AssertFinalRedirect(step);

        var tool = await new McpCallHandler(rig.Db, new HardeningTestUser(), rig.Service, NullLogger<McpCallHandler>.Instance)
            .ExecuteAsync(JsonSerializer.SerializeToElement(new { server = "srv", tool = "t", arguments = new { } }), CancellationToken.None)
            .WaitAsync(Watchdog);
        Assert.Equal(RedirectRefusedException.Code, tool.GetProperty("error_code").GetString());

        Assert.All(rig.Transport.Requests, u => Assert.Equal("/token", u.AbsolutePath));
    }

    [Fact]
    public async Task An_mcp_health_check_stores_a_cut_off_grant_as_a_coded_refusal()
    {
        var rig = await McpClientCredentials(Short);
        await using var _ = rig.Db;

        var health = await rig.Service.CheckAsync(rig.Server.McpServerId, CancellationToken.None).WaitAsync(Watchdog);

        Assert.Equal(RedirectRefusedException.Code, health.ErrorCode);
        Assert.Equal(IntegrationEntity.StatusUnreachable, health.Status);
        var stored = await rig.Db.McpServers.AsNoTracking().SingleAsync();
        Assert.Equal(health.Error, stored.LastCheckError);
        Assert.DoesNotContain("as.example.test", stored.LastCheckError);
        Assert.DoesNotContain(RedirectHost, stored.LastCheckError);
        Assert.NotEqual(McpServer.StatusNeedsAuthorization, stored.Status);
    }

    [Fact]
    public async Task A_cancelled_caller_of_an_mcp_client_credentials_grant_still_sees_cancellation()
    {
        var rig = await McpClientCredentials(TimeSpan.FromSeconds(30));
        await using var _ = rig.Db;
        await AssertStaysCancellation(ct => rig.Client.ListToolsAsync(rig.Server, ct));
        Assert.DoesNotContain(rig.Transport.Requests, u => u.AbsolutePath == "/mcp");
    }

    // ── integration health check ───────────────────────────────────────────

    private static IntegrationHealthChecker Checker(IUrlGuard guard, HttpMessageHandler transport, TimeSpan budget) =>
        new(new Mapping.NoAuth(), new Mapping.PassthroughSecrets(), guard, new Clients(guard, transport),
            NullLogger<IntegrationHealthChecker>.Instance) { Timeout = budget };

    [Fact]
    public async Task An_integration_health_check_whose_redirect_check_runs_out_of_budget_reports_the_refusal_not_a_timeout()
    {
        await using var db = await IntegrationDb();
        var transport = new Transport();

        var health = await Checker(new HangingTargetCheck(), transport, Short).CheckAsync(await db.Integrations.SingleAsync(), CancellationToken.None)
            .WaitAsync(Watchdog);

        Assert.Equal(RedirectRefusedException.Code, health.ErrorCode);
        Assert.Equal(IntegrationEntity.StatusDegraded, health.Status);
        Assert.DoesNotContain("timed out", health.Error);
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task An_ordinary_health_check_timeout_is_still_a_timeout_without_a_refusal_code()
    {
        await using var db = await IntegrationDb();
        var health = await Checker(new PermissiveGuard(), new Transport(hang: true), Short)
            .CheckAsync(await db.Integrations.SingleAsync(), CancellationToken.None).WaitAsync(Watchdog);

        Assert.Contains("timed out", health.Error);
        Assert.Null(health.ErrorCode);
    }

    [Fact]
    public async Task A_cancelled_caller_of_a_health_check_still_sees_cancellation()
    {
        await using var db = await IntegrationDb();
        var row = await db.Integrations.SingleAsync();
        await AssertStaysCancellation(ct => Checker(new HangingTargetCheck(), new Transport(), TimeSpan.FromSeconds(30)).CheckAsync(row, ct));
    }

    // ── REST executor (catalogued) ─────────────────────────────────────────

    private static async Task<(AppDbContext Db, RestOperationExecutor Executor)> Executor(IUrlGuard guard, HttpMessageHandler transport, TimeSpan budget)
    {
        var db = NewDb();
        db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "example-api", Content = "openapi: 3.0.0", OperationCount = 1,
            BaseUrl = $"https://{ApiHost}", AuthType = "none", IsActive = true, AllowPrivateNetwork = false,
        });
        await db.SaveChangesAsync();
        var executor = new RestOperationExecutor(db, new Mapping.OneOperationIndex(), new Mapping.PassthroughSecrets(), guard,
            new HardeningTestUser(), new Clients(guard, transport), new Mapping.NoAuth(), new ConfigurationBuilder().Build(),
            NullLogger<RestOperationExecutor>.Instance) { RequestTimeout = budget };
        return (db, executor);
    }

    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });

    [Fact]
    public async Task The_rest_executor_and_its_chat_tool_report_a_cut_off_redirect_check_as_a_final_refusal()
    {
        var transport = new Transport();
        var (db, executor) = await Executor(new HangingTargetCheck(), transport, Short);
        await using var _ = db;

        var result = await executor.ExecuteAsync("get_status", Empty, Empty, default, CancellationToken.None).WaitAsync(Watchdog);
        Assert.Equal(RedirectRefusedException.Code, result.ErrorCode);
        Assert.DoesNotContain("timed out", result.Error);

        var tool = await new ExecuteOperationHandler(executor)
            .ExecuteAsync(JsonSerializer.SerializeToElement(new { operation_id = "get_status" }), CancellationToken.None).WaitAsync(Watchdog);
        Assert.Equal(RedirectRefusedException.Code, tool.GetProperty("error_code").GetString());
        Assert.Equal(2, transport.Requests.Count); // one per call
    }

    [Fact]
    public async Task An_ordinary_rest_executor_timeout_is_still_an_uncoded_timeout()
    {
        var (db, executor) = await Executor(new PermissiveGuard(), new Transport(hang: true), Short);
        await using var _ = db;

        var result = await executor.ExecuteAsync("get_status", Empty, Empty, default, CancellationToken.None).WaitAsync(Watchdog);

        Assert.Null(result.ErrorCode);
        Assert.Contains("timed out", result.Error);
    }

    [Fact]
    public async Task A_cancelled_caller_of_the_rest_executor_still_sees_cancellation()
    {
        var (db, executor) = await Executor(new HangingTargetCheck(), new Transport(), TimeSpan.FromSeconds(30));
        await using var _ = db;
        await AssertStaysCancellation(ct => executor.ExecuteAsync("get_status", Empty, Empty, default, ct));
    }

    // ── notifications ──────────────────────────────────────────────────────

    private static async Task<(AppDbContext Db, Guid ChannelId, PlainProtector Protector)> Channel()
    {
        var protector = new PlainProtector();
        var db = NewDb();
        var id = Guid.NewGuid();
        db.NotificationChannels.Add(new NotificationChannel
        {
            NotificationChannelId = id, Name = "example-channel", Slug = "example-channel",
            Kind = NotificationChannel.KindWebhook, WebhookUrlEncrypted = protector.Encrypt("https://hooks.example.test/secret-token"),
            Enabled = true,
        });
        await db.SaveChangesAsync();
        return (db, id, protector);
    }

    [Theory]
    [InlineData(20, 0.3)] // the attempt budget is the one that fires
    [InlineData(0.2, 30)] // the client's own timeout is the one that fires
    public async Task A_notification_whose_redirect_check_is_cut_off_is_one_coded_delivery(double clientTimeoutSeconds, double attemptSeconds)
    {
        var (db, id, protector) = await Channel();
        await using var _ = db;
        var guard = new HangingTargetCheck();
        var transport = new Transport();
        var dispatcher = new NotificationDispatcher(db, protector, guard,
            new Clients(guard, transport, TimeSpan.FromSeconds(clientTimeoutSeconds)), NullLogger<NotificationDispatcher>.Instance)
        {
            Timeout = TimeSpan.FromSeconds(attemptSeconds),
        };

        var result = await dispatcher.SendAsync(id, "hello", null, CancellationToken.None).WaitAsync(Watchdog);

        Assert.False(result.Success);
        Assert.Equal(1, result.Attempts);
        Assert.Single(transport.Requests);
        Assert.Equal(RedirectRefusedException.Code, result.ErrorCode);
        Assert.Equal("redirect refused; configure the channel's final webhook URL", result.Error);
    }

    [Fact]
    public async Task A_cancelled_caller_of_a_notification_still_sees_cancellation()
    {
        var (db, id, protector) = await Channel();
        await using var _ = db;
        var guard = new HangingTargetCheck();
        await AssertStaysCancellation(ct => new NotificationDispatcher(db, protector, guard, new Clients(guard, new Transport()),
            NullLogger<NotificationDispatcher>.Instance) { Timeout = TimeSpan.FromSeconds(30) }.SendAsync(id, "hello", null, ct));
    }

    // ── a client whose own timeout is the budget (GitHub) ──────────────────

    [Fact]
    public async Task The_github_client_reports_a_redirect_check_cut_off_by_its_client_timeout_as_a_coded_refusal()
    {
        await using var db = NewDb();
        var credentialId = Guid.NewGuid();
        var protector = new PlainProtector();
        db.Credentials.Add(new Credential
        {
            CredentialId = credentialId, Name = "example-git", Type = "git_token",
            AuthMethod = Credential.AuthMethodToken, EncryptedToken = protector.Encrypt("ghp_x"), IsActive = true,
        });
        await db.SaveChangesAsync();
        var guard = new HangingTargetCheck();
        var transport = new Transport();
        var github = new GitHubService(db, protector, guard, new Clients(guard, transport, Short), new ConfigurationBuilder().Build(),
            NullLogger<GitHubService>.Instance);

        var error = await Assert.ThrowsAsync<ValidationException>(() => github.CreateRepoAsync(
            new GitHubCreateRepoRequest { CredentialId = credentialId, Name = "example-repo" }, CancellationToken.None).WaitAsync(Watchdog));

        Assert.Equal(RedirectRefusedException.Code, error.Code);
        Assert.Single(transport.Requests);
    }

    // ── the classifier itself ──────────────────────────────────────────────

    [Fact]
    public void The_classifier_reads_through_wrapping_and_aggregates_but_never_through_a_cancelled_caller()
    {
        using var budget = new CancellationTokenSource();
        budget.Cancel();
        var interrupted = new RedirectCheckInterruptedException(307, budget.Token);
        var wrapped = new AggregateException(new InvalidOperationException("sdk"), new TaskCanceledException("wrapped", interrupted));

        Assert.Equal(RedirectRefusalReason.TargetNotChecked,
            Assert.IsType<RedirectRefusedException>(RedirectRefusedException.FromInterruptedCheck(wrapped, CancellationToken.None)).Reason);
        Assert.Null(RedirectRefusedException.FromInterruptedCheck(wrapped, budget.Token));
        Assert.Null(RedirectRefusedException.FromInterruptedCheck(new TaskCanceledException("plain"), CancellationToken.None));
    }

    // ── host-free guard text and OAuth error bodies ────────────────────────

    [Fact]
    public void A_guard_denial_message_and_log_omit_a_literal_address_and_a_looked_up_name()
    {
        var log = new RedirectTargetRefusalTests.CapturingLogger<UrlGuard>();
        var guard = new UrlGuard(new ConfigurationBuilder().Build(), log, _ => throw new SocketException((int)SocketError.HostNotFound));

        var literal = Assert.Throws<InvalidOperationException>(() => guard.EnsureSafe("http://169.254.169.254/latest"));
        var lookedUp = Assert.Throws<InvalidOperationException>(() => guard.EnsureSafe("https://secret-name.example.test/x"));

        Assert.DoesNotContain("169.254.169.254", literal.Message);
        Assert.DoesNotContain("secret-name.example.test", lookedUp.Message);
        Assert.Equal(EgressRefusedException.FinalMessage, EgressRefusedException.FromGuardDenial(literal).PublicMessage);
        Assert.Equal(EgressRefusedException.DnsMessage, EgressRefusedException.FromGuardDenial(lookedUp).PublicMessage);
        Assert.DoesNotContain("169.254.169.254", log.Text);
        Assert.DoesNotContain("secret-name.example.test", log.Text);
        Assert.Contains("reason=blocked_hostname", log.Text);
        Assert.Contains("reason=dns_resolution_failed", log.Text);
    }

    [Theory]
    [InlineData("""{"error":"invalid_request","error_description":"see https://as.example.test/token"}""", ", error=invalid_request")]
    [InlineData("""{"error":"https://as.example.test"}""", "")]
    [InlineData("not json https://as.example.test/token", "")]
    public void An_oauth_error_body_keeps_only_a_standard_error_code(string body, string suffix)
    {
        Assert.Equal(suffix, McpOAuthService.OAuthErrorSuffix(body));
        Assert.DoesNotContain("as.example.test", McpOAuthService.OAuthErrorSuffix(body));
    }
}
