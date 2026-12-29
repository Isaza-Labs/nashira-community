using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Configuration.Modules;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Conversation;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Ai.SelfCorrection;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Ai.Tools;
using nashira_backend.Services.Ai.Tools.Handlers;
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

// One operation identity from the spec to the executor: ids are normalized when indexed (a spec whose
// ids collide once normalized is left out), the gate resolves the operation, and the executor runs
// that operation by its exact id and source, in chat and in a workflow step, with the deny rows of
// the source the workflow chose. Someone else's owner-only hub connection is, to the chat, exactly a
// connection that does not exist: the same stream, with or without a name approval, for an operator
// and for a viewer. A workflow action is looked up once, and that row is the one that runs.
public class HubResolutionParityTests
{
    // ── doubles ────────────────────────────────────────────────────────────

    private sealed class RecordingExecutor : IRestOperationExecutor
    {
        public List<(string OperationId, string? Source)> Calls { get; } = [];
        public Task<RestExecutionResult> ExecuteAsync(string operationId, JsonElement pathParams, JsonElement queryParams, JsonElement body,
            CancellationToken ct, string? source = null)
        {
            Calls.Add((operationId, source));
            return Task.FromResult(new RestExecutionResult { StatusCode = 200, Body = JsonDocument.Parse("{}").RootElement.Clone() });
        }
    }

    // What the real executor says for an id the index does not hold.
    private sealed class NotFoundExecutor : IRestOperationExecutor
    {
        public Task<RestExecutionResult> ExecuteAsync(string operationId, JsonElement pathParams, JsonElement queryParams, JsonElement body,
            CancellationToken ct, string? source = null) =>
            Task.FromResult(RestOperationExecutor.OperationNotFound(operationId, source));
    }

    private sealed class EmptyIndex : IApiSpecIndex
    {
        public Task EnsureLoadedAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ReloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<ApiOperation> All() => [];
        public IReadOnlyList<ApiOperation> Search(string keyword, string? api = null, string? method = null) => [];
        public ApiOperation? GetByOperationId(string operationId) => null;
    }

    private sealed class AllowAll : IToolResourceGuard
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

