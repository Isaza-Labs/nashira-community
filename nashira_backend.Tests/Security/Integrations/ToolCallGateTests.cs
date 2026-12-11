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
using nashira_backend.Services.Ai.SelfCorrection;
using nashira_backend.Services.Ai.Tools;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Security;
using nashira_backend.Services.Trace;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Handlers;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;
using Mapping = nashira_backend.Tests.RedirectRefusalMappingTests;

namespace nashira_backend.Tests.Security.Integrations;

// The gate in front of every call on a hub connection: the chat dispatcher, the workflow MCP and
// integration-action steps, and the manual call endpoint. Only a granted, current, read tool runs;
// everything else is refused with a fixed code before the handler (or any secret) is reached, and
// every outcome is audited (a failed audit refuses the call). Name approvals do not apply to hub
// tools. Write and destructive hub calls are refused until exact-call approvals exist; the manual
// endpoint refuses them for good. Legacy connections behave as before.
public class ToolCallGateTests
{
    // ── doubles ────────────────────────────────────────────────────────────

    private sealed class CountingHandler(string name) : IToolHandler
    {
        public int Calls;
        public string Name => name;
        public string Description => name;
        public JsonElement ParametersSchema { get; } = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();
        public Task<JsonElement> ExecuteAsync(JsonElement args, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true }));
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

    private sealed class CountingMcpService : IMcpServerService
    {
        public int Calls;
        public Task<McpSyncResult> SyncToolsAsync(Guid serverId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IntegrationHealthLike> CheckAsync(Guid serverId, CancellationToken ct) => throw new NotSupportedException();
        public Task<McpCallResult> CallAsync(Guid serverId, string toolName, JsonElement arguments, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new McpCallResult("ok", null, false));
        }
    }

    // ── rig ────────────────────────────────────────────────────────────────

    private sealed class Rig
    {
        public required AppDbContext Db { get; init; }
        public required McpServer Server { get; init; }
        public required Kit.User Owner { get; init; }
        public IAuditLogger? AuditOverride { get; set; }
        public string? Denial { get; set; }

        public ToolCallGate Gate(ICurrentUser user) => new(Db, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
            new Guard(Denial), AuditOverride ?? Kit.Audit(Db, user), new Mapping.OneOperationIndex(), NullLogger<ToolCallGate>.Instance);

        public async Task GrantAsync(string tool, Guid user) =>
            await new ToolGrantService(Db, Owner, Kit.Audit(Db, Owner)).SetGrantAsync(Server.McpServerId, tool, user, true, default);
    }

    private static async Task<Rig> HubAsync(string visibility = ConnectionVisibility.Shared, string origin = ConnectionOrigin.Hub)
    {
        var db = Kit.NewDb();
        var owner = Kit.NewUser();
        var server = await Kit.McpServerAsync(db, owner.UserId, visibility, origin);
        foreach (var name in new[] { "list_vms", "create_vm", "wipe_disk" })
            db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = server.McpServerId, Name = name, Enabled = true, IsActive = true });
        await db.SaveChangesAsync();
        await Kit.PinAsync(db, ConnectionKind.Mcp, server.McpServerId,
            ("list_vms", null, ToolRiskTier.Read), ("create_vm", null, ToolRiskTier.Write), ("wipe_disk", null, ToolRiskTier.Destructive));
        return new Rig { Db = db, Server = server, Owner = owner };
    }

    private static (ToolDispatcher Dispatcher, CountingHandler Handler) Dispatcher(Rig rig, ICurrentUser user)
    {
        var handler = new CountingHandler("mcp_call");
        var registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
        registry.Register(handler);
        var services = new ServiceCollection().AddSingleton(handler).BuildServiceProvider();
        var dispatcher = new ToolDispatcher(registry, services, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
            new Guard(rig.Denial), new NoAutonomy(), rig.AuditOverride ?? Kit.Audit(rig.Db, user),
            new SelfCorrectionEngine(new NoLearnings(), NullLogger<SelfCorrectionEngine>.Instance), NullLogger<ToolDispatcher>.Instance,
            new NoTrace(), rig.Gate(user));
        return (dispatcher, handler);
    }

    private static JsonElement McpArgs(string tool, object? arguments = null) =>
        JsonSerializer.SerializeToElement(new { server = "srv", tool, arguments = arguments ?? new { } });

    private static string? Code(ToolCallOutput output) =>
        output.Result.TryGetProperty("error_code", out var c) ? c.GetString() : null;

    private static async Task<List<string>> Outcomes(AppDbContext db) =>
        (await db.AuditEvents.AsNoTracking().Where(a => a.EntityType == "tool" && a.Action == "call").OrderBy(a => a.Sequence).ToListAsync())
        .Select(a => JsonDocument.Parse(a.AfterJson!).RootElement)
        .Select(e => e.GetProperty("outcome").GetString() + ":" + (e.GetProperty("code").ValueKind == JsonValueKind.String ? e.GetProperty("code").GetString() : ""))
        .ToList();

    // ── chat ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_granted_read_tool_runs_once_and_is_audited_with_the_argument_hash_only()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var user = Kit.NewUser();
        await rig.GrantAsync("list_vms", user.UserId);
        var (dispatcher, handler) = Dispatcher(rig, user);

        var output = await dispatcher.DispatchAsync("mcp_call", McpArgs("list_vms", new { region = "secret-region-name" }), default);

        Assert.True(output.Success);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(["allowed:"], await Outcomes(rig.Db));
        var row = await rig.Db.AuditEvents.AsNoTracking().SingleAsync(a => a.EntityType == "tool");
        Assert.DoesNotContain("secret-region-name", row.AfterJson);
        Assert.Contains("\"args_sha256\":\"", row.AfterJson);
    }

    [Theory]
    [InlineData("list_vms", false, ToolCallRefusal.NotGranted)]
    [InlineData("create_vm", true, ToolCallRefusal.ApprovalRequired)]
    [InlineData("wipe_disk", true, ToolCallRefusal.ApprovalRequired)]
    [InlineData("not_pinned", true, ToolCallRefusal.ManifestMismatch)]
    public async Task Anything_but_a_granted_read_is_refused_before_the_handler(string tool, bool grant, string code)
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var user = Kit.NewUser();
        if (grant && tool != "not_pinned") await rig.GrantAsync(tool, user.UserId);
        var (dispatcher, handler) = Dispatcher(rig, user);

        var output = await dispatcher.DispatchAsync("mcp_call", McpArgs(tool), default);

        Assert.False(output.Success);
        Assert.Equal(code, Code(output));
        Assert.Equal(ToolCallRefusal.Message(code), output.ErrorMessage);
        Assert.Equal(0, handler.Calls);
        Assert.Equal([$"refused:{code}"], await Outcomes(rig.Db));
    }

    [Fact]
    public async Task Quarantine_blocking_a_disabled_tool_a_disabled_server_and_a_changed_tool_each_refuse()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var user = Kit.NewUser();
        await rig.GrantAsync("list_vms", user.UserId);
        var (dispatcher, handler) = Dispatcher(rig, user);
        async Task<string?> Call() => Code(await dispatcher.DispatchAsync("mcp_call", McpArgs("list_vms"), default));

        var policy = await rig.Db.ToolPolicies.SingleAsync(p => p.ToolName == "list_vms");
        policy.Quarantined = true;
        await rig.Db.SaveChangesAsync();
        Assert.Equal(ToolCallRefusal.ToolQuarantined, await Call());
        policy.Quarantined = false;
        policy.RiskTier = ToolRiskTier.Blocked;
        await rig.Db.SaveChangesAsync();
        Assert.Equal(ToolCallRefusal.ToolBlocked, await Call());
        policy.RiskTier = ToolRiskTier.Read;
        var tool = await rig.Db.McpTools.SingleAsync(t => t.Name == "list_vms");
        tool.Enabled = false;
        await rig.Db.SaveChangesAsync();
        Assert.Equal(ToolCallRefusal.ToolDisabled, await Call());
        tool.Enabled = true;
        var server = await rig.Db.McpServers.SingleAsync();
        server.Enabled = false;
        await rig.Db.SaveChangesAsync();
        Assert.Equal(ToolCallRefusal.Disabled, await Call());
        server.Enabled = true;
        await rig.Db.SaveChangesAsync();
        await Kit.PinAsync(rig.Db, ConnectionKind.Mcp, rig.Server.McpServerId,
            ("list_vms", "now also writes", ToolRiskTier.Read), ("create_vm", null, ToolRiskTier.Write), ("wipe_disk", null, ToolRiskTier.Destructive));
        Assert.Equal(ToolCallRefusal.NotGranted, await Call());

        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task An_owner_only_server_of_someone_else_is_not_found()
    {
        var rig = await HubAsync(ConnectionVisibility.OwnerOnly);
        await using var owned = rig.Db;

        var outsider = Kit.NewUser("admin");
        var (asOutsider, handler) = Dispatcher(rig, outsider);
        // Exactly what a server that does not exist answers.
        var hidden = await asOutsider.DispatchAsync("mcp_call", McpArgs("list_vms"), default);
        Assert.False(hidden.Success);
        Assert.Equal("""{"error":"no MCP server named \u0027srv\u0027 is registered"}""", hidden.Result.GetRawText());
        Assert.Equal(0, handler.Calls);
    }

    // The role is the only thing between this caller and the call: the server is theirs, the tool is granted to
    // them. As a viewer they are refused for their role (and nothing runs); the same user and grant as an operator run it.
    [Fact]
    public async Task A_viewer_with_a_grant_is_refused_by_role_and_an_operator_with_the_same_grant_runs()
    {
        var rig = await HubAsync(ConnectionVisibility.OwnerOnly);
        await using var owned = rig.Db;
        await rig.GrantAsync("list_vms", rig.Owner.UserId);

        var (asViewer, viewerHandler) = Dispatcher(rig, new Kit.User(rig.Owner.UserId, "viewer"));
        var refused = await asViewer.DispatchAsync("mcp_call", McpArgs("list_vms"), default);
        Assert.False(refused.Success);
        Assert.Equal(ToolCallRefusal.RoleDenied, Code(refused));
        Assert.Equal(0, viewerHandler.Calls);

        var (asOperator, operatorHandler) = Dispatcher(rig, new Kit.User(rig.Owner.UserId, "operator"));
        var ran = await asOperator.DispatchAsync("mcp_call", McpArgs("list_vms"), default);
        Assert.True(ran.Success, ran.Result.GetRawText());
        Assert.Equal(1, operatorHandler.Calls);
    }

    [Fact]
    public async Task The_shared_grant_covers_everyone_but_not_on_an_owner_only_server()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        await new ToolGrantService(rig.Db, Kit.NewUser("admin"), Kit.Audit(rig.Db, rig.Owner))
            .SetGrantAsync(rig.Server.McpServerId, "list_vms", null, true, default);
        var (dispatcher, handler) = Dispatcher(rig, Kit.NewUser());

        Assert.True((await dispatcher.DispatchAsync("mcp_call", McpArgs("list_vms"), default)).Success);

        var server = await rig.Db.McpServers.SingleAsync();
        server.Visibility = ConnectionVisibility.OwnerOnly;
        await rig.Db.SaveChangesAsync();
        var (asOwner, _) = Dispatcher(rig, rig.Owner);
        Assert.Equal(ToolCallRefusal.NotGranted, Code(await asOwner.DispatchAsync("mcp_call", McpArgs("list_vms"), default)));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Legacy_deny_rows_still_apply_to_hub_tools()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var user = Kit.NewUser();
        await rig.GrantAsync("list_vms", user.UserId);
        rig.Denial = "denied by a resource grant";

        var output = await Dispatcher(rig, user).Dispatcher.DispatchAsync("mcp_call", McpArgs("list_vms"), default);

        Assert.Equal(ToolCallRefusal.ResourceDenied, Code(output));
    }

    [Fact]
    public async Task Arguments_with_no_canonical_form_are_refused()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var user = Kit.NewUser();
        await rig.GrantAsync("list_vms", user.UserId);
        var (dispatcher, handler) = Dispatcher(rig, user);
        var args = JsonDocument.Parse("""{"server":"srv","tool":"list_vms","arguments":{"n":9007199254740993}}""").RootElement;

        var output = await dispatcher.DispatchAsync("mcp_call", args, default);

        Assert.Equal(ToolCallRefusal.ScreenRefused, Code(output));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task A_granted_read_whose_audit_fails_does_not_run()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var user = Kit.NewUser();
        await rig.GrantAsync("list_vms", user.UserId);
        rig.AuditOverride = new Kit.FailingAudit();
        var (dispatcher, handler) = Dispatcher(rig, user);

        var output = await dispatcher.DispatchAsync("mcp_call", McpArgs("list_vms"), default);

        Assert.Equal(ToolCallRefusal.AuditFailed, Code(output));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Name_approvals_do_not_apply_to_hub_tools_and_legacy_tools_keep_them()
    {
        var hub = await HubAsync();
        await using var ownedHub = hub.Db;
        var user = Kit.NewUser();
        await hub.GrantAsync("create_vm", user.UserId);
        var (dispatcher, handler) = Dispatcher(hub, user);
        // No name prompt for a hub tool: its approval is per exact call.
        Assert.Null(await dispatcher.RequiresConfirmationAsync("mcp_call", McpArgs("create_vm"), default));
        dispatcher.ApproveTools(["mcp_call"]);
        Assert.Null(await dispatcher.RequiresConfirmationAsync("mcp_call", McpArgs("create_vm"), default));
        Assert.Equal(ToolCallRefusal.ApprovalRequired, Code(await dispatcher.DispatchAsync("mcp_call", McpArgs("create_vm"), default)));
        Assert.Equal(0, handler.Calls);

        var legacy = await HubAsync(origin: ConnectionOrigin.Legacy);
        await using var ownedLegacy = legacy.Db;
        var (legacyDispatcher, legacyHandler) = Dispatcher(legacy, Kit.NewUser());
        Assert.Equal(PermissionClassifier.TierSingleConfirm, await legacyDispatcher.RequiresConfirmationAsync("mcp_call", McpArgs("create_vm"), default));
        Assert.True((await legacyDispatcher.DispatchAsync("mcp_call", McpArgs("create_vm"), default)).Success);
        Assert.Equal(1, legacyHandler.Calls);
        Assert.Empty(await legacy.Db.AuditEvents.AsNoTracking().Where(a => a.EntityType == "tool").ToListAsync());
    }

    // ── execute_operation on a hub integration ─────────────────────────────

    private static async Task<(AppDbContext Db, Integration Integration, Kit.User Owner)> HubApiAsync()
    {
        var db = Kit.NewDb();
        var owner = Kit.NewUser();
        var integration = new Integration
        {
            IntegrationId = Guid.NewGuid(), Name = "example-api", Slug = "example-api", Type = "generic", BaseUrl = "https://api.example.test",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = owner.UserId,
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

    private static ToolCallGate ApiGate(AppDbContext db, ICurrentUser user) => new(db, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
        new Guard(), Kit.Audit(db, user), new Mapping.OneOperationIndex(), NullLogger<ToolCallGate>.Instance);

    [Fact]
    public async Task An_operation_on_a_hub_integration_is_pinned_on_first_use_and_needs_a_grant()
    {
        var (db, integration, owner) = await HubApiAsync();
        await using var owned = db;
        var user = Kit.NewUser();
        var args = JsonSerializer.SerializeToElement(new { operation_id = "get_status" });
        var call = await ApiGate(db, user).ResolveChatCallAsync("execute_operation", args, default);
        Assert.NotNull(call);
        Assert.Equal("operation:get_status", call!.ToolName);

        var refused = await ApiGate(db, user).EvaluateAsync(call, ToolCallSurface.Chat, default);
        Assert.Equal(ToolCallRefusal.NotGranted, refused.RefusalCode);
        var policy = await db.ToolPolicies.AsNoTracking().SingleAsync();
        Assert.Equal(ToolRiskTier.Read, policy.RiskTier); // GET /status

        await new ToolGrantService(db, owner, Kit.Audit(db, owner)).SetGrantAsync(integration.IntegrationId, "operation:get_status", user.UserId, true, default);
        var allowed = await ApiGate(db, user).EvaluateAsync(call, ToolCallSurface.Chat, default);
        Assert.True(allowed.Allowed);
        Assert.Single(await db.ToolManifests.AsNoTracking().ToListAsync()); // not re-pinned when nothing changed
    }

    // ── workflow steps ─────────────────────────────────────────────────────

    private static SnippetRequest Step(string type, object input) => new()
    {
        NodeId = "step", WorkflowId = Guid.NewGuid(), SnippetId = Guid.NewGuid(), SnippetType = type,
        Input = JsonSerializer.SerializeToElement(input), TimeoutSeconds = 10,
    };

    [Theory]
    [InlineData("list_vms", false, ToolCallRefusal.NotGranted)]
    [InlineData("create_vm", true, ToolCallRefusal.ApprovalRequired)]
    public async Task A_workflow_mcp_step_on_a_hub_server_is_refused_without_a_grant_and_for_writes(string tool, bool grant, string code)
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var user = Kit.NewUser();
        if (grant) await rig.GrantAsync(tool, user.UserId);
        var mcp = new CountingMcpService();

        var result = await new McpCallSnippetHandler(rig.Db, mcp, rig.Gate(user))
            .ExecuteAsync(Step("mcp_call", new { server = "srv", tool, arguments = new { } }), default);

        Assert.False(result.Success);
        Assert.Equal(code, result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Equal(0, mcp.Calls);
    }

    [Fact]
    public async Task A_workflow_mcp_step_runs_a_granted_read_and_a_legacy_server_as_before()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var user = Kit.NewUser();
        await rig.GrantAsync("list_vms", user.UserId);
        var mcp = new CountingMcpService();

        var result = await new McpCallSnippetHandler(rig.Db, mcp, rig.Gate(user))
            .ExecuteAsync(Step("mcp_call", new { server = "srv", tool = "list_vms", arguments = new { } }), default);
        Assert.True(result.Success);

        var legacy = await HubAsync(origin: ConnectionOrigin.Legacy);
        await using var ownedLegacy = legacy.Db;
        var legacyResult = await new McpCallSnippetHandler(legacy.Db, mcp, legacy.Gate(user))
            .ExecuteAsync(Step("mcp_call", new { server = "srv", tool = "create_vm", arguments = new { } }), default);
        Assert.True(legacyResult.Success);
        Assert.Equal(2, mcp.Calls);
    }

    private sealed class CountingSecrets : nashira_backend.Services.Ai.Secrets.ISecretResolver
    {
        public int Calls;
        public Task<string?> ResolveAsync(string source, string idOrName, string field, CancellationToken ct) { Calls++; return Task.FromResult<string?>(null); }
        public Task<string> SubstituteAsync(string template, CancellationToken ct) { Calls++; return Task.FromResult(template); }
        public Task<string> SubstituteAsync(string template, bool allowSessionRefs, CancellationToken ct) { Calls++; return Task.FromResult(template); }
    }

    [Fact]
    public async Task A_workflow_action_step_on_a_hub_integration_is_refused_before_any_secret_is_resolved()
    {
        var (db, integration, owner) = await HubApiAsync();
        await using var owned = db;
        db.IntegrationActions.Add(new IntegrationAction
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = integration.IntegrationId, Name = "restart_device", Method = "POST",
            Path = "/devices/{id}/restart", Enabled = true, IsActive = true,
        });
        await db.SaveChangesAsync();
        var user = Kit.NewUser();
        var secrets = new CountingSecrets();
        var handler = new IntegrationActionSnippetHandler(db, new Mapping.NoAuth(), secrets, new Mapping.AllowAllGuard(),
            new Mapping.RedirectingFactory(), NullLogger<IntegrationActionSnippetHandler>.Instance, ApiGate(db, user));

        var result = await handler.ExecuteAsync(Step("integration_action",
            new { integration = "example-api", action = "restart_device", @params = new { id = "7" } }), default);

        Assert.Equal(ToolCallRefusal.NotGranted, result.ErrorCode);
        Assert.Equal(0, secrets.Calls);

        await new ToolGrantService(db, owner, Kit.Audit(db, owner)).SetGrantAsync(integration.IntegrationId, "action:restart_device", user.UserId, true, default);
        var write = await handler.ExecuteAsync(Step("integration_action",
            new { integration = "example-api", action = "restart_device", @params = new { id = "7" } }), default);
        Assert.Equal(ToolCallRefusal.ApprovalRequired, write.ErrorCode); // POST: write
        Assert.Equal(0, secrets.Calls);
    }

    // ── the manual endpoint ────────────────────────────────────────────────

    private sealed class PlainProtector : ISecretProtector
    {
        public byte[]? Encrypt(string? plaintext) => plaintext is null ? null : System.Text.Encoding.UTF8.GetBytes(plaintext);
        public string? Decrypt(byte[]? ciphertext) => ciphertext is null ? null : System.Text.Encoding.UTF8.GetString(ciphertext);
    }

    [Fact]
    public async Task The_manual_endpoint_runs_a_granted_hub_read_and_refuses_hub_writes_even_when_granted()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var user = Kit.NewUser();
        await rig.GrantAsync("list_vms", user.UserId);
        await rig.GrantAsync("create_vm", user.UserId);
        var mcp = new CountingMcpService();
        var controller = new McpServerController(rig.Db, user, new PlainProtector(), mcp, null!);
        var log = NullLogger<McpServerController>.Instance;

        await controller.Call(rig.Server.McpServerId, new McpCallRequest { Tool = "list_vms" }, log, rig.Gate(user), default);
        Assert.Equal(1, mcp.Calls);

        var refused = await Assert.ThrowsAsync<ForbiddenException>(() =>
            controller.Call(rig.Server.McpServerId, new McpCallRequest { Tool = "create_vm" }, log, rig.Gate(user), default));
        Assert.Equal(ToolCallRefusal.ManualWriteRefused, refused.Code);
        var ungranted = await Assert.ThrowsAsync<ForbiddenException>(() =>
            controller.Call(rig.Server.McpServerId, new McpCallRequest { Tool = "wipe_disk" }, log, rig.Gate(user), default));
        Assert.Equal(ToolCallRefusal.NotGranted, ungranted.Code);
        Assert.Equal(1, mcp.Calls);
    }

    // ── wiring ─────────────────────────────────────────────────────────────

    [Fact]
    public void The_hub_setup_registers_the_gate()
    {
        var services = new ServiceCollection();
        services.AddHybridIntegrations(new ConfigurationBuilder().Build());
        Assert.Contains(services, d => d.ServiceType == typeof(IToolCallGate) && d.ImplementationType == typeof(ToolCallGate));
    }

    private static async Task<(AppDbContext Db, Integration Integration, Kit.User Owner)> HubApiWithActionAsync(string visibility)
    {
        var (db, integration, owner) = await HubApiAsync();
        integration.Visibility = visibility;
        db.IntegrationActions.Add(new IntegrationAction
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = integration.IntegrationId, Name = "get_device", Method = "GET",
            Path = "/devices/{id}", Enabled = true, IsActive = true,
        });
        await db.SaveChangesAsync();
        return (db, integration, owner);
    }

    private static void AddDuplicateAction(AppDbContext db, Guid integrationId) =>
        db.IntegrationActions.Add(new IntegrationAction
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = integrationId, Name = "get_device", Method = "DELETE",
            Path = "/devices/{id}", Enabled = true, IsActive = true,
        });

    [Fact]
    public async Task A_hub_api_connection_with_a_duplicate_tool_name_is_refused_even_with_an_older_manifest()
    {
        var (db, integration, owner) = await HubApiWithActionAsync(ConnectionVisibility.Shared);
        await using var owned = db;
        var action = await db.IntegrationActions.AsNoTracking().SingleAsync();
        var call = (await ApiGate(db, owner).ResolveActionAsync(integration, action.Name, action.OperationId, JsonSerializer.SerializeToElement(new { }), default))!;
        Assert.Equal(ToolCallRefusal.NotGranted, (await ApiGate(db, owner).EvaluateAsync(call, ToolCallSurface.Workflow, default)).RefusalCode);
        await new ToolGrantService(db, owner, Kit.Audit(db, owner)).SetGrantAsync(integration.IntegrationId, "action:get_device", owner.UserId, true, default);
        Assert.True((await ApiGate(db, owner).EvaluateAsync(call, ToolCallSurface.Workflow, default)).Allowed);

        AddDuplicateAction(db, integration.IntegrationId);
        await db.SaveChangesAsync();
        var refused = await ApiGate(db, owner).EvaluateAsync(call, ToolCallSurface.Workflow, default);

        Assert.Equal(ToolCallRefusal.ManifestMismatch, refused.RefusalCode);
        Assert.Single(await db.ToolManifests.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task An_outsider_on_an_owner_only_hub_api_connection_learns_nothing_and_writes_no_manifest()
    {
        var (db, integration, _) = await HubApiWithActionAsync(ConnectionVisibility.OwnerOnly);
        await using var owned = db;
        AddDuplicateAction(db, integration.IntegrationId);
        await db.SaveChangesAsync();
        var outsider = Kit.NewUser("admin");
        var action = await db.IntegrationActions.AsNoTracking().FirstAsync();
        var call = (await ApiGate(db, outsider).ResolveActionAsync(integration, action.Name, action.OperationId, JsonSerializer.SerializeToElement(new { }), default))!;

        var refused = await ApiGate(db, outsider).EvaluateAsync(call, ToolCallSurface.Workflow, default);

        Assert.Equal(ToolCallRefusal.NotFound, refused.RefusalCode);
        Assert.Empty(await db.ToolManifests.AsNoTracking().ToListAsync());
        Assert.Empty(await db.ToolPolicies.AsNoTracking().ToListAsync());

        // A clean catalog: still nothing pinned on an outsider's call.
        var duplicate = await db.IntegrationActions.Where(a => a.Method == "DELETE").SingleAsync();
        duplicate.IsActive = false;
        await db.SaveChangesAsync();
        Assert.Equal(ToolCallRefusal.NotFound, (await ApiGate(db, outsider).EvaluateAsync(call, ToolCallSurface.Workflow, default)).RefusalCode);
        Assert.Empty(await db.ToolManifests.AsNoTracking().ToListAsync());
    }
}
