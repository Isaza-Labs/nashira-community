using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Controllers;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos.Mcp;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Ai.SelfCorrection;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Ai.Tools;
using nashira_backend.Services.Ai.Tools.Handlers;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Security;
using nashira_backend.Services.Trace;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Handlers;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;
using Mapping = nashira_backend.Tests.RedirectRefusalMappingTests;

namespace nashira_backend.Tests.Security.Integrations;

// Every query that materializes a connection's credentials or configuration carries the caller's visibility
// and the active check itself: a connection hidden from the caller, deactivated or deleted after the gate
// allowed the call (and before that read) is not read, nothing runs against it, and the caller is answered
// exactly as for a target that does not exist. Each test makes the change at a fixed point, never by timing,
// and has a positive control in which the row stays visible and the call runs.
public class ReloadVisibilityTests
{
    internal static readonly Guid Low = new("00000000-0000-0000-0000-00000000000a");
    internal static readonly Guid SpecId = new("00000000-0000-0000-0000-00000000000b");
    internal static readonly Guid CredentialId = new("00000000-0000-0000-0000-00000000000c");

    // ── fakes ──────────────────────────────────────────────────────────────

    internal sealed class Transport : IMcpClient
    {
        public int Calls;
        public McpCallResult Answer { get; set; } = new("ok", null, false);
        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(McpServer server, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<McpToolDescriptor>>([]);
        public Task<McpCallResult> CallToolAsync(McpServer server, string toolName, JsonElement arguments, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(Answer);
        }
    }

    internal sealed class CountingAuth : IIntegrationAuthApplier
    {
        public int Calls;
        public Task ApplyAsync(HttpRequestMessage request, IntegrationEntity integration, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.CompletedTask;
        }
    }

    internal sealed class CountingSecrets : ISecretResolver
    {
        public int Calls;
        public Task<string?> ResolveAsync(string source, string idOrName, string field, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult<string?>(null);
        }
        public Task<string> SubstituteAsync(string template, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(template);
        }
        public Task<string> SubstituteAsync(string template, bool allowSessionRefs, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(template);
        }
    }

    internal sealed class OkHttp : IHttpClientFactory
    {
        public int Requests;
        public HttpClient CreateClient(string name) => new(new Handler(this));
        private sealed class Handler(OkHttp owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Interlocked.Increment(ref owner.Requests);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json") });
            }
        }
    }

