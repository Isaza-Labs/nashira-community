using System.Diagnostics;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using nashira_backend.Configuration.Modules;
using nashira_backend.Controllers;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Errors;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Modules;
using nashira_backend.Services.Security;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;

namespace nashira_backend.Tests.Security.Integrations;

// What an MCP server returns is screened before any sink, with the real service: the manual endpoint's
// HTTP response (text and structured result), and the service's own log line and stored health text for a
// call that failed to authenticate upstream. A legacy server's manual result is handed on as before.
public class HubOutputTests
{
    private const string AwsKey = "AKIAIOSFODNN7EXAMPLE";
    // Built at run time, so no token-shaped literal is in the source.
    private static readonly string GitHubToken = "gh" + "p_" + "abcdefghijklmnopqrstuvwxyz0123456789";

    private sealed class Only(params Type[] controllers) : ControllerFeatureProvider
    {
        protected override bool IsController(TypeInfo typeInfo) => controllers.Contains(typeInfo.AsType());
    }

    private sealed class OperatorScheme(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "operator")], "test")), "test")));
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public byte[]? Encrypt(string? plaintext) => plaintext is null ? null : Encoding.UTF8.GetBytes(plaintext);
        public string? Decrypt(byte[]? ciphertext) => ciphertext is null ? null : Encoding.UTF8.GetString(ciphertext);
    }

    // Errors the pipeline logged, so a failed request says why.
    private sealed class Errors : ILoggerProvider, ILogger
    {
        public static readonly List<string> Seen = [];
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error) lock (Seen) Seen.Add(formatter(state, exception) + " " + exception);
        }
    }

    // The manual endpoint through the MVC pipeline the application runs, in process (no socket, no port).
    private static RequestDelegate Pipeline(AppDbContext db, ICurrentUser me, IMcpServerService service, IToolCallGate gate)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(new Errors()));
        services.AddSingleton(new DiagnosticListener("hub-output"));
        services.AddSingleton<DiagnosticSource>(sp => sp.GetRequiredService<DiagnosticListener>());
        services.AddControllers(options =>
            {
                options.Conventions.Add(new ModuleControllerConvention());
                options.Filters.Add<ModuleAvailabilityFilter>();
                options.Filters.Add<AuditMutationFilter>();
            })
            .AddApplicationPart(typeof(McpServerController).Assembly)
            .ConfigureApplicationPartManager(m =>
            {
                foreach (var p in m.FeatureProviders.OfType<ControllerFeatureProvider>().ToList()) m.FeatureProviders.Remove(p);
                m.FeatureProviders.Add(new Only(typeof(McpServerController)));
            });
        services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, OperatorScheme>("test", _ => { });
        services.AddAuthorization(options =>
        {
            options.AddPolicy("Admin", p => p.RequireRole("admin"));
            options.AddPolicy("Operator", p => p.RequireRole("admin", "operator"));
            options.AddPolicy("Viewer", p => p.RequireAuthenticatedUser());
            options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
        });
        services.AddProblemDetails();
        services.AddExceptionHandler<DomainExceptionHandler>();
        services.AddExceptionHandler<UniqueViolationExceptionHandler>();
        services.AddExceptionHandler<UnhandledExceptionHandler>();
        services.AddSingleton(ModuleSelection.Parse(null));
        services.AddSingleton(db);
        services.AddSingleton(me);
        services.AddSingleton<ISecretProtector>(new PlainProtector());
        services.AddSingleton(Kit.Audit(db, me));
        services.AddSingleton(service);
        services.AddSingleton(gate);
        var provider = services.BuildServiceProvider();
        var app = new ApplicationBuilder(provider);
        app.UseExceptionHandler();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseEndpoints(e => e.MapControllers());
        var pipeline = app.Build();
        return async context =>
        {
            using var scope = provider.CreateScope();
            context.RequestServices = scope.ServiceProvider;
            await pipeline(context);
        };
    }

    private static async Task<(int Status, string Body)> PostAsync(RequestDelegate pipeline, string path, string body)
    {
        var context = new DefaultHttpContext();
        var bytes = Encoding.UTF8.GetBytes(body);
        context.Request.Method = "POST";
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("localhost");
        context.Request.Path = path;
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = bytes.Length;
        context.Request.Body = new MemoryStream(bytes);
        var response = new MemoryStream();
        context.Response.Body = response;
        await pipeline(context);
        return (context.Response.StatusCode, Encoding.UTF8.GetString(response.ToArray()));
    }

    private static void Clean(string text)
    {
        Assert.DoesNotContain(AwsKey, text);
        Assert.DoesNotContain(GitHubToken, text);
        Assert.DoesNotContain("\u0007", text, StringComparison.Ordinal);
        Assert.DoesNotContain("‮", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u0007", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\\u202E", text, StringComparison.OrdinalIgnoreCase);
    }

    private static McpCallResult Dirty() => new(
        $"ok {AwsKey} \u0007bell ‮turned",
        JsonDocument.Parse($$"""{"token":"{{GitHubToken}}","note":"x\u0007y"}""").RootElement.Clone(),
        false);

    [Fact]
    public async Task The_manual_call_screens_a_hub_servers_text_and_structured_result_before_answering()
    {
        var world = await ReloadVisibilityTests.McpWorldAsync();
        await using var _db = world.Db;
        world.Transport.Answer = Dirty();
        var service = new McpServerService(world.Db, world.Transport, NullLogger<McpServerService>.Instance);
        var pipeline = Pipeline(world.Db, world.Me, service, ReloadVisibilityTests.RealGate(world.Db, world.Me, new ReloadVisibilityTests.TwoOperationIndex()));

        var (status, body) = await PostAsync(pipeline, "/api/mcp/servers/00000000-0000-0000-0000-00000000000a/call", """{"tool":"list_vms","arguments":{}}""");

        Assert.True(status == 200, body + string.Join("\n", Errors.Seen));
        Assert.Equal(1, world.Transport.Calls);
        Clean(body);
        Assert.Contains("bell", body);
        Assert.Contains("turned", body);
        Assert.Contains("note", body);
    }

    [Fact]
    public async Task The_manual_call_hands_on_a_legacy_servers_result_as_before()
    {
        var db = Kit.NewDb();
        await using var _db = db;
        var me = Kit.NewUser("operator");
        var server = await Kit.McpServerAsync(db, null, origin: ConnectionOrigin.Legacy);
        db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = server.McpServerId, Name = "list_vms", Enabled = true, IsActive = true });
        await db.SaveChangesAsync();
        var transport = new ReloadVisibilityTests.Transport { Answer = Dirty() };
        var service = new McpServerService(db, transport, NullLogger<McpServerService>.Instance);
        var pipeline = Pipeline(db, me, service, ReloadVisibilityTests.RealGate(db, me, new ReloadVisibilityTests.TwoOperationIndex()));

        var (status, body) = await PostAsync(pipeline, $"/api/mcp/servers/{server.McpServerId}/call", """{"tool":"list_vms","arguments":{}}""");

        Assert.True(status == 200, body + string.Join("\n", Errors.Seen));
        Assert.Contains(AwsKey, body);
        Assert.Contains(GitHubToken, body);
    }

    // ── the service's log line and stored health text ──────────────────────

    private sealed class Captured : ILogger<McpServerService>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = state is IEnumerable<KeyValuePair<string, object?>> pairs ? string.Join("|", pairs.Select(p => $"{p.Key}={p.Value}")) : "";
            Lines.Add(formatter(state, exception) + " || " + values);
        }
    }

    [Theory]
    [InlineData(ConnectionOrigin.Hub)]
    [InlineData(ConnectionOrigin.Legacy)]
    public async Task A_call_that_fails_to_authenticate_upstream_is_logged_and_stored_without_credentials_or_control_characters(string origin)
    {
        var db = Kit.NewDb();
        await using var _db = db;
        var server = await Kit.McpServerAsync(db, Guid.NewGuid(), origin: origin);
        db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = server.McpServerId, Name = "list_vms", Enabled = true, IsActive = true });
        await db.SaveChangesAsync();
        var transport = new ReloadVisibilityTests.Transport
        {
            Answer = new McpCallResult($"authentication failed: token={GitHubToken} key {AwsKey} \u0007‮end", null, true),
        };
        var log = new Captured();
        var service = new McpServerService(db, transport, log);

        var result = await CallAsync(service, server);

        Assert.True(result.IsError);
        var stored = await db.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == server.McpServerId);
        Assert.Equal(nashira_backend.Data.Models.Integration.StatusDegraded, stored.Status);
        Assert.Contains("failed to authenticate upstream", stored.LastCheckError);
        Clean(stored.LastCheckError!);
        var line = Assert.Single(log.Lines, l => l.Contains("mcp.call.session_expired"));
        Clean(line);
        Assert.Contains("authentication failed", line);
    }

    // No text, only a structured result, whose credentials and control characters are written as JSON escapes
    // (the key's first letter as \u0041, the token's as \u0067, a bell and a bidi override as escapes): what
    // the log and the stored health text receive is screened on the decoded values.
    [Theory]
    [InlineData(ConnectionOrigin.Hub)]
    [InlineData(ConnectionOrigin.Legacy)]
    public async Task A_structured_only_authentication_failure_is_logged_and_stored_without_escaped_credentials_or_controls(string origin)
    {
        var db = Kit.NewDb();
        await using var _db = db;
        var server = await Kit.McpServerAsync(db, Guid.NewGuid(), origin: origin);
        db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = server.McpServerId, Name = "list_vms", Enabled = true, IsActive = true });
        await db.SaveChangesAsync();
        const string escaped = """
            {"error":"authentication failed","key":"\u0041KIAIOSFODNN7EXAMPLE","token":"\u0067hp_abcdefghijklmnopqrstuvwxyz0123456789","note":"a\u0007b\u202Ec"}
            """;
        var structured = JsonDocument.Parse(escaped).RootElement.Clone();
        Assert.Contains("\\u0041KIA", structured.GetRawText());
        var transport = new ReloadVisibilityTests.Transport { Answer = new McpCallResult("", structured, true) };
        var log = new Captured();
        var service = new McpServerService(db, transport, log);

        var result = await CallAsync(service, server);

        Assert.True(result.IsError);
        var stored = await db.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == server.McpServerId);
        Assert.Equal(nashira_backend.Data.Models.Integration.StatusDegraded, stored.Status);
        Assert.Contains("failed to authenticate upstream", stored.LastCheckError);
        var line = Assert.Single(log.Lines, l => l.Contains("mcp.call.session_expired"));
        foreach (var text in new[] { stored.LastCheckError!, line })
        {
            Clean(text);
            Assert.DoesNotContain("IOSFODNN7EXAMPLE", text);
            Assert.DoesNotContain("abcdefghijklmnopqrstuvwxyz0123456789", text);
            Assert.DoesNotContain("\\u0041", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("\\u0067", text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("authentication failed", text);
        }
    }

    // Opaque secrets in a failed authentication's answer, as text (a bare high-entropy value, and a secret-named JSON
    // field inside the text) or as a structured result: neither the log nor the stored health text keeps them.
    [Theory]
    [InlineData("text")]
    [InlineData("structured")]
    public async Task A_failed_authentications_opaque_tokens_are_neither_logged_nor_stored(string shape)
    {
        var opaque = string.Concat("Rk4Wn8Tq", "2Lz6Yp9X", "c3Vb7Hm5", "Jd1Gs0Fa");
        const string session = "sess-alpha-alpha-0001";
        var db = Kit.NewDb();
        await using var _db = db;
        var server = await Kit.McpServerAsync(db, Guid.NewGuid(), origin: ConnectionOrigin.Hub);
        db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = server.McpServerId, Name = "list_vms", Enabled = true, IsActive = true });
        await db.SaveChangesAsync();
        var answer = shape == "text"
            ? new McpCallResult($$"""unauthorized: session {{opaque}} expired {"access_token": "{{session}}"}""", null, true)
            : new McpCallResult("", JsonSerializer.SerializeToElement(new { error = "unauthorized", access_token = session, detail = opaque }), true);
        var transport = new ReloadVisibilityTests.Transport { Answer = answer };
        var log = new Captured();
        var service = new McpServerService(db, transport, log);

        await CallAsync(service, server);

        var stored = await db.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == server.McpServerId);
        Assert.Equal(nashira_backend.Data.Models.Integration.StatusDegraded, stored.Status);
        var line = Assert.Single(log.Lines, l => l.Contains("mcp.call.session_expired"));
        foreach (var text in new[] { stored.LastCheckError!, line })
        {
            Assert.DoesNotContain(session, text);
            for (var i = 0; i + 8 <= opaque.Length; i++)
                Assert.DoesNotContain(opaque.Substring(i, 8), text);
            Assert.Contains("unauthorized", text);
            Assert.Contains("access_token", text);
        }
    }

    // A hub server is called only through the gated path (the ungated one refuses hub servers); a legacy server as before.
    private static async Task<McpCallResult> CallAsync(McpServerService service, McpServer server)
    {
        var args = JsonSerializer.SerializeToElement(new { });
        if (server.Origin != ConnectionOrigin.Hub)
            return await service.CallAsync(server.McpServerId, "list_vms", args, default);
        var caller = new EnforcementTestKit.User(server.OwnerUserId ?? Guid.NewGuid(), "admin");
        return await service.CallGatedAsync(new McpCallScope(server.McpServerId, server.Name, caller), "list_vms", args, default)
               ?? throw new InvalidOperationException("the hub server was not reachable through the gated path");
    }
}
