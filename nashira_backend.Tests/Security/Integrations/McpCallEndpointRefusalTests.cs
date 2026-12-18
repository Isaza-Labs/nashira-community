using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using nashira_backend.Controllers;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos.Mcp;
using nashira_backend.Data.Models;
using nashira_backend.Services.Errors;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Net;
using nashira_backend.Services.Security;
using IntegrationEntity = nashira_backend.Data.Models.Integration;

namespace nashira_backend.Tests.Security.Integrations;

// The manual tool-call endpoint (POST /api/mcp/servers/{id}/call) answers a refusal the way the
// other MCP endpoints do: HTTP 400 with the refusal's code and fixed text. A refusal by the egress
// policy (at connect time or by the URL check), a refused redirect (including one whose target check
// ran out of time) and a failure whose exception graph cannot be searched in full never reach the
// last-resort handler, so neither the response nor any log line names the server's host, port or
// path. A cancelled caller still sees cancellation, and nothing is stored for any of them.
//
// Each test runs the real controller action, and a failure goes through the real exception handlers
// in the order the application registers them, all logging to one capturing provider.
public class McpCallEndpointRefusalTests
{
    private const string Secret = "secret-mcp.internal.example";
    private const string RedirectSecret = "secret-redirect.internal.example";
    private const string ServerUrl = $"https://{Secret}:8443/private/mcp";
    private static readonly string[] Markers = [Secret, RedirectSecret, ":8443", "/private"];
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(20);
    private static string HostPort => $"Connection refused ({Secret}:8443)";

    // ── logging ────────────────────────────────────────────────────────────

    private sealed class Capture : ILoggerProvider
    {
        public ConcurrentQueue<string> Records { get; } = new();
        public string Text => string.Join('\n', Records);
        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
        public void Dispose() { }

        private sealed class Logger(Capture sink, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            {
                sink.Records.Enqueue($"{category} scope: {state}");
                return null;
            }
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                sink.Records.Enqueue($"{category} {logLevel} {formatter(state, exception)} {state} {exception}");
        }
    }