    private sealed class NoDeny : IToolResourceGuard
    {
        public Task<string?> DenyReasonAsync(string toolName, JsonElement args, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class NoAutonomy : IToolAutonomyResolver
    {
        public Task<bool> IsReadOnlyCallAsync(string toolName, JsonElement args, CancellationToken ct) => Task.FromResult(false);
    }

    private sealed class NoLearnings : ILearningsStore
    {
        public Task<AgentLearning?> FindBestFixAsync(string toolName, string serviceType, string errorMessage, CancellationToken ct) =>
            Task.FromResult<AgentLearning?>(null);
        public Task RecordOutcomeAsync(Guid learningId, bool success, CancellationToken ct) => Task.CompletedTask;
        public Task RecordDiscoveredAsync(string errorPattern, string errorCategory, string serviceType,
            string toolName, string fixStrategy, string? fixParamsJson, CancellationToken ct) => Task.CompletedTask;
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

    // Two catalogued operations of one API: a read and a write.
    internal sealed class TwoOperationIndex : IApiSpecIndex
    {
        private readonly ApiOperation[] _ops =
        [
            new() { OperationId = "get_status", Api = "example-api", Method = "GET", Path = "/status" },
            new() { OperationId = "create_thing", Api = "example-api", Method = "POST", Path = "/things" },
        ];
        public Task EnsureLoadedAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ReloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<ApiOperation> All() => _ops;
        public IReadOnlyList<ApiOperation> Search(string keyword, string? api = null, string? method = null) => _ops;
        public ApiOperation? GetByOperationId(string operationId) => _ops.FirstOrDefault(o => o.OperationId == operationId);

        // The spec edited in place: the operation keeps its id and API, with another method or path.
        internal void Replace(string operationId, string method, string path)
        {
            var i = Array.FindIndex(_ops, o => o.OperationId == operationId);
            _ops[i] = new ApiOperation { OperationId = operationId, Api = _ops[i].Api, Method = method, Path = path };
        }
    }

    /// <summary>The real gate, with a change made at a fixed point of a call: before or after it evaluates, after its hidden check, or before an approval.</summary>
    internal sealed class FlippingGate(IToolCallGate inner) : IToolCallGate
    {
        public Action? BeforeEvaluate { get; set; }
        public Action? AfterEvaluate { get; set; }
        public Action? AfterHiddenCheck { get; set; }
        public Action? BeforeAuthorize { get; set; }
        public int Flipped { get; private set; }

        private void Run(ref Action? action)
        {
            if (action is null) return;
            var a = action;
            action = null;
            Flipped++;
            a();
        }

        public Task<HubToolCall?> ResolveChatCallAsync(string dispatcherTool, JsonElement args, CancellationToken ct) => inner.ResolveChatCallAsync(dispatcherTool, args, ct);
        public Task<HubToolCall?> ResolveMcpAsync(McpServer server, string tool, JsonElement arguments, CancellationToken ct) => inner.ResolveMcpAsync(server, tool, arguments, ct);
        public Task<McpServer?> FindMcpServerAsync(string name, CancellationToken ct) => inner.FindMcpServerAsync(name, ct);
        public Task<ConnectionVisibilityFilters.McpLookup> LookupMcpServerAsync(string name, CancellationToken ct) => inner.LookupMcpServerAsync(name, ct);
        public Task<HubToolCall?> ResolveActionAsync(IntegrationEntity integration, string actionName, string? operationId, JsonElement arguments, CancellationToken ct) =>
            inner.ResolveActionAsync(integration, actionName, operationId, arguments, ct);
        public Task<HubToolCall?> ResolveOperationAsync(string operationId, string? source, JsonElement args, CancellationToken ct) =>
            inner.ResolveOperationAsync(operationId, source, args, ct);
        public async Task<GateResult> EvaluateAsync(HubToolCall call, string surface, CancellationToken ct)
        {
            var before = BeforeEvaluate;
            Run(ref before);
            BeforeEvaluate = before;
            var result = await inner.EvaluateAsync(call, surface, ct);
            var a = AfterEvaluate;
            Run(ref a);
            AfterEvaluate = a;
            return result;
        }
        public async Task<bool> IsHiddenAsync(HubToolCall call, CancellationToken ct)
        {
            var hidden = await inner.IsHiddenAsync(call, ct);
            var a = AfterHiddenCheck;
            Run(ref a);
            AfterHiddenCheck = a;
            return hidden;
        }
        public IQueryable<IntegrationEntity> VisibleIntegrations(IQueryable<IntegrationEntity> integrations) => inner.VisibleIntegrations(integrations);
        public IQueryable<McpServer> VisibleServers(IQueryable<McpServer> servers) => inner.VisibleServers(servers);
        public Task<ScreenedResult> ScreenResultAsync(HubToolCall call, JsonElement result, CancellationToken ct) => inner.ScreenResultAsync(call, result, ct);
        public Task RecordRefusalAsync(HubToolCall call, string surface, string code, CancellationToken ct) => inner.RecordRefusalAsync(call, surface, code, ct);
        public Task<ApprovalOutcome> AuthorizeOrRequestAsync(HubToolCall call, GateResult evaluated, IReadOnlyCollection<Guid> offered,
            Guid? conversationId, CancellationToken ct)
        {
            var a = BeforeAuthorize;
            Run(ref a);
            BeforeAuthorize = a;
            return inner.AuthorizeOrRequestAsync(call, evaluated, offered, conversationId, ct);
        }
    }

    // ── the world ──────────────────────────────────────────────────────────

    internal static ToolCallGate RealGate(AppDbContext db, ICurrentUser user, IApiSpecIndex index) =>
        new(db, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new NoDeny(), Kit.Audit(db, user),
            index, NullLogger<ToolCallGate>.Instance, new CallApprovalService(db, user, Kit.Audit(db, user), TimeProvider.System));

    // Someone else's owner-only connection now (the change every test makes), deactivated, or deleted.
    internal static void Change(Func<AppDbContext> other, Guid id, string change)
    {
        using var db = other();
        if (change == "deactivate-spec")
        {
            db.AiApiSpecs.Single(x => x.AiApiSpecId == SpecId).IsActive = false;
            db.SaveChanges();
            return;
        }
        if (change == "rebind-spec")
        {
            // The spec now belongs to another shared integration (one the caller may see as well).
            var elsewhere = Guid.NewGuid();
            db.Integrations.Add(new IntegrationEntity
            {
                IntegrationId = elsewhere, Name = "elsewhere", Slug = "elsewhere", Type = "generic", BaseUrl = "https://elsewhere.example.test",
                IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(), Visibility = ConnectionVisibility.Shared,
            });
            db.AiApiSpecs.Single(x => x.AiApiSpecId == SpecId).IntegrationId = elsewhere;
            db.SaveChanges();
            return;
        }
        if (db.McpServers.SingleOrDefault(s => s.McpServerId == id) is { } server)
        {
            switch (change)
            {
                case "hide": server.Visibility = ConnectionVisibility.OwnerOnly; server.OwnerUserId = Guid.NewGuid(); break;
                case "deactivate": server.IsActive = false; break;
                case "delete": db.McpServers.Remove(server); break;
                default: throw new ArgumentOutOfRangeException(nameof(change));
            }
        }
        else
        {
            var row = db.Integrations.Single(i => i.IntegrationId == id);
            switch (change)
            {
                case "hide": row.Visibility = ConnectionVisibility.OwnerOnly; row.OwnerUserId = Guid.NewGuid(); break;
                case "deactivate": row.IsActive = false; break;
                case "delete": db.Integrations.Remove(row); break;
                default: throw new ArgumentOutOfRangeException(nameof(change));
            }
        }
        db.SaveChanges();
    }

    // The change, and what the spy had seen of the connection and its spec at that moment: nothing of them may be
    // read after it (a full read made while the connection was still visible is the code working as intended).
    internal sealed class Flip(List<Guid> seen, Func<AppDbContext> other, string change)
    {
        public int? SeenAtChange { get; private set; }
        public void Run()
        {
            if (change != "none") Change(other, Low, change);
            SeenAtChange = seen.Count(id => id == Low || id == SpecId);
        }
        public void NothingReadSince()
        {
            Assert.NotNull(SeenAtChange);
            Assert.Equal(SeenAtChange, seen.Count(id => id == Low || id == SpecId));
        }
    }

    private static int Refusals(AppDbContext db) =>
        db.AuditEvents.AsNoTracking().Count(a => a.EntityType == HybridAuditEvents.Tool.EntityType && a.EntityId == Low
            && ((a.AfterJson ?? "") + (a.BeforeJson ?? "")).Contains("\"outcome\":\"refused\""));

    internal sealed record McpWorld(SetWatchDb Db, Func<AppDbContext> Other, Kit.User Me, Transport Transport);

    // A shared hub MCP server someone else owns, with a credential, a read and a write tool pinned and granted to the caller;
    // or (ownedByCaller) the caller's own owner-only server, which also has a destructive tool.
    internal static async Task<McpWorld> McpWorldAsync(bool withServer = true, bool ownedByCaller = false)
    {
        var (db, other) = SetWatchDb.Create();
        var me = Kit.NewUser("operator");
        var owner = ownedByCaller ? me : Kit.NewUser("operator");
        var tools = ownedByCaller ? new[] { "list_vms", "create_vm", "delete_vm" } : ["list_vms", "create_vm"];
        if (withServer)
        {
            db.Credentials.Add(new Credential
            {
                CredentialId = CredentialId, Name = "srv-cred", Type = "token", AuthMethod = Credential.AuthMethodToken, EncryptedToken = [1, 2, 3], IsActive = true,
            });
            db.McpServers.Add(new McpServer
            {
                McpServerId = Low, Name = "srv", Url = "https://srv.example.test/mcp", IsActive = true, Enabled = true,
                Origin = ConnectionOrigin.Hub, OwnerUserId = owner.UserId,
                Visibility = ownedByCaller ? ConnectionVisibility.OwnerOnly : ConnectionVisibility.Shared,
                AuthCredentialId = CredentialId, AuthConfigEncrypted = [9, 9, 9], Status = IntegrationEntity.StatusHealthy,
            });
            foreach (var tool in tools)
                db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = Low, Name = tool, Enabled = true, IsActive = true });
            await db.SaveChangesAsync();
            await ToolManifests.StageAsync(db, ConnectionKind.Mcp, Low, tools.Select(tool => new ToolManifestInput(tool, null, """{"type":"object"}""", null,
                tool switch { "list_vms" => ToolRiskTier.Read, "create_vm" => ToolRiskTier.Write, _ => ToolRiskTier.Destructive })).ToList(),
                DateTime.UtcNow, default);
            await db.SaveChangesAsync();
            foreach (var tool in tools)
                await new ToolGrantService(db, owner, Kit.Audit(db, owner)).SetGrantAsync(Low, tool, me.UserId, true, default);
        }
        db.ChangeTracker.Clear();
        return new McpWorld(db, other, me, new Transport());
    }

