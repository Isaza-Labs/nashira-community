using System.Net;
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
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Ai.SelfCorrection;
using nashira_backend.Services.Ai.Tools;
using nashira_backend.Services.Ai.Tools.Handlers;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Inventory;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Net;
using nashira_backend.Services.Security;
using nashira_backend.Services.Trace;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Handlers;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Mapping = nashira_backend.Tests.RedirectRefusalMappingTests;

namespace nashira_backend.Tests.Security.Integrations;

// Budgets nest: the REST executor's request budget wraps integration authentication, whose token
// request has a budget of its own; the MCP call deadline wraps the token grant. Whichever budget
// cuts off a redirect-target check, the classifier asks whether the ORIGINAL caller stopped waiting
// (RequestBudget records it behind every budget), so the result is a final redirect_refused while
// that caller waits, and cancellation once it has cancelled, at every consumer: the executor, the
// chat dispatcher, the integration action, the MCP step and chat handler, MCP health and the OAuth
// callback. The interruption search is bounded and de-duplicated and says when it could not finish.
public class NestedBudgetAndCallerCancellationTests
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(20);

    // ── doubles ────────────────────────────────────────────────────────────

    private sealed class HangingTargetCheck : IUrlGuard
    {
        public void EnsureSafe(string url, bool allowPrivate = false) { }
        public async Task<bool> IsAllowedQuietlyAsync(string url, bool allowPrivate, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return true;
        }
    }

    // /token either redirects (its target check then hangs) or never answers; anything else answers 200.
    private sealed class Transport(bool tokenHangs = false) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Requests) Requests.Add(request.RequestUri!);
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/token" && tokenHangs)
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            if (path is "/token" or "/api/dcim/devices/")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://elsewhere.example.test/next");
                return redirect;
            }
            if (path == "/mcp") return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Clients(IUrlGuard guard, HttpMessageHandler transport, TimeSpan? timeout = null) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            var client = new HttpClient(new RejectRedirectHandler(guard) { InnerHandler = new Keep(transport) });
            if (timeout is { } t) client.Timeout = t;
            return client;
        }
        private sealed class Keep(HttpMessageHandler inner) : DelegatingHandler(inner) { protected override void Dispose(bool disposing) { } }
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public byte[]? Encrypt(string? plaintext) => plaintext is null ? null : Encoding.UTF8.GetBytes(plaintext);
        public string? Decrypt(byte[]? ciphertext) => ciphertext is null ? null : Encoding.UTF8.GetString(ciphertext);
    }

    private static AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"nested-budget-{Guid.NewGuid()}").Options);

    private static IServiceScopeFactory Scopes(AppDbContext? db = null)
    {
        var services = new ServiceCollection().AddSingleton<ISecretResolver>(new Mapping.PassthroughSecrets());
        services.AddScoped<MutableCurrentUser>();
        if (db is not null) services.AddSingleton(db);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static async Task<T> Run<T>(Func<CancellationToken, Task<T>> run, CancellationToken caller) => await run(caller).WaitAsync(Watchdog);

    private static async Task AssertCancellation(Func<CancellationToken, Task> run)
    {
        using var caller = new CancellationTokenSource(Short);
        var error = await Record.ExceptionAsync(() => run(caller.Token).WaitAsync(Watchdog));
        Assert.IsAssignableFrom<OperationCanceledException>(error);
    }

    // ── the REST executor with real integration OAuth ──────────────────────

    private sealed record ExecutorRig(AppDbContext Db, Transport Transport, RestOperationExecutor Executor);

    private static async Task<ExecutorRig> Executor(TimeSpan outer, TimeSpan inner, bool tokenHangs = false)
    {
        var db = NewDb();
        var integrationId = Guid.NewGuid();
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = integrationId, Name = "example-api", Slug = "example-api", Type = "generic", BaseUrl = "https://api.example.test",
            AuthConfig = """{"method":"oauth2_client_credentials","token_url":"https://as.example.test/token","client_id":"cid","client_secret":"secret"}""",
            IsActive = true, Enabled = true,
        });
        db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "example-api", Content = "openapi: 3.0.0", OperationCount = 1,
            BaseUrl = null, IntegrationId = integrationId, AuthType = "none", AllowPrivateNetwork = false, IsActive = true,
        });
        await db.SaveChangesAsync();
        var guard = new HangingTargetCheck();
        var transport = new Transport(tokenHangs);
        var clients = new Clients(guard, transport);
        var tokens = new IntegrationOAuthTokenService(Scopes(), guard, clients, NullLogger<IntegrationOAuthTokenService>.Instance) { RequestTimeout = inner };
        var applier = new IntegrationAuthApplier(new Mapping.PassthroughSecrets(), tokens, db, new PlainProtector(), new HardeningTestUser(),
            NullLogger<IntegrationAuthApplier>.Instance);
        var executor = new RestOperationExecutor(db, new Mapping.OneOperationIndex(), new Mapping.PassthroughSecrets(), guard,
            new HardeningTestUser(), clients, applier, new ConfigurationBuilder().Build(), NullLogger<RestOperationExecutor>.Instance)
        {
            RequestTimeout = outer,
        };
        return new ExecutorRig(db, transport, executor);
    }

    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });

    [Theory]
    [InlineData(true)]  // the executor's own budget is the shorter one (the token request's budget still runs)
    [InlineData(false)] // the token request's budget is the shorter one
    public async Task A_token_redirect_cut_off_during_executor_authentication_is_a_final_refusal(bool outerShorter)
    {
        var rig = await Executor(outerShorter ? Short : Long, outerShorter ? Long : Short);
        await using var _ = rig.Db;

        var result = await Run(ct => rig.Executor.ExecuteAsync("get_status", Empty, Empty, default, ct), CancellationToken.None);

        Assert.Equal(RedirectRefusedException.Code, result.ErrorCode);
        Assert.DoesNotContain("elsewhere.example.test", result.Error);
        Assert.Equal("/token", Assert.Single(rig.Transport.Requests).AbsolutePath); // the API was never called
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_chat_dispatcher_does_not_correct_or_rerun_a_cut_off_authentication(bool outerShorter)
    {
        var rig = await Executor(outerShorter ? Short : Long, outerShorter ? Long : Short);
        await using var _ = rig.Db;
        var (dispatcher, handler, store) = Dispatcher(new ExecuteOperationHandler(rig.Executor));

        var output = await Run(ct => dispatcher.DispatchAsync("execute_operation",
            JsonSerializer.SerializeToElement(new { operation_id = "get_status" }), ct), CancellationToken.None);

        Assert.False(output.Success);
        Assert.Equal(RedirectRefusedException.Code, output.Result.GetProperty("error_code").GetString());
        Assert.Equal(1, handler.Calls);
        Assert.Equal(0, store.Lookups);
        Assert.Single(rig.Transport.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_plain_slow_token_endpoint_is_still_a_retryable_timeout(bool outerShorter)
    {
        var rig = await Executor(outerShorter ? Short : Long, outerShorter ? Long : Short, tokenHangs: true);
        await using var _ = rig.Db;

        var result = await Run(ct => rig.Executor.ExecuteAsync("get_status", Empty, Empty, default, ct), CancellationToken.None);

        Assert.Null(result.ErrorCode);
        Assert.Contains("timed out", result.Error);
    }

    [Fact]
    public async Task A_cancelled_caller_of_executor_authentication_still_sees_cancellation()
    {
        var rig = await Executor(Long, Long);
        await using var _ = rig.Db;
        await AssertCancellation(ct => rig.Executor.ExecuteAsync("get_status", Empty, Empty, default, ct));
    }

    // ── the integration action with real integration OAuth ─────────────────

    private static async Task<(AppDbContext Db, IntegrationActionSnippetHandler Handler)> Action(bool tokenHangs)
    {
        var db = NewDb();
        var id = Guid.NewGuid();
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = id, Name = "example-api", Slug = "example-api", Type = "generic", BaseUrl = "https://api.example.test",
            AuthConfig = """{"method":"oauth2_client_credentials","token_url":"https://as.example.test/token","client_id":"cid","client_secret":"secret"}""",
            IsActive = true, Enabled = true,
        });
        db.IntegrationActions.Add(new IntegrationAction
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = id, OperationId = "get_status", Name = "get-status", Method = "GET", Path = "/status", ReadOnly = true,
        });
        await db.SaveChangesAsync();
        var guard = new HangingTargetCheck();
        var clients = new Clients(guard, new Transport(tokenHangs));
        var tokens = new IntegrationOAuthTokenService(Scopes(), guard, clients, NullLogger<IntegrationOAuthTokenService>.Instance) { RequestTimeout = Long };
        var applier = new IntegrationAuthApplier(new Mapping.PassthroughSecrets(), tokens, db, new PlainProtector(), new HardeningTestUser(),
            NullLogger<IntegrationAuthApplier>.Instance);
        return (db, new IntegrationActionSnippetHandler(db, applier, new Mapping.PassthroughSecrets(), guard, clients,
            NullLogger<IntegrationActionSnippetHandler>.Instance));
    }

    [Theory]
    [InlineData(true)]  // the token endpoint never answers
    [InlineData(false)] // the token endpoint redirects and its target check hangs
    public async Task A_cancelled_caller_of_an_integration_action_during_real_oauth_sees_cancellation_not_a_retryable_auth_failure(bool tokenHangs)
    {
        var (db, handler) = await Action(tokenHangs);
        await using var _ = db;
        await AssertCancellation(ct => handler.ExecuteAsync(
            Mapping.Request(Snippet.TypeIntegrationAction, new { integration = "example-api", action = "get_status" }), ct));
    }

    // ── MCP: step, chat handler, dispatcher, health, OAuth callback ────────

    private sealed record McpRig(AppDbContext Db, McpServer Server, Transport Transport, McpServerService Service);

    private static async Task<McpRig> Mcp(bool tokenHangs = true)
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
        var transport = new Transport(tokenHangs);
        var http = new Clients(guard, transport);
        var oauth = new McpOAuthService(http, guard, NullLogger<McpOAuthService>.Instance);
        var tokens = new McpTokenService(Scopes(db), protector, guard, http, oauth, NullLogger<McpTokenService>.Instance) { RequestTimeout = Long };
        var connections = new McpConnectionFactory(protector, guard, tokens, db, NullLogger<McpConnectionFactory>.Instance);
        var client = new McpClient(connections, http, NullLoggerFactory.Instance, Long);
        return new McpRig(db, server, transport, new McpServerService(db, client, NullLogger<McpServerService>.Instance));
    }

    [Fact]
    public async Task A_cancelled_caller_of_an_mcp_step_sees_cancellation_not_a_retryable_mcp_error()
    {
        var rig = await Mcp();
        await using var _ = rig.Db;
        await AssertCancellation(ct => new McpCallSnippetHandler(rig.Db, rig.Service)
            .ExecuteAsync(Mapping.Request(Snippet.TypeMcpCall, new { server = "srv", tool = "t" }), ct));
    }

    [Fact]
    public async Task A_cancelled_caller_of_the_mcp_chat_handler_and_the_dispatcher_sees_cancellation()
    {
        var rig = await Mcp();
        await using var _ = rig.Db;
        var mcpHandler = new McpCallHandler(rig.Db, new HardeningTestUser(), rig.Service, NullLogger<McpCallHandler>.Instance);
        var args = JsonSerializer.SerializeToElement(new { server = "srv", tool = "t", arguments = new { } });

        await AssertCancellation(ct => mcpHandler.ExecuteAsync(args, ct));

        var (dispatcher, counted, store) = Dispatcher(mcpHandler);
        await AssertCancellation(ct => dispatcher.DispatchAsync(counted.Name, args, ct));
        Assert.Equal(0, store.Lookups); // no correction was looked for, so nothing could re-run the call
    }

    [Fact]
    public async Task A_cancelled_caller_of_an_mcp_health_check_sees_cancellation_and_stores_nothing()
    {
        var rig = await Mcp();
        await using var _ = rig.Db;

        await AssertCancellation(ct => rig.Service.CheckAsync(rig.Server.McpServerId, ct));

        // Nothing was even attempted: no status or error was set on the tracked row (a save under the
        // cancelled token would fail anyway, so the stored row alone would not show it).
        Assert.False(rig.Db.ChangeTracker.HasChanges());
        var stored = await rig.Db.McpServers.AsNoTracking().SingleAsync();
        Assert.Equal(IntegrationEntity.StatusHealthy, stored.Status);
        Assert.Null(stored.LastCheckError);
    }

    [Fact]
    public async Task A_cancelled_caller_of_an_mcp_tool_sync_sees_cancellation_and_stores_nothing()
    {
        var rig = await Mcp();
        await using var _ = rig.Db;

        await AssertCancellation(ct => rig.Service.SyncToolsAsync(rig.Server.McpServerId, ct));

        Assert.False(rig.Db.ChangeTracker.HasChanges()); // no status, error or tool row was touched
        var stored = await rig.Db.McpServers.AsNoTracking().SingleAsync();
        Assert.Equal(IntegrationEntity.StatusHealthy, stored.Status);
        Assert.Null(stored.LastCheckError);
        Assert.Null((await rig.Db.McpTools.AsNoTracking().SingleAsync()).DisappearedAt);
    }

    [Fact]
    public async Task A_cancelled_caller_of_the_oauth_callback_sees_cancellation_and_the_status_is_kept()
    {
        var protector = new PlainProtector();
        await using var db = NewDb();
        var server = new McpServer
        {
            McpServerId = Guid.NewGuid(), Name = "srv", Url = "https://mcp.example.test/mcp", IsActive = true, Enabled = true,
            AuthType = McpServer.AuthOAuthAuthorizationCode, Status = IntegrationEntity.StatusHealthy,
            AuthConfigEncrypted = McpAuthConfigCodec.Encrypt(new McpAuthConfig
            {
                ClientId = "cid", TokenUrl = "https://as.example.test/token", AuthorizationEndpoint = "https://as.example.test/authorize",
                CodeVerifier = "verifier", StateNonce = "nonce", RedirectUri = "https://app.example.test/callback",
                PendingInitiatedBy = OAuthInitiator.AdminId,
            }, protector),
        };
        OAuthInitiator.Bind(server, protector);
        OAuthInitiator.AddAdmin(db);
        db.McpServers.Add(server);
        await db.SaveChangesAsync();
        var guard = new HangingTargetCheck();
        var oauth = new McpOAuthService(new Clients(guard, new Transport(tokenHangs: true)), guard, NullLogger<McpOAuthService>.Instance) { HttpTimeout = Long };
        var dp = new EphemeralDataProtectionProvider();
        var state = dp.CreateProtector("nashira.mcp.oauth-state").ToTimeLimitedDataProtector()
            .Protect(JsonSerializer.Serialize(new { s = server.McpServerId.ToString(), n = "nonce" }), TimeSpan.FromMinutes(5));
        var flow = new McpOAuthFlowService(db, oauth, protector, dp, new ConfigurationBuilder().Build(), NullLogger<McpOAuthFlowService>.Instance);

        await AssertCancellation(ct => flow.HandleCallbackAsync(server.McpServerId, "code", state, null, "https://app.example.test/callback", ct));

        Assert.False(db.ChangeTracker.HasChanges()); // needs_authorization was not even set on the tracked row
        Assert.Equal(IntegrationEntity.StatusHealthy, (await db.McpServers.AsNoTracking().SingleAsync()).Status);
    }

    // A failure too deep to inspect is stored and returned as fixed text with a final code, never as
    // the exception's own message: the egress search runs first over the same shared walk and fails
    // closed as an incomplete inspection (the boundary depth itself is in ExceptionGraphAgreementTests).
    private sealed class DeepFailureClient : IMcpClient
    {
        private static Exception Deep()
        {
            Exception e = new HttpRequestException("Connection refused (secret-mcp.internal.example:8443)");
            for (var i = 0; i < 12; i++) e = new InvalidOperationException("wrap", e);
            return e;
        }
        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(McpServer server, CancellationToken ct) =>
            Task.FromException<IReadOnlyList<McpToolDescriptor>>(Deep());
        public Task<McpCallResult> CallToolAsync(McpServer server, string toolName, JsonElement arguments, CancellationToken ct) =>
            Task.FromException<McpCallResult>(Deep());
    }

    [Fact]
    public async Task Mcp_sync_and_check_store_fixed_text_when_the_failure_is_too_deep_to_inspect()
    {
        await using var db = NewDb();
        var id = Guid.NewGuid();
        db.McpServers.Add(new McpServer { McpServerId = id, Name = "srv", Url = "https://mcp.example.test/mcp", IsActive = true, Enabled = true });
        await db.SaveChangesAsync();
        var service = new McpServerService(db, new DeepFailureClient(), NullLogger<McpServerService>.Instance);

        var sync = await Assert.ThrowsAsync<ValidationException>(() => service.SyncToolsAsync(id, CancellationToken.None));
        Assert.Equal(EgressRefusedException.Code, sync.Code);
        Assert.DoesNotContain("secret-mcp", sync.Message);

        var check = await service.CheckAsync(id, CancellationToken.None);
        Assert.Equal(EgressRefusedException.Code, check.ErrorCode);
        Assert.Equal(EgressRefusedException.FinalMessage, check.Error);
        Assert.Equal(EgressRefusedException.FinalMessage, (await db.McpServers.AsNoTracking().SingleAsync()).LastCheckError);
    }

    // ── NetBox (its client timeout is the budget) ──────────────────────────

    private static InventorySource NetBoxSource() => new()
    {
        InventorySourceId = Guid.NewGuid(), Name = "lab", Kind = InventorySource.KindNetBox, BaseUrl = "https://netbox.example.test",
    };

    [Fact]
    public async Task A_netbox_sync_whose_redirect_check_is_cut_off_by_the_client_timeout_is_a_final_refusal()
    {
        await using var db = NewDb();
        var guard = new HangingTargetCheck();
        var transport = new Transport();
        var sync = new NetBoxSyncService(db, new HardeningTestUser(), new Mapping.PassthroughSecrets(), guard,
            new Clients(guard, transport, Short), NullLogger<NetBoxSyncService>.Instance);

        var error = await Assert.ThrowsAsync<ValidationException>(() => sync.SyncAsync(NetBoxSource(), dryRun: true, CancellationToken.None).WaitAsync(Watchdog));

        Assert.Equal(RedirectRefusedException.Code, error.Code);
        Assert.DoesNotContain("netbox.example.test", error.Message);
        Assert.DoesNotContain("elsewhere.example.test", error.Message);
        Assert.Equal("/api/dcim/devices/", Assert.Single(transport.Requests).AbsolutePath);
    }

    [Fact]
    public async Task A_cancelled_caller_of_a_netbox_sync_still_sees_cancellation()
    {
        await using var db = NewDb();
        var guard = new HangingTargetCheck();
        var sync = new NetBoxSyncService(db, new HardeningTestUser(), new Mapping.PassthroughSecrets(), guard,
            new Clients(guard, new Transport(), Long), NullLogger<NetBoxSyncService>.Instance);

        await AssertCancellation(ct => sync.SyncAsync(NetBoxSource(), true, ct));
    }

    private sealed class HangingDevices : HttpMessageHandler
    {
        public int Requests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task A_plain_netbox_timeout_is_not_reported_as_a_redirect_refusal()
    {
        await using var db = NewDb();
        var transport = new HangingDevices();
        var sync = new NetBoxSyncService(db, new HardeningTestUser(), new Mapping.PassthroughSecrets(), new PermissiveGuard(),
            new Clients(new PermissiveGuard(), transport, Short), NullLogger<NetBoxSyncService>.Instance);

        var error = await Record.ExceptionAsync(() => sync.SyncAsync(NetBoxSource(), true, CancellationToken.None).WaitAsync(Watchdog));

        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.DoesNotContain("redirect", error!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, transport.Requests);
    }

    // ── the interruption search ────────────────────────────────────────────

    private static RedirectCheckInterruptedException Marker()
    {
        using var budget = new CancellationTokenSource();
        budget.Cancel();
        return new RedirectCheckInterruptedException(302, budget.Token);
    }

    [Fact]
    public void Repeated_aggregate_children_do_not_exhaust_the_search_before_a_later_marker()
    {
        var repeated = new InvalidOperationException("the same child, many times");
        var graph = new AggregateException(Enumerable.Repeat<Exception>(repeated, 200).Append(new TaskCanceledException("wrapped", Marker())));

        var result = RedirectRefusedException.FromInterruptedCheck(graph, CancellationToken.None);

        Assert.Equal(RedirectRefusalReason.TargetNotChecked, Assert.IsType<RedirectRefusedException>(result).Reason);
    }

    [Fact]
    public void A_very_wide_aggregate_stops_the_search_and_fails_closed()
    {
        var graph = new AggregateException(Enumerable.Range(0, 400).Select(i => (Exception)new InvalidOperationException($"child {i}"))
            .Append(new TaskCanceledException("wrapped", Marker())));

        var result = RedirectRefusedException.FromInterruptedCheck(graph, CancellationToken.None);

        Assert.Equal(EgressRefusedException.IncompleteReason, EgressRefusedException.Find(Assert.IsType<HttpRequestException>(result))?.Reason);
    }

    [Fact]
    public void A_marker_below_the_depth_limit_stops_the_search_and_fails_closed()
    {
        Exception e = Marker();
        for (var i = 0; i < 12; i++) e = new InvalidOperationException($"wrap {i}", e);

        var result = RedirectRefusedException.FromInterruptedCheck(e, CancellationToken.None);

        Assert.Equal(EgressRefusedException.IncompleteReason, EgressRefusedException.Find(Assert.IsType<HttpRequestException>(result))?.Reason);
    }

    [Fact]
    public void A_searched_graph_without_a_marker_and_a_cancelled_caller_are_both_no_refusal()
    {
        Assert.Null(RedirectRefusedException.FromInterruptedCheck(new TaskCanceledException("plain", new TimeoutException()), CancellationToken.None));
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        Assert.Null(RedirectRefusedException.FromInterruptedCheck(new TaskCanceledException("wrapped", Marker()), caller.Token));
    }

    [Fact]
    public void A_nested_budget_is_judged_by_the_original_caller_behind_it()
    {
        using var caller = new CancellationTokenSource();
        using var outer = RequestBudget.Start(caller.Token, Timeout.InfiniteTimeSpan);
        using var inner = RequestBudget.Start(outer.Token, Timeout.InfiniteTimeSpan);

        Assert.Equal(caller.Token, RequestBudget.OriginalOf(inner.Token));
        Assert.Equal(caller.Token, inner.Caller);
        Assert.NotNull(RedirectRefusedException.FromInterruptedCheck(new TaskCanceledException("wrapped", Marker()), outer.Token));
        caller.Cancel();
        Assert.Null(RedirectRefusedException.FromInterruptedCheck(new TaskCanceledException("wrapped", Marker()), outer.Token));
    }

    // ── the chat dispatcher harness ────────────────────────────────────────

    private static (ToolDispatcher Dispatcher, CountingHandler Handler, Store Store) Dispatcher(IToolHandler inner)
    {
        var handler = new CountingHandler(inner);
        var store = new Store();
        var registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
        registry.Register(handler);
        var services = new ServiceCollection().AddSingleton(handler).BuildServiceProvider();
        var dispatcher = new ToolDispatcher(registry, services, new HardeningTestUser(),
            new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new OpenGuard(), new NoAutonomy(), new NoAudit(),
            new SelfCorrectionEngine(store, NullLogger<SelfCorrectionEngine>.Instance), NullLogger<ToolDispatcher>.Instance, new NoTrace());
        return (dispatcher, handler, store);
    }

    private sealed class CountingHandler(IToolHandler inner) : IToolHandler
    {
        public int Calls;
        public string Name => inner.Name;
        public string Description => inner.Description;
        public JsonElement ParametersSchema => inner.ParametersSchema;
        public Task<JsonElement> ExecuteAsync(JsonElement args, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return inner.ExecuteAsync(args, ct);
        }
    }

    // Offers a parameter adjustment for any error, so a retry is always available.
    private sealed class Store : ILearningsStore
    {
        public int Lookups;
        public Task<AgentLearning?> FindBestFixAsync(string toolName, string serviceType, string errorMessage, CancellationToken ct)
        {
            Interlocked.Increment(ref Lookups);
            return Task.FromResult<AgentLearning?>(new AgentLearning
            {
                AgentLearningId = Guid.NewGuid(), FixStrategy = AgentLearning.StrategyParameterAdjust,
                FixParamsJson = """{"query_params":{"example":"1"}}""", Confidence = 0.9,
            });
        }
        public Task RecordOutcomeAsync(Guid learningId, bool success, CancellationToken ct) => Task.CompletedTask;
        public Task RecordDiscoveredAsync(string errorPattern, string errorCategory, string serviceType,
            string toolName, string fixStrategy, string? fixParamsJson, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class OpenGuard : IToolResourceGuard
    {
        public Task<string?> DenyReasonAsync(string toolName, JsonElement args, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class NoAutonomy : IToolAutonomyResolver
    {
        public Task<bool> IsReadOnlyCallAsync(string toolName, JsonElement args, CancellationToken ct) => Task.FromResult(false);
    }

    private sealed class NoAudit : IAuditLogger
    {
        public Task LogAsync(string entityType, Guid? entityId, string action, object? before = null, object? after = null,
            CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class NoTrace : ITraceLogger
    {
        public void Event(string category, string action, object? metadata = null, string? error = null, int? durationMs = null) { }
        public ITraceScope Begin(string category, string action, object? metadata = null) => new Scope();
        private sealed class Scope : ITraceScope
        {
            public void Complete(object? metadata = null) { }
            public void Fail(string error, object? metadata = null) { }
            public void Dispose() { }
        }
    }
}
