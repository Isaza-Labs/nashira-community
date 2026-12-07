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

    private static string Normalized(string sse) => Timings.Replace(Guids.Replace(sse, "<id>"), "\"$1\":<t>");

    // Runs one chat turn on a database that either holds someone else's owner-only hub connection or
    // holds nothing, and returns the stream and the number of gate refusal records.
    private static async Task<(string Stream, int Refusals, string Requests)> TurnAsync(string tool, string role, bool nameApproved, bool hidden,
        bool denied = false, string? rawArguments = null, bool skill = false)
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
                    new ToolAutonomyResolver(db, index, NullLogger<ToolAutonomyResolver>.Instance));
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

        var stream = new MemoryStream();
        await kit.Runner.RunAsync(new AgentTurnRequest(null, "look", Approvals: nameApproved ? [tool] : null),
            new SseAgentEventSink(stream), default);
        var refusals = await kit.Db.AuditEvents.AsNoTracking()
            .CountAsync(e => e.EntityType == HybridAuditEvents.Tool.EntityType);
        return (Encoding.UTF8.GetString(stream.ToArray()), refusals, string.Join("\n", kit.Http.Requests));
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
    public async Task The_chat_stream_for_someone_elses_owner_only_connection_is_the_stream_for_a_missing_one(
        string tool, string role, bool nameApproved, bool denied = false, string? rawArguments = null)
    {
        var missing = await TurnAsync(tool, role, nameApproved, hidden: false, denied, rawArguments);
        var hidden = await TurnAsync(tool, role, nameApproved, hidden: true, denied, rawArguments);

        Assert.Equal(Normalized(missing.Stream), Normalized(hidden.Stream));
        // And the turn got where it should: paused to ask, refused by role, or answered "not found".
        if (!nameApproved) Assert.Contains("confirmation_required", hidden.Stream);
        else if (role == "viewer") Assert.Contains("permission denied", hidden.Stream);
        else if (rawArguments is not null) Assert.Contains(ToolDispatcher.DuplicatePropertyMessage, hidden.Stream);
        else Assert.Contains(tool == "mcp_call" ? "no MCP server named" : "not found", hidden.Stream);
        Assert.Equal(0, missing.Refusals);
        // Only the record tells them apart: the gate wrote its refusal (when the call got that far).
        if (nameApproved) Assert.Equal(1, hidden.Refusals);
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