    internal sealed record ApiWorld(SetWatchDb Db, Func<AppDbContext> Other, Kit.User Me, TwoOperationIndex Index);

    // A shared hub integration someone else owns, with a credential, its spec, both operations pinned as the gate
    // pins them and granted to the caller. By default its auth_config carries an inline token, which overrides the
    // linked credential's (so the credential is read but never decrypted or sent); with `inlineToken: false` the
    // integration only names the method and the linked credential supplies the token that is sent.
    internal static async Task<ApiWorld> ApiWorldAsync(bool withIntegration = true, bool inlineToken = true)
    {
        var (db, other) = SetWatchDb.Create();
        var owner = Kit.NewUser("operator");
        var me = Kit.NewUser("operator");
        var index = new TwoOperationIndex();
        if (withIntegration)
        {
            db.Credentials.Add(new Credential
            {
                CredentialId = CredentialId, Name = "api-cred", Type = "token", AuthMethod = Credential.AuthMethodToken, EncryptedToken = [1, 2, 3], IsActive = true,
            });
            db.Integrations.Add(new IntegrationEntity
            {
                IntegrationId = Low, Name = "example-api", Slug = "example-api", Type = "generic", BaseUrl = "https://api.example.test",
                IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = owner.UserId, Visibility = ConnectionVisibility.Shared,
                AuthCredentialId = CredentialId,
                AuthConfig = inlineToken ? """{"token":"integration-secret"}""" : """{"method":"bearer"}""",
            });
            db.AiApiSpecs.Add(new AiApiSpec
            {
                AiApiSpecId = SpecId, Api = "example-api", Content = "openapi: 3.0.0 # spec-secret", OperationCount = 2, IntegrationId = Low,
                AuthType = "none", AuthConfig = """{"k":"spec-secret"}""", IsActive = true,
            });
            await db.SaveChangesAsync();
            await ToolManifests.StageAsync(db, ConnectionKind.Api, Low,
                index.All().Select(op => new ToolManifestInput(ToolCallGate.OperationTool(op.OperationId),
                    string.IsNullOrEmpty(op.Summary) ? op.Description : op.Summary,
                    JsonSerializer.Serialize(new { method = op.Method.ToUpperInvariant(), path = op.Path }), null,
                    TierHeuristic.ForApiOperation(op.Method, op.OperationId))).ToList(), DateTime.UtcNow, default);
            await db.SaveChangesAsync();
            foreach (var op in index.All())
                await new ToolGrantService(db, owner, Kit.Audit(db, owner)).SetGrantAsync(Low, ToolCallGate.OperationTool(op.OperationId), me.UserId, true, default);
        }
        db.ChangeTracker.Clear();
        return new ApiWorld(db, other, me, index);
    }