    private static ILoggerFactory Factory(Capture log) =>
        LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(log));

    // ── the API ────────────────────────────────────────────────────────────

    private sealed record Answer(int Status, string Body)
    {
        public JsonElement Json => JsonDocument.Parse(Body).RootElement;
    }

    private static readonly McpCallRequest Request = new() { Tool = "t", Arguments = JsonSerializer.SerializeToElement(new { }) };

    // The action, then (for a failure) the exception handlers in Program's order. Cancellation is not
    // an answer: it propagates as it does from the endpoint.
    private static async Task<Answer> CallAsync(Rig rig, CancellationToken ct)
    {
        try
        {
            var response = await rig.Controller.Call(rig.Id, Request, rig.Factory.CreateLogger<McpServerController>(), LegacyOnlyGate(rig), ct).WaitAsync(Watchdog);
            return new Answer(200, JsonSerializer.Serialize(response.Value));
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not TimeoutException)
        {
            var context = new DefaultHttpContext();
            context.Request.Method = "POST";
            context.Request.Path = $"/api/mcp/servers/{rig.Id}/call";
            context.Response.Body = new MemoryStream();
            IExceptionHandler[] handlers =
            [
                new DomainExceptionHandler(rig.Factory.CreateLogger<DomainExceptionHandler>()),
                new UniqueViolationExceptionHandler(rig.Factory.CreateLogger<UniqueViolationExceptionHandler>()),
                new UnhandledExceptionHandler(rig.Factory.CreateLogger<UnhandledExceptionHandler>()),
            ];
            foreach (var handler in handlers)
                if (await handler.TryHandleAsync(context, ex, CancellationToken.None)) break;
            return new Answer(context.Response.StatusCode, Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
        }
    }

    // These servers are legacy: the gate only has to say so, which needs nothing but the server row.
    private static nashira_backend.Services.Ai.Enforcement.IToolCallGate LegacyOnlyGate(Rig rig) =>
        new nashira_backend.Services.Ai.Enforcement.ToolCallGate(rig.Db, new HardeningTestUser(), null!, null!, null!, null!,
            rig.Factory.CreateLogger<nashira_backend.Services.Ai.Enforcement.ToolCallGate>());

    private static void AssertNoMarkers(string text)
    {
        foreach (var marker in Markers) Assert.DoesNotContain(marker, text);
    }

    private static void AssertLogsNameNoHost(Rig rig)
    {
        var leaking = rig.Log.Records.Where(r => Markers.Any(m => r.Contains(m, StringComparison.Ordinal))).ToList();
        Assert.True(leaking.Count == 0, "log lines naming the host:\n" + string.Join("\n---\n", leaking));
    }

    private static async Task AssertNothingStoredAsync(Rig rig)
    {
        Assert.False(rig.Db.ChangeTracker.HasChanges());
        var stored = await rig.Db.McpServers.AsNoTracking().SingleAsync();
        Assert.Equal(IntegrationEntity.StatusHealthy, stored.Status);
        Assert.Null(stored.LastCheckError);
    }

    private static void AssertRefusal(Rig rig, Answer answer, string code, string logEvent)
    {
        Assert.Equal(StatusCodes.Status400BadRequest, answer.Status);
        Assert.Equal(code, answer.Json.GetProperty("code").GetString());
        AssertNoMarkers(answer.Body);
        AssertLogsNameNoHost(rig);
        Assert.Contains(logEvent, rig.Log.Text);
        Assert.DoesNotContain("unhandled.exception", rig.Log.Text);
    }

    // ── rigs ───────────────────────────────────────────────────────────────

    private sealed record Rig(AppDbContext Db, Guid Id, McpServerController Controller, ILoggerFactory Factory, Capture Log, IDisposable? Owned)
        : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Owned?.Dispose();
            Factory.Dispose();
            await Db.DisposeAsync();
        }
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public byte[]? Encrypt(string? plaintext) => plaintext is null ? null : Encoding.UTF8.GetBytes(plaintext);
        public string? Decrypt(byte[]? ciphertext) => ciphertext is null ? null : Encoding.UTF8.GetString(ciphertext);
    }

    private static async Task<(AppDbContext Db, McpServer Server)> Db(McpAuthConfig? clientCredentials = null)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"mcp-call-endpoint-{Guid.NewGuid()}").Options);
        var server = new McpServer
        {
            McpServerId = Guid.NewGuid(), Name = "srv", Url = ServerUrl, IsActive = true, Enabled = true,
            Status = IntegrationEntity.StatusHealthy,
        };
        if (clientCredentials is not null)
        {
            server.AuthType = McpServer.AuthOAuthClientCredentials;
            server.AuthConfigEncrypted = McpAuthConfigCodec.Encrypt(clientCredentials, new PlainProtector());
        }
        db.McpServers.Add(server);
        db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = server.McpServerId, Name = "t", Enabled = true, IsActive = true, InputSchemaJson = "{}" });
        await db.SaveChangesAsync();
        return (db, server);
    }

    private static Rig Build(AppDbContext db, Guid id, Capture log, ILoggerFactory factory, IMcpClient client, IDisposable? owned = null)
    {
        var service = new McpServerService(db, client, factory.CreateLogger<McpServerService>());
        return new Rig(db, id, new McpServerController(db, new HardeningTestUser(), new PlainProtector(), service, null!), factory, log, owned);
    }

    // The production MCP client stack over the given clients and URL check.
    private static async Task<Rig> RealStack(Func<ILoggerFactory, IHttpClientFactory> http, Func<ILoggerFactory, IUrlGuard> guard,
        McpAuthConfig? clientCredentials = null, TimeSpan? grantBudget = null)
    {
        var (db, server) = await Db(clientCredentials);
        var log = new Capture();
        var factory = Factory(log);
        var clients = http(factory);
        var urlGuard = guard(factory);
        var protector = new PlainProtector();
        var scopes = new ServiceCollection().AddSingleton(db).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var oauth = new McpOAuthService(clients, urlGuard, factory.CreateLogger<McpOAuthService>());
        var tokens = new McpTokenService(scopes, protector, urlGuard, clients, oauth, factory.CreateLogger<McpTokenService>())
        {
            RequestTimeout = grantBudget ?? Long,
        };
        var connections = new McpConnectionFactory(protector, urlGuard, tokens, db, factory.CreateLogger<McpConnectionFactory>());
        var client = new McpClient(connections, clients, factory, TimeSpan.FromSeconds(60));
        return Build(db, server.McpServerId, log, factory, client, clients as IDisposable);
    }

    // The real pinned clients (production redirect handler in front of the pinned connector, logging to
    // the capture); every lookup answers loopback, so every connection is refused at connect time.
    private sealed class RefusingClients : IHttpClientFactory, IDisposable
    {
        private readonly ServiceProvider _provider;

        public RefusingClients(ILoggerFactory logging)
        {
            var services = new ServiceCollection();
            services.AddSingleton(logging);
            services.AddLogging();
            services.AddSingleton<IUrlGuard>(new PermissiveGuard());
            services.AddSingleton<IEgressResolver>(new ScriptedResolver([IPAddress.Loopback]));
            services.AddSingleton<IEgressSocketConnector>(new ForwardingConnector(1));
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddGuardedHttpClients();
            _provider = services.BuildServiceProvider();
        }

        public HttpClient CreateClient(string name)
        {
            var policy = name.EndsWith(EgressClients.PrivateSuffix, StringComparison.Ordinal) ? EgressPolicy.Private : EgressPolicy.Public;
            var pinned = GuardedHttpClients.CreatePinnedHandler(_provider, policy, insecure: name.Contains("insecure", StringComparison.Ordinal));
            return new HttpClient(new RejectRedirectHandler(_provider.GetRequiredService<IUrlGuard>()) { InnerHandler = pinned });
        }

        public void Dispose() => _provider.Dispose();
    }

    // The production redirect handler in front of a scripted transport.
    private sealed class Clients(IUrlGuard guard, HttpMessageHandler transport) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(new RejectRedirectHandler(guard) { InnerHandler = new Keep(transport) }) { Timeout = TimeSpan.FromMinutes(3) };
        private sealed class Keep(HttpMessageHandler inner) : DelegatingHandler(inner) { protected override void Dispose(bool disposing) { } }
    }

    // Answers every request with a redirect to another private-looking address, or (hangToken) never
    // answers the token request until cancelled.
    private sealed class Redirecting(bool hangToken = false) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (hangToken && request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
                await Task.Delay(Timeout.Infinite, ct);
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri($"https://{RedirectSecret}:8443/private/next");
            return response;
        }
    }

    // The redirect target's check never finishes on its own; it ends only when cancelled.
    private sealed class HangingTargetCheck : IUrlGuard
    {
        public void EnsureSafe(string url, bool allowPrivate = false) { }
        public async Task<bool> IsAllowedQuietlyAsync(string url, bool allowPrivate, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return true;
        }
    }

    private static McpAuthConfig ClientCredentials() => new()
    {
        ClientId = "cid", ClientSecret = "csec", TokenUrl = $"https://{Secret}:8443/private/token",
        AccessToken = "stale", ExpiresAt = DateTime.UtcNow.AddHours(-1),
    };

    // ── egress refusals ────────────────────────────────────────────────────

    [Fact]
    public async Task A_connection_the_egress_policy_refuses_is_a_400_with_the_egress_code_and_names_no_host()
    {
        await using var rig = await RealStack(f => new RefusingClients(f), _ => new PermissiveGuard());

        var answer = await CallAsync(rig, CancellationToken.None);

        AssertRefusal(rig, answer, EgressRefusedException.Code, "mcp.call.egress_refused");
        Assert.Equal(EgressRefusedException.FinalMessage, answer.Json.GetProperty("error").GetString());
        await AssertNothingStoredAsync(rig);
    }

    // The MCP client library's own log lines would carry the transport exception (host:port); it is
    // given no logger, so tool sync and the health check of a refused server log no host either.
    [Fact]
    public async Task Tool_sync_and_the_health_check_of_a_refused_server_log_no_host()
    {
        await using var rig = await RealStack(f => new RefusingClients(f), _ => new PermissiveGuard());

        var sync = await Record.ExceptionAsync(() => rig.Controller.Sync(rig.Id, CancellationToken.None));
        var health = (await rig.Controller.Check(rig.Id, CancellationToken.None)).Value!;

        Assert.Equal(EgressRefusedException.Code, Assert.IsType<nashira_backend.Exceptions.ValidationException>(sync).Code);
        Assert.Equal(EgressRefusedException.Code, health.ErrorCode);
        Assert.Contains("mcp.sync.egress_refused", rig.Log.Text);
        Assert.Contains("mcp.check.egress_refused", rig.Log.Text);
        AssertLogsNameNoHost(rig);
    }

    [Fact]
    public async Task A_server_url_the_url_check_denies_is_a_400_with_the_egress_code_and_names_no_host()
    {
        await using var rig = await RealStack(f => new RefusingClients(f),
            f => new UrlGuard(new ConfigurationBuilder().Build(), f.CreateLogger<UrlGuard>(), _ => [IPAddress.Parse("10.0.0.5")]));

        var answer = await CallAsync(rig, CancellationToken.None);

        AssertRefusal(rig, answer, EgressRefusedException.Code, "mcp.call.egress_refused");
        Assert.Equal(EgressRefusedException.FinalMessage, answer.Json.GetProperty("error").GetString());
        await AssertNothingStoredAsync(rig);
    }

    // ── redirect refusals ──────────────────────────────────────────────────

    [Fact]
    public async Task A_redirect_is_a_400_with_the_redirect_code_and_names_neither_host()
    {
        await using var rig = await RealStack(_ => new Clients(new PermissiveGuard(), new Redirecting()), _ => new PermissiveGuard());

        var answer = await CallAsync(rig, CancellationToken.None);

        AssertRefusal(rig, answer, RedirectRefusedException.Code, "mcp.call.redirect_refused");
        Assert.Contains("HTTP 302", answer.Json.GetProperty("error").GetString());
        await AssertNothingStoredAsync(rig);
    }

    [Fact]
    public async Task A_token_redirect_whose_target_check_runs_out_of_time_is_a_400_with_the_redirect_code()
    {
        var guard = new HangingTargetCheck();
        await using var rig = await RealStack(_ => new Clients(guard, new Redirecting()), _ => guard, ClientCredentials(), grantBudget: Short);

        var answer = await CallAsync(rig, CancellationToken.None);

        AssertRefusal(rig, answer, RedirectRefusedException.Code, "mcp.call.redirect_refused");
        Assert.Contains($"reason={RedirectRefusalReason.TargetNotChecked}", rig.Log.Text);
        await AssertNothingStoredAsync(rig);
    }

    // ── a graph that cannot be searched in full ────────────────────────────

    private sealed class FailingMcpClient(Func<CancellationToken, Task<Exception>> failure) : IMcpClient
    {
        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(McpServer server, CancellationToken ct) =>
            throw new NotSupportedException();
        public async Task<McpCallResult> CallToolAsync(McpServer server, string toolName, JsonElement arguments, CancellationToken ct) =>
            throw await failure(ct);
    }

    // `levels` wrappers around a leaf: the leaf is on level `levels`. Every message names the host.
    private static Exception Chain(int levels)
    {
        Exception e = new HttpRequestException(HostPort);
        for (var i = 0; i < levels; i++) e = new HttpRequestException(HostPort, e);
        return e;
    }

    // One exception reached first deep and then again from level 1, where its repeated links add up.
    private static Exception SharedRevisit()
    {
        var leaf = new HttpRequestException(HostPort);
        var shared = new AggregateException(HostPort, Enumerable.Repeat<Exception>(leaf, 150));
        Exception deep = shared;
        for (var i = 0; i < 3; i++) deep = new HttpRequestException(HostPort, deep);
        return new AggregateException(HostPort, deep, shared);
    }

    private static Exception Graph(string shape) => shape switch
    {
        "chain 8" => Chain(8),
        "shared revisit" => SharedRevisit(),
        _ => new HttpRequestException(HostPort, new EgressRefusedException("loopback address")),
    };

    private static async Task<Rig> Failing(Func<CancellationToken, Task<Exception>> failure)
    {
        var (db, server) = await Db();
        var log = new Capture();
        var factory = Factory(log);
        return Build(db, server.McpServerId, log, factory, new FailingMcpClient(failure));
    }

    [Theory]
    [InlineData("chain 8")]
    [InlineData("shared revisit")]
    public async Task A_failure_whose_graph_cannot_be_searched_in_full_is_a_400_with_fixed_text(string shape)
    {
        await using var rig = await Failing(_ => Task.FromResult(Graph(shape)));

        var answer = await CallAsync(rig, CancellationToken.None);

        AssertRefusal(rig, answer, EgressRefusedException.Code, "mcp.call.egress_refused");
        Assert.Equal(EgressRefusedException.FinalMessage, answer.Json.GetProperty("error").GetString());
        Assert.Contains($"reason={EgressRefusedException.IncompleteReason}", rig.Log.Text);
        await AssertNothingStoredAsync(rig);
    }

    // ── cancellation ───────────────────────────────────────────────────────

    [Fact]
    public async Task A_cancelled_caller_of_a_real_call_sees_cancellation_and_nothing_is_stored()
    {
        await using var rig = await RealStack(_ => new Clients(new PermissiveGuard(), new Redirecting(hangToken: true)), _ => new PermissiveGuard(),
            ClientCredentials());
        using var caller = new CancellationTokenSource(Short);

        var error = await Record.ExceptionAsync(() => CallAsync(rig, caller.Token));

        Assert.IsAssignableFrom<OperationCanceledException>(error);
        await AssertNothingStoredAsync(rig);
        AssertLogsNameNoHost(rig);
    }

    // A failure that arrives as the caller cancels, and that holds a refusal or cannot be searched in
    // full, is still cancellation: no 400 refusal answer.
    [Theory]
    [InlineData("refusal")]
    [InlineData("chain 8")]
    [InlineData("shared revisit")]
    public async Task A_cancelled_caller_sees_cancellation_whatever_the_failure_holds(string shape)
    {
        await using var rig = await Failing(async ct =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { }
            return Graph(shape);
        });
        using var caller = new CancellationTokenSource(Short);

        var error = await Record.ExceptionAsync(() => CallAsync(rig, caller.Token));

        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.DoesNotContain("mcp.call.egress_refused", rig.Log.Text);
        Assert.DoesNotContain("mcp.call.redirect_refused", rig.Log.Text);
        await AssertNothingStoredAsync(rig);
    }
}
