using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Controllers;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos.Chat;
using nashira_backend.Data.DTos.Mcp;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Conversation;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Ai.SelfCorrection;
using nashira_backend.Services.Ai.Tools;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Trace;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Handlers;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;
using Mapping = nashira_backend.Tests.RedirectRefusalMappingTests;

namespace nashira_backend.Tests.Security.Integrations;

// Every way into a hub connection goes through the gate, in order, and runs only what the gate
// checked: a padded server name or a differently cased tool name resolves to the same connection;
// the catalogued rest_call step is gated; a failed hub call is never retried with other arguments
// (and a legacy retry never moves onto a hub connection); the canonical arguments are executed; the
// arguments' values reach no audit row, stream frame or turn record; an owner-only connection of
// someone else answers exactly as one that does not exist, on every surface. Approvals: decided
// once, from pending only; consumed only with an approver, the destructive confirmation, before
// expiry by any clock, under the same credential, and for an admin on a shared connection; every
// id that authorizes nothing is recorded.
public class HubCallHardeningTests
{
    // ── doubles ────────────────────────────────────────────────────────────

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        public TimeSpan StepPerRead { get; set; }
        public override DateTimeOffset GetUtcNow()
        {
            var now = Now;
            Now += StepPerRead;
            return now;
        }
    }

    private sealed class RecordingHandler(string name, bool fails = false) : IToolHandler
    {
        public int Calls;
        public List<string> Args { get; } = [];
        public string Name => name;
        public string Description => name;
        public JsonElement ParametersSchema { get; } = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();
        public Task<JsonElement> ExecuteAsync(JsonElement args, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            lock (Args) Args.Add(args.GetRawText());
            return Task.FromResult(fails
                ? JsonSerializer.SerializeToElement(new { error = "field 'size' must be a number" })
                : JsonSerializer.SerializeToElement(new { ok = true }));
        }
    }

    private sealed class Guard(string? denial = null) : IToolResourceGuard
    {
        public Task<string?> DenyReasonAsync(string toolName, JsonElement args, CancellationToken ct) => Task.FromResult(denial);
    }

    private sealed class NoAutonomy : IToolAutonomyResolver
    {
        public Task<bool> IsReadOnlyCallAsync(string toolName, JsonElement args, CancellationToken ct) => Task.FromResult(false);
    }

    // Offers a parameter adjustment for every failure: the arguments given here.
    private sealed class Learnings(string fixParamsJson) : ILearningsStore
    {
        public Task<AgentLearning?> FindBestFixAsync(string toolName, string serviceType, string errorMessage, CancellationToken ct) =>
            Task.FromResult<AgentLearning?>(new AgentLearning
            {
                AgentLearningId = Guid.NewGuid(), FixStrategy = AgentLearning.StrategyParameterAdjust, FixParamsJson = fixParamsJson, Confidence = 0.9,
            });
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

    // Fails required audit rows of one entity type; everything else goes to the real logger.
    private sealed class FailingFor(string entityType, IAuditLogger inner, string? onlyAction = null) : IAuditLogger
    {
        public Task LogRequiredAsync(string type, Guid? id, string action, object? after = null, CancellationToken ct = default) =>
            type == entityType && (onlyAction is null || onlyAction == action) ? throw new InvalidOperationException("audit store unavailable") : inner.LogRequiredAsync(type, id, action, after, ct);
        public Task LogAsync(string type, Guid? id, string action, object? before = null, object? after = null, CancellationToken ct = default) =>
            inner.LogAsync(type, id, action, before, after, ct);
    }

    private sealed class CountingMcpService : IMcpServerService
    {
        public int Calls;
        public List<string> Args { get; } = [];
        public Task<McpSyncResult> SyncToolsAsync(Guid serverId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IntegrationHealthLike> CheckAsync(Guid serverId, CancellationToken ct) => throw new NotSupportedException();
        public Task<McpCallResult> CallAsync(Guid serverId, string toolName, JsonElement arguments, CancellationToken ct)
        {
            Calls++;
            Args.Add(arguments.GetRawText());
            return Task.FromResult(new McpCallResult("ok", null, false));
        }
    }

    private sealed class CountingExecutor : IRestOperationExecutor
    {
        public int Calls;
        public Task<RestExecutionResult> ExecuteAsync(string operationId, JsonElement pathParams, JsonElement queryParams, JsonElement body,
            CancellationToken ct, string? source = null)
        {
            Calls++;
            return Task.FromResult(new RestExecutionResult { StatusCode = 200, Body = JsonDocument.Parse("{}").RootElement.Clone() });
        }
    }

    // ── rig ────────────────────────────────────────────────────────────────

    private sealed class Rig
    {
        public required AppDbContext Db { get; init; }
        public required McpServer Server { get; init; }
        public required Kit.User Owner { get; init; }
        public ManualClock Clock { get; } = new();
        public IToolResourceGuard? GuardOverride { get; set; }
        public ILearningsStore Learnings { get; set; } = new Learnings("{}");
        public Func<AppDbContext, ICurrentUser, IAuditLogger>? AuditFactory { get; set; }
        public Func<IToolCallGate, IToolCallGate>? WrapGate { get; set; }

        public IAuditLogger Audit(ICurrentUser user) => AuditFactory?.Invoke(Db, user) ?? Kit.Audit(Db, user);
        public CallApprovalService Approvals(ICurrentUser user) => new(Db, user, Audit(user), Clock);
        public ToolCallGate Gate(ICurrentUser user) => new(Db, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
            GuardOverride ?? new Guard(), Audit(user), new Mapping.OneOperationIndex(), NullLogger<ToolCallGate>.Instance, Approvals(user));

        public (ToolDispatcher Dispatcher, RecordingHandler Handler) Dispatcher(ICurrentUser user, Guid conversation,
            RecordingHandler? handler = null, params Guid[] offered)
        {
            handler ??= new RecordingHandler("mcp_call");
            var registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
            registry.Register(handler);
            var services = new ServiceCollection().AddSingleton(handler).BuildServiceProvider();
            var d = new ToolDispatcher(registry, services, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
                GuardOverride ?? new Guard(), new NoAutonomy(), Audit(user),
                new SelfCorrectionEngine(Learnings, NullLogger<SelfCorrectionEngine>.Instance), NullLogger<ToolDispatcher>.Instance,
                new NoTrace(), WrapGate is null ? Gate(user) : WrapGate(Gate(user))) { ConversationId = conversation };
            d.OfferApprovals(offered);
            return (d, handler);
        }

        public Task GrantAsync(string tool, Guid user) =>
            new ToolGrantService(Db, Owner, Kit.Audit(Db, Owner)).SetGrantAsync(Server.McpServerId, tool, user, true, default);
    }

    private static async Task<Rig> HubAsync(string visibility = ConnectionVisibility.Shared, Guid? owner = null, AppDbContext? db = null)
    {
        db ??= Kit.NewDb();
        var ownerUser = new Kit.User(owner ?? Guid.NewGuid());
        var server = await Kit.McpServerAsync(db, ownerUser.UserId, visibility);
        foreach (var name in new[] { "list_vms", "create_vm", "wipe_disk" })
            db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = server.McpServerId, Name = name, Enabled = true, IsActive = true });
        await db.SaveChangesAsync();
        await Kit.PinAsync(db, ConnectionKind.Mcp, server.McpServerId,
            ("list_vms", null, ToolRiskTier.Read), ("create_vm", null, ToolRiskTier.Write), ("wipe_disk", null, ToolRiskTier.Destructive));
        return new Rig { Db = db, Server = server, Owner = ownerUser };
    }

    private static JsonElement Call(string tool, object? arguments = null, string server = "srv") =>
        JsonSerializer.SerializeToElement(new { server, tool, arguments = arguments ?? new { name = "vm-1" } });

    private static string? Code(ToolCallOutput o) => o.Result.TryGetProperty("error_code", out var c) ? c.GetString() : null;

    private static async Task<List<string>> ApprovalEvents(AppDbContext db) =>
        (await db.AuditEvents.AsNoTracking().Where(a => a.EntityType == "approval").OrderBy(a => a.Sequence).ToListAsync())
        .Select(a => a.Action + (a.AfterJson!.Contains("\"reason\"") ? ":" + JsonDocument.Parse(a.AfterJson).RootElement.GetProperty("reason").GetString() : ""))
        .ToList();

    private static async Task<(Kit.User User, Guid Conversation, Guid Id)> ApprovedAsync(Rig rig, string tool, object? args, Kit.User? user = null,
        string? confirm = null)
    {
        user ??= Kit.NewUser();
        await rig.GrantAsync(tool, user.UserId);
        var conversation = Guid.NewGuid();
        var ticket = (await rig.Dispatcher(user, conversation).Dispatcher.DispatchAsync("mcp_call", Call(tool, args), default)).Approval!;
        await rig.Approvals(user).DecideAsync(ticket.ApprovalId, true, confirm, default);
        return (user, conversation, ticket.ApprovalId);
    }

    // ── one resolution: padded names and cased tool names ──────────────────

    [Theory]
    [InlineData(" srv ")]
    [InlineData(" srv")]
    [InlineData("srv ")]
    [InlineData("srv\t")]
    [InlineData("srv\n")]
    [InlineData("\nsrv")]
    [InlineData("srv\u00A0")]
    public async Task A_padded_server_name_reaches_the_same_hub_server_and_its_gate(string padded)
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var user = Kit.NewUser();
        var (dispatcher, handler) = rig.Dispatcher(user, Guid.NewGuid());
        dispatcher.ApproveTools(["mcp_call"]);

        Assert.Null(await dispatcher.RequiresConfirmationAsync("mcp_call", Call("wipe_disk", server: padded), default));
        Assert.Equal(ToolCallRefusal.NotGranted, Code(await dispatcher.DispatchAsync("mcp_call", Call("wipe_disk", server: padded), default)));
        await rig.GrantAsync("create_vm", user.UserId);
        Assert.NotNull((await dispatcher.DispatchAsync("mcp_call", Call("create_vm", server: padded), default)).Approval);
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("MCP_CALL")]
    [InlineData("Mcp_Call")]
    public async Task A_differently_cased_tool_name_is_the_same_tool_and_a_name_approval_still_does_nothing(string cased)
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var user = Kit.NewUser();
        await rig.GrantAsync("create_vm", user.UserId);
        var (dispatcher, handler) = rig.Dispatcher(user, Guid.NewGuid());
        dispatcher.ApproveTools(["mcp_call", cased]);

        Assert.Null(await dispatcher.RequiresConfirmationAsync(cased, Call("create_vm"), default));
        Assert.NotNull((await dispatcher.DispatchAsync(cased, Call("create_vm"), default)).Approval);
        Assert.NotNull(await dispatcher.HubDisplayArgsAsync(cased, Call("create_vm"), default));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task A_differently_cased_execute_operation_is_gated_on_a_hub_integration()
    {
        var (db, integration, owner) = await HubApiAsync();
        await using var owned = db;
        var user = Kit.NewUser();
        var handler = new RecordingHandler("execute_operation");
        var registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
        registry.Register(handler);
        var services = new ServiceCollection().AddSingleton(handler).BuildServiceProvider();
        var dispatcher = new ToolDispatcher(registry, services, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
            new Guard(), new NoAutonomy(), Kit.Audit(db, user), new SelfCorrectionEngine(new Learnings("{}"), NullLogger<SelfCorrectionEngine>.Instance),
            NullLogger<ToolDispatcher>.Instance, new NoTrace(), ApiGate(db, user));
        dispatcher.ApproveTools(["execute_operation"]);

        var output = await dispatcher.DispatchAsync("EXECUTE_OPERATION", JsonSerializer.SerializeToElement(new { operation_id = "get_status" }), default);

        Assert.Equal(ToolCallRefusal.NotGranted, Code(output));
        Assert.Equal(0, handler.Calls);
    }

    // ── the catalogued rest_call step ──────────────────────────────────────

    private static async Task<(AppDbContext Db, IntegrationEntity Integration, Kit.User Owner)> HubApiAsync(string visibility = ConnectionVisibility.Shared)
    {
        var db = Kit.NewDb();
        var owner = Kit.NewUser();
        var integration = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "example-api", Slug = "example-api", Type = "generic", BaseUrl = "https://api.example.test",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = owner.UserId, Visibility = visibility,
        };
        db.Integrations.Add(integration);
        db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "example-api", Content = "openapi: 3.0.0", OperationCount = 1,
            IntegrationId = integration.IntegrationId, AuthType = "none", IsActive = true,
        });
        await db.SaveChangesAsync();
        return (db, integration, owner);
    }

    private static ToolCallGate ApiGate(AppDbContext db, ICurrentUser user, IToolResourceGuard? guard = null) =>
        new(db, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), guard ?? new Guard(), Kit.Audit(db, user),
            new Mapping.OneOperationIndex(), NullLogger<ToolCallGate>.Instance, new CallApprovalService(db, user, Kit.Audit(db, user), TimeProvider.System));

    private static SnippetRequest Step(string type, object input) => new()
    {
        NodeId = "step", WorkflowId = Guid.NewGuid(), SnippetId = Guid.NewGuid(), SnippetType = type,
        Input = JsonSerializer.SerializeToElement(input), TimeoutSeconds = 10,
    };

    private static RestCallSnippetHandler RestStep(IRestOperationExecutor executor, IToolCallGate gate) =>
        new(executor, new Mapping.AllowAllGuard(), new Mapping.PassthroughSecrets(), new Mapping.RedirectingFactory(), gate);

    [Fact]
    public async Task A_catalogued_rest_call_on_a_hub_integration_needs_a_grant_and_runs_a_granted_read()
    {
        var (db, integration, owner) = await HubApiAsync();
        await using var owned = db;
        var user = Kit.NewUser();
        var executor = new CountingExecutor();

        var refused = await RestStep(executor, ApiGate(db, user)).ExecuteAsync(Step("rest_call", new { operation_id = "get_status" }), default);
        Assert.Equal(ToolCallRefusal.NotGranted, refused.ErrorCode);
        Assert.False(refused.Retryable);
        Assert.Equal(0, executor.Calls);

        await new ToolGrantService(db, owner, Kit.Audit(db, owner)).SetGrantAsync(integration.IntegrationId, "operation:get_status", user.UserId, true, default);
        var ran = await RestStep(executor, ApiGate(db, user)).ExecuteAsync(Step("rest_call", new { operation_id = "get_status" }), default);
        Assert.True(ran.Success);
        Assert.Equal(1, executor.Calls);
    }

    [Fact]
    public async Task A_catalogued_rest_call_write_on_a_hub_integration_is_refused_until_steps_can_hold()
    {
        var (db, integration, owner) = await HubApiAsync();
        await using var owned = db;
        var user = Kit.NewUser();
        var executor = new CountingExecutor();
        await RestStep(executor, ApiGate(db, user)).ExecuteAsync(Step("rest_call", new { operation_id = "get_status" }), default); // pins the manifest
        await new ToolGrantService(db, owner, Kit.Audit(db, owner)).SetGrantAsync(integration.IntegrationId, "operation:get_status", user.UserId, true, default);
        await new ToolGrantService(db, Kit.NewUser("admin"), Kit.Audit(db, owner)).SetTierAsync(integration.IntegrationId, "operation:get_status", ToolRiskTier.Write, default);

        var refused = await RestStep(executor, ApiGate(db, user)).ExecuteAsync(Step("rest_call", new { operation_id = "get_status" }), default);

        Assert.Equal(ToolCallRefusal.ApprovalRequired, refused.ErrorCode);
        Assert.Equal(0, executor.Calls);
    }

    [Fact]
    public async Task A_catalogued_rest_call_on_someone_elses_owner_only_integration_answers_like_an_unknown_operation()
    {
        var (db, _, _) = await HubApiAsync(ConnectionVisibility.OwnerOnly);
        await using var owned = db;
        var outsider = Kit.NewUser("admin");
        var executor = new CountingExecutor();

        var hidden = await RestStep(executor, ApiGate(db, outsider)).ExecuteAsync(Step("rest_call", new { operation_id = "get_status" }), default);

        var missing = RestOperationExecutor.OperationNotFound("get_status", null);
        Assert.Equal(missing.Error, hidden.Error);
        Assert.Equal("rest_error", hidden.ErrorCode);
        Assert.Equal(0, executor.Calls);
    }

    [Fact]
    public async Task A_catalogued_rest_call_on_a_legacy_spec_runs_as_before()
    {
        var (db, integration, _) = await HubApiAsync();
        await using var owned = db;
        integration.Origin = ConnectionOrigin.Legacy;
        await db.SaveChangesAsync();
        var executor = new CountingExecutor();

        var ran = await RestStep(executor, ApiGate(db, Kit.NewUser())).ExecuteAsync(Step("rest_call", new { operation_id = "get_status" }), default);

        Assert.True(ran.Success);
        Assert.Equal(1, executor.Calls);
        Assert.Empty(await db.ToolManifests.AsNoTracking().ToListAsync());
    }

    // ── no retries with other arguments ────────────────────────────────────

    [Theory]
    [InlineData("""{"arguments":{"size":1}}""")]
    [InlineData("""{"tool":"wipe_disk"}""")]
    public async Task A_failed_hub_call_is_not_retried_with_corrected_arguments(string fix)
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        rig.Learnings = new Learnings(fix);
        var user = Kit.NewUser();
        await rig.GrantAsync("list_vms", user.UserId);
        var (dispatcher, handler) = rig.Dispatcher(user, Guid.NewGuid(), new RecordingHandler("mcp_call", fails: true));

        var output = await dispatcher.DispatchAsync("mcp_call", Call("list_vms"), default);

        Assert.False(output.Success);
        Assert.Equal(1, handler.Calls);
        Assert.DoesNotContain(handler.Args, a => a.Contains("wipe_disk"));
    }

    [Fact]
    public async Task A_legacy_retry_never_moves_onto_a_hub_connection()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        await Kit.McpServerAsync(rig.Db, Guid.NewGuid(), origin: ConnectionOrigin.Legacy, name: "legacy-srv");
        rig.Learnings = new Learnings("""{"server":"srv","tool":"wipe_disk"}""");
        var user = Kit.NewUser();
        var (dispatcher, handler) = rig.Dispatcher(user, Guid.NewGuid(), new RecordingHandler("mcp_call", fails: true));

        await dispatcher.DispatchAsync("mcp_call", Call("anything", server: "legacy-srv"), default);

        Assert.Equal(1, handler.Calls);
        Assert.DoesNotContain(handler.Args, a => a.Contains("\"srv\""));
    }

    // ── canonical execution ────────────────────────────────────────────────

    [Fact]
    public async Task An_approved_call_runs_with_the_canonical_arguments_it_was_approved_for()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var (user, conversation, id) = await ApprovedAsync(rig, "create_vm", JsonDocument.Parse("""{"id":9007199254740992}""").RootElement);

        var (dispatcher, handler) = rig.Dispatcher(user, conversation, null, id);
        var swapped = JsonDocument.Parse("""{"server":"srv","tool":"create_vm","arguments":{"id":9007199254740993e0}}""").RootElement;
        var output = await dispatcher.DispatchAsync("mcp_call", swapped, default);

        Assert.True(output.Success);
        var ran = Assert.Single(handler.Args);
        Assert.Contains("\"id\":9007199254740992", ran);
        Assert.DoesNotContain("9007199254740993", ran);
        Assert.Contains("\"server\":\"srv\"", ran);
    }

    [Fact]
    public async Task A_workflow_mcp_step_runs_the_canonical_arguments()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var user = Kit.NewUser();
        await rig.GrantAsync("list_vms", user.UserId);
        var mcp = new CountingMcpService();

        var result = await new McpCallSnippetHandler(rig.Db, mcp, rig.Gate(user)).ExecuteAsync(
            new SnippetRequest
            {
                NodeId = "s", WorkflowId = Guid.NewGuid(), SnippetId = Guid.NewGuid(), SnippetType = "mcp_call", TimeoutSeconds = 10,
                Input = JsonDocument.Parse("""{"server":"srv","tool":"list_vms","arguments":{"b":1.50,"a":1E2}}""").RootElement,
            }, default);

        Assert.True(result.Success);
        Assert.Equal("""{"a":100,"b":1.5}""", Assert.Single(mcp.Args));
    }

    // ── no argument values in records or the stream ────────────────────────

    [Fact]
    public async Task A_hub_call_writes_no_raw_arguments_or_remote_text_to_any_audit_row()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var (user, conversation, id) = await ApprovedAsync(rig, "create_vm", new { password = "SECRET-PW-1", name = "VALUE-NAME-1" });
        var (dispatcher, _) = rig.Dispatcher(user, conversation, new RecordingHandler("mcp_call", fails: true), id);

        await dispatcher.DispatchAsync("mcp_call", Call("create_vm", new { password = "SECRET-PW-1", name = "VALUE-NAME-1" }), default);

        var rows = await rig.Db.AuditEvents.AsNoTracking().ToListAsync();
        Assert.DoesNotContain(rows, r => r.EntityType.StartsWith("agent", StringComparison.Ordinal));
        foreach (var r in rows)
        {
            Assert.DoesNotContain("SECRET-PW-1", (r.AfterJson ?? "") + (r.BeforeJson ?? ""));
            Assert.DoesNotContain("VALUE-NAME-1", (r.AfterJson ?? "") + (r.BeforeJson ?? ""));
            Assert.DoesNotContain("must be a number", (r.AfterJson ?? "") + (r.BeforeJson ?? ""));
        }
    }

    private const string CreateVmRound =
        "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"function\":{\"name\":\"mcp_call\",\"arguments\":\"{\\\"server\\\":\\\"srv\\\",\\\"tool\\\":\\\"create_vm\\\",\\\"arguments\\\":{\\\"name\\\":\\\"VALUE-NAME-2\\\",\\\"password\\\":\\\"SECRET-PW-2\\\",\\\"comment\\\":\\\"the token is VALUE-TOKEN-2\\\"}}\"}}]}}]}\n\n"
        + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n"
        + "data: [DONE]\n\n";

    private const string DoneRound =
        "data: {\"choices\":[{\"delta\":{\"content\":\"Created.\"}}]}\n\n"
        + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n"
        + "data: [DONE]\n\n";

    // One kit per turn over one database and one scripted model: each turn gets its own dispatcher and
    // services, as each chat request gets its own scope.
    private static RunnerTestKit RunnerKit(RecordingHandler handler, ScriptedHttp http, string database, ICurrentUser caller) =>
        new(http, caller: caller, databaseName: database, tools: (user, db) =>
        {
            var registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
            registry.Register(handler);
            var services = new ServiceCollection().AddSingleton(handler).BuildServiceProvider();
            var audit = Kit.Audit(db, user);
            var gate = new ToolCallGate(db, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new Guard(), audit,
                new Mapping.OneOperationIndex(), NullLogger<ToolCallGate>.Instance, new CallApprovalService(db, user, audit, TimeProvider.System));
            var dispatcher = new ToolDispatcher(registry, services, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
                new Guard(), new NoAutonomy(), audit, new SelfCorrectionEngine(new Learnings("{}"), NullLogger<SelfCorrectionEngine>.Instance),
                NullLogger<ToolDispatcher>.Instance, new NoTrace(), gate);
            return (registry, dispatcher);
        });

    private static async Task<McpServer> HubServerIn(AppDbContext db)
    {
        var server = await Kit.McpServerAsync(db, Guid.NewGuid());
        db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = server.McpServerId, Name = "create_vm", Enabled = true, IsActive = true });
        await db.SaveChangesAsync();
        await Kit.PinAsync(db, ConnectionKind.Mcp, server.McpServerId, ("create_vm", null, ToolRiskTier.Write));
        await new ToolGrantService(db, new Kit.User(Guid.NewGuid(), "admin"), Kit.Audit(db, new Kit.User(Guid.NewGuid(), "admin")))
            .SetGrantAsync(server.McpServerId, "create_vm", null, true, default);
        return server;
    }

    [Fact]
    public async Task A_chat_turn_streams_and_records_no_raw_hub_arguments_and_binds_the_approval_to_its_conversation()
    {
        var handler = new RecordingHandler("mcp_call");
        var http = new ScriptedHttp(CreateVmRound, CreateVmRound, CreateVmRound, DoneRound);
        var database = $"turns-{Guid.NewGuid()}";
        var me = new Kit.User(Guid.NewGuid(), "admin");
        await using var kit = RunnerKit(handler, http, database, me);
        await HubServerIn(kit.Db);
        var conversation = Guid.NewGuid();
        // A name approval persisted on the conversation from earlier turns changes nothing for a hub tool.
        kit.Db.AIConversations.Add(new AIConversation
        {
            AIConversationId = conversation, UserId = me.UserId,
            Title = "t", ApprovedToolsJson = """["mcp_call"]""", IsActive = true,
        });
        await kit.Db.SaveChangesAsync();

        var stream = new MemoryStream();
        await kit.Runner.RunAsync(new AgentTurnRequest(conversation, "create vm-1"), new SseAgentEventSink(stream), default);
        var text = Encoding.UTF8.GetString(stream.ToArray());
        Assert.Contains("\"confirmation_required\"", text);
        Assert.DoesNotContain("tool_start", text);
        Assert.DoesNotContain("SECRET-PW-2", text);
        Assert.Equal(0, handler.Calls);
        var row = await kit.Db.CallApprovals.AsNoTracking().SingleAsync();
        Assert.Equal(conversation, row.ConversationId);
        Assert.DoesNotContain("SECRET-PW-2", row.RedactedArgsPreview);

        var requester = new Kit.User(row.RequesterUserId);
        await new CallApprovalService(kit.Db, requester, Kit.Audit(kit.Db, requester), TimeProvider.System).DecideAsync(row.ApprovalId, true, null, default);

        // In another conversation the approved id runs nothing.
        var elsewhere = new MemoryStream();
        await using var second = RunnerKit(handler, http, database, me);
        await second.Runner.RunAsync(new AgentTurnRequest(Guid.NewGuid(), "create vm-1", ApprovalIds: [row.ApprovalId]), new SseAgentEventSink(elsewhere), default);
        Assert.Equal(0, handler.Calls);

        var ran = new MemoryStream();
        await using var third = RunnerKit(handler, http, database, me);
        await third.Runner.RunAsync(new AgentTurnRequest(conversation, "create vm-1", ApprovalIds: [row.ApprovalId]), new SseAgentEventSink(ran), default);
        Assert.Equal(1, handler.Calls);
        var ranText = Encoding.UTF8.GetString(ran.ToArray());
        Assert.Contains("args_preview", ranText);
        Assert.DoesNotContain("SECRET-PW-2", ranText);
        Assert.DoesNotContain("VALUE-TOKEN-2", ranText);
        var turns = await kit.Db.AgentTurns.AsNoTracking().ToListAsync();
        Assert.Contains(turns, t => t.ToolCallsJson.Contains("args_preview"));
        foreach (var turn in turns)
        {
            Assert.DoesNotContain("SECRET-PW-2", turn.ToolCallsJson);
            Assert.DoesNotContain("VALUE-TOKEN-2", turn.ToolCallsJson);
        }
    }

    // ── someone else's owner-only connection looks like no connection ──────

    [Fact]
    public async Task Every_surface_answers_a_hidden_server_exactly_like_a_missing_one()
    {
        var rig = await HubAsync(ConnectionVisibility.OwnerOnly);
        await using var owned = rig.Db;
        var outsider = Kit.NewUser("admin");

        var (dispatcher, handler) = rig.Dispatcher(outsider, Guid.NewGuid());
        var hidden = await dispatcher.DispatchAsync("mcp_call", Call("list_vms"), default);
        var hiddenOdd = await dispatcher.DispatchAsync("mcp_call",
            JsonDocument.Parse("""{"server":"srv","tool":"list_vms","arguments":{"n":9007199254740993}}""").RootElement, default);
        var missingHandler = new McpCallHandlerProbe(rig.Db);
        var missing = await missingHandler.UnknownAsync("srv");
        Assert.Equal(missing, hidden.Result.GetRawText());
        Assert.Equal(missing, hiddenOdd.Result.GetRawText());
        Assert.Equal(0, handler.Calls);

        var mcp = new CountingMcpService();
        var step = await new McpCallSnippetHandler(rig.Db, mcp, rig.Gate(outsider))
            .ExecuteAsync(Step("mcp_call", new { server = "srv", tool = "list_vms", arguments = new { } }), default);
        var missingStep = await new McpCallSnippetHandler(rig.Db, mcp, rig.Gate(outsider))
            .ExecuteAsync(Step("mcp_call", new { server = "nope", tool = "list_vms", arguments = new { } }), default);
        Assert.Equal(missingStep.Error!.Replace("nope", "srv"), step.Error);
        Assert.Equal(missingStep.ErrorCode, step.ErrorCode);

        var controller = new McpServerController(rig.Db, outsider, new PlainProtector(), mcp, null!);
        var manualHidden = await Assert.ThrowsAsync<NotFoundException>(() =>
            controller.Call(rig.Server.McpServerId, new McpCallRequest { Tool = "list_vms" }, NullLogger<McpServerController>.Instance, rig.Gate(outsider), default));
        var manualMissing = await Assert.ThrowsAsync<NotFoundException>(() =>
            new McpServerController(rig.Db, outsider, new PlainProtector(), new McpServerService(rig.Db, null!, NullLogger<McpServerService>.Instance), null!)
                .Call(Guid.NewGuid(), new McpCallRequest { Tool = "list_vms" }, NullLogger<McpServerController>.Instance, rig.Gate(outsider), default));
        Assert.Equal(manualMissing.Message, manualHidden.Message);
        Assert.Equal(manualMissing.Code, manualHidden.Code);
        Assert.Equal(0, mcp.Calls);
    }

    // The handler's own answer for a server name that resolves to nothing.
    private sealed class McpCallHandlerProbe(AppDbContext db)
    {
        public async Task<string> UnknownAsync(string name)
        {
            var handler = new nashira_backend.Services.Ai.Tools.Handlers.McpCallHandler(db, new Kit.User(Guid.NewGuid(), "admin"), null!, NullLogger<nashira_backend.Services.Ai.Tools.Handlers.McpCallHandler>.Instance);
            var other = name + "-not-registered";
            var result = await handler.ExecuteAsync(JsonSerializer.SerializeToElement(new { server = other, tool = "x" }), default);
            return result.GetRawText().Replace(other, name);
        }
    }

    private sealed class PlainProtector : nashira_backend.Services.Security.ISecretProtector
    {
        public byte[]? Encrypt(string? plaintext) => plaintext is null ? null : Encoding.UTF8.GetBytes(plaintext);
        public string? Decrypt(byte[]? ciphertext) => ciphertext is null ? null : Encoding.UTF8.GetString(ciphertext);
    }

    [Fact]
    public async Task A_workflow_action_on_a_hidden_integration_answers_like_a_missing_one_and_names_no_action()
    {
        var (db, integration, _) = await HubApiAsync(ConnectionVisibility.OwnerOnly);
        await using var owned = db;
        integration.Enabled = false;
        await db.SaveChangesAsync();
        var outsider = Kit.NewUser("admin");
        var handler = new IntegrationActionSnippetHandler(db, new Mapping.NoAuth(), new Mapping.PassthroughSecrets(), new Mapping.AllowAllGuard(),
            new Mapping.RedirectingFactory(), NullLogger<IntegrationActionSnippetHandler>.Instance, ApiGate(db, outsider));

        var hidden = await handler.ExecuteAsync(Step("integration_action", new { integration = "example-api", action = "anything" }), default);
        var missing = await handler.ExecuteAsync(Step("integration_action", new { integration = "nope", action = "anything" }), default);

        Assert.Equal(missing.Error!.Replace("nope", "example-api"), hidden.Error);
        Assert.Equal(missing.ErrorCode, hidden.ErrorCode);
    }

    [Fact]
    public async Task A_workflow_action_respects_a_deny_row_for_its_integration()
    {
        var (db, integration, owner) = await HubApiAsync();
        await using var owned = db;
        db.IntegrationActions.Add(new IntegrationAction
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = integration.IntegrationId, Name = "get_device", Method = "GET", Path = "/d",
            Enabled = true, IsActive = true,
        });
        var user = Kit.NewUser();
        db.UserToolPermissions.Add(new UserToolPermission
        {
            UserToolPermissionId = Guid.NewGuid(), UserId = user.UserId, ToolDomain = PermissionCatalog.IntegrationPrefix + "example-api",
            CanRead = false, CanWrite = false, CanExecute = false, IsActive = true,
        });
        await db.SaveChangesAsync();
        await new IntegrationActionSnippetHandler(db, new Mapping.NoAuth(), new Mapping.PassthroughSecrets(), new Mapping.AllowAllGuard(),
                new Mapping.RedirectingFactory(), NullLogger<IntegrationActionSnippetHandler>.Instance, ApiGate(db, user))
            .ExecuteAsync(Step("integration_action", new { integration = "example-api", action = "get_device" }), default); // pins the manifest
        await new ToolGrantService(db, owner, Kit.Audit(db, owner)).SetGrantAsync(integration.IntegrationId, "action:get_device", user.UserId, true, default);
        var guard = new ToolResourceGuard(db, user, new Mapping.OneOperationIndex(), new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
            NullLogger<ToolResourceGuard>.Instance);
        var handler = new IntegrationActionSnippetHandler(db, new Mapping.NoAuth(), new Mapping.PassthroughSecrets(), new Mapping.AllowAllGuard(),
            new Mapping.RedirectingFactory(), NullLogger<IntegrationActionSnippetHandler>.Instance, ApiGate(db, user, guard));

        var result = await handler.ExecuteAsync(Step("integration_action", new { integration = "example-api", action = "get_device" }), default);

        Assert.Equal(ToolCallRefusal.ResourceDenied, result.ErrorCode);
    }

    [Fact]
    public async Task A_viewer_hub_call_is_refused_by_the_gate_and_audited()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var viewer = Kit.NewUser("viewer");

        var output = await rig.Dispatcher(viewer, Guid.NewGuid()).Dispatcher.DispatchAsync("mcp_call", Call("list_vms"), default);

        Assert.Equal(ToolCallRefusal.RoleDenied, Code(output));
        var row = await rig.Db.AuditEvents.AsNoTracking().SingleAsync(a => a.EntityType == "tool");
        Assert.Contains("role_denied", row.AfterJson);
    }

    // ── approvals: decide, consume, mismatches ─────────────────────────────

    [Fact]
    public async Task A_decision_is_made_once_and_a_failed_decision_audit_leaves_it_pending()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var user = Kit.NewUser();
        await rig.GrantAsync("create_vm", user.UserId);
        var ticket = (await rig.Dispatcher(user, Guid.NewGuid()).Dispatcher.DispatchAsync("mcp_call", Call("create_vm"), default)).Approval!;

        rig.AuditFactory = (db, u) => new FailingFor("approval", Kit.Audit(db, u));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Approvals(user).DecideAsync(ticket.ApprovalId, true, null, default));
        Assert.Equal(CallApprovalStatus.Pending, (await rig.Db.CallApprovals.AsNoTracking().SingleAsync()).Status);
        Assert.False(rig.Db.ChangeTracker.HasChanges());

        rig.AuditFactory = null;
        await rig.Approvals(user).DecideAsync(ticket.ApprovalId, false, null, default);
        await Assert.ThrowsAsync<ValidationException>(() => rig.Approvals(user).DecideAsync(ticket.ApprovalId, true, null, default));
        Assert.Equal(CallApprovalStatus.Denied, (await rig.Db.CallApprovals.AsNoTracking().SingleAsync()).Status);
    }

    private static async Task<(Rig Rig, Guid Id, ApprovalBinding Binding)> ConsumableAsync(string tier = ToolRiskTier.Write, string? confirmSha = null,
        Guid? approver = null)
    {
        var rig = await HubAsync();
        var requester = Guid.NewGuid();
        var b = new ApprovalBinding(requester, Guid.NewGuid(), null, null, ConnectionKind.Mcp, rig.Server.McpServerId, "binding:x",
            "create_vm", new string('t', 64), new string('a', 64), tier);
        var row = new CallApproval
        {
            ApprovalId = Guid.NewGuid(), RequesterUserId = requester, ApproverUserId = approver, ConversationId = b.ConversationId,
            ConnectionKind = b.ConnectionKind, ConnectionId = b.ConnectionId, CredentialBindingId = b.CredentialBindingId, ToolName = b.ToolName,
            ToolSha256 = b.ToolSha256, ArgsSha256 = b.ArgsSha256, Tier = b.Tier, ConfirmTextSha256 = confirmSha,
            CreatedAt = rig.Clock.Now.UtcDateTime, ExpiresAt = rig.Clock.Now.UtcDateTime + ApprovalTtl.Chat, Status = CallApprovalStatus.Approved,
        };
        rig.Db.CallApprovals.Add(row);
        await rig.Db.SaveChangesAsync();
        return (rig, row.ApprovalId, b);
    }

    public static TheoryData<string> BindingFields() =>
        ["requester", "conversation", "run", "step", "kind", "connection", "binding", "tool", "tool_sha", "args", "tier"];

    [Theory]
    [MemberData(nameof(BindingFields))]
    public async Task Consume_refuses_a_change_in_any_bound_field(string field)
    {
        var (rig, id, b) = await ConsumableAsync(approver: Guid.NewGuid());
        await using var owned = rig.Db;
        var changed = field switch
        {
            "requester" => b with { RequesterUserId = Guid.NewGuid() },
            "conversation" => b with { ConversationId = Guid.NewGuid() },
            "run" => b with { RunId = Guid.NewGuid() },
            "step" => b with { StepSeq = 1 },
            "kind" => b with { ConnectionKind = ConnectionKind.Api },
            "connection" => b with { ConnectionId = Guid.NewGuid() },
            "binding" => b with { CredentialBindingId = "binding:y" },
            "tool" => b with { ToolName = "list_vms" },
            "tool_sha" => b with { ToolSha256 = new string('u', 64) },
            "args" => b with { ArgsSha256 = new string('z', 64) },
            _ => b with { Tier = ToolRiskTier.Read },
        };
        var service = rig.Approvals(new Kit.User(b.RequesterUserId));

        Assert.False(await service.ConsumeAsync(id, changed, default));
        Assert.True(await service.ConsumeAsync(id, b, default));
    }

    [Fact]
    public async Task Consume_needs_an_approver_and_for_a_destructive_call_the_typed_confirmation()
    {
        var (noApprover, id1, b1) = await ConsumableAsync();
        await using (noApprover.Db)
            Assert.False(await noApprover.Approvals(new Kit.User(b1.RequesterUserId)).ConsumeAsync(id1, b1, default));

        var (unconfirmed, id2, b2) = await ConsumableAsync(ToolRiskTier.Destructive, CallApprovalService.Sha256("something else"), Guid.NewGuid());
        await using (unconfirmed.Db)
            Assert.False(await unconfirmed.Approvals(new Kit.User(b2.RequesterUserId)).ConsumeAsync(id2, b2, default));

        var (confirmed, id3, b3) = await ConsumableAsync(ToolRiskTier.Destructive, CallApprovalService.Sha256("create_vm"), Guid.NewGuid());
        await using (confirmed.Db)
            Assert.True(await confirmed.Approvals(new Kit.User(b3.RequesterUserId)).ConsumeAsync(id3, b3, default));
    }

    [Fact]
    public async Task Consume_refuses_at_the_exact_expiry_and_when_time_runs_out_while_it_works()
    {
        var (rig, id, b) = await ConsumableAsync(approver: Guid.NewGuid());
        await using var owned = rig.Db;
        var service = rig.Approvals(new Kit.User(b.RequesterUserId));

        rig.Clock.Now += ApprovalTtl.Chat; // exactly at expiry
        Assert.False(await service.ConsumeAsync(id, b, default));

        var (slow, id2, b2) = await ConsumableAsync(approver: Guid.NewGuid());
        await using var owned2 = slow.Db;
        slow.Clock.Now += ApprovalTtl.Chat - TimeSpan.FromSeconds(1);
        slow.Clock.StepPerRead = TimeSpan.FromSeconds(2); // the check after the statement sees a later time
        Assert.False(await slow.Approvals(new Kit.User(b2.RequesterUserId)).ConsumeAsync(id2, b2, default));
        Assert.Contains("expired:expired", await ApprovalEvents(slow.Db));
    }

    [Fact]
    public async Task A_demoted_admin_or_a_connection_shared_after_approval_runs_no_destructive_call()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var admin = Kit.NewUser("admin");
        var (_, conversation, id) = await ApprovedAsync(rig, "wipe_disk", null, admin, "wipe_disk");
        var demoted = new Kit.User(admin.UserId, "operator");
        var (dispatcher, handler) = rig.Dispatcher(demoted, conversation, null, id);
        Assert.Equal(ToolCallRefusal.ApprovalRequiresAdmin, Code(await dispatcher.DispatchAsync("mcp_call", Call("wipe_disk"), default)));
        Assert.Equal(0, handler.Calls);

        var ownerId = Guid.NewGuid();
        var mine = await HubAsync(ConnectionVisibility.OwnerOnly, ownerId);
        await using var ownedMine = mine.Db;
        var owner = new Kit.User(ownerId, "operator");
        var (_, conv2, id2) = await ApprovedAsync(mine, "wipe_disk", null, owner, "wipe_disk");
        var server = await mine.Db.McpServers.SingleAsync();
        server.Visibility = ConnectionVisibility.Shared;
        await mine.Db.SaveChangesAsync();
        var (d2, h2) = mine.Dispatcher(owner, conv2, null, id2);
        Assert.Equal(ToolCallRefusal.ApprovalRequiresAdmin, Code(await d2.DispatchAsync("mcp_call", Call("wipe_disk"), default)));
        Assert.Equal(0, h2.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rotating_the_linked_credential_in_place_voids_the_approval(bool material)
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var credential = new Credential { CredentialId = Guid.NewGuid(), Name = "c", AuthMethod = Credential.AuthMethodToken, EncryptedToken = [1, 2, 3] };
        rig.Db.Credentials.Add(credential);
        (await rig.Db.McpServers.SingleAsync()).AuthCredentialId = credential.CredentialId;
        await rig.Db.SaveChangesAsync();
        var (user, conversation, id) = await ApprovedAsync(rig, "create_vm", null);

        // The stored material, or only what else the credential row says (its last change).
        if (material) credential.EncryptedToken = [9, 9, 9];
        credential.UpdatedAt = DateTime.UtcNow.AddMinutes(1);
        await rig.Db.SaveChangesAsync();
        var (dispatcher, handler) = rig.Dispatcher(user, conversation, null, id);

        Assert.NotNull((await dispatcher.DispatchAsync("mcp_call", Call("create_vm"), default)).Approval);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Ids_that_authorize_nothing_are_recorded_but_ids_for_other_calls_are_not()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var (other, _, foreignId) = await ApprovedAsync(rig, "create_vm", null);
        var user = Kit.NewUser();
        await rig.GrantAsync("create_vm", user.UserId);
        await rig.GrantAsync("list_vms", user.UserId);
        var conversation = Guid.NewGuid();
        var mineForOtherArgs = (await rig.Dispatcher(user, conversation).Dispatcher.DispatchAsync("mcp_call", Call("create_vm", new { name = "a" }), default)).Approval!;
        var mineForThis = (await rig.Dispatcher(user, conversation).Dispatcher.DispatchAsync("mcp_call", Call("create_vm", new { name = "b" }), default)).Approval!;
        await rig.Approvals(user).DecideAsync(mineForOtherArgs.ApprovalId, true, null, default);
        await rig.Approvals(user).DecideAsync(mineForThis.ApprovalId, true, null, default);
        var before = (await ApprovalEvents(rig.Db)).Count;

        var (dispatcher, handler) = rig.Dispatcher(user, conversation, null, foreignId, Guid.NewGuid(), mineForOtherArgs.ApprovalId, mineForThis.ApprovalId);
        Assert.True((await dispatcher.DispatchAsync("mcp_call", Call("create_vm", new { name = "b" }), default)).Success);
        // One matched: nothing is recorded against the others for this call.
        Assert.Equal(["consumed"], (await ApprovalEvents(rig.Db)).Skip(before).ToList());

        var (again, _) = rig.Dispatcher(user, conversation, null, foreignId, Guid.NewGuid());
        await again.DispatchAsync("mcp_call", Call("create_vm", new { name = "c" }), default);
        var after = (await ApprovalEvents(rig.Db)).Skip(before + 1).ToList();
        Assert.Contains("mismatch:other_requester", after);
        Assert.Contains("mismatch:unknown", after);

        await Assert.ThrowsAsync<NotFoundException>(() => rig.Approvals(user).DecideAsync(foreignId, true, null, default));
        Assert.Equal("mismatch:other_requester", (await ApprovalEvents(rig.Db)).Last());
        Assert.Equal(1, handler.Calls);
        _ = other;
    }

    [Theory]
    [InlineData("tool.call")]
    [InlineData("approval.consumed")]
    public async Task A_call_whose_record_fails_after_the_consume_does_not_run(string failing)
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var (user, conversation, id) = await ApprovedAsync(rig, "create_vm", null);
        var (entity, action) = failing == "tool.call"
            ? (HybridAuditEvents.Tool.EntityType, HybridAuditEvents.Tool.Call)
            : (HybridAuditEvents.Approval.EntityType, HybridAuditEvents.Approval.Consumed);
        rig.AuditFactory = (db, u) => new FailingFor(entity, Kit.Audit(db, u), action);

        var (dispatcher, handler) = rig.Dispatcher(user, conversation, null, id);
        var output = await dispatcher.DispatchAsync("mcp_call", Call("create_vm"), default);

        Assert.False(output.Success);
        Assert.Equal(ToolCallRefusal.AuditFailed, Code(output));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task A_cancelled_approval_audit_leaves_nothing_a_later_save_could_write()
    {
        var interceptor = new CancellingInterceptor();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"cancel-{Guid.NewGuid()}").AddInterceptors(interceptor).Options);
        var user = Kit.NewUser();
        var service = new CallApprovalService(db, user, Kit.Audit(db, user), TimeProvider.System);
        var b = new ApprovalBinding(user.UserId, Guid.NewGuid(), null, null, ConnectionKind.Mcp, Guid.NewGuid(), "binding", "t",
            new string('t', 64), new string('a', 64), ToolRiskTier.Write);

        interceptor.Armed = true;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.MintAsync(b, "srv", null, "{}", ApprovalTtl.Chat, default));
        interceptor.Armed = false;
        await db.SaveChangesAsync();

        Assert.Empty(await db.CallApprovals.AsNoTracking().ToListAsync());
        Assert.Empty(await db.AuditEvents.AsNoTracking().ToListAsync());
    }

    private sealed class CancellingInterceptor : SaveChangesInterceptor
    {
        public bool Armed { get; set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            Armed ? throw new OperationCanceledException("cancelled during save") : base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    [Fact]
    public async Task An_api_operation_call_is_approved_and_run_exactly_once()
    {
        var (db, integration, owner) = await HubApiAsync();
        await using var owned = db;
        var user = Kit.NewUser();
        await ApiGate(db, user).EvaluateAsync((await ApiGate(db, user).ResolveChatCallAsync("execute_operation",
            JsonSerializer.SerializeToElement(new { operation_id = "get_status" }), default))!, ToolCallSurface.Chat, default);
        await new ToolGrantService(db, owner, Kit.Audit(db, owner)).SetGrantAsync(integration.IntegrationId, "operation:get_status", user.UserId, true, default);
        await new ToolGrantService(db, Kit.NewUser("admin"), Kit.Audit(db, owner)).SetTierAsync(integration.IntegrationId, "operation:get_status", ToolRiskTier.Write, default);
        var handler = new RecordingHandler("execute_operation");
        ToolDispatcher Dispatcher(params Guid[] offered)
        {
            var registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
            registry.Register(handler);
            var d = new ToolDispatcher(registry, new ServiceCollection().AddSingleton(handler).BuildServiceProvider(), user,
                new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new Guard(), new NoAutonomy(), Kit.Audit(db, user),
                new SelfCorrectionEngine(new Learnings("{}"), NullLogger<SelfCorrectionEngine>.Instance), NullLogger<ToolDispatcher>.Instance,
                new NoTrace(), ApiGate(db, user)) { ConversationId = Guid.Parse("22222222-2222-2222-2222-222222222222") };
            d.OfferApprovals(offered);
            return d;
        }
        var args = JsonSerializer.SerializeToElement(new { operation_id = "get_status", query_params = new { q = "x" } });

        var ticket = (await Dispatcher().DispatchAsync("execute_operation", args, default)).Approval!;
        await new CallApprovalService(db, user, Kit.Audit(db, user), TimeProvider.System).DecideAsync(ticket.ApprovalId, true, null, default);
        Assert.True((await Dispatcher(ticket.ApprovalId).DispatchAsync("execute_operation", args, default)).Success);
        Assert.NotNull((await Dispatcher(ticket.ApprovalId).DispatchAsync("execute_operation", args, default)).Approval);

        Assert.Equal(1, handler.Calls);
        Assert.Contains("\"operation_id\":\"get_status\"", handler.Args[0]);
    }

    // ── previews ───────────────────────────────────────────────────────────

    [Fact]
    public async Task The_preview_and_the_confirmation_frame_hold_no_secret()
    {
        var args = JsonSerializer.SerializeToElement(new
        {
            password = "v01-HIDDEN-42",
            pwd = "v02-HIDDEN-42",
            passwd = "v03-HIDDEN-42",
            pw = "v04-HIDDEN-42",
            userPw = "v05-HIDDEN-42",
            password1 = "v06-HIDDEN-42",
            note = "the password is v07-HIDDEN-42",
            dsn_text = "Server=db;Password=v08-HIDDEN-42;",
            target = "Host=db;Username=app;Pwd=v09-HIDDEN-42",
            url = "postgres://app:v10-HIDDEN-42@db:5432/x",
            query = "a=1&api_key=v11-HIDDEN-42",
            nested = new { token = "v12-HIDDEN-42", list = new[] { "secret: v13-HIDDEN-42" } },
            comment = "AKIAIOSFODNN7EXAMPLE",
            name = "vm-1",
        });

        var preview = ArgsPreview.For(args);
        var stream = new MemoryStream();
        await new SseAgentEventSink(stream).ApprovalRequiredAsync("mcp_call",
            new ApprovalTicket(Guid.NewGuid(), "srv", "create_vm", ToolRiskTier.Write, null, DateTime.UtcNow.AddMinutes(10), preview, null), default);
        var frame = Encoding.UTF8.GetString(stream.ToArray());

        foreach (var text in new[] { preview, frame })
        {
            Assert.DoesNotContain("HIDDEN-42", text);
            Assert.DoesNotContain("AKIAIOSFODNN7EXAMPLE", text);
            Assert.Contains("vm-1", text);
        }
    }

    [Theory]
    [InlineData("get the status of vm-1")]
    [InlineData("Server=db;Database=app")]
    [InlineData("https://example.test/path?q=1")]
    public void Ordinary_values_stay_visible_in_the_preview(string value)
    {
        Assert.Contains(value, ArgsPreview.For(JsonSerializer.SerializeToElement(new { text = value })));
    }

    [Theory]
    [InlineData("Server=db;Password=abc123;", true)]
    [InlineData("Host=db;Pwd=abc123", true)]
    [InlineData("a=1&api_key=abc123", true)]
    [InlineData("postgres://app:abc123@db:5432/x", true)]
    [InlineData("Server=db;Database=app", false)]
    [InlineData("https://example.test/a:b@c", false)]
    public void Connection_string_and_url_secrets_are_credential_shaped(string text, bool shaped)
    {
        Assert.Equal(shaped, CredentialShapes.LooksLikeCredential(text));
    }

    // ── padded operation ids ───────────────────────────────────────────────

    [Theory]
    [InlineData(" get_status")]
    [InlineData("get_status ")]
    [InlineData("get_status\n")]
    public async Task A_padded_operation_id_of_a_hub_operation_is_gated_and_runs_under_its_exact_id(string padded)
    {
        var (db, integration, owner) = await HubApiAsync();
        await using var owned = db;
        var user = Kit.NewUser();
        var handler = new RecordingHandler("execute_operation");
        ToolDispatcher Dispatcher()
        {
            var registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
            registry.Register(handler);
            return new ToolDispatcher(registry, new ServiceCollection().AddSingleton(handler).BuildServiceProvider(), user,
                new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new Guard(), new NoAutonomy(), Kit.Audit(db, user),
                new SelfCorrectionEngine(new Learnings("{}"), NullLogger<SelfCorrectionEngine>.Instance), NullLogger<ToolDispatcher>.Instance,
                new NoTrace(), ApiGate(db, user));
        }
        var args = JsonSerializer.SerializeToElement(new { operation_id = padded });

        Assert.Equal(ToolCallRefusal.NotGranted, Code(await Dispatcher().DispatchAsync("execute_operation", args, default)));
        Assert.Equal(0, handler.Calls);

        await new ToolGrantService(db, owner, Kit.Audit(db, owner)).SetGrantAsync(integration.IntegrationId, "operation:get_status", user.UserId, true, default);
        Assert.True((await Dispatcher().DispatchAsync("execute_operation", args, default)).Success);
        Assert.Contains("\"operation_id\":\"get_status\"", Assert.Single(handler.Args));
    }

    // ── wiring and inputs ──────────────────────────────────────────────────

    [Theory]
    [InlineData(typeof(ToolDispatcher))]
    [InlineData(typeof(McpCallSnippetHandler))]
    [InlineData(typeof(IntegrationActionSnippetHandler))]
    [InlineData(typeof(RestCallSnippetHandler))]
    public void What_dependency_injection_builds_always_has_a_gate(Type type)
    {
        // DI uses public constructors only: each one takes the gate, and none has it optional.
        var ctors = type.GetConstructors();
        Assert.NotEmpty(ctors);
        Assert.All(ctors, c => Assert.Contains(c.GetParameters(), p => p.ParameterType == typeof(IToolCallGate) && !p.HasDefaultValue));
    }

    [Fact]
    public void The_gate_dependency_injection_builds_always_issues_approvals()
    {
        Assert.All(typeof(ToolCallGate).GetConstructors(), c =>
            Assert.Contains(c.GetParameters(), p => p.ParameterType == typeof(CallApprovalService) && !p.HasDefaultValue));
    }

    [Theory]
    [InlineData("""{"message":"hi","conversation_id":"00000000-0000-0000-0000-000000000000"}""")]
    [InlineData(null)]
    public async Task The_chat_refuses_an_all_zero_conversation_and_too_many_approval_ids(string? json)
    {
        var request = json is null
            ? new ChatRequest { Message = "hi", ApprovalIds = Enumerable.Range(0, ToolCallGate.MaxOfferedApprovals + 1).Select(_ => Guid.NewGuid()).ToList() }
            : JsonSerializer.Deserialize<ChatRequest>(json)!;
        var controller = new AiChatController(null!) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        controller.HttpContext.Response.Body = new MemoryStream();

        await controller.Chat(request, default);

        Assert.Equal(StatusCodes.Status400BadRequest, controller.HttpContext.Response.StatusCode);
    }

    // ── every offered id that authorizes nothing is recorded exactly once ──

    // By the id offered, which every record carries: one is keyed by the approval when it is on the call's connection,
    // else by the connection.
    private static Task<int> RecordsFor(AppDbContext db, Guid id) =>
        db.AuditEvents.AsNoTracking().CountAsync(e => e.EntityType == HybridAuditEvents.Approval.EntityType
            && e.AfterJson!.Contains(id.ToString())
            && (e.Action == HybridAuditEvents.Approval.Mismatch || e.Action == HybridAuditEvents.Approval.Expired));

    [Fact]
    public async Task An_approval_offered_for_another_tool_is_recorded_once()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var admin = Kit.NewUser("admin");
        var (_, conversation, id) = await ApprovedAsync(rig, "create_vm", null, admin);
        await rig.GrantAsync("wipe_disk", admin.UserId);

        var (dispatcher, handler) = rig.Dispatcher(admin, conversation, null, id);
        Assert.NotNull((await dispatcher.DispatchAsync("mcp_call", Call("wipe_disk"), default)).Approval);

        Assert.Equal(1, await RecordsFor(rig.Db, id));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task An_approval_offered_for_another_connection_is_recorded_once()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var (user, conversation, id) = await ApprovedAsync(rig, "create_vm", null);
        var other = await Kit.McpServerAsync(rig.Db, rig.Owner.UserId, name: "srv2");
        rig.Db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = other.McpServerId, Name = "create_vm", Enabled = true, IsActive = true });
        await rig.Db.SaveChangesAsync();
        await Kit.PinAsync(rig.Db, ConnectionKind.Mcp, other.McpServerId, ("create_vm", null, ToolRiskTier.Write));
        await new ToolGrantService(rig.Db, rig.Owner, Kit.Audit(rig.Db, rig.Owner)).SetGrantAsync(other.McpServerId, "create_vm", user.UserId, true, default);

        var (dispatcher, handler) = rig.Dispatcher(user, conversation, null, id);
        Assert.NotNull((await dispatcher.DispatchAsync("mcp_call", Call("create_vm", server: "srv2"), default)).Approval);

        Assert.Equal(1, await RecordsFor(rig.Db, id));
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("consumed")]
    public async Task A_replayed_approval_for_the_same_call_is_recorded_once(string state)
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var (user, conversation, id) = await ApprovedAsync(rig, "create_vm", null);
        if (state == "consumed")
            Assert.True((await rig.Dispatcher(user, conversation, null, id).Dispatcher.DispatchAsync("mcp_call", Call("create_vm"), default)).Success);
        else
            rig.Clock.Now += ApprovalTtl.Chat + TimeSpan.FromSeconds(1);
        var before = await RecordsFor(rig.Db, id);

        var (dispatcher, handler) = rig.Dispatcher(user, conversation, null, id);
        Assert.NotNull((await dispatcher.DispatchAsync("mcp_call", Call("create_vm"), default)).Approval);

        Assert.Equal(before + 1, await RecordsFor(rig.Db, id));
    }

    [Fact]
    public async Task A_turn_whose_calls_each_have_their_approval_records_no_mismatch()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var user = Kit.NewUser();
        await rig.GrantAsync("create_vm", user.UserId);
        var conversation = Guid.NewGuid();
        var first = (await rig.Dispatcher(user, conversation).Dispatcher.DispatchAsync("mcp_call", Call("create_vm", new { name = "a" }), default)).Approval!;
        var second = (await rig.Dispatcher(user, conversation).Dispatcher.DispatchAsync("mcp_call", Call("create_vm", new { name = "b" }), default)).Approval!;
        await rig.Approvals(user).DecideAsync(first.ApprovalId, true, null, default);
        await rig.Approvals(user).DecideAsync(second.ApprovalId, true, null, default);

        var (dispatcher, handler) = rig.Dispatcher(user, conversation, null, first.ApprovalId, second.ApprovalId);
        Assert.True((await dispatcher.DispatchAsync("mcp_call", Call("create_vm", new { name = "a" }), default)).Success);
        Assert.True((await dispatcher.DispatchAsync("mcp_call", Call("create_vm", new { name = "b" }), default)).Success);

        Assert.Equal(2, handler.Calls);
        Assert.Equal(0, await RecordsFor(rig.Db, first.ApprovalId));
        Assert.Equal(0, await RecordsFor(rig.Db, second.ApprovalId));
    }

    // ── the workflow MCP step resolves names as the gate does ──────────────

    [Theory]
    [InlineData(" srv ")]
    [InlineData("srv\t")]
    public async Task A_workflow_mcp_step_with_a_padded_server_name_reaches_the_gate(string padded)
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var mcp = new CountingMcpService();

        var result = await new McpCallSnippetHandler(rig.Db, mcp, rig.Gate(Kit.NewUser()))
            .ExecuteAsync(Step("mcp_call", new { server = padded, tool = "wipe_disk", arguments = new { } }), default);

        Assert.Equal(ToolCallRefusal.NotGranted, result.ErrorCode);
        Assert.Equal(0, mcp.Calls);
    }

    [Fact]
    public async Task A_workflow_mcp_step_for_a_missing_server_repeats_nothing_it_was_given()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;

        var result = await new McpCallSnippetHandler(rig.Db, new CountingMcpService(), rig.Gate(Kit.NewUser()))
            .ExecuteAsync(Step("mcp_call", new { server = "<b>MARKER-NAME</b>", tool = "list_vms", arguments = new { } }), default);

        Assert.Equal("not_found", result.ErrorCode);
        Assert.DoesNotContain("MARKER-NAME", result.Error);
    }

    // ── a cancelled consume record ─────────────────────────────────────────

    private sealed class CancelOnConsumedRecord : SaveChangesInterceptor
    {
        public bool Armed { get; set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            Armed && eventData.Context!.ChangeTracker.Entries<AuditEvent>()
                .Any(e => e.State == EntityState.Added && e.Entity.Action == HybridAuditEvents.Approval.Consumed)
                ? throw new OperationCanceledException("cancelled while recording the consume")
                : base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    // Cancelled while the consume is recorded: the call does not run, the approval stays spent (as
    // when that record fails), and nothing staged is left for a later save to write.
    [Fact]
    public async Task A_call_cancelled_while_its_consume_is_recorded_does_not_run_and_leaves_nothing_staged()
    {
        var interceptor = new CancelOnConsumedRecord();
        var rig = await HubAsync(db: new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"cancel-consume-{Guid.NewGuid()}").AddInterceptors(interceptor).Options));
        await using var owned = rig.Db;
        var (user, conversation, id) = await ApprovedAsync(rig, "create_vm", null);
        var rows = await rig.Db.AuditEvents.AsNoTracking().CountAsync();

        interceptor.Armed = true;
        var (dispatcher, handler) = rig.Dispatcher(user, conversation, null, id);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatcher.DispatchAsync("mcp_call", Call("create_vm"), default));
        interceptor.Armed = false;

        Assert.Equal(0, handler.Calls);
        Assert.NotNull((await rig.Db.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == id)).ConsumedAt);
        await rig.Db.SaveChangesAsync();
        Assert.Equal(rows, await rig.Db.AuditEvents.AsNoTracking().CountAsync());
        var (again, againHandler) = rig.Dispatcher(user, conversation, null, id);
        Assert.NotNull((await again.DispatchAsync("mcp_call", Call("create_vm"), default)).Approval);
        Assert.Equal(0, againHandler.Calls);
    }

    // ── at most 32 offered ids, in the dispatcher and in the gate ──────────

    private sealed class CountingGate(IToolCallGate inner) : IToolCallGate
    {
        public List<int> Offered { get; } = [];
        public Task<HubToolCall?> ResolveChatCallAsync(string dispatcherTool, JsonElement args, CancellationToken ct) => inner.ResolveChatCallAsync(dispatcherTool, args, ct);
        public Task<HubToolCall?> ResolveMcpAsync(McpServer server, string tool, JsonElement arguments, CancellationToken ct) => inner.ResolveMcpAsync(server, tool, arguments, ct);
        public Task<McpServer?> FindMcpServerAsync(string name, CancellationToken ct) => inner.FindMcpServerAsync(name, ct);
        public Task<ConnectionVisibilityFilters.McpLookup> LookupMcpServerAsync(string name, CancellationToken ct) => inner.LookupMcpServerAsync(name, ct);
        public Task<HubToolCall?> ResolveActionAsync(IntegrationEntity integration, string actionName, string? operationId, JsonElement arguments, CancellationToken ct) =>
            inner.ResolveActionAsync(integration, actionName, operationId, arguments, ct);
        public Task<HubToolCall?> ResolveOperationAsync(string operationId, string? source, JsonElement args, CancellationToken ct) =>
            inner.ResolveOperationAsync(operationId, source, args, ct);
        public Task<GateResult> EvaluateAsync(HubToolCall call, string surface, CancellationToken ct) => inner.EvaluateAsync(call, surface, ct);
        public Task<bool> IsHiddenAsync(HubToolCall call, CancellationToken ct) => inner.IsHiddenAsync(call, ct);
        public IQueryable<IntegrationEntity> VisibleIntegrations(IQueryable<IntegrationEntity> integrations) => inner.VisibleIntegrations(integrations);
        public IQueryable<McpServer> VisibleServers(IQueryable<McpServer> servers) => inner.VisibleServers(servers);
        public Task<ScreenedResult> ScreenResultAsync(HubToolCall call, JsonElement result, CancellationToken ct) =>
            inner.ScreenResultAsync(call, result, ct);
        public Task RecordRefusalAsync(HubToolCall call, string surface, string code, CancellationToken ct) =>
            inner.RecordRefusalAsync(call, surface, code, ct);
        public Task<ApprovalOutcome> AuthorizeOrRequestAsync(HubToolCall call, GateResult evaluated, IReadOnlyCollection<Guid> offered,
            Guid? conversationId, CancellationToken ct)
        {
            Offered.Add(offered.Count);
            return inner.AuthorizeOrRequestAsync(call, evaluated, offered, conversationId, ct);
        }
    }

    [Fact]
    public async Task The_dispatcher_offers_at_most_32_ids_so_a_33rd_authorizes_nothing()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var (user, conversation, id) = await ApprovedAsync(rig, "create_vm", null);
        CountingGate? counting = null;
        rig.WrapGate = inner => counting = new CountingGate(inner);
        var offered = Enumerable.Range(0, ToolCallGate.MaxOfferedApprovals).Select(_ => Guid.NewGuid()).Append(id).ToArray();

        var (dispatcher, handler) = rig.Dispatcher(user, conversation, null, offered);
        Assert.NotNull((await dispatcher.DispatchAsync("mcp_call", Call("create_vm"), default)).Approval);

        Assert.Equal(0, handler.Calls);
        Assert.Equal([ToolCallGate.MaxOfferedApprovals], counting!.Offered);
        Assert.Null((await rig.Db.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == id)).ConsumedAt);
    }

    [Fact]
    public async Task The_gate_reads_at_most_32_offered_ids_so_a_33rd_authorizes_nothing()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var (user, conversation, id) = await ApprovedAsync(rig, "create_vm", null);
        var gate = rig.Gate(user);
        var call = (await gate.ResolveChatCallAsync("mcp_call", Call("create_vm"), default))!;
        var evaluated = await gate.EvaluateAsync(call, ToolCallSurface.Chat, default);
        var offered = Enumerable.Range(0, ToolCallGate.MaxOfferedApprovals).Select(_ => Guid.NewGuid()).Append(id).ToList();

        var outcome = await gate.AuthorizeOrRequestAsync(call, evaluated, offered, conversation, default);

        Assert.False(outcome.Authorized);
        Assert.NotNull(outcome.Ticket);
        Assert.Null((await rig.Db.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == id)).ConsumedAt);
    }

    // Expiry is checked by every clock before the spend is saved, and never after: a consume is refused
    // and unspent, or allowed and spent; never spent and refused.
    [Fact]
    public async Task A_consume_is_never_spent_and_refused()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var (user, conversation, id) = await ApprovedAsync(rig, "create_vm", null);
        var row = await rig.Db.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == id);
        var b = new ApprovalBinding(row.RequesterUserId, row.ConversationId, row.RunId, row.StepSeq, row.ConnectionKind, row.ConnectionId,
            row.CredentialBindingId, row.ToolName, row.ToolSha256, row.ArgsSha256, row.Tier);
        // Two reads before the expiry, a third one at it.
        rig.Clock.Now = new DateTimeOffset(DateTime.SpecifyKind(row.ExpiresAt, DateTimeKind.Utc)) - TimeSpan.FromSeconds(2);
        rig.Clock.StepPerRead = TimeSpan.FromSeconds(1);

        var consumed = await rig.Approvals(user).ConsumeAsync(id, b, default);
        var after = await rig.Db.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == id);

        Assert.Equal(consumed, after.ConsumedAt is not null);
        Assert.True(consumed);
    }

    // A hub call refused for the turn's spent mutation budget is marked as a refusal (nothing about its
    // target is acted on afterwards), as every other refusal is.
    [Fact]
    public async Task A_hub_call_refused_for_the_mutation_budget_is_marked_as_a_refusal()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var user = Kit.NewUser();
        await rig.GrantAsync("create_vm", user.UserId);
        var (dispatcher, handler) = rig.Dispatcher(user, Guid.NewGuid());
        dispatcher.MutationBudget = 0;

        var output = await dispatcher.DispatchAsync("mcp_call", Call("create_vm"), default);

        Assert.False(output.Success);
        Assert.True(output.GateRefused);
        Assert.Null(output.Approval);
        Assert.Equal(0, handler.Calls);
    }

    // ── a decision that lands after the expiry does not stand ──────────────

    [Fact]
    public async Task A_decision_that_waits_past_the_expiry_leaves_the_approval_expired()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var user = Kit.NewUser();
        await rig.GrantAsync("create_vm", user.UserId);
        var ticket = (await rig.Dispatcher(user, Guid.NewGuid()).Dispatcher.DispatchAsync("mcp_call", Call("create_vm"), default)).Approval!;
        var expiresAt = (await rig.Db.CallApprovals.AsNoTracking().SingleAsync()).ExpiresAt;

        // Unexpired when the decision starts; expired by the time it would change the row.
        rig.Clock.Now = new DateTimeOffset(DateTime.SpecifyKind(expiresAt, DateTimeKind.Utc)) - TimeSpan.FromSeconds(1);
        rig.Clock.StepPerRead = TimeSpan.FromSeconds(2);
        var refused = await Assert.ThrowsAsync<ValidationException>(() => rig.Approvals(user).DecideAsync(ticket.ApprovalId, true, null, default));

        Assert.Equal(CallApprovalService.ExpiredCode, refused.Code);
        var row = await rig.Db.CallApprovals.AsNoTracking().SingleAsync();
        Assert.Equal(CallApprovalStatus.Expired, row.Status);
        Assert.Null(row.ApproverUserId);
    }

    // ── previews: invisible characters, order, numbers, shapes ─────────────

    [Theory]
    [InlineData("""{"pa\u200Bssword":"v1-HIDDEN-42"}""")]
    [InlineData("""{"dsn":"x","conn":"Server=db;Pa\u200Bssword=v2-HIDDEN-42;"}""")]
    [InlineData("""{"comment":"AK\u200BIAHIDDENHIDDEN4242"}""")]
    [InlineData("""{"comment":"AK\uDB40\uDC01IAHIDDENHIDDEN4242"}""")]
    [InlineData("""{"comment":"ASIAHIDDENHIDDEN4242"}""")]
    [InlineData("""{"comment":"Basic dXNlcjpISURERU4tNDI="}""")]
    [InlineData("""{"AKIAHIDDENHIDDEN4242":1}""")]
    public void Invisible_characters_and_credential_shapes_do_not_get_a_secret_into_the_preview(string json)
    {
        var preview = ArgsPreview.For(JsonDocument.Parse(json).RootElement);

        Assert.DoesNotContain("HIDDEN", preview);
        Assert.DoesNotContain("dXNlcjpISURERU4tNDI", preview);
        Assert.Contains(ArgsPreview.Redacted, preview);
    }

    [Fact]
    public void The_preview_is_canonical_and_shows_no_control_bidi_or_format_characters()
    {
        var preview = ArgsPreview.For(JsonDocument.Parse("""{"b":1.50,"a":1E2,"c":"x\u202Ey\uDB40\uDC01z\u0007w"}""").RootElement);

        Assert.Equal("""{"a":100,"b":1.5,"c":"xyzw"}""", preview);
    }

    // ── the heuristic reads Unicode scalars ────────────────────────────────

    [Theory]
    [InlineData("list_items", "dr\U000E0020opping the database", ToolRiskTier.Destructive)]
    [InlineData("list_items", "dr\U0001D428p the database", ToolRiskTier.Write)]
    [InlineData("list\U000E0001_items", null, ToolRiskTier.Read)]
    public void Supplementary_format_characters_and_letters_are_handled(string name, string? description, string tier)
    {
        Assert.Equal(tier, TierHeuristic.ForMcpTool(name, description, destructiveHint: false));
    }

    // ── an admin override from before the baseline existed ─────────────────

    [Fact]
    public async Task An_older_admin_override_takes_its_baseline_on_the_first_sync()
    {
        var db = Kit.NewDb();
        await using var owned = db;
        var connection = Guid.NewGuid();
        db.ToolPolicies.Add(new ToolPolicy
        {
            ConnectionKind = ConnectionKind.Mcp, ConnectionId = connection, ToolName = "search_tickets",
            RiskTier = ToolRiskTier.Read, HeuristicTier = ToolRiskTier.Write, TierSource = ToolTierSource.Admin, AdminBaselineTier = null,
        });
        await db.SaveChangesAsync();
        async Task Sync(string tier)
        {
            await ToolManifests.StageAsync(db, ConnectionKind.Mcp, connection,
                [new ToolManifestInput("search_tickets", tier, """{"type":"object"}""", null, tier)], DateTime.UtcNow, default);
            await db.SaveChangesAsync();
        }

        await Sync(ToolRiskTier.Read);
        Assert.Equal(ToolRiskTier.Write, (await db.ToolPolicies.AsNoTracking().SingleAsync()).AdminBaselineTier);
        await Sync(ToolRiskTier.Write);
        Assert.Equal(ToolRiskTier.Read, (await db.ToolPolicies.AsNoTracking().SingleAsync()).RiskTier);
        await Sync(ToolRiskTier.Destructive);
        Assert.Equal(ToolRiskTier.Destructive, (await db.ToolPolicies.AsNoTracking().SingleAsync()).RiskTier);
    }
}