    private static (SetWatchDb Db, Func<AppDbContext> Other, Kit.User Me) Parts(object world) => world switch
    {
        McpWorld m => (m.Db, m.Other, m.Me),
        ApiWorld a => (a.Db, a.Other, a.Me),
        _ => throw new ArgumentOutOfRangeException(nameof(world)),
    };

    internal static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    // The operation as the gate checks it (the integration it allowed and the operation's pinned hash): what a hub run is bound to.
    internal static CheckedOperation Checked(ApiWorld world, string operationId = "get_status") =>
        new(Low, ToolCallGate.OperationToolSha256(world.Index.All().Single(o => o.OperationId == operationId)));
    internal static readonly JsonElement JsonNull = JsonDocument.Parse("null").RootElement.Clone();

    internal static RestOperationExecutor Executor(AppDbContext db, ICurrentUser me, IApiSpecIndex index, CountingSecrets secrets, OkHttp http, CountingAuth auth) =>
        new(db, index, secrets, new Mapping.AllowAllGuard(), me, http, auth, new ConfigurationBuilder().Build(), NullLogger<RestOperationExecutor>.Instance);

    internal static ToolDispatcher Dispatcher(AppDbContext db, ICurrentUser user, IToolHandler handler, IToolCallGate gate)
    {
        var registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
        registry.Register(handler);
        var services = new ServiceCollection();
        services.AddSingleton(handler.GetType(), handler);
        return new ToolDispatcher(registry, services.BuildServiceProvider(), user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
            new NoDeny(), new NoAutonomy(), Kit.Audit(db, user), new SelfCorrectionEngine(new NoLearnings(), NullLogger<SelfCorrectionEngine>.Instance),
            NullLogger<ToolDispatcher>.Instance, new NoTrace(), gate);
    }

    internal static SnippetRequest Step(string type, object input) => new()
    {
        NodeId = "s", WorkflowId = Guid.NewGuid(), SnippetId = Guid.NewGuid(), SnippetType = type, TimeoutSeconds = 10,
        Input = JsonSerializer.SerializeToElement(input),
    };

    internal static void SameAnswer(SnippetResult expected, SnippetResult actual)
    {
        Assert.Equal(expected.Success, actual.Success);
        Assert.Equal(expected.Error, actual.Error);
        Assert.Equal(expected.ErrorCode, actual.ErrorCode);
        Assert.Equal(expected.Retryable, actual.Retryable);
        Assert.Equal(expected.Output.ValueKind == JsonValueKind.Undefined ? "" : expected.Output.GetRawText(),
            actual.Output.ValueKind == JsonValueKind.Undefined ? "" : actual.Output.GetRawText());
    }

    private static void SameAnswer(ToolCallOutput expected, ToolCallOutput actual)
    {
        Assert.Equal(expected.Result.GetRawText(), actual.Result.GetRawText());
        Assert.Equal(expected.Success, actual.Success);
        Assert.Equal(expected.Untrusted, actual.Untrusted);
        Assert.Null(actual.Approval);
    }

    // ── the MCP lookup by name ─────────────────────────────────────────────

    [Theory]
    [InlineData("none")]
    [InlineData("hide")]
    [InlineData("deactivate")]
    [InlineData("delete")]
    public async Task The_mcp_lookup_by_name_loads_a_server_only_while_the_caller_may_see_it(string change)
    {
        var seen = MaterializedIds.Record();
        var world = await McpWorldAsync();
        await using var _db = world.Db;
        var unknown = await ConnectionVisibilityFilters.LookupMcpServerAsync(world.Db, world.Me, "nowhere", default);
        seen.Clear();
        // The heads (first opening of McpServers), then the full read (the second).
        world.Db.Watch = typeof(McpServer);
        world.Db.At = world.Db.Opened<McpServer>() + 2;
        var flip = new Flip(seen, world.Other, change);
        world.Db.Then = flip.Run;

        var lookup = await ConnectionVisibilityFilters.LookupMcpServerAsync(world.Db, world.Me, "srv", default);

        Assert.True(world.Db.Fired);
        if (change == "none")
        {
            Assert.Equal(Low, lookup.Server!.McpServerId);
            Assert.Contains(Low, seen);
            return;
        }
        Assert.Equal(unknown, lookup);
        Assert.Null(lookup.Server);
        flip.NothingReadSince();
    }

    // ── the REST executor: the spec and its integration ────────────────────

    // The executor's last opening of a set in a run where nothing changes: that is the full read the test changes the row before.
    private static async Task<int> LastOpeningAsync<T>(ApiWorld world, string operationId) where T : class
    {
        var before = world.Db.Opened<T>();
        var result = await Executor(world.Db, world.Me, world.Index, new CountingSecrets(), new OkHttp(), new CountingAuth())
            .ExecuteGatedAsync(Checked(world, operationId), operationId, EmptyObject, EmptyObject, JsonNull, null, default);
        Assert.True(result.Success, result.Error);
        return world.Db.Opened<T>() - before;
    }