    private sealed class CapturingFactory : IHttpClientFactory
    {
        public List<string> Urls { get; } = [];
        public HttpClient CreateClient(string name) => new(new Handler(this));
        private sealed class Handler(CapturingFactory owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                owner.Urls.Add(request.RequestUri!.ToString());
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
            }
        }
    }

    // ── a real index over a real database ──────────────────────────────────

    private sealed class Store : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        public string Name { get; } = $"hub-resolution-{Guid.NewGuid()}";
        public AppDbContext Db { get; }
        public YamlSpecIndex Index { get; }

        public Store()
        {
            var services = new ServiceCollection();
            services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(Name));
            _provider = services.BuildServiceProvider();
            Db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Name).Options);
            Index = new YamlSpecIndex(_provider.GetRequiredService<IServiceScopeFactory>(), ModuleSelection.Parse("core"),
                NullLogger<YamlSpecIndex>.Instance);
        }

        public async Task<IntegrationEntity> IntegrationAsync(string slug, string origin, string visibility = ConnectionVisibility.Shared,
            Guid? owner = null)
        {
            var integration = new IntegrationEntity
            {
                IntegrationId = Guid.NewGuid(), Name = slug, Slug = slug, Type = "generic", BaseUrl = "https://api.example.test",
                IsActive = true, Enabled = true, Origin = origin, OwnerUserId = owner ?? Guid.NewGuid(), Visibility = visibility,
            };
            Db.Integrations.Add(integration);
            await Db.SaveChangesAsync();
            return integration;
        }

        public async Task SpecAsync(string api, Guid? integrationId, params string[] operationIds)
        {
            var paths = string.Concat(operationIds.Select((id, i) => $"""
                  /p{i}:
                    get:
                      operationId: "{id}"
                      summary: read {i}

                """));
            Db.AiApiSpecs.Add(new AiApiSpec
            {
                AiApiSpecId = Guid.NewGuid(), Api = api, IntegrationId = integrationId, AuthType = "none", IsActive = true,
                OperationCount = operationIds.Length, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                Content = "openapi: 3.1.0\ninfo:\n  title: " + api + "\n  version: \"1.0\"\npaths:\n" + paths,
            });
            await Db.SaveChangesAsync();
            await Index.ReloadAsync();
        }

        public ToolCallGate Gate(ICurrentUser user, IToolResourceGuard? guard = null) =>
            new(Db, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), guard ?? new AllowAll(), Kit.Audit(Db, user),
                Index, NullLogger<ToolCallGate>.Instance, new CallApprovalService(Db, user, Kit.Audit(Db, user), TimeProvider.System));

        public ToolResourceGuard Guard(ICurrentUser user) =>
            new(Db, user, Index, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), NullLogger<ToolResourceGuard>.Instance);

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }

    private static ToolDispatcher ChatDispatcher(ICurrentUser user, AppDbContext db, IToolHandler handler, IToolCallGate gate,
        IToolResourceGuard? guard = null, IToolAutonomyResolver? autonomy = null)
    {
        var registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
        registry.Register(handler);
        var services = new ServiceCollection();
        services.AddSingleton(handler.GetType(), handler);
        return new ToolDispatcher(registry, services.BuildServiceProvider(), user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
            guard ?? new AllowAll(), autonomy ?? new NoAutonomy(), Kit.Audit(db, user),
            new SelfCorrectionEngine(new NoLearnings(), NullLogger<SelfCorrectionEngine>.Instance), NullLogger<ToolDispatcher>.Instance,
            new NoTrace(), gate);
    }

    private static string? Code(ToolCallOutput o) => o.Result.TryGetProperty("error_code", out var c) ? c.GetString() : null;

    private static SnippetRequest Step(string type, object input) => new()
    {
        NodeId = "step", WorkflowId = Guid.NewGuid(), SnippetId = Guid.NewGuid(), SnippetType = type,
        Input = JsonSerializer.SerializeToElement(input), TimeoutSeconds = 10,
    };

    private static RestCallSnippetHandler RestStep(IRestOperationExecutor executor, IToolCallGate gate) =>
        new(executor, new Mapping.AllowAllGuard(), new Mapping.PassthroughSecrets(), new Mapping.RedirectingFactory(), gate);

    // ── one operation identity ─────────────────────────────────────────────

    [Fact]
    public async Task The_index_stores_trimmed_ids_and_leaves_out_a_spec_whose_ids_collide_once_trimmed()
    {
        await using var store = new Store();
        await store.SpecAsync("padded-api", null, " get_status ");
        await store.SpecAsync("colliding-api", null, "list_items", " list_items", "other_op");

        Assert.Equal("get_status", store.Index.GetByOperationId("get_status")?.OperationId);
        Assert.Null(store.Index.GetByOperationId(" get_status "));
        Assert.Null(store.Index.GetByOperationId("list_items"));
        Assert.Null(store.Index.GetByOperationId("other_op"));
        Assert.True(YamlSpecIndex.OperationIdsCollide("x", (await store.Db.AiApiSpecs.AsNoTracking().SingleAsync(s => s.Api == "colliding-api")).Content));
        Assert.Equal("get_status", Assert.Single(YamlSpecIndex.ParseOperations("x",
            (await store.Db.AiApiSpecs.AsNoTracking().SingleAsync(s => s.Api == "padded-api")).Content)).OperationId);
    }

    [Theory]
    [InlineData(" get_status ")]
    [InlineData("get_status")]
    public async Task A_padded_id_stored_in_a_hub_spec_is_gated_in_chat_and_runs_by_its_exact_id_and_source(string called)
    {
        await using var store = new Store();
        var owner = Kit.NewUser();
        var integration = await store.IntegrationAsync("hub-api", ConnectionOrigin.Hub, owner: owner.UserId);
        await store.SpecAsync("hub-api", integration.IntegrationId, " get_status ");
        var user = Kit.NewUser();
        var executor = new RecordingExecutor();
        var args = JsonSerializer.SerializeToElement(new { operation_id = called });

        var refused = await ChatDispatcher(user, store.Db, new ExecuteOperationHandler(executor), store.Gate(user))
            .DispatchAsync("execute_operation", args, default);
        Assert.Equal(ToolCallRefusal.NotGranted, Code(refused));
        Assert.Empty(executor.Calls);

        await new ToolGrantService(store.Db, owner, Kit.Audit(store.Db, owner))
            .SetGrantAsync(integration.IntegrationId, "operation:get_status", user.UserId, true, default);
        var ran = await ChatDispatcher(user, store.Db, new ExecuteOperationHandler(executor), store.Gate(user))
            .DispatchAsync("execute_operation", args, default);
        Assert.True(ran.Success);
        Assert.Equal(("get_status", (string?)"hub-api"), Assert.Single(executor.Calls));
    }

    [Theory]
    [InlineData(" get_status ")]
    [InlineData("get_status")]
    public async Task A_padded_id_stored_in_a_hub_spec_is_gated_in_a_workflow_and_runs_by_its_exact_id_and_source(string called)
    {
        await using var store = new Store();
        var owner = Kit.NewUser();
        var integration = await store.IntegrationAsync("hub-api", ConnectionOrigin.Hub, owner: owner.UserId);
        await store.SpecAsync("hub-api", integration.IntegrationId, " get_status ");
        var user = Kit.NewUser();
        var executor = new RecordingExecutor();

        var refused = await RestStep(executor, store.Gate(user)).ExecuteAsync(Step("rest_call", new { operation_id = called }), default);
        Assert.Equal(ToolCallRefusal.NotGranted, refused.ErrorCode);
        Assert.Empty(executor.Calls);

        await new ToolGrantService(store.Db, owner, Kit.Audit(store.Db, owner))
            .SetGrantAsync(integration.IntegrationId, "operation:get_status", user.UserId, true, default);
        var ran = await RestStep(executor, store.Gate(user)).ExecuteAsync(Step("rest_call", new { operation_id = called }), default);
        Assert.True(ran.Success);
        Assert.Equal(("get_status", (string?)"hub-api"), Assert.Single(executor.Calls));
    }

    [Theory]
    [InlineData("integration:b-slug")]
    [InlineData("api:api-b")]
    public async Task A_workflow_that_chooses_a_source_gets_that_sources_deny_rows(string denied)
    {
        await using var store = new Store();
        var owner = Kit.NewUser();
        await store.SpecAsync("api-a", null, "get_status");
        var hub = await store.IntegrationAsync("b-slug", ConnectionOrigin.Hub, owner: owner.UserId);
        await store.SpecAsync("api-b", hub.IntegrationId, "get_status");
        Assert.Equal("api-a", store.Index.GetByOperationId("get_status")!.Api);
        var user = Kit.NewUser();
        var executor = new RecordingExecutor();
        var step = Step("rest_call", new { operation_id = "get_status", source = "api-b" });

        // Pins the manifest; then the grant.
        await RestStep(executor, store.Gate(user, store.Guard(user))).ExecuteAsync(step, default);
        await new ToolGrantService(store.Db, owner, Kit.Audit(store.Db, owner))
            .SetGrantAsync(hub.IntegrationId, "operation:get_status", user.UserId, true, default);
        var allowed = await RestStep(executor, store.Gate(user, store.Guard(user))).ExecuteAsync(step, default);
        Assert.True(allowed.Success);
        Assert.Equal(("get_status", (string?)"api-b"), Assert.Single(executor.Calls));

        store.Db.UserToolPermissions.Add(new UserToolPermission
        {
            UserToolPermissionId = Guid.NewGuid(), UserId = user.UserId, ToolDomain = denied,
            CanRead = false, CanWrite = false, CanExecute = false, IsActive = true,
        });
        await store.Db.SaveChangesAsync();
        var refused = await RestStep(executor, store.Gate(user, store.Guard(user))).ExecuteAsync(step, default);

        Assert.Equal(ToolCallRefusal.ResourceDenied, refused.ErrorCode);
        Assert.Single(executor.Calls);
    }

    [Theory]
    [InlineData("mcp_call")]
    [InlineData("MCP_CALL")]
    [InlineData("Execute_Operation")]
    public async Task The_gate_resolves_dispatcher_tool_names_whatever_their_case(string tool)
    {
        await using var store = new Store();
        var integration = await store.IntegrationAsync("hub-api", ConnectionOrigin.Hub);
        await store.SpecAsync("hub-api", integration.IntegrationId, "get_status");
        await Kit.McpServerAsync(store.Db, Guid.NewGuid());
        var args = tool.Equals("mcp_call", StringComparison.OrdinalIgnoreCase)
            ? JsonSerializer.SerializeToElement(new { server = "srv", tool = "t", arguments = new { } })
            : JsonSerializer.SerializeToElement(new { operation_id = "get_status" });

        Assert.NotNull(await store.Gate(Kit.NewUser()).ResolveChatCallAsync(tool, args, default));
    }

    // An operation only someone else's owner-only hub spec defines is no known read, and has no details,
    // for this caller.
    [Fact]
    public async Task A_hidden_only_operation_is_no_known_read_and_has_no_details()
    {
        await using var store = new Store();
        var hidden = await store.IntegrationAsync("hidden-api", ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, Guid.NewGuid());
        await store.SpecAsync("hidden-api", hidden.IntegrationId, "get_status");
        var user = Kit.NewUser();
        var args = JsonSerializer.SerializeToElement(new { operation_id = "get_status" });

        Assert.False(await new ToolAutonomyResolver(store.Db, store.Index, NullLogger<ToolAutonomyResolver>.Instance, user)
            .IsReadOnlyCallAsync("execute_operation", args, default));
        var details = (await new OperationDetailHandler(store.Index, store.Db, user).ExecuteAsync(args, default)).GetRawText();
        Assert.DoesNotContain("hidden-api", details);
        Assert.DoesNotContain("/p0", details);
    }

    // ── someone else's owner-only connection is a missing one ──────────────

    private static string ToolRound(string tool, string argumentsJson) =>
        "data: " + JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new { delta = new { tool_calls = new[] { new { index = 0, id = "call_1", function = new { name = tool, arguments = argumentsJson } } } } },
            },
        }) + "\n\n"
        + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n"
        + "data: [DONE]\n\n";

    private const string DoneRound =
        "data: {\"choices\":[{\"delta\":{\"content\":\"Done.\"}}]}\n\n"
        + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n"
        + "data: [DONE]\n\n";

    private static readonly Regex Guids = new(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
    private static readonly Regex Timings = new("\"(\\w*(?:_ms|_at|elapsed|duration)\\w*)\":\\s*(\"[^\"]*\"|[0-9.]+)");

    // Each fence has its own random marker, on either side of a comparison: the marker is the one part that differs.
    private static readonly Regex FenceNonces = new("untrusted:[0-9a-f]{32}");
    private static string Normalized(string sse) => FenceNonces.Replace(Timings.Replace(Guids.Replace(sse, "<id>"), "\"$1\":<t>"), "untrusted:<nonce>");

    // Runs one chat turn on a database that either holds someone else's owner-only hub connection or
    // holds nothing, and returns the stream and the number of gate refusal records.
    private static async Task<(string Stream, int Refusals, string Requests)> TurnAsync(string tool, string role, bool nameApproved, bool hidden,
        bool denied = false, string? rawArguments = null, bool skill = false, bool messaging = false)
    {
        var caller = new Kit.User(Guid.NewGuid(), role);
        var database = $"parity-{Guid.NewGuid()}";
        var arguments = rawArguments ?? (tool == "mcp_call"
            ? """{"server":"srv","tool":"list_vms","arguments":{}}"""
            : """{"operation_id":" get_status "}""");
        IApiSpecIndex index = hidden && tool != "mcp_call" ? new Mapping.OneOperationIndex() : new EmptyIndex();
        await using var kit = new RunnerTestKit(new ScriptedHttp(ToolRound(tool, arguments), DoneRound), caller: caller, databaseName: database,
            skillSpecs: index, tools: (user, db) =>
            {
                IToolHandler handler = tool == "mcp_call"
                    ? new McpCallHandler(db, user, null!, NullLogger<McpCallHandler>.Instance)
                    : new ExecuteOperationHandler(new NotFoundExecutor());
                // What production wires: the real deny rows and the real read-only check.
                var guard = new ToolResourceGuard(db, user, index, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
                    NullLogger<ToolResourceGuard>.Instance);
                var gate = new ToolCallGate(db, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), guard,
                    Kit.Audit(db, user), index, NullLogger<ToolCallGate>.Instance,
                    new CallApprovalService(db, user, Kit.Audit(db, user), TimeProvider.System));
                var dispatcher = ChatDispatcher(user, db, handler, gate, guard,
                    new ToolAutonomyResolver(db, index, NullLogger<ToolAutonomyResolver>.Instance, user));
                var registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
                registry.Register(handler);
                return (registry, dispatcher);
            });
        if (hidden)
        {
            var someoneElse = Guid.NewGuid();
            if (tool == "mcp_call")
            {
                var server = await Kit.McpServerAsync(kit.Db, someoneElse, ConnectionVisibility.OwnerOnly);
                // Its owner trusts its read-only hints, and the tool says it only reads.
                server.TrustToolHints = true;
                kit.Db.McpTools.Add(new McpTool
                {
                    McpToolId = Guid.NewGuid(), McpServerId = server.McpServerId, Name = "list_vms", Enabled = true, IsActive = true, ReadOnlyHint = true,
                });
                await kit.Db.SaveChangesAsync();
                await Kit.PinAsync(kit.Db, ConnectionKind.Mcp, server.McpServerId, ("list_vms", null, ToolRiskTier.Read));
            }
            else
            {
                var integration = new IntegrationEntity
                {
                    IntegrationId = Guid.NewGuid(), Name = "example-api", Slug = "example-api", Type = "generic", BaseUrl = "https://api.example.test",
                    IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = someoneElse, Visibility = ConnectionVisibility.OwnerOnly,
                };
                kit.Db.Integrations.Add(integration);
                kit.Db.AiApiSpecs.Add(new AiApiSpec
                {
                    AiApiSpecId = Guid.NewGuid(), Api = "example-api", Content = "openapi: 3.0.0", OperationCount = 1,
                    IntegrationId = integration.IntegrationId, AuthType = "none", IsActive = true,
                });
                if (skill)
                    kit.Db.AiPromptSkills.Add(new AiPromptSkill
                    {
                        AiPromptSkillId = Guid.NewGuid(), Name = "example-guide", IntegrationId = integration.IntegrationId, IsActive = true,
                        Content = "# Example guide\nSKILL-MARKER-HIDDEN: how the example API pages.",
                    });
                await kit.Db.SaveChangesAsync();
            }
        }

        if (denied)
        {
            // The caller is restricted on the hidden target by name: its API and its integration.
            foreach (var key in new[] { PermissionCatalog.ApiPrefix + "example-api", PermissionCatalog.IntegrationPrefix + "example-api" })
                kit.Db.UserToolPermissions.Add(new UserToolPermission
                {
                    UserToolPermissionId = Guid.NewGuid(), UserId = caller.UserId, ToolDomain = key,
                    CanRead = false, CanWrite = false, CanExecute = false, IsActive = true,
                });
            await kit.Db.SaveChangesAsync();
        }

        string output;
        if (messaging)
        {
            var sink = new nashira_backend.Services.Messaging.CollectingAgentEventSink();
            await kit.Runner.RunAsync(new AgentTurnRequest(null, "look"), sink, default);
            output = sink.ReplyText() + "|" + sink.Error;
        }
        else
        {
            var stream = new MemoryStream();
            await kit.Runner.RunAsync(new AgentTurnRequest(null, "look", Approvals: nameApproved ? [tool] : null),
                new SseAgentEventSink(stream), default);
            output = Encoding.UTF8.GetString(stream.ToArray());
        }
        var refusals = await kit.Db.AuditEvents.AsNoTracking()
            .CountAsync(e => e.EntityType == HybridAuditEvents.Tool.EntityType);
        return (output, refusals, string.Join("\n", kit.Http.Requests));
    }

    // A call nobody approved by name, with arguments that cannot be read (in a value, or in the field that
    // names the server, tool or operation): the turn is the one for a missing target, in chat and in
    // messaging, with the real read-only check. Someone else's owner-only server trusts its hints and its
    // tool says it only reads, which would waive the confirmation a missing one needs if anything about
    // the call were looked up. Readable arguments are the control.
    [Theory]
    [InlineData("mcp_call", "mcp-value", false)]
    [InlineData("mcp_call", "mcp-value", true)]
    [InlineData("mcp_call", "mcp-server", false)]
    [InlineData("mcp_call", "mcp-server", true)]
    [InlineData("mcp_call", "mcp-tool", false)]
    [InlineData("mcp_call", "mcp-tool", true)]
    [InlineData("mcp_call", "mcp-readable", true)]
    [InlineData("execute_operation", "op-id", false)]
    [InlineData("execute_operation", "op-id", true)]
    [InlineData("execute_operation", "op-value", false)]
    [InlineData("execute_operation", "op-value", true)]
    public async Task An_unapproved_call_with_unreadable_arguments_is_the_turn_for_a_missing_target(string tool, string kind, bool messaging)
    {
        var raw = (kind switch
        {
            "mcp-value" => "{\"server\":\"srv\",\"tool\":\"list_vms\",\"arguments\":{\"x\":\"@U@d800\"}}",
            "mcp-server" => "{\"server\":\"@U@d800\",\"tool\":\"list_vms\",\"arguments\":{}}",
            "mcp-tool" => "{\"server\":\"srv\",\"tool\":\"@U@d800\",\"arguments\":{}}",
            "mcp-readable" => "{\"server\":\"srv\",\"tool\":\"list_vms\",\"arguments\":{}}",
            "op-id" => "{\"operation_id\":\"@U@d800\"}",
            _ => "{\"operation_id\":\" get_status \",\"x\":\"@U@d800\"}",
        }).Replace("@U@", "\\u");

        var missing = await TurnAsync(tool, "operator", nameApproved: false, hidden: false, rawArguments: raw, messaging: messaging);
        var hidden = await TurnAsync(tool, "operator", nameApproved: false, hidden: true, rawArguments: raw, messaging: messaging);

        Assert.Equal(Normalized(missing.Stream), Normalized(hidden.Stream));
        Assert.Equal(Normalized(missing.Requests), Normalized(hidden.Requests));
        Assert.Equal(0, missing.Refusals);
        if (kind == "mcp-readable") Assert.Contains("confirm", hidden.Stream, StringComparison.OrdinalIgnoreCase);
        // Unreadable: refused by dispatch, never first asked about.
        else if (!messaging) Assert.DoesNotContain("confirmation_required", hidden.Stream);
    }

    // The read-only check sees only servers the caller may see: someone else's owner-only server, whatever
    // its hints, is never a known read; the owner's own is, as a shared one is.
    [Theory]
    [InlineData(ConnectionVisibility.OwnerOnly, false, false)]
    [InlineData(ConnectionVisibility.OwnerOnly, true, true)]
    [InlineData(ConnectionVisibility.Shared, false, true)]
    public async Task The_read_only_check_sees_only_servers_the_caller_may_see(string visibility, bool callerOwns, bool readOnly)
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"autonomy-{Guid.NewGuid()}").Options);
        var caller = Kit.NewUser();
        var server = await Kit.McpServerAsync(db, callerOwns ? caller.UserId : Guid.NewGuid(), visibility);
        server.TrustToolHints = true;
        db.McpTools.Add(new McpTool
        {
            McpToolId = Guid.NewGuid(), McpServerId = server.McpServerId, Name = "list_vms", Enabled = true, IsActive = true, ReadOnlyHint = true,
        });
        await db.SaveChangesAsync();
        var resolver = new ToolAutonomyResolver(db, new EmptyIndex(), NullLogger<ToolAutonomyResolver>.Instance, caller);

        Assert.Equal(readOnly, await resolver.IsReadOnlyCallAsync("mcp_call",
            JsonSerializer.SerializeToElement(new { server = server.Name, tool = "list_vms" }), default));
        // Arguments that cannot be read are never a known read.
        var unreadable = JsonDocument.Parse("{\"server\":\"" + server.Name + "\",\"tool\":\"list_vms\",\"x\":\"" + "@U@d800".Replace("@U@", "\\u") + "\"}").RootElement;
        Assert.False(await resolver.IsReadOnlyCallAsync("mcp_call", unreadable, default));
    }

    [Theory]
    [InlineData("mcp_call", "operator", false)]
    [InlineData("mcp_call", "operator", true)]
    [InlineData("mcp_call", "viewer", false)]
    [InlineData("mcp_call", "viewer", true)]
    [InlineData("execute_operation", "operator", false)]
    [InlineData("execute_operation", "operator", true)]
    [InlineData("execute_operation", "viewer", false)]
    [InlineData("execute_operation", "viewer", true)]
    [InlineData("execute_operation", "operator", true, true)]
    [InlineData("execute_operation", "operator", false, true)]
    // Arguments that repeat a property name.
    [InlineData("execute_operation", "operator", true, false, """{"operation_id":"get_status","body":{},"body":{}}""")]
    [InlineData("mcp_call", "operator", true, false, """{"server":"srv","tool":"list_vms","arguments":{},"arguments":{}}""")]
    [InlineData("execute_operation", "operator", true, false, """{"operation_id":" get_status ","n":9007199254740993,"body":{},"body":{}}""")]
    [InlineData("execute_operation", "operator", true, false, """{"operation_id":" get_status ","x":"\ud800","body":{},"body":{}}""")]
    public async Task The_chat_stream_for_someone_elses_owner_only_connection_is_the_stream_for_a_missing_one(
        string tool, string role, bool nameApproved, bool denied = false, string? rawArguments = null)
    {
        var missing = await TurnAsync(tool, role, nameApproved, hidden: false, denied, rawArguments);
        var hidden = await TurnAsync(tool, role, nameApproved, hidden: true, denied, rawArguments);

        Assert.Equal(Normalized(missing.Stream), Normalized(hidden.Stream));
        // And the turn got where it should: paused to ask, refused by role, or answered "not found".
        if (!nameApproved) Assert.Contains("confirmation_required", hidden.Stream);
        else if (role == "viewer") Assert.Contains("permission denied", hidden.Stream);
        // (Arguments the runner cannot decode, an unpaired surrogate say, are answered before dispatch:
        // the same for every target, which is what the comparison above shows.)
        else if (rawArguments is not null)
        {
            if (!rawArguments.Contains("\\ud800")) Assert.Contains(ToolDispatcher.DuplicatePropertyMessage, hidden.Stream);
        }
        else Assert.Contains(tool == "mcp_call" ? "no MCP server named" : "not found", hidden.Stream);
        Assert.Equal(0, missing.Refusals);
        // Not even the trail tells them apart: a refusal of a connection missing for the caller is logged, never recorded
        // in the trail the caller can read.
        Assert.Equal(0, hidden.Refusals);
    }

    // ── ids that only match once folded ────────────────────────────────────

    [Theory]
    [InlineData("Get_Status")]
    [InlineData("GET_STATUS")]
    [InlineData("get\\u200B_status")]
    [InlineData("\\uFF47\\uFF45\\uFF54_status")]
    [InlineData("\\u0130s_ready")]
    public async Task An_id_that_matches_a_hub_operation_only_once_folded_is_refused_not_run(string escaped)
    {
        await using var store = new Store();
        var owner = Kit.NewUser();
        var integration = await store.IntegrationAsync("hub-api", ConnectionOrigin.Hub, owner: owner.UserId);
        await store.SpecAsync("hub-api", integration.IntegrationId, "get_status", "is_ready");
        var user = Kit.NewUser();
        var grants = new ToolGrantService(store.Db, owner, Kit.Audit(store.Db, owner));
        var executor = new RecordingExecutor();
        var args = JsonDocument.Parse("{\"operation_id\":\"" + escaped + "\"}").RootElement;
        Assert.NotEqual("get_status", args.GetProperty("operation_id").GetString());

        // Granted under their exact ids, so only the folding stands between the call and a run.
        await RestStep(executor, store.Gate(user)).ExecuteAsync(Step("rest_call", new { operation_id = "get_status" }), default);
        await grants.SetGrantAsync(integration.IntegrationId, "operation:get_status", user.UserId, true, default);
        await grants.SetGrantAsync(integration.IntegrationId, "operation:is_ready", user.UserId, true, default);
        executor.Calls.Clear();

        var chat = await ChatDispatcher(user, store.Db, new ExecuteOperationHandler(executor), store.Gate(user))
            .DispatchAsync("execute_operation", args, default);
        var step = await RestStep(executor, store.Gate(user)).ExecuteAsync(new SnippetRequest
        {
            NodeId = "step", WorkflowId = Guid.NewGuid(), SnippetId = Guid.NewGuid(), SnippetType = "rest_call", TimeoutSeconds = 10,
            Input = args,
        }, default);

        Assert.False(chat.Success);
        Assert.NotNull(Code(chat));
        Assert.False(step.Success);
        Assert.False(step.Retryable);
        Assert.Empty(executor.Calls);
    }

    // ── the credential an approval binds is the resolved source's ──────────

    [Fact]
    public async Task An_approval_is_bound_to_the_credential_of_the_source_the_call_resolved_to()
    {
        await using var store = new Store();
        var owner = Kit.NewUser();
        await store.SpecAsync("api-a", null, "get_status");
        var hub = await store.IntegrationAsync("b-slug", ConnectionOrigin.Hub, owner: owner.UserId);
        await store.SpecAsync("api-b", hub.IntegrationId, "get_status");
        var user = Kit.NewUser();
        var conversation = Guid.NewGuid();
        var gate = store.Gate(user);
        var args = JsonSerializer.SerializeToElement(new { });
        var call = (await gate.ResolveOperationAsync("get_status", "api-b", args, default))!;
        Assert.Equal("api-b", call.Source);
        await gate.EvaluateAsync(call, ToolCallSurface.Chat, default); // pins the manifest
        await new ToolGrantService(store.Db, owner, Kit.Audit(store.Db, owner)).SetGrantAsync(hub.IntegrationId, "operation:get_status", user.UserId, true, default);
        await new ToolGrantService(store.Db, Kit.NewUser("admin"), Kit.Audit(store.Db, owner)).SetTierAsync(hub.IntegrationId, "operation:get_status", ToolRiskTier.Write, default);
        var approvals = new CallApprovalService(store.Db, user, Kit.Audit(store.Db, user), TimeProvider.System);
        async Task<Guid> ApprovedAsync()
        {
            var evaluated = await store.Gate(user).EvaluateAsync(call, ToolCallSurface.Chat, default);
            var ticket = (await store.Gate(user).AuthorizeOrRequestAsync(call, evaluated, [], conversation, default)).Ticket!;
            await approvals.DecideAsync(ticket.ApprovalId, true, null, default);
            return ticket.ApprovalId;
        }
        async Task<bool> RunsAsync(Guid id)
        {
            var evaluated = await store.Gate(user).EvaluateAsync(call, ToolCallSurface.Chat, default);
            return (await store.Gate(user).AuthorizeOrRequestAsync(call, evaluated, [id], conversation, default)).Authorized;
        }

        Assert.True(await RunsAsync(await ApprovedAsync()));

        var second = await ApprovedAsync();
        var specB = await store.Db.AiApiSpecs.SingleAsync(x => x.Api == "api-b");
        specB.AuthType = "bearer";
        specB.AuthConfig = """{"token":"rotated"}""";
        await store.Db.SaveChangesAsync();
        Assert.False(await RunsAsync(second));
    }

    // The credential an approval binds is the one of the spec the call resolved to, whatever other spec
    // defines the same id: someone else's owner-only one or a stale one whose name differs only by case,
    // or another visible one later by name. The stored binding is compared with the binding computed now:
    // rotating the other spec's credentials leaves it equal and the approval runs; rotating the resolved
    // spec's changes it and the next approval does not run.
    [Theory]
    [InlineData("hidden", "public-api", "Public-Api", true)]
    [InlineData("hidden", "public-api", "Public-Api", false)]
    [InlineData("hidden", "Public-Api", "public-api", true)]
    [InlineData("hidden", "Public-Api", "public-api", false)]
    [InlineData("stale", "public-api", "Public-Api", true)]
    [InlineData("stale", "Public-Api", "public-api", false)]
    [InlineData("visible", "aaa-api", "zzz-api", true)]
    [InlineData("visible", "aaa-api", "zzz-api", false)]
    public async Task An_approval_binds_the_resolved_specs_credential_not_another_ones(string kind, string resolvedApi, string otherApi, bool otherFirst)
    {
        await using var store = new Store();
        var owner = Kit.NewUser();
        var user = Kit.NewUser();
        async Task Other()
        {
            var other = kind == "hidden"
                ? await store.IntegrationAsync("other-slug", ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, Guid.NewGuid())
                : await store.IntegrationAsync("other-slug", ConnectionOrigin.Hub, owner: owner.UserId);
            await store.SpecAsync(otherApi, other.IntegrationId, "get_status");
        }
        if (otherFirst) await Other();
        var resolved = await store.IntegrationAsync("resolved-slug", ConnectionOrigin.Hub, owner: owner.UserId);
        await store.SpecAsync(resolvedApi, resolved.IntegrationId, "get_status");
        if (!otherFirst) await Other();
        if (kind == "stale")
        {
            // Deactivated after the index was loaded: the index still holds it.
            (await store.Db.AiApiSpecs.SingleAsync(x => x.Api == otherApi)).IsActive = false;
            await store.Db.SaveChangesAsync();
        }
        var conversation = Guid.NewGuid();
        var args = JsonSerializer.SerializeToElement(new { });
        var call = (await store.Gate(user).ResolveOperationAsync("get_status", null, args, default))!;
        Assert.Equal(resolvedApi, call.Source);
        Assert.Equal(resolved.IntegrationId, call.Connection.Id);
        await store.Gate(user).EvaluateAsync(call, ToolCallSurface.Chat, default); // pins the manifest
        await new ToolGrantService(store.Db, owner, Kit.Audit(store.Db, owner)).SetGrantAsync(resolved.IntegrationId, "operation:get_status", user.UserId, true, default);
        await new ToolGrantService(store.Db, Kit.NewUser("admin"), Kit.Audit(store.Db, owner)).SetTierAsync(resolved.IntegrationId, "operation:get_status", ToolRiskTier.Write, default);
        var approvals = new CallApprovalService(store.Db, user, Kit.Audit(store.Db, user), TimeProvider.System);
        async Task<Guid> ApprovedAsync()
        {
            var evaluated = await store.Gate(user).EvaluateAsync(call, ToolCallSurface.Chat, default);
            var ticket = (await store.Gate(user).AuthorizeOrRequestAsync(call, evaluated, [], conversation, default)).Ticket!;
            await approvals.DecideAsync(ticket.ApprovalId, true, null, default);
            return ticket.ApprovalId;
        }
        async Task<bool> RunsAsync(Guid id)
        {
            var evaluated = await store.Gate(user).EvaluateAsync(call, ToolCallSurface.Chat, default);
            return (await store.Gate(user).AuthorizeOrRequestAsync(call, evaluated, [id], conversation, default)).Authorized;
        }
        async Task<string> StoredAsync(Guid id) =>
            (await store.Db.CallApprovals.AsNoTracking().SingleAsync(a => a.ApprovalId == id)).CredentialBindingId;
        Task<string?> NowAsync() => store.Gate(user).CredentialBindingAsync(call, default);
        async Task RotateAsync(string api)
        {
            var spec = await store.Db.AiApiSpecs.SingleAsync(x => x.Api == api);
            spec.AuthType = "bearer";
            spec.AuthConfig = "{\"value\":\"" + Guid.NewGuid() + "\"}";
            await store.Db.SaveChangesAsync();
        }

        var first = await ApprovedAsync();
        Assert.Equal(await StoredAsync(first), await NowAsync());
        await RotateAsync(otherApi);
        Assert.Equal(await StoredAsync(first), await NowAsync());
        Assert.True(await RunsAsync(first));

        var second = await ApprovedAsync();
        await RotateAsync(resolvedApi);
        Assert.NotEqual(await StoredAsync(second), await NowAsync());
        Assert.False(await RunsAsync(second));
    }

    // ── the action catalog leaves out a spec whose ids collide ─────────────

    [Fact]
    public async Task The_action_catalog_leaves_out_a_spec_whose_ids_collide_once_trimmed()
    {
        await using var store = new Store();
        var integration = await store.IntegrationAsync("devices", ConnectionOrigin.Hub);
        await store.SpecAsync("colliding-api", integration.IntegrationId, "list_items", " list_items");
        await store.SpecAsync("clean-api", integration.IntegrationId, "get_device");

        await new nashira_backend.Services.Integration.IntegrationActionSync(store.Db,
            NullLogger<nashira_backend.Services.Integration.IntegrationActionSync>.Instance).SyncAsync(integration.IntegrationId, default);

        var actions = await store.Db.IntegrationActions.AsNoTracking().Where(a => a.IntegrationId == integration.IntegrationId && a.IsActive).ToListAsync();
        Assert.Equal(["get_device"], actions.Select(a => a.OperationId).ToList());
    }

    // The next model request after a call to someone else's owner-only operation is the request after
    // a call to an operation that does not exist: its integration's skill is neither indexed nor loaded.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_hidden_integrations_skill_never_reaches_the_model(bool nameApproved)
    {
        var missing = await TurnAsync("execute_operation", "operator", nameApproved, hidden: false);
        var hidden = await TurnAsync("execute_operation", "operator", nameApproved, hidden: true, skill: true);

        Assert.DoesNotContain("SKILL-MARKER-HIDDEN", hidden.Requests);
        Assert.DoesNotContain("example-guide", hidden.Requests);
        Assert.Equal(Normalized(missing.Requests), Normalized(hidden.Requests));
    }

    // The integration a call is about resolves only when the caller may see it.
    [Theory]
    [InlineData(ConnectionVisibility.Shared, true)]
    [InlineData(ConnectionVisibility.OwnerOnly, false)]
    public async Task A_calls_integration_for_skills_resolves_only_when_the_caller_may_see_it(string visibility, bool resolves)
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"skill-call-{Guid.NewGuid()}").Options);
        var integration = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "example-api", Slug = "example-api", Type = "generic", BaseUrl = "https://api.example.test",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(), Visibility = visibility,
        };
        db.Integrations.Add(integration);
        db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "example-api", Content = "openapi: 3.0.0", OperationCount = 1,
            IntegrationId = integration.IntegrationId, AuthType = "none", IsActive = true,
        });
        await db.SaveChangesAsync();
        var catalog = new nashira_backend.Services.Ai.Skills.ScopedSkillCatalog(db, new Mapping.OneOperationIndex(), Kit.NewUser());

        var found = await catalog.IntegrationForToolCallAsync("execute_operation",
            JsonSerializer.SerializeToElement(new { operation_id = "get_status" }), default);

        Assert.Equal(resolves ? integration.IntegrationId : null, found);
    }

    // An API named directly (discover_operations): the integration resolves only while the caller may see
    // it and it is active.
    [Theory]
    [InlineData(ConnectionVisibility.Shared, true, true)]
    [InlineData(ConnectionVisibility.OwnerOnly, true, false)]
    [InlineData(ConnectionVisibility.Shared, false, false)]
    public async Task An_api_named_directly_resolves_its_integration_only_when_the_caller_may_see_it(string visibility, bool active, bool resolves)
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"skill-api-{Guid.NewGuid()}").Options);
        var integration = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "example-api", Slug = "example-api", Type = "generic", BaseUrl = "https://api.example.test",
            IsActive = active, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(), Visibility = visibility,
        };
        db.Integrations.Add(integration);
        db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "example-api", Content = "openapi: 3.0.0", OperationCount = 1,
            IntegrationId = integration.IntegrationId, AuthType = "none", IsActive = true,
        });
        await db.SaveChangesAsync();
        var catalog = new nashira_backend.Services.Ai.Skills.ScopedSkillCatalog(db, new EmptyIndex(), Kit.NewUser());

        var found = await catalog.IntegrationForToolCallAsync("discover_operations",
            JsonSerializer.SerializeToElement(new { api = "example-api" }), default);

        Assert.Equal(resolves ? integration.IntegrationId : null, found);
    }

    // Runs the real discover tool, after its integration's owner made it owner-only (the turn's skill list
    // was read before that).
    private sealed class RestrictedWhileRunning(AppDbContext db, Guid integrationId, IToolHandler inner) : IToolHandler
    {
        public string Name => inner.Name;
        public string Description => inner.Description;
        public JsonElement ParametersSchema => inner.ParametersSchema;
        public async Task<JsonElement> ExecuteAsync(JsonElement args, CancellationToken ct)
        {
            var row = await db.Integrations.SingleAsync(i => i.IntegrationId == integrationId, ct);
            row.Visibility = ConnectionVisibility.OwnerOnly;
            await db.SaveChangesAsync(ct);
            return await inner.ExecuteAsync(args, ct);
        }
    }

    // A skill still in the turn's list does not load for an integration the caller can no longer see.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_skill_still_listed_does_not_load_once_its_integration_is_hidden(bool restrict)
    {
        var caller = new Kit.User(Guid.NewGuid(), "operator");
        var integrationId = Guid.NewGuid();
        var arguments = "{\"api\":\"example-api\"}";
        await using var kit = new RunnerTestKit(new ScriptedHttp(ToolRound("discover_operations", arguments), DoneRound), caller: caller,
            databaseName: $"listed-skill-{Guid.NewGuid()}", skillSpecs: new EmptyIndex(),
            tools: (user, db) =>
            {
                IToolHandler handler = new DiscoverOperationsHandler(new EmptyIndex(), db, user);
                if (restrict) handler = new RestrictedWhileRunning(db, integrationId, handler);
                var registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
                registry.Register(handler);
                var gate = new ToolCallGate(db, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new AllowAll(),
                    Kit.Audit(db, user), new EmptyIndex(), NullLogger<ToolCallGate>.Instance,
                    new CallApprovalService(db, user, Kit.Audit(db, user), TimeProvider.System));
                return (registry, ChatDispatcher(user, db, handler, gate));
            });
        kit.Db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = integrationId, Name = "example-api", Slug = "example-api", Type = "generic", BaseUrl = "https://api.example.test",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(), Visibility = ConnectionVisibility.Shared,
        });
        kit.Db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "example-api", Content = "openapi: 3.0.0", OperationCount = 1,
            IntegrationId = integrationId, AuthType = "none", IsActive = true,
        });
        kit.Db.AiPromptSkills.Add(new AiPromptSkill
        {
            AiPromptSkillId = Guid.NewGuid(), Name = "example-guide", IntegrationId = integrationId, IsActive = true,
            Content = "# Example guide\nSKILL-MARKER-BODY: how the example API pages.",
        });
        await kit.Db.SaveChangesAsync();

        await kit.Runner.RunAsync(new AgentTurnRequest(null, "look", Approvals: ["discover_operations"]), new SseAgentEventSink(new MemoryStream()), default);

        Assert.Equal(2, kit.Http.Requests.Count);
        Assert.DoesNotContain("SKILL-MARKER-BODY", kit.Http.Requests[0]);
        // Shared throughout: the call loads the skill. Hidden by the time the call returns: it does not.
        Assert.Equal(!restrict, kit.Http.Requests[1].Contains("SKILL-MARKER-BODY", StringComparison.Ordinal));
    }

    // A call the gate refused (here: no grant) brings nothing of its integration's skill into the turn.
    [Fact]
    public async Task A_refused_call_loads_no_skill()
    {
        var caller = new Kit.User(Guid.NewGuid());
        var arguments = """{"operation_id":"get_status"}""";
        await using var kit = new RunnerTestKit(new ScriptedHttp(ToolRound("execute_operation", arguments), DoneRound), caller: caller,
            databaseName: $"refused-skill-{Guid.NewGuid()}", skillSpecs: new Mapping.OneOperationIndex(),
            tools: (user, db) =>
            {
                var handler = new ExecuteOperationHandler(new RecordingExecutor());
                var index = new Mapping.OneOperationIndex();
                var gate = new ToolCallGate(db, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new AllowAll(),
                    Kit.Audit(db, user), index, NullLogger<ToolCallGate>.Instance,
                    new CallApprovalService(db, user, Kit.Audit(db, user), TimeProvider.System));
                var registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
                registry.Register(handler);
                return (registry, ChatDispatcher(user, db, handler, gate));
            });
        var integration = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "example-api", Slug = "example-api", Type = "generic", BaseUrl = "https://api.example.test",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(), Visibility = ConnectionVisibility.Shared,
        };
        kit.Db.Integrations.Add(integration);
        kit.Db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "example-api", Content = "openapi: 3.0.0", OperationCount = 1,
            IntegrationId = integration.IntegrationId, AuthType = "none", IsActive = true,
        });
        kit.Db.AiPromptSkills.Add(new AiPromptSkill
        {
            AiPromptSkillId = Guid.NewGuid(), Name = "example-guide", IntegrationId = integration.IntegrationId, IsActive = true,
            Content = "# Example guide\nSKILL-MARKER-BODY: how the example API pages.",
        });
        await kit.Db.SaveChangesAsync();

        await kit.Runner.RunAsync(new AgentTurnRequest(null, "look", Approvals: ["execute_operation"]), new SseAgentEventSink(new MemoryStream()), default);

        Assert.Equal(2, kit.Http.Requests.Count);
        Assert.Contains("not_granted", kit.Http.Requests[1]);
        Assert.DoesNotContain("SKILL-MARKER-BODY", kit.Http.Requests[1]);
    }

    // A visible hub call with repeated arguments is refused before it is evaluated: no skill of its
    // integration is loaded, and the record says refused (never allowed), granted or not.
    [Theory]
    [InlineData(true, """{"operation_id":"get_status","body":{},"body":{}}""")]
    [InlineData(false, """{"operation_id":"get_status","body":{},"body":{}}""")]
    // A problem the canonical form stops at first (an integer it cannot hold exactly, in a member that sorts
    // earlier) does not hide a name repeated inside a later member.
    [InlineData(true, """{"operation_id":"get_status","a":9007199254740993,"body":{"x":1,"x":2}}""")]
    public async Task A_visible_call_with_repeated_arguments_is_recorded_refused_and_loads_no_skill(bool granted, string arguments)
    {
        var caller = new Kit.User(Guid.NewGuid());
        var index = new Mapping.OneOperationIndex();
        await using var kit = new RunnerTestKit(new ScriptedHttp(ToolRound("execute_operation", arguments), DoneRound), caller: caller,
            databaseName: $"repeated-visible-{Guid.NewGuid()}", skillSpecs: index,
            tools: (user, db) =>
            {
                var handler = new ExecuteOperationHandler(new RecordingExecutor());
                var gate = new ToolCallGate(db, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new AllowAll(),
                    Kit.Audit(db, user), index, NullLogger<ToolCallGate>.Instance,
                    new CallApprovalService(db, user, Kit.Audit(db, user), TimeProvider.System));
                var registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
                registry.Register(handler);
                return (registry, ChatDispatcher(user, db, handler, gate));
            });
        var owner = Kit.NewUser();
        var integration = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "example-api", Slug = "example-api", Type = "generic", BaseUrl = "https://api.example.test",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = owner.UserId, Visibility = ConnectionVisibility.Shared,
        };
        kit.Db.Integrations.Add(integration);
        kit.Db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "example-api", Content = "openapi: 3.0.0", OperationCount = 1,
            IntegrationId = integration.IntegrationId, AuthType = "none", IsActive = true,
        });
        kit.Db.AiPromptSkills.Add(new AiPromptSkill
        {
            AiPromptSkillId = Guid.NewGuid(), Name = "example-guide", IntegrationId = integration.IntegrationId, IsActive = true,
            Content = "# Example guide\nSKILL-MARKER-BODY: how the example API pages.",
        });
        await kit.Db.SaveChangesAsync();
        if (granted)
        {
            await new ToolCallGate(kit.Db, caller, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new AllowAll(),
                Kit.Audit(kit.Db, caller), index, NullLogger<ToolCallGate>.Instance,
                new CallApprovalService(kit.Db, caller, Kit.Audit(kit.Db, caller), TimeProvider.System))
                .EvaluateAsync((await new ToolCallGate(kit.Db, caller, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new AllowAll(),
                    Kit.Audit(kit.Db, caller), index, NullLogger<ToolCallGate>.Instance,
                    new CallApprovalService(kit.Db, caller, Kit.Audit(kit.Db, caller), TimeProvider.System))
                    .ResolveOperationAsync("get_status", null, JsonSerializer.SerializeToElement(new { }), default))!, ToolCallSurface.Chat, default);
            await new ToolGrantService(kit.Db, owner, Kit.Audit(kit.Db, owner)).SetGrantAsync(integration.IntegrationId, "operation:get_status", caller.UserId, true, default);
        }
        var before = await kit.Db.AuditEvents.AsNoTracking().CountAsync(e => e.EntityType == HybridAuditEvents.Tool.EntityType);

        await kit.Runner.RunAsync(new AgentTurnRequest(null, "look", Approvals: ["execute_operation"]), new SseAgentEventSink(new MemoryStream()), default);

        Assert.Equal(2, kit.Http.Requests.Count);
        Assert.Contains(ToolDispatcher.DuplicatePropertyMessage, kit.Http.Requests[1]);
        Assert.DoesNotContain("SKILL-MARKER-BODY", kit.Http.Requests[1]);
        var records = (await kit.Db.AuditEvents.AsNoTracking().Where(e => e.EntityType == HybridAuditEvents.Tool.EntityType).ToListAsync()).Skip(before).ToList();
        var record = Assert.Single(records);
        Assert.Contains("\"outcome\":\"refused\"", record.AfterJson);
        Assert.Contains("\"code\":\"screen_refused\"", record.AfterJson);
    }

    // ── two visible specs sharing an id: the first by API name, everywhere ──

    [Fact]
    public async Task The_index_keeps_the_first_api_by_name_whatever_the_storage_order()
    {
        foreach (var order in new[] { new[] { "zzz-api", "aaa-api" }, new[] { "aaa-api", "zzz-api" } })
        {
            await using var store = new Store();
            foreach (var api in order) await store.SpecAsync(api, null, "get_status");
            Assert.Equal("aaa-api", store.Index.GetByOperationId("get_status")?.Api);
        }
    }

    private sealed class UnsortedIndex(params ApiOperation[] ops) : IApiSpecIndex
    {
        public Task EnsureLoadedAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ReloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<ApiOperation> All() => ops;
        public IReadOnlyList<ApiOperation> Search(string keyword, string? api = null, string? method = null) => ops;
        public ApiOperation? GetByOperationId(string operationId) => ops.FirstOrDefault(o => o.OperationId == operationId);
    }

    [Fact]
    public async Task The_resolution_takes_the_first_visible_api_by_name_whatever_the_index_holds_first()
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"order-{Guid.NewGuid()}").Options);
        foreach (var api in new[] { "zzz-api", "aaa-api" })
            db.AiApiSpecs.Add(new AiApiSpec { AiApiSpecId = Guid.NewGuid(), Api = api, Content = "openapi: 3.0.0", IsActive = true });
        await db.SaveChangesAsync();
        var index = new UnsortedIndex(
            new ApiOperation { OperationId = "get_status", Api = "zzz-api", Method = "GET", Path = "/z" },
            new ApiOperation { OperationId = "get_status", Api = "aaa-api", Method = "GET", Path = "/a" });

        var op = await OperationResolution.ResolveAsync(db, index, Kit.NewUser(), "get_status", null, includeHidden: false, default);

        Assert.Equal("aaa-api", op?.Api);
    }

    private sealed class HeaderCapture : IHttpClientFactory
    {
        public List<(string Url, string? Auth)> Sent { get; } = [];
        public HttpClient CreateClient(string name) => new(new Handler(this));
        private sealed class Handler(HeaderCapture owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                owner.Sent.Add((request.RequestUri!.ToString(), request.Headers.Authorization?.ToString()));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
            }
        }
    }

    // Two visible hub specs define the same id, each with its own destination and credential. The call goes
    // to the first API by name with that API's credential, in both storage orders; a deny on the other API
    // changes nothing and a deny on the chosen one refuses.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Two_visible_specs_run_and_deny_by_the_first_api_by_name(bool zzzFirst)
    {
        await using var store = new Store();
        var owner = Kit.NewUser();
        var user = Kit.NewUser();
        var ids = new Dictionary<string, Guid>();
        foreach (var api in zzzFirst ? new[] { "zzz-api", "aaa-api" } : new[] { "aaa-api", "zzz-api" })
        {
            var integration = await store.IntegrationAsync(api, ConnectionOrigin.Hub, owner: owner.UserId);
            ids[api] = integration.IntegrationId;
            await store.SpecAsync(api, integration.IntegrationId, "get_status");
            var spec = await store.Db.AiApiSpecs.SingleAsync(x => x.Api == api);
            spec.BaseUrl = $"https://{api}.example.test";
            spec.AuthType = "bearer";
            spec.AuthConfig = "{\"value\":\"token-" + api + "\"}";
            await store.Db.SaveChangesAsync();
        }
        await store.Index.ReloadAsync();
        var http = new HeaderCapture();
        var executor = new RestOperationExecutor(store.Db, store.Index, new Mapping.PassthroughSecrets(), new Mapping.AllowAllGuard(), user, http,
            new Mapping.NoAuth(), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), NullLogger<RestOperationExecutor>.Instance);
        var step = Step("rest_call", new { operation_id = "get_status" });
        // The first call pins the chosen API's manifest; that one is granted.
        await RestStep(executor, store.Gate(user, store.Guard(user))).ExecuteAsync(step, default);
        await new ToolGrantService(store.Db, owner, Kit.Audit(store.Db, owner)).SetGrantAsync(ids["aaa-api"], "operation:get_status", user.UserId, true, default);
        http.Sent.Clear();

        var ran = await RestStep(executor, store.Gate(user, store.Guard(user))).ExecuteAsync(step, default);
        Assert.True(ran.Success, ran.Error);
        var sent = Assert.Single(http.Sent);
        Assert.StartsWith("https://aaa-api.example.test/", sent.Url);
        Assert.Equal("Bearer token-aaa-api", sent.Auth);

        // A deny on the API that is not chosen changes nothing; a deny on the chosen one refuses.
        store.Db.UserToolPermissions.Add(new UserToolPermission
        {
            UserToolPermissionId = Guid.NewGuid(), UserId = user.UserId, ToolDomain = PermissionCatalog.ApiPrefix + "zzz-api",
            CanRead = false, CanWrite = false, CanExecute = false, IsActive = true,
        });
        await store.Db.SaveChangesAsync();
        Assert.True((await RestStep(executor, store.Gate(user, store.Guard(user))).ExecuteAsync(step, default)).Success);
        Assert.Equal(2, http.Sent.Count);
        store.Db.UserToolPermissions.Add(new UserToolPermission
        {
            UserToolPermissionId = Guid.NewGuid(), UserId = user.UserId, ToolDomain = PermissionCatalog.ApiPrefix + "aaa-api",
            CanRead = false, CanWrite = false, CanExecute = false, IsActive = true,
        });
        await store.Db.SaveChangesAsync();
        Assert.Equal(ToolCallRefusal.ResourceDenied, (await RestStep(executor, store.Gate(user, store.Guard(user))).ExecuteAsync(step, default)).ErrorCode);
        Assert.Equal(2, http.Sent.Count);
        Assert.DoesNotContain(http.Sent, x => x.Url.Contains("zzz-api") || x.Auth == "Bearer token-zzz-api");
    }

    // A source naming someone else's owner-only spec contributes no deny keys: it is as absent as a
    // source that names nothing.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_hidden_source_contributes_nothing_to_the_deny_rows(bool hiddenFirst)
    {
        await using var store = new Store();
        if (!hiddenFirst) await store.SpecAsync("public-api", null, "get_status");
        var hidden = await store.IntegrationAsync("hidden-api", ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, Guid.NewGuid());
        await store.SpecAsync("hidden-api", hidden.IntegrationId, "get_status");
        if (hiddenFirst) await store.SpecAsync("public-api", null, "get_status");
        var user = Kit.NewUser();
        foreach (var key in new[] { PermissionCatalog.ApiPrefix + "hidden-api", PermissionCatalog.IntegrationPrefix + "hidden-api" })
            store.Db.UserToolPermissions.Add(new UserToolPermission
            {
                UserToolPermissionId = Guid.NewGuid(), UserId = user.UserId, ToolDomain = key, CanRead = false, CanWrite = false, CanExecute = false, IsActive = true,
            });
        await store.Db.SaveChangesAsync();
        var guard = store.Guard(user);

        var named = await guard.DenyReasonAsync("execute_operation", JsonSerializer.SerializeToElement(new { operation_id = "get_status", source = "hidden-api" }), default);
        var nothing = await guard.DenyReasonAsync("execute_operation", JsonSerializer.SerializeToElement(new { operation_id = "get_status", source = "nowhere-api" }), default);

        Assert.Equal(nothing, named);
        Assert.Null(named);
    }

    // A spec is absent when its row is inactive, or when its integration's row is inactive or gone, even if
    // the index still holds it and nothing would hide it from the caller.
    [Theory]
    [InlineData("spec-inactive")]
    [InlineData("integration-inactive")]
    [InlineData("integration-gone")]
    public async Task A_stale_visible_spec_resolves_to_nothing(string mode)
    {
        await using var store = new Store();
        var integration = await store.IntegrationAsync("shared-api", ConnectionOrigin.Hub, ConnectionVisibility.Shared, Guid.NewGuid());
        await store.SpecAsync("shared-api", integration.IntegrationId, "get_status");
        var user = Kit.NewUser();
        Assert.NotNull(await OperationResolution.ResolveAsync(store.Db, store.Index, user, "get_status", null, includeHidden: true, default));

        switch (mode)
        {
            case "spec-inactive":
                (await store.Db.AiApiSpecs.SingleAsync()).IsActive = false;
                break;
            case "integration-inactive":
                (await store.Db.Integrations.SingleAsync()).IsActive = false;
                break;
            default:
                store.Db.Integrations.Remove(await store.Db.Integrations.SingleAsync());
                break;
        }
        await store.Db.SaveChangesAsync();

        Assert.Equal("shared-api", store.Index.GetByOperationId("get_status")?.Api);
        Assert.Null(await OperationResolution.ResolveAsync(store.Db, store.Index, user, "get_status", null, includeHidden: true, default));
    }

    // The integration a call is about, for skills, resolves only when the caller may see it (an api named
    // directly, as discover_operations does, included).
    [Fact]
    public async Task A_hidden_api_named_directly_resolves_to_no_integration_for_skills()
    {
        await using var store = new Store();
        var hidden = await store.IntegrationAsync("hidden-api", ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, Guid.NewGuid());
        await store.SpecAsync("hidden-api", hidden.IntegrationId, "get_status");
        var catalog = new nashira_backend.Services.Ai.Skills.ScopedSkillCatalog(store.Db, store.Index, Kit.NewUser());

        Assert.Null(await catalog.IntegrationForToolCallAsync("discover_operations", JsonSerializer.SerializeToElement(new { api = "hidden-api" }), default));
    }

    // ── the audit logger's change-and-record unit ──────────────────────────

    private sealed class FailAuditSave : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public bool Armed { get; set; }
        public bool Cancel { get; set; }
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            Armed && eventData.Context!.ChangeTracker.Entries<AuditEvent>().Any(e => e.State == EntityState.Added)
                ? throw (Cancel ? new OperationCanceledException("cancelled") : new InvalidOperationException("audit store unavailable"))
                : base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    // Cancelled while saving: nothing stays staged, and the chain's lock is free for the next writer.
    [Fact]
    public async Task A_cancelled_change_and_record_leaves_nothing_staged_and_releases_the_chain()
    {
        var interceptor = new FailAuditSave { Armed = true, Cancel = true };
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"audit-cancel-{Guid.NewGuid()}").AddInterceptors(interceptor).Options);
        var logger = (nashira_backend.Services.Audit.ITransactionalAuditLogger)Kit.Audit(db, Kit.NewUser());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            logger.LogRequiredWithChangeAsync(_ => Task.FromResult<object?>(new { changed = 1 }), "probe", Guid.NewGuid(), "cancelled", default));
        interceptor.Armed = false;

        var next = logger.LogRequiredWithChangeAsync(_ => Task.FromResult<object?>(new { changed = 2 }), "probe", Guid.NewGuid(), "next", default);
        Assert.Same(next, await Task.WhenAny(next, Task.Delay(TimeSpan.FromSeconds(5))));
        Assert.True(await next);
        Assert.Equal("next", Assert.Single(await db.AuditEvents.AsNoTracking().ToListAsync()).Action);
    }

    [Fact]
    public async Task The_audit_logger_records_a_change_only_when_the_change_says_so_and_leaves_nothing_after_a_failure()
    {
        var interceptor = new FailAuditSave();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"audit-unit-{Guid.NewGuid()}").AddInterceptors(interceptor).Options);
        var logger = (nashira_backend.Services.Audit.ITransactionalAuditLogger)Kit.Audit(db, Kit.NewUser());

        Assert.False(await logger.LogRequiredWithChangeAsync(_ => Task.FromResult<object?>(null), "probe", Guid.NewGuid(), "nothing", default));
        Assert.Empty(await db.AuditEvents.AsNoTracking().ToListAsync());

        Assert.True(await logger.LogRequiredWithChangeAsync(_ => Task.FromResult<object?>(new { changed = 1 }), "probe", Guid.NewGuid(), "changed", default));
        var row = Assert.Single(await db.AuditEvents.AsNoTracking().ToListAsync());
        Assert.Equal("changed", row.Action);
        Assert.Contains("\"changed\":1", row.AfterJson);

        interceptor.Armed = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            logger.LogRequiredWithChangeAsync(_ => Task.FromResult<object?>(new { changed = 2 }), "probe", Guid.NewGuid(), "failed", default));
        interceptor.Armed = false;
        await db.SaveChangesAsync();
        Assert.Single(await db.AuditEvents.AsNoTracking().ToListAsync());
    }

    // ── a workflow action is looked up once ────────────────────────────────

    [Fact]
    public async Task A_workflow_action_named_by_one_actions_name_and_anothers_operation_id_runs_the_named_one()
    {
        await using var store = new Store();
        var owner = Kit.NewUser();
        var integration = await store.IntegrationAsync("devices", ConnectionOrigin.Hub, owner: owner.UserId);
        // Inserted first: an action whose operation id is the other action's name.
        store.Db.IntegrationActions.Add(new IntegrationAction
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = integration.IntegrationId, Name = "list_devices", OperationId = "show_device",
            Method = "GET", Path = "/wrong", Enabled = true, IsActive = true,
        });
        store.Db.IntegrationActions.Add(new IntegrationAction
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = integration.IntegrationId, Name = "show_device", OperationId = "other",
            Method = "GET", Path = "/right", Enabled = true, IsActive = true,
        });
        await store.Db.SaveChangesAsync();
        var user = Kit.NewUser();
        var http = new CapturingFactory();
        IntegrationActionSnippetHandler Handler() => new(store.Db, new Mapping.NoAuth(), new Mapping.PassthroughSecrets(), new Mapping.AllowAllGuard(),
            http, NullLogger<IntegrationActionSnippetHandler>.Instance, store.Gate(user));
        var step = Step("integration_action", new { integration = "devices", action = "show_device" });

        await Handler().ExecuteAsync(step, default); // pins the manifest
        await new ToolGrantService(store.Db, owner, Kit.Audit(store.Db, owner))
            .SetGrantAsync(integration.IntegrationId, "action:show_device", user.UserId, true, default);
        var result = await Handler().ExecuteAsync(step, default);

        Assert.True(result.Success, result.Error);
        Assert.EndsWith("/right", Assert.Single(http.Urls));
    }
}
