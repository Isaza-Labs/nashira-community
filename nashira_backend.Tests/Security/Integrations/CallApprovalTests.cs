using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Controllers;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Conversation;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Ai.SelfCorrection;
using nashira_backend.Services.Ai.Tools;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Trace;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;
using Mapping = nashira_backend.Tests.RedirectRefusalMappingTests;

namespace nashira_backend.Tests.Security.Integrations;

// Exact-call approvals for hub tools in chat. A write or destructive call that passed every gate is
// paused on a pending approval bound to: the requester, the conversation, the connection and its
// credential, the tool and its hash, the canonical arguments' hash and the tier. Only the requester
// can decide it (a destructive call on a shared connection: a requester who is an admin, typing the
// tool name). It runs once, on a matching consume, within ten minutes. A name approval, a consumed,
// swapped, foreign or expired approval runs nothing, and each refusal is audited.
public class CallApprovalTests
{
    // ── doubles ────────────────────────────────────────────────────────────

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class CountingHandler : IToolHandler
    {
        public int Calls;
        public string Name => "mcp_call";
        public string Description => "mcp_call";
        public JsonElement ParametersSchema { get; } = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();
        public Task<JsonElement> ExecuteAsync(JsonElement args, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true }));
        }
    }

    private sealed class OpenGuard : IToolResourceGuard
    {
        public Task<string?> DenyReasonAsync(string toolName, JsonElement args, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class NoAutonomy : IToolAutonomyResolver
    {
        public Task<bool> IsReadOnlyCallAsync(string toolName, JsonElement args, CancellationToken ct) => Task.FromResult(true);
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

    // ── rig ────────────────────────────────────────────────────────────────

    private sealed class Rig
    {
        public required AppDbContext Db { get; init; }
        public required McpServer Server { get; init; }
        public required Kit.User Owner { get; init; }
        public ManualClock Clock { get; } = new();
        public IAuditLogger? AuditOverride { get; set; }

        public CallApprovalService Approvals(ICurrentUser user) => new(Db, user, AuditOverride ?? Kit.Audit(Db, user), Clock);

        public ToolCallGate Gate(ICurrentUser user) => new(Db, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
            new OpenGuard(), AuditOverride ?? Kit.Audit(Db, user), new Mapping.OneOperationIndex(), NullLogger<ToolCallGate>.Instance,
            Approvals(user));

        public (ToolDispatcher Dispatcher, CountingHandler Handler) Dispatcher(ICurrentUser user, Guid conversation, params Guid[] offered)
        {
            var handler = new CountingHandler();
            var registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
            registry.Register(handler);
            var services = new ServiceCollection().AddSingleton(handler).BuildServiceProvider();
            var dispatcher = new ToolDispatcher(registry, services, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
                new OpenGuard(), new NoAutonomy(), Kit.Audit(Db, user),
                new SelfCorrectionEngine(new NoLearnings(), NullLogger<SelfCorrectionEngine>.Instance), NullLogger<ToolDispatcher>.Instance,
                new NoTrace(), Gate(user)) { ConversationId = conversation };
            dispatcher.OfferApprovals(offered);
            return (dispatcher, handler);
        }

        public Task GrantAsync(string tool, Guid user) =>
            new ToolGrantService(Db, Owner, Kit.Audit(Db, Owner)).SetGrantAsync(Server.McpServerId, tool, user, true, default);
    }

    private static async Task<Rig> HubAsync(string visibility = ConnectionVisibility.Shared, Guid? owner = null)
    {
        var db = Kit.NewDb();
        var ownerUser = new Kit.User(owner ?? Guid.NewGuid());
        var server = await Kit.McpServerAsync(db, ownerUser.UserId, visibility);
        server.TrustToolHints = true;
        foreach (var name in new[] { "list_vms", "create_vm", "wipe_disk" })
            db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = server.McpServerId, Name = name, Enabled = true, IsActive = true });
        await db.SaveChangesAsync();
        await ToolManifests.StageAsync(db, ConnectionKind.Mcp, server.McpServerId,
        [
            new ToolManifestInput("list_vms", null, """{"type":"object"}""", ToolManifests.HintsJson(true, false), ToolRiskTier.Read),
            // The server says read-only; Nashira says write.
            new ToolManifestInput("create_vm", null, """{"type":"object"}""", ToolManifests.HintsJson(true, false), ToolRiskTier.Write),
            new ToolManifestInput("wipe_disk", null, """{"type":"object"}""", ToolManifests.HintsJson(false, false), ToolRiskTier.Destructive),
        ], DateTime.UtcNow, default);
        await db.SaveChangesAsync();
        return new Rig { Db = db, Server = server, Owner = ownerUser };
    }

    private static JsonElement Call(string tool, object? arguments = null) =>
        JsonSerializer.SerializeToElement(new { server = "srv", tool, arguments = arguments ?? new { size = "small", name = "vm-1" } });

    private static async Task<List<string>> Approvals(AppDbContext db) =>
        (await db.AuditEvents.AsNoTracking().Where(a => a.EntityType == "approval").OrderBy(a => a.Sequence).ToListAsync())
        .Select(a => a.Action + (a.Action is "mismatch" or "expired" && a.AfterJson!.Contains("\"reason\"")
            ? ":" + JsonDocument.Parse(a.AfterJson!).RootElement.GetProperty("reason").GetString() : ""))
        .ToList();

    private static async Task<(Kit.User User, Guid Conversation, Guid ApprovalId)> ApprovedWriteAsync(Rig rig, string tool = "create_vm", object? args = null)
    {
        var user = Kit.NewUser();
        await rig.GrantAsync(tool, user.UserId);
        var conversation = Guid.NewGuid();
        var (dispatcher, handler) = rig.Dispatcher(user, conversation);
        var output = await dispatcher.DispatchAsync("mcp_call", Call(tool, args), default);
        Assert.Equal(0, handler.Calls);
        var ticket = Assert.IsType<ApprovalTicket>(output.Approval);
        await rig.Approvals(user).DecideAsync(ticket.ApprovalId, approve: true, null, default);
        return (user, conversation, ticket.ApprovalId);
    }

    // ── the round trip ─────────────────────────────────────────────────────

    [Fact]
    public async Task An_approved_exact_call_runs_once_and_every_step_is_audited()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var (user, conversation, id) = await ApprovedWriteAsync(rig);

        var (dispatcher, handler) = rig.Dispatcher(user, conversation, id);
        var output = await dispatcher.DispatchAsync("mcp_call", Call("create_vm"), default);

        Assert.True(output.Success);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(["requested", "approved", "consumed"], await Approvals(rig.Db));
        var row = await rig.Db.CallApprovals.AsNoTracking().SingleAsync();
        Assert.NotNull(row.ConsumedAt);
        Assert.Equal(user.UserId, row.ApproverUserId);
        var call = await rig.Db.AuditEvents.AsNoTracking().Where(a => a.EntityType == "tool").OrderBy(a => a.Sequence).LastAsync();
        Assert.Contains($"\"approval_id\":\"{id}\"", call.AfterJson);
        Assert.DoesNotContain("vm-1", call.AfterJson);
    }

    [Fact]
    public async Task The_ticket_binds_the_call_and_expires_in_ten_minutes()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var user = Kit.NewUser();
        await rig.GrantAsync("create_vm", user.UserId);
        var conversation = Guid.NewGuid();
        var (dispatcher, _) = rig.Dispatcher(user, conversation);

        var ticket = (await dispatcher.DispatchAsync("mcp_call", Call("create_vm", new { name = "vm-1", password = "hunter2-secret" }), default)).Approval!;

        Assert.Equal(TimeSpan.FromMinutes(10), ApprovalTtl.Chat);
        Assert.Equal(TimeSpan.FromHours(1), ApprovalTtl.WorkflowHeld);
        Assert.Equal(rig.Clock.Now.UtcDateTime + ApprovalTtl.Chat, ticket.ExpiresAt);
        Assert.Equal(ToolRiskTier.Write, ticket.Tier);
        Assert.Null(ticket.ConfirmText);
        Assert.DoesNotContain("hunter2-secret", ticket.RedactedArgsPreview);
        Assert.Contains("vm-1", ticket.RedactedArgsPreview);
        var row = await rig.Db.CallApprovals.AsNoTracking().SingleAsync();
        Assert.Equal(conversation, row.ConversationId);
        Assert.Equal(user.UserId, row.RequesterUserId);
        Assert.Equal(CallApprovalStatus.Pending, row.Status);
        Assert.Equal(nashira_backend.Services.Security.CanonicalJson.Sha256Hex(
            JsonSerializer.SerializeToElement(new { name = "vm-1", password = "hunter2-secret" })), row.ArgsSha256);
        Assert.DoesNotContain("hunter2-secret", row.RedactedArgsPreview);
    }

    // ── SR-10..SR-14, SR-16 ────────────────────────────────────────────────

    [Fact]
    public async Task SR10_a_name_approval_authorizes_no_hub_call()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var user = Kit.NewUser();
        await rig.GrantAsync("create_vm", user.UserId);
        var (dispatcher, handler) = rig.Dispatcher(user, Guid.NewGuid());
        dispatcher.ApproveTools(["mcp_call", "create_vm"]);

        var output = await dispatcher.DispatchAsync("mcp_call", Call("create_vm"), default);

        Assert.NotNull(output.Approval);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task SR11_a_consumed_approval_does_not_run_a_second_time()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var (user, conversation, id) = await ApprovedWriteAsync(rig);
        var (first, handler) = rig.Dispatcher(user, conversation, id);
        Assert.True((await first.DispatchAsync("mcp_call", Call("create_vm"), default)).Success);

        var (again, handlerAgain) = rig.Dispatcher(user, conversation, id);
        var output = await again.DispatchAsync("mcp_call", Call("create_vm"), default);

        Assert.NotNull(output.Approval); // asked again; the spent one did nothing
        Assert.NotEqual(id, output.Approval!.ApprovalId);
        Assert.Equal(1, handler.Calls + handlerAgain.Calls);
        Assert.Contains("mismatch:consumed", await Approvals(rig.Db));
    }

    [Fact]
    public async Task SR12_changed_arguments_do_not_match_but_the_same_arguments_in_another_key_order_do()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var (user, conversation, id) = await ApprovedWriteAsync(rig, args: new { size = "small", name = "vm-1" });

        var (swapped, handler) = rig.Dispatcher(user, conversation, id);
        var swappedOutput = await swapped.DispatchAsync("mcp_call", Call("create_vm", new { size = "huge", name = "vm-1" }), default);
        Assert.NotNull(swappedOutput.Approval);
        Assert.Equal(0, handler.Calls);
        Assert.Contains("mismatch:binding_mismatch", await Approvals(rig.Db));

        var (reordered, handler2) = rig.Dispatcher(user, conversation, id);
        var reorderedArgs = JsonDocument.Parse("""{"server":"srv","tool":"create_vm","arguments":{"name":"vm-1","size":"small"}}""").RootElement;
        Assert.True((await reordered.DispatchAsync("mcp_call", reorderedArgs, default)).Success);
        Assert.Equal(1, handler2.Calls);
    }

    [Fact]
    public async Task SR13_another_users_approval_neither_runs_nor_can_be_decided()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var user1 = Kit.NewUser();
        await rig.GrantAsync("create_vm", user1.UserId);
        var conversation = Guid.NewGuid();
        var ticket = (await rig.Dispatcher(user1, conversation).Dispatcher.DispatchAsync("mcp_call", Call("create_vm"), default)).Approval!;

        var user2 = Kit.NewUser("admin");
        await rig.GrantAsync("create_vm", user2.UserId);
        await Assert.ThrowsAsync<NotFoundException>(() => rig.Approvals(user2).DecideAsync(ticket.ApprovalId, true, null, default));

        await rig.Approvals(user1).DecideAsync(ticket.ApprovalId, true, null, default);
        var (dispatcher, handler) = rig.Dispatcher(user2, conversation, ticket.ApprovalId);
        var output = await dispatcher.DispatchAsync("mcp_call", Call("create_vm"), default);

        Assert.NotNull(output.Approval);
        Assert.NotEqual(ticket.ApprovalId, output.Approval!.ApprovalId);
        Assert.Equal(0, handler.Calls);
        Assert.Null((await rig.Db.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == ticket.ApprovalId)).ConsumedAt);
    }

    [Fact]
    public async Task SR14_an_expired_approval_runs_nothing_and_cannot_be_decided()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var (user, conversation, id) = await ApprovedWriteAsync(rig);
        rig.Clock.Now += ApprovalTtl.Chat + TimeSpan.FromSeconds(1);

        var (dispatcher, handler) = rig.Dispatcher(user, conversation, id);
        var output = await dispatcher.DispatchAsync("mcp_call", Call("create_vm"), default);
        Assert.NotNull(output.Approval);
        Assert.Equal(0, handler.Calls);
        Assert.Contains("expired:expired", await Approvals(rig.Db));

        var pending = output.Approval!.ApprovalId;
        rig.Clock.Now += ApprovalTtl.Chat + TimeSpan.FromSeconds(1);
        var error = await Assert.ThrowsAsync<ValidationException>(() => rig.Approvals(user).DecideAsync(pending, true, null, default));
        Assert.Equal(CallApprovalService.ExpiredCode, error.Code);
        Assert.Equal(CallApprovalStatus.Expired, (await rig.Db.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == pending)).Status);
    }

    [Fact]
    public async Task SR16_a_read_only_hint_does_not_lower_a_write_and_is_shown_beside_nashiras_tier()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var user = Kit.NewUser();
        await rig.GrantAsync("create_vm", user.UserId);
        var (dispatcher, handler) = rig.Dispatcher(user, Guid.NewGuid());

        Assert.Null(await dispatcher.RequiresConfirmationAsync("mcp_call", Call("create_vm"), default));
        var ticket = (await dispatcher.DispatchAsync("mcp_call", Call("create_vm"), default)).Approval!;

        Assert.Equal(ToolRiskTier.Write, ticket.Tier);
        Assert.Equal(ToolRiskTier.Read, ticket.HintTier);
        Assert.Equal(0, handler.Calls);
    }

    // ── other bindings ─────────────────────────────────────────────────────

    [Fact]
    public async Task An_approval_does_not_move_to_another_conversation()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var (user, _, id) = await ApprovedWriteAsync(rig);

        var (dispatcher, handler) = rig.Dispatcher(user, Guid.NewGuid(), id);
        Assert.NotNull((await dispatcher.DispatchAsync("mcp_call", Call("create_vm"), default)).Approval);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Changing_the_connections_credential_voids_the_approval()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var (user, conversation, id) = await ApprovedWriteAsync(rig);
        var server = await rig.Db.McpServers.SingleAsync();
        server.AuthCredentialId = Guid.NewGuid();
        await rig.Db.SaveChangesAsync();

        var (dispatcher, handler) = rig.Dispatcher(user, conversation, id);
        Assert.NotNull((await dispatcher.DispatchAsync("mcp_call", Call("create_vm"), default)).Approval);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task A_denied_approval_runs_nothing()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var user = Kit.NewUser();
        await rig.GrantAsync("create_vm", user.UserId);
        var conversation = Guid.NewGuid();
        var ticket = (await rig.Dispatcher(user, conversation).Dispatcher.DispatchAsync("mcp_call", Call("create_vm"), default)).Approval!;
        await rig.Approvals(user).DecideAsync(ticket.ApprovalId, approve: false, null, default);

        var (dispatcher, handler) = rig.Dispatcher(user, conversation, ticket.ApprovalId);
        Assert.NotNull((await dispatcher.DispatchAsync("mcp_call", Call("create_vm"), default)).Approval);
        Assert.Equal(0, handler.Calls);
        await Assert.ThrowsAsync<ValidationException>(() => rig.Approvals(user).DecideAsync(ticket.ApprovalId, true, null, default));
    }

    // ── who may approve (shared vs owner-only, write vs destructive) ───────

    [Fact]
    public async Task A_destructive_call_on_a_shared_connection_needs_an_admin_requester_and_the_typed_tool_name()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var operatorUser = Kit.NewUser("operator");
        await rig.GrantAsync("wipe_disk", operatorUser.UserId);
        // An operator is not even asked: nobody could approve it for them.
        var (operatorDispatcher, operatorHandler) = rig.Dispatcher(operatorUser, Guid.NewGuid());
        var asked = await operatorDispatcher.DispatchAsync("mcp_call", Call("wipe_disk"), default);
        Assert.Null(asked.Approval);
        Assert.Equal(ToolCallRefusal.ApprovalRequiresAdmin, asked.Result.GetProperty("error_code").GetString());
        Assert.Equal(0, operatorHandler.Calls);
        // And an approval minted for one some other way still cannot be approved by them.
        var minted = await rig.Approvals(operatorUser).MintAsync(new ApprovalBinding(operatorUser.UserId, Guid.NewGuid(), null, null,
            ConnectionKind.Mcp, rig.Server.McpServerId, "binding", "wipe_disk", new string('t', 64), new string('a', 64),
            ToolRiskTier.Destructive), "srv", null, "{}", ApprovalTtl.Chat, default);
        Assert.Equal("wipe_disk", minted.ConfirmText);
        var refused = await Assert.ThrowsAsync<ForbiddenException>(() =>
            rig.Approvals(operatorUser).DecideAsync(minted.ApprovalId, true, "wipe_disk", default));
        Assert.Equal(CallApprovalService.RequiresAdminCode, refused.Code);

        var admin = Kit.NewUser("admin");
        await rig.GrantAsync("wipe_disk", admin.UserId);
        var conversation = Guid.NewGuid();
        var adminTicket = (await rig.Dispatcher(admin, conversation).Dispatcher.DispatchAsync("mcp_call", Call("wipe_disk"), default)).Approval!;
        var typo = await Assert.ThrowsAsync<ValidationException>(() =>
            rig.Approvals(admin).DecideAsync(adminTicket.ApprovalId, true, "wipe disk", default));
        Assert.Equal(CallApprovalService.ConfirmMismatchCode, typo.Code);
        await rig.Approvals(admin).DecideAsync(adminTicket.ApprovalId, true, "wipe_disk", default);

        var (dispatcher, handler) = rig.Dispatcher(admin, conversation, adminTicket.ApprovalId);
        Assert.True((await dispatcher.DispatchAsync("mcp_call", Call("wipe_disk"), default)).Success);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(CallApprovalService.Sha256("wipe_disk"),
            (await rig.Db.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == adminTicket.ApprovalId)).ConfirmTextSha256);
    }

    [Fact]
    public async Task On_an_owner_only_connection_the_owner_approves_their_own_destructive_call()
    {
        var owner = Guid.NewGuid();
        var rig = await HubAsync(ConnectionVisibility.OwnerOnly, owner);
        await using var owned = rig.Db;
        var ownerUser = new Kit.User(owner, "operator");
        await rig.GrantAsync("wipe_disk", owner);
        var conversation = Guid.NewGuid();
        var ticket = (await rig.Dispatcher(ownerUser, conversation).Dispatcher.DispatchAsync("mcp_call", Call("wipe_disk"), default)).Approval!;

        await rig.Approvals(ownerUser).DecideAsync(ticket.ApprovalId, true, "wipe_disk", default);
        var (dispatcher, handler) = rig.Dispatcher(ownerUser, conversation, ticket.ApprovalId);

        Assert.True((await dispatcher.DispatchAsync("mcp_call", Call("wipe_disk"), default)).Success);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task A_write_on_a_shared_connection_is_approved_by_its_requester()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var (user, conversation, id) = await ApprovedWriteAsync(rig);
        Assert.Equal(CallApprovalStatus.Approved, (await rig.Db.CallApprovals.AsNoTracking().SingleAsync()).Status);
        Assert.True((await rig.Dispatcher(user, conversation, id).Dispatcher.DispatchAsync("mcp_call", Call("create_vm"), default)).Success);
    }

    // ── audit failures ─────────────────────────────────────────────────────

    [Fact]
    public async Task No_approval_is_issued_when_its_audit_fails()
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var user = Kit.NewUser();
        await rig.GrantAsync("create_vm", user.UserId);
        rig.AuditOverride = new Kit.FailingAudit();
        var (dispatcher, handler) = rig.Dispatcher(user, Guid.NewGuid());

        var output = await dispatcher.DispatchAsync("mcp_call", Call("create_vm"), default);

        Assert.Null(output.Approval);
        Assert.Equal(ToolCallRefusal.AuditFailed, output.Result.GetProperty("error_code").GetString());
        Assert.Equal(0, handler.Calls);
        Assert.Empty(await rig.Db.CallApprovals.AsNoTracking().ToListAsync());
        Assert.False(rig.Db.ChangeTracker.Entries<CallApproval>().Any());
    }

    // ── the client contract ────────────────────────────────────────────────

    [Fact]
    public async Task The_stream_frame_carries_the_approval_and_never_the_arguments()
    {
        var stream = new MemoryStream();
        var sink = new SseAgentEventSink(stream);
        var ticket = new ApprovalTicket(Guid.NewGuid(), "srv", "wipe_disk", ToolRiskTier.Destructive, ToolRiskTier.Read,
            new DateTime(2026, 12, 6, 12, 10, 0, DateTimeKind.Utc), """{"disk":"sda"}""", "wipe_disk");

        await sink.ApprovalRequiredAsync("mcp_call", ticket, default);

        var text = Encoding.UTF8.GetString(stream.ToArray());
        var frame = JsonDocument.Parse(text[(text.IndexOf("data:", StringComparison.Ordinal) + 5)..].Trim()).RootElement;
        Assert.Equal("confirmation_required", frame.GetProperty("type").GetString());
        Assert.Equal(ticket.ApprovalId, frame.GetProperty("approval_id").GetGuid());
        Assert.True(frame.GetProperty("exact_call").GetBoolean());
        Assert.Equal("destructive", frame.GetProperty("tier").GetString());
        Assert.Equal("read", frame.GetProperty("hint_tier").GetString());
        Assert.Equal("wipe_disk", frame.GetProperty("confirm_text").GetString());
        Assert.False(frame.TryGetProperty("args", out _));
    }

    [Theory]
    [InlineData("""{"decision":"approve","extra":1}""")]
    [InlineData("""{"descision":"approve"}""")]
    public void A_misspelled_decide_field_is_a_binding_error(string json)
    {
        Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize<ApprovalsController.DecideRequest>(json,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("yes")]
    [InlineData("Approve")]
    public async Task Only_approve_or_deny_is_a_decision(string? decision)
    {
        var rig = await HubAsync();
        await using var owned = rig.Db;
        var controller = new ApprovalsController(rig.Approvals(Kit.NewUser()), new nashira_backend.Configuration.IntegrationsOptions { Hub = true });
        await Assert.ThrowsAsync<ValidationException>(() =>
            controller.Decide(Guid.NewGuid(), new ApprovalsController.DecideRequest { Decision = decision }, default));
    }

    [Fact]
    public void The_approvals_routes_are_behind_the_hub_flag_with_a_bounded_body()
    {
        Assert.Single(typeof(ApprovalsController).GetCustomAttributes(typeof(nashira_backend.Configuration.RequireIntegrationsHubAttribute), false));
        var decide = typeof(ApprovalsController).GetMethod(nameof(ApprovalsController.Decide))!;
        Assert.Single(decide.GetCustomAttributes(typeof(nashira_backend.Configuration.BoundedRequestBodyAttribute), false));
    }

    [Fact]
    public void The_hub_setup_registers_approvals_and_a_clock()
    {
        var services = new ServiceCollection();
        nashira_backend.Services.Integration.HybridIntegrationsSetup.AddHybridIntegrations(services,
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        Assert.Contains(services, d => d.ServiceType == typeof(CallApprovalService));
        Assert.Contains(services, d => d.ServiceType == typeof(TimeProvider));
    }

    // ── through the chat runner ────────────────────────────────────────────

    private const string CreateVmRound =
        "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"function\":{\"name\":\"mcp_call\",\"arguments\":\"{\\\"server\\\":\\\"srv\\\",\\\"tool\\\":\\\"create_vm\\\",\\\"arguments\\\":{\\\"name\\\":\\\"vm-1\\\"}}\"}}]}}]}\n\n"
        + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n"
        + "data: [DONE]\n\n";

    private const string DoneRound =
        "data: {\"choices\":[{\"delta\":{\"content\":\"Created.\"}}]}\n\n"
        + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n"
        + "data: [DONE]\n\n";

    [Fact]
    public async Task A_chat_turn_pauses_on_the_exact_call_and_the_next_turn_runs_it_once()
    {
        CountingHandler handler = new();
        await using var kit = new RunnerTestKit(new ScriptedHttp(CreateVmRound, CreateVmRound, DoneRound), tools: (user, db) =>
        {
            var registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
            registry.Register(handler);
            var services = new ServiceCollection().AddSingleton(handler).BuildServiceProvider();
            var clock = new ManualClock();
            var audit = Kit.Audit(db, user);
            var gate = new ToolCallGate(db, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new OpenGuard(), audit,
                new Mapping.OneOperationIndex(), NullLogger<ToolCallGate>.Instance, new CallApprovalService(db, user, audit, clock));
            var dispatcher = new ToolDispatcher(registry, services, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
                new OpenGuard(), new NoAutonomy(), audit, new SelfCorrectionEngine(new NoLearnings(), NullLogger<SelfCorrectionEngine>.Instance),
                NullLogger<ToolDispatcher>.Instance, new NoTrace(), gate);
            return (registry, dispatcher);
        });
        var server = await Kit.McpServerAsync(kit.Db, Guid.NewGuid());
        kit.Db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = server.McpServerId, Name = "create_vm", Enabled = true, IsActive = true });
        await kit.Db.SaveChangesAsync();
        await Kit.PinAsync(kit.Db, ConnectionKind.Mcp, server.McpServerId, ("create_vm", null, ToolRiskTier.Write));
        var owner = new Kit.User(server.OwnerUserId!.Value);

        // The kit's signed-in user is internal to it: the tool is enabled for everyone on this shared
        // server, and the requester is read back from the approval row.
        await new ToolGrantService(kit.Db, new Kit.User(Guid.NewGuid(), "admin"), Kit.Audit(kit.Db, owner))
            .SetGrantAsync(server.McpServerId, "create_vm", null, true, default);

        // Turn 1: a name approval is sent too; the call still pauses on an exact-call approval.
        var conversation = Guid.NewGuid();
        await kit.Runner.RunAsync(new AgentTurnRequest(conversation, "create vm-1", Approvals: ["mcp_call"]), kit.Sink, default);
        var ticket = Assert.Single(kit.Sink.Approvals);
        Assert.Equal(0, handler.Calls);

        var row = await kit.Db.CallApprovals.AsNoTracking().SingleAsync();
        var requesterUser = new Kit.User(row.RequesterUserId);
        await new CallApprovalService(kit.Db, requesterUser, Kit.Audit(kit.Db, requesterUser), new ManualClock())
            .DecideAsync(ticket.ApprovalId, true, null, default);

        // Turn 2: the same exact call with the approval id runs once.
        await kit.Runner.RunAsync(new AgentTurnRequest(conversation, "create vm-1", ApprovalIds: [ticket.ApprovalId]), kit.Sink, default);
        Assert.Equal(1, handler.Calls);
        Assert.Single(kit.Sink.Approvals);
        Assert.NotNull((await kit.Db.CallApprovals.AsNoTracking().SingleAsync()).ConsumedAt);
    }
}