    [Theory]
    [InlineData("spec", "none")]
    [InlineData("spec", "hide")]
    [InlineData("spec", "deactivate")]
    [InlineData("spec", "delete")]
    [InlineData("spec", "deactivate-spec")]
    [InlineData("integration", "none")]
    [InlineData("integration", "hide")]
    [InlineData("integration", "deactivate")]
    [InlineData("integration", "delete")]
    public async Task The_rest_executor_reads_a_spec_and_its_integration_only_while_the_caller_may_see_them(string read, string change)
    {
        var seen = MaterializedIds.Record();
        var world = await ApiWorldAsync();
        await using var _db = world.Db;
        var empty = await ApiWorldAsync(withIntegration: false);
        await using var _empty = empty.Db;
        var unknown = await Executor(empty.Db, empty.Me, empty.Index, new CountingSecrets(), new OkHttp(), new CountingAuth())
            .ExecuteAsync("get_status", EmptyObject, EmptyObject, JsonNull, default);
        // The full read of the spec is the executor's last opening of AiApiSpecs; of its integration, its last of Integrations.
        var last = read == "spec" ? await LastOpeningAsync<AiApiSpec>(world, "get_status") : await LastOpeningAsync<IntegrationEntity>(world, "get_status");
        seen.Clear();
        world.Db.Watch = read == "spec" ? typeof(AiApiSpec) : typeof(IntegrationEntity);
        world.Db.At = (read == "spec" ? world.Db.Opened<AiApiSpec>() : world.Db.Opened<IntegrationEntity>()) + last;
        var flip = new Flip(seen, world.Other, change);
        world.Db.Then = flip.Run;
        var (secrets, http, auth) = (new CountingSecrets(), new OkHttp(), new CountingAuth());

        var result = await Executor(world.Db, world.Me, world.Index, secrets, http, auth)
            .ExecuteGatedAsync(Checked(world), "get_status", EmptyObject, EmptyObject, JsonNull, null, default);

        Assert.True(world.Db.Fired);
        if (change == "none")
        {
            Assert.True(result.Success, result.Error);
            Assert.Equal(1, http.Requests);
            return;
        }
        Assert.Equal(unknown.Error, result.Error);
        Assert.Equal(unknown.ErrorCode, result.ErrorCode);
        Assert.Equal(unknown.StatusCode, result.StatusCode);
        Assert.Equal(unknown.Success, result.Success);
        Assert.Equal(0, http.Requests);
        Assert.Equal(0, auth.Calls);
        Assert.Equal(0, secrets.Calls);
        flip.NothingReadSince();
    }

    // The hub path names the integration the gate allowed: the operation runs only on it, never on a spec that is
    // (now) bound to another integration.
    [Fact]
    public async Task A_gated_rest_execution_runs_only_on_the_integration_the_gate_allowed()
    {
        var world = await ApiWorldAsync();
        await using var _db = world.Db;
        var http = new OkHttp();
        var executor = Executor(world.Db, world.Me, world.Index, new CountingSecrets(), http, new CountingAuth());
        var unknown = RestOperationExecutor.OperationNotFound("get_status", "example-api");

        var other = await executor.ExecuteGatedAsync(Checked(world) with { ConnectionId = Guid.NewGuid() }, "get_status", EmptyObject, EmptyObject, JsonNull, "example-api", default);
        Assert.Equal(unknown.Error, other.Error);
        Assert.Equal(0, http.Requests);

        var allowed = await executor.ExecuteGatedAsync(Checked(world), "get_status", EmptyObject, EmptyObject, JsonNull, "example-api", default);
        Assert.True(allowed.Success, allowed.Error);
        Assert.Equal(1, http.Requests);
    }

    // ── the manual MCP endpoint ────────────────────────────────────────────

    [Theory]
    [InlineData("none")]
    [InlineData("hide")]
    [InlineData("deactivate")]
    [InlineData("delete")]
    public async Task The_manual_mcp_call_runs_only_on_a_server_the_caller_may_still_see(string change)
    {
        var seen = MaterializedIds.Record();
        var world = await McpWorldAsync();
        await using var _db = world.Db;
        var service = new McpServerService(world.Db, world.Transport, NullLogger<McpServerService>.Instance);
        var controller = new McpServerController(world.Db, world.Me, new PlainProtector(), service, Kit.Audit(world.Db, world.Me));
        var unknown = await Assert.ThrowsAsync<NotFoundException>(() => controller.Call(Guid.NewGuid(), new McpCallRequest { Tool = "list_vms" },
            NullLogger<McpServerController>.Instance, RealGate(world.Db, world.Me, new TwoOperationIndex()), default));
        seen.Clear();
        var refusals = Refusals(world.Db);
        // After the gate allowed it, before the service reads the server to call it.
        var flip = new Flip(seen, world.Other, change);
        var gate = new FlippingGate(RealGate(world.Db, world.Me, new TwoOperationIndex()))
        {
            AfterEvaluate = flip.Run,
        };

        if (change == "none")
        {
            var ok = await controller.Call(Low, new McpCallRequest { Tool = "list_vms" }, NullLogger<McpServerController>.Instance, gate, default);
            Assert.NotNull(ok.Value);
            Assert.Equal(1, world.Transport.Calls);
            return;
        }
        var refused = await Assert.ThrowsAsync<NotFoundException>(() => controller.Call(Low, new McpCallRequest { Tool = "list_vms" },
            NullLogger<McpServerController>.Instance, gate, default));

        Assert.Equal(1, gate.Flipped);
        Assert.Equal(unknown.Message, refused.Message);
        Assert.Equal(unknown.Code, refused.Code);
        Assert.Equal(0, world.Transport.Calls);
        flip.NothingReadSince();
        Assert.Equal(refusals, Refusals(world.Db));
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public byte[]? Encrypt(string? plaintext) => plaintext is null ? null : Encoding.UTF8.GetBytes(plaintext);
        public string? Decrypt(byte[]? ciphertext) => ciphertext is null ? null : Encoding.UTF8.GetString(ciphertext);
    }

    // ── the workflow MCP step ──────────────────────────────────────────────

    [Theory]
    [InlineData("none")]
    [InlineData("hide")]
    [InlineData("deactivate")]
    [InlineData("delete")]
    public async Task The_workflow_mcp_step_runs_only_on_a_server_the_caller_may_still_see(string change)
    {
        var seen = MaterializedIds.Record();
        var world = await McpWorldAsync();
        await using var _db = world.Db;
        var service = new McpServerService(world.Db, world.Transport, NullLogger<McpServerService>.Instance);
        var unknown = await new McpCallSnippetHandler(world.Db, service, RealGate(world.Db, world.Me, new TwoOperationIndex()))
            .ExecuteAsync(Step("mcp_call", new { server = "nowhere", tool = "list_vms" }), default);
        seen.Clear();
        var refusals = Refusals(world.Db);
        // After the gate allowed it and its hidden check passed, before the service reads the server to call it.
        var flip = new Flip(seen, world.Other, change);
        var gate = new FlippingGate(RealGate(world.Db, world.Me, new TwoOperationIndex()))
        {
            AfterHiddenCheck = flip.Run,
        };

        var step = await new McpCallSnippetHandler(world.Db, service, gate).ExecuteAsync(Step("mcp_call", new { server = "srv", tool = "list_vms" }), default);

        if (change == "none")
        {
            Assert.True(step.Success, step.Error);
            Assert.Equal(1, world.Transport.Calls);
            return;
        }
        Assert.Equal(1, gate.Flipped);
        // The unknown name differs only in the name it gives back.
        Assert.Equal(unknown.Success, step.Success);
        Assert.Equal(unknown.Error.Replace("nowhere", "srv"), step.Error);
        Assert.Equal(unknown.ErrorCode, step.ErrorCode);
        Assert.Equal(unknown.Retryable, step.Retryable);
        Assert.Equal(unknown.Output.ValueKind == JsonValueKind.Undefined ? "" : unknown.Output.GetRawText().Replace("nowhere", "srv"),
            step.Output.ValueKind == JsonValueKind.Undefined ? "" : step.Output.GetRawText());
        Assert.Equal(0, world.Transport.Calls);
        flip.NothingReadSince();
        Assert.Equal(refusals, Refusals(world.Db));
    }

    // ── the workflow REST step ─────────────────────────────────────────────

    [Theory]
    [InlineData("none")]
    [InlineData("hide")]
    [InlineData("deactivate")]
    [InlineData("delete")]
    public async Task The_workflow_rest_step_runs_only_on_an_integration_the_caller_may_still_see(string change)
    {
        var seen = MaterializedIds.Record();
        var world = await ApiWorldAsync();
        await using var _db = world.Db;
        var empty = await ApiWorldAsync(withIntegration: false);
        await using var _empty = empty.Db;
        RestCallSnippetHandler StepFor(ApiWorld w, IToolCallGate gate, CountingSecrets secrets, OkHttp http, CountingAuth auth) =>
            new(Executor(w.Db, w.Me, w.Index, secrets, http, auth), new Mapping.AllowAllGuard(), secrets, http, gate);
        var unknown = await StepFor(empty, RealGate(empty.Db, empty.Me, empty.Index), new(), new(), new())
            .ExecuteAsync(Step("rest_call", new { operation_id = "get_status" }), default);
        seen.Clear();
        var (secrets, http, auth) = (new CountingSecrets(), new OkHttp(), new CountingAuth());
        var flip = new Flip(seen, world.Other, change);
        var gate = new FlippingGate(RealGate(world.Db, world.Me, world.Index))
        {
            AfterHiddenCheck = flip.Run,
        };

        var step = await StepFor(world, gate, secrets, http, auth).ExecuteAsync(Step("rest_call", new { operation_id = "get_status" }), default);

        if (change == "none")
        {
            Assert.True(step.Success, step.Error);
            Assert.Equal(1, http.Requests);
            return;
        }
        Assert.Equal(1, gate.Flipped);
        SameAnswer(unknown, step);
        Assert.Equal(0, http.Requests);
        Assert.Equal(0, auth.Calls);
        Assert.Equal(0, secrets.Calls);
        flip.NothingReadSince();
    }

    // ── chat: a hub call whose target goes away after the gate ─────────────

    [Theory]
    [InlineData("mcp", "none")]
    [InlineData("mcp", "hide")]
    [InlineData("mcp", "delete")]
    [InlineData("api", "none")]
    [InlineData("api", "hide")]
    [InlineData("api", "delete")]
    public async Task A_chat_hub_call_whose_target_goes_away_after_the_gate_is_answered_as_a_missing_one(string kind, string change)
    {
        var seen = MaterializedIds.Record();
        var mcp = kind == "mcp";
        var world = mcp ? (object)await McpWorldAsync() : await ApiWorldAsync();
        var empty = mcp ? (object)await McpWorldAsync(withServer: false) : await ApiWorldAsync(withIntegration: false);
        var (db, other, me) = Parts(world);
        var (emptyDb, _, emptyMe) = Parts(empty);
        await using var _db = db;
        await using var _empty = emptyDb;
        var transport = new Transport();
        var http = new OkHttp();
        IToolHandler Handler(AppDbContext d, ICurrentUser u) => mcp
            ? new McpCallHandler(d, u, new McpServerService(d, transport, NullLogger<McpServerService>.Instance), NullLogger<McpCallHandler>.Instance)
            : new ExecuteOperationHandler(Executor(d, u, new TwoOperationIndex(), new CountingSecrets(), http, new CountingAuth()));
        var (tool, args) = mcp
            ? ("mcp_call", JsonSerializer.SerializeToElement(new { server = "srv", tool = "list_vms", arguments = new { } }))
            : ("execute_operation", JsonSerializer.SerializeToElement(new { operation_id = "get_status" }));
        var unknown = await Dispatcher(emptyDb, emptyMe, Handler(emptyDb, emptyMe), RealGate(emptyDb, emptyMe, new TwoOperationIndex()))
            .DispatchAsync(tool, args, default);
        seen.Clear();
        var flip = new Flip(seen, other, change);
        var gate = new FlippingGate(RealGate(db, me, new TwoOperationIndex()))
        {
            AfterEvaluate = flip.Run,
        };

        var output = await Dispatcher(db, me, Handler(db, me), gate).DispatchAsync(tool, args, default);

        if (change == "none")
        {
            Assert.True(output.Success, output.Result.GetRawText());
            Assert.Equal(1, mcp ? transport.Calls : http.Requests);
            return;
        }
        Assert.Equal(1, gate.Flipped);
        SameAnswer(unknown, output);
        Assert.Equal(0, transport.Calls + http.Requests);
        flip.NothingReadSince();
    }

    // ── the credential binding of an exact-call approval ───────────────────

    [Theory]
    [InlineData("mcp", "none")]
    [InlineData("mcp", "hide")]
    [InlineData("mcp", "deactivate")]
    [InlineData("mcp", "delete")]
    [InlineData("api", "none")]
    [InlineData("api", "hide")]
    [InlineData("api", "deactivate")]
    [InlineData("api", "delete")]
    [InlineData("api", "deactivate-spec")]
    public async Task An_approval_binds_the_credentials_of_a_connection_only_while_the_caller_may_see_it(string kind, string change)
    {
        var seen = MaterializedIds.Record();
        var mcp = kind == "mcp";
        var world = mcp ? (object)await McpWorldAsync() : await ApiWorldAsync();
        var empty = mcp ? (object)await McpWorldAsync(withServer: false) : await ApiWorldAsync(withIntegration: false);
        var (db, other, me) = Parts(world);
        var (emptyDb, _, emptyMe) = Parts(empty);
        await using var _db = db;
        await using var _empty = emptyDb;
        var transport = new Transport();
        var http = new OkHttp();
        IToolHandler Handler(AppDbContext d, ICurrentUser u) => mcp
            ? new McpCallHandler(d, u, new McpServerService(d, transport, NullLogger<McpServerService>.Instance), NullLogger<McpCallHandler>.Instance)
            : new ExecuteOperationHandler(Executor(d, u, new TwoOperationIndex(), new CountingSecrets(), http, new CountingAuth()));
        // A write: it needs an exact-call approval, whose binding reads the connection's credential sources.
        var (tool, args) = mcp
            ? ("mcp_call", JsonSerializer.SerializeToElement(new { server = "srv", tool = "create_vm", arguments = new { } }))
            : ("execute_operation", JsonSerializer.SerializeToElement(new { operation_id = "create_thing", body = new { } }));
        var unknown = await Dispatcher(emptyDb, emptyMe, Handler(emptyDb, emptyMe), RealGate(emptyDb, emptyMe, new TwoOperationIndex()))
            .DispatchAsync(tool, args, default);
        seen.Clear();
        var credentialReads = db.Opened<Credential>();
        var refusals = Refusals(db);
        var flip = new Flip(seen, other, change);
        var gate = new FlippingGate(RealGate(db, me, new TwoOperationIndex()))
        {
            BeforeAuthorize = flip.Run,
        };

        var output = await Dispatcher(db, me, Handler(db, me), gate).DispatchAsync(tool, args, default);

        if (change == "none")
        {
            Assert.NotNull(output.Approval);
            Assert.True(db.Opened<Credential>() > credentialReads);
            Assert.Equal(1, await db.CallApprovals.CountAsync());
            return;
        }
        Assert.Equal(1, gate.Flipped);
        SameAnswer(unknown, output);
        Assert.Equal(credentialReads, db.Opened<Credential>());
        Assert.Equal(0, await db.CallApprovals.CountAsync());
        Assert.Equal(refusals, Refusals(db));
        Assert.Equal(0, transport.Calls + http.Requests);
        flip.NothingReadSince();
    }

    // ── the approval: later points of the binding, and the destructive policy ──

    // A call that needs an exact-call approval (a write; on the caller's own server, a destructive call), with the
    // change armed at a point inside the approval by `arm`, against the same call on a world without the
    // connection: either an approval is requested (nothing changed), or the answer is the missing target's, with
    // no approval, no refusal recorded, nothing called and nothing of the connection read after the change.
    private static async Task ApprovalCaseAsync(string kind, string change, Action<SetWatchDb, Flip, FlippingGate> arm, bool ownDestructive = false)
    {
        var seen = MaterializedIds.Record();
        var mcp = kind == "mcp";
        var world = mcp ? (object)await McpWorldAsync(ownedByCaller: ownDestructive) : await ApiWorldAsync();
        var empty = mcp ? (object)await McpWorldAsync(withServer: false) : await ApiWorldAsync(withIntegration: false);
        var (db, other, me) = Parts(world);
        var (emptyDb, _, emptyMe) = Parts(empty);
        await using var _db = db;
        await using var _empty = emptyDb;
        var transport = new Transport();
        var http = new OkHttp();
        IToolHandler Handler(AppDbContext d, ICurrentUser u) => mcp
            ? new McpCallHandler(d, u, new McpServerService(d, transport, NullLogger<McpServerService>.Instance), NullLogger<McpCallHandler>.Instance)
            : new ExecuteOperationHandler(Executor(d, u, new TwoOperationIndex(), new CountingSecrets(), http, new CountingAuth()));
        var (tool, args) = mcp
            ? ("mcp_call", JsonSerializer.SerializeToElement(new { server = "srv", tool = ownDestructive ? "delete_vm" : "create_vm", arguments = new { } }))
            : ("execute_operation", JsonSerializer.SerializeToElement(new { operation_id = "create_thing", body = new { } }));
        var unknown = await Dispatcher(emptyDb, emptyMe, Handler(emptyDb, emptyMe), RealGate(emptyDb, emptyMe, new TwoOperationIndex()))
            .DispatchAsync(tool, args, default);
        seen.Clear();
        var refusals = Refusals(db);
        var flip = new Flip(seen, other, change);
        var gate = new FlippingGate(RealGate(db, me, new TwoOperationIndex()));
        arm(db, flip, gate);

        var output = await Dispatcher(db, me, Handler(db, me), gate).DispatchAsync(tool, args, default);

        Assert.NotNull(flip.SeenAtChange);
        if (change == "none")
        {
            Assert.NotNull(output.Approval);
            Assert.Equal(1, await db.CallApprovals.CountAsync());
            return;
        }
        SameAnswer(unknown, output);
        Assert.Equal(0, await db.CallApprovals.CountAsync());
        Assert.Equal(refusals, Refusals(db));
        Assert.Equal(0, transport.Calls + http.Requests);
        flip.NothingReadSince();
    }

    // How many times the approval of a write operation opens the specs, in a run where nothing changes: the
    // binding's spec query is the last of them.
    private static async Task<int> SpecOpeningsInApprovalAsync()
    {
        var world = await ApiWorldAsync();
        await using var _db = world.Db;
        var start = -1;
        var gate = new FlippingGate(RealGate(world.Db, world.Me, world.Index)) { BeforeAuthorize = () => start = world.Db.Opened<AiApiSpec>() };
        var output = await Dispatcher(world.Db, world.Me,
                new ExecuteOperationHandler(Executor(world.Db, world.Me, world.Index, new CountingSecrets(), new OkHttp(), new CountingAuth())), gate)
            .DispatchAsync("execute_operation", JsonSerializer.SerializeToElement(new { operation_id = "create_thing", body = new { } }), default);
        Assert.NotNull(output.Approval);
        Assert.True(start >= 0);
        return world.Db.Opened<AiApiSpec>() - start;
    }

    // Changed immediately before the binding reads the operation's spec: the integration hidden, deactivated or
    // deleted, the spec alone deactivated, or the spec bound to another integration. No binding, so no approval.
    [Theory]
    [InlineData("none")]
    [InlineData("hide")]
    [InlineData("deactivate")]
    [InlineData("delete")]
    [InlineData("deactivate-spec")]
    [InlineData("rebind-spec")]
    public async Task An_approval_is_not_requested_when_the_operations_spec_is_gone_when_the_binding_reads_it(string change)
    {
        var openings = await SpecOpeningsInApprovalAsync();
        await ApprovalCaseAsync("api", change, (db, flip, gate) => gate.BeforeAuthorize = () =>
        {
            db.Watch = typeof(AiApiSpec);
            db.At = db.Opened<AiApiSpec>() + openings;
            db.Then = flip.Run;
        });
    }

    // Changed immediately before the binding reads the linked credential's fields (its only credential read).
    [Theory]
    [InlineData("mcp", "none")]
    [InlineData("mcp", "hide")]
    [InlineData("mcp", "deactivate")]
    [InlineData("mcp", "delete")]
    [InlineData("api", "none")]
    [InlineData("api", "hide")]
    [InlineData("api", "deactivate")]
    [InlineData("api", "delete")]
    public async Task An_approval_reads_the_linked_credential_only_while_its_connection_is_still_there_for_the_caller(string kind, string change) =>
        await ApprovalCaseAsync(kind, change, (db, flip, gate) => gate.BeforeAuthorize = () =>
        {
            db.Watch = typeof(Credential);
            db.At = db.Opened<Credential>() + 1;
            db.Then = flip.Run;
        });

    // An operator's destructive call on their own owner-only server (which they may approve), the server gone or
    // hidden after the gate allowed it: the missing server's answer, not the destructive policy's refusal.
    [Theory]
    [InlineData("none")]
    [InlineData("hide")]
    [InlineData("deactivate")]
    [InlineData("delete")]
    public async Task An_operators_own_destructive_target_gone_before_the_approval_is_a_missing_one_not_a_refusal(string change) =>
        await ApprovalCaseAsync("mcp", change, (_, flip, gate) => gate.BeforeAuthorize = flip.Run, ownDestructive: true);
}
