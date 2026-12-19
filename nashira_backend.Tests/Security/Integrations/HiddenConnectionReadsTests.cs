using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Controllers;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos;
using nashira_backend.Data.DTos.Mcp;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Ai.Tools.Handlers;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Handlers;
using Microsoft.AspNetCore.Mvc;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;
using Mapping = nashira_backend.Tests.RedirectRefusalMappingTests;

namespace nashira_backend.Tests.Security.Integrations;

// Someone else's owner-only hub connection does not exist for this caller on any read: the catalog
// lists, the reads by id, the tool list, the bundle, the action catalog and the chat's own catalog
// tools leave it out or answer exactly as for a random id. The health checks answer the same way, and
// before any request goes out or any status changes. A workflow step on it answers as for a missing
// connection whatever the gate refused first (a viewer's role, say).
public class HiddenConnectionReadsTests
{
    private sealed class PlainProtector : nashira_backend.Services.Security.ISecretProtector
    {
        public byte[]? Encrypt(string? plaintext) => plaintext is null ? null : Encoding.UTF8.GetBytes(plaintext);
        public string? Decrypt(byte[]? ciphertext) => ciphertext is null ? null : Encoding.UTF8.GetString(ciphertext);
    }

    private sealed class CountingMcp : IMcpServerService
    {
        public int Checks;
        public int Calls;
        public Task<McpSyncResult> SyncToolsAsync(Guid serverId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IntegrationHealthLike> CheckAsync(Guid serverId, CancellationToken ct)
        {
            Checks++;
            throw new NotFoundException("mcp server not found");
        }
        public List<Guid> CalledServers { get; } = [];
        public Task<McpCallResult> CallAsync(Guid serverId, string toolName, JsonElement arguments, CancellationToken ct)
        {
            Calls++;
            CalledServers.Add(serverId);
            return Task.FromResult(new McpCallResult("ok", null, false));
        }
    }

    private sealed class CountingHealth : IIntegrationHealthChecker
    {
        public int Checks;
        public Task<IntegrationHealth> CheckAsync(IntegrationEntity integration, CancellationToken ct)
        {
            Checks++;
            return Task.FromResult(new IntegrationHealth("healthy", 200, 1, null));
        }
    }

    private sealed class AllowAll : IToolResourceGuard
    {
        public Task<string?> DenyReasonAsync(string toolName, JsonElement args, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed record World(AppDbContext Db, McpServer Server, IntegrationEntity Integration, Kit.User Owner);

    // Someone else's owner-only hub server and integration, each with a tool or action and a spec.
    private static async Task<World> HiddenAsync()
    {
        var db = Kit.NewDb();
        var owner = Kit.NewUser();
        var server = await Kit.McpServerAsync(db, owner.UserId, ConnectionVisibility.OwnerOnly, name: "hidden-srv");
        db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = server.McpServerId, Name = "list_vms", Enabled = true, IsActive = true });
        var integration = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "Hidden Billing", Slug = "hidden-billing", Type = "generic", BaseUrl = "https://hidden.example.test",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = owner.UserId, Visibility = ConnectionVisibility.OwnerOnly,
            LastCheckedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), Status = IntegrationEntity.StatusHealthy,
        };
        db.Integrations.Add(integration);
        db.IntegrationActions.Add(new IntegrationAction
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = integration.IntegrationId, Name = "get_invoice", Method = "GET", Path = "/i",
            Enabled = true, IsActive = true,
        });
        db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "hidden-billing-api", Content = "openapi: 3.0.0", OperationCount = 1,
            IntegrationId = integration.IntegrationId, AuthType = "none", IsActive = true,
        });
        // A public one of each, which every caller sees.
        await Kit.McpServerAsync(db, Guid.NewGuid(), ConnectionVisibility.Shared, name: "public-srv");
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "Public Billing", Slug = "public-billing", Type = "generic", BaseUrl = "https://public.example.test",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(), Visibility = ConnectionVisibility.Shared,
        });
        await db.SaveChangesAsync();
        return new World(db, server, integration, owner);
    }

    private static async Task<(string Hidden, string Missing)> NotFoundBoth(Func<Guid, Task> read, Guid hiddenId)
    {
        var hidden = await Assert.ThrowsAsync<NotFoundException>(() => read(hiddenId));
        var missing = await Assert.ThrowsAsync<NotFoundException>(() => read(Guid.NewGuid()));
        Assert.Equal(missing.Message, hidden.Message);
        return (hidden.Message, missing.Message);
    }

    [Theory]
    [InlineData("operator")]
    [InlineData("admin")]
    public async Task The_mcp_catalog_reads_and_the_check_answer_a_hidden_server_as_a_random_id(string role)
    {
        var world = await HiddenAsync();
        await using var owned = world.Db;
        var user = Kit.NewUser(role);
        var mcp = new CountingMcp();
        var controller = new McpServerController(world.Db, user, new PlainProtector(), mcp, Kit.Audit(world.Db, user));

        var listed = Assert.IsType<ListResponse<McpServerResponse>>(Assert.IsType<OkObjectResult>((await controller.Get()).Result).Value);
        Assert.Equal(["public-srv"], listed.Items.Select(i => i.Name).ToList());
        Assert.Equal(1, listed.Total);
        await NotFoundBoth(id => controller.GetById(id, default), world.Server.McpServerId);
        await NotFoundBoth(id => controller.Tools(id, ct: default), world.Server.McpServerId);
        await NotFoundBoth(id => controller.Check(id, default), world.Server.McpServerId);

        // The check of the hidden server reached nothing (the random id's check is answered by the lookup too).
        Assert.Equal(0, mcp.Checks);
        Assert.Equal(IntegrationEntity.StatusHealthy, (await world.Db.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == world.Server.McpServerId)).Status);
    }

    [Fact]
    public async Task The_integration_reads_the_bundle_and_the_check_answer_a_hidden_integration_as_a_random_id()
    {
        var world = await HiddenAsync();
        await using var owned = world.Db;
        var user = Kit.NewUser("operator");
        var health = new CountingHealth();
        var controller = new IntegrationController(world.Db, user, health, null!, null!, Kit.Audit(world.Db, user), null!);

        var listed = Assert.IsType<ListResponse<nashira_backend.Data.DTos.Integration.IntegrationResponse>>(Assert.IsType<OkObjectResult>((await controller.Get()).Result).Value);
        Assert.Equal(["Public Billing"], listed.Items.Select(i => i.Name).ToList());
        await NotFoundBoth(id => controller.GetById(id, default), world.Integration.IntegrationId);
        await NotFoundBoth(id => controller.GetBundle(id, default), world.Integration.IntegrationId);
        await NotFoundBoth(id => controller.Check(id, default), world.Integration.IntegrationId);

        Assert.Equal(0, health.Checks);
        Assert.Equal(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            (await world.Db.Integrations.AsNoTracking().SingleAsync(i => i.IntegrationId == world.Integration.IntegrationId)).LastCheckedAt);

        var actions = new IntegrationActionController(world.Db, user, Kit.Audit(world.Db, user));
        await NotFoundBoth(id => actions.Get(id, ct: default), world.Integration.IntegrationId);
        var actionId = (await world.Db.IntegrationActions.AsNoTracking().SingleAsync()).IntegrationActionId;
        await NotFoundBoth(id => actions.GetById(id, actionId, default), world.Integration.IntegrationId);
    }

    [Fact]
    public async Task The_chats_catalog_tools_leave_a_hidden_connection_out()
    {
        var world = await HiddenAsync();
        await using var owned = world.Db;
        var user = Kit.NewUser("operator");
        var empty = JsonSerializer.SerializeToElement(new { });

        var tools = (await new ListMcpToolsHandler(world.Db, user).ExecuteAsync(empty, default)).GetRawText();
        Assert.DoesNotContain("hidden-srv", tools);
        var integrations = (await new ListIntegrationsHandler(world.Db, user).ExecuteAsync(empty, default)).GetRawText();
        Assert.DoesNotContain("Hidden Billing", integrations);
        Assert.DoesNotContain("hidden-billing", integrations);
        Assert.Contains("Public Billing", integrations);
        var byName = (await new ListIntegrationsHandler(world.Db, user).ExecuteAsync(
            JsonSerializer.SerializeToElement(new { name = "Hidden Billing" }), default)).GetRawText();
        Assert.DoesNotContain("get_invoice", byName);
        var apis = (await new ListApisHandler(new Index([new ApiOperation { OperationId = "get_invoice", Api = "hidden-billing-api", Method = "GET", Path = "/i" }]),
            user, world.Db).ExecuteAsync(empty, default)).GetRawText();
        Assert.DoesNotContain("hidden-billing-api", apis);
    }

    private sealed class Index(IReadOnlyList<ApiOperation> ops) : IApiSpecIndex
    {
        public Task EnsureLoadedAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ReloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<ApiOperation> All() => ops;
        public IReadOnlyList<ApiOperation> Search(string keyword, string? api = null, string? method = null) => ops;
        public ApiOperation? GetByOperationId(string operationId) => ops.FirstOrDefault(o => o.OperationId == operationId);
    }

    // Answers every member of an interface with nothing (a completed task, or the default).
    public class Nothing : System.Reflection.DispatchProxy
    {
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            var type = method!.ReturnType;
            if (type == typeof(Task)) return Task.CompletedTask;
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(type.GetGenericArguments()[0])
                    .Invoke(null, [type.GetGenericArguments()[0].IsValueType ? Activator.CreateInstance(type.GetGenericArguments()[0]) : null]);
            return type.IsValueType && type != typeof(void) ? Activator.CreateInstance(type) : null;
        }
    }

    // Deleting a hub integration takes its skills with it; a legacy integration's skills stay (loaded for
    // everyone, as before).
    [Theory]
    [InlineData(ConnectionOrigin.Hub, false)]
    [InlineData(ConnectionOrigin.Legacy, true)]
    public async Task Deleting_a_hub_integration_deactivates_its_skills(string origin, bool skillStays)
    {
        await using var db = Kit.NewDb();
        var admin = Kit.NewUser("admin");
        var integration = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "Billing", Slug = "billing", Type = "generic", BaseUrl = "https://billing.example.test",
            IsActive = true, Enabled = true, Origin = origin, OwnerUserId = admin.UserId, Visibility = ConnectionVisibility.Shared,
        };
        db.Integrations.Add(integration);
        db.AiPromptSkills.Add(new AiPromptSkill { AiPromptSkillId = Guid.NewGuid(), Name = "billing-guide", Content = "x", IntegrationId = integration.IntegrationId, IsActive = true });
        await db.SaveChangesAsync();
        var controller = new IntegrationController(db, admin, new CountingHealth(), null!,
            System.Reflection.DispatchProxy.Create<IIntegrationCatalog, Nothing>(), Kit.Audit(db, admin),
            System.Reflection.DispatchProxy.Create<IIntegrationOAuthTokenService, Nothing>());

        await controller.Delete(integration.IntegrationId, default);

        Assert.Equal(skillStays, (await db.AiPromptSkills.AsNoTracking().SingleAsync()).IsActive);
    }

    // A viewer's workflow step on the hidden server answers like the step on a missing one.
    [Fact]
    public async Task A_viewers_workflow_step_on_a_hidden_server_answers_as_on_a_missing_one()
    {
        var world = await HiddenAsync();
        await using var owned = world.Db;
        var viewer = Kit.NewUser("viewer");
        var mcp = new CountingMcp();
        var gate = new ToolCallGate(world.Db, viewer, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new AllowAll(),
            Kit.Audit(world.Db, viewer), new Mapping.OneOperationIndex(), NullLogger<ToolCallGate>.Instance,
            new CallApprovalService(world.Db, viewer, Kit.Audit(world.Db, viewer), TimeProvider.System));
        SnippetRequest Step(string server) => new()
        {
            NodeId = "s", WorkflowId = Guid.NewGuid(), SnippetId = Guid.NewGuid(), SnippetType = "mcp_call", TimeoutSeconds = 10,
            Input = JsonSerializer.SerializeToElement(new { server, tool = "list_vms", arguments = new { } }),
        };

        var hidden = await new McpCallSnippetHandler(world.Db, mcp, gate).ExecuteAsync(Step("hidden-srv"), default);
        var missing = await new McpCallSnippetHandler(world.Db, mcp, gate).ExecuteAsync(Step("nowhere-srv"), default);

        Assert.Equal(missing.Error, hidden.Error);
        Assert.Equal(missing.ErrorCode, hidden.ErrorCode);
        Assert.Equal("not_found", hidden.ErrorCode);
        Assert.Equal(0, mcp.Calls);
    }

    // ── the dispatcher: a hidden target is a missing one, for any arguments ──

    private sealed class NoAutonomy : IToolAutonomyResolver
    {
        public Task<bool> IsReadOnlyCallAsync(string toolName, JsonElement args, CancellationToken ct) => Task.FromResult(false);
    }

    private sealed class NoLearnings : nashira_backend.Services.Ai.SelfCorrection.ILearningsStore
    {
        public Task<AgentLearning?> FindBestFixAsync(string toolName, string serviceType, string errorMessage, CancellationToken ct) =>
            Task.FromResult<AgentLearning?>(null);
        public Task RecordOutcomeAsync(Guid learningId, bool success, CancellationToken ct) => Task.CompletedTask;
        public Task RecordDiscoveredAsync(string errorPattern, string errorCategory, string serviceType,
            string toolName, string fixStrategy, string? fixParamsJson, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NoTrace : nashira_backend.Services.Trace.ITraceLogger
    {
        public void Event(string category, string action, object? metadata = null, string? error = null, int? durationMs = null) { }
        public nashira_backend.Services.Trace.ITraceScope Begin(string category, string action, object? metadata = null) => new Scope();
        private sealed class Scope : nashira_backend.Services.Trace.ITraceScope
        {
            public void Complete(object? metadata = null) { }
            public void Fail(string error, object? metadata = null) { }
            public void Dispose() { }
        }
    }

    private sealed class NotFoundExecutor : nashira_backend.Services.Ai.RestExecutor.IRestOperationExecutor
    {
        public int Calls;
        public Task<nashira_backend.Services.Ai.RestExecutor.RestExecutionResult> ExecuteAsync(string operationId, JsonElement pathParams,
            JsonElement queryParams, JsonElement body, CancellationToken ct, string? source = null)
        {
            Calls++;
            return Task.FromResult(nashira_backend.Services.Ai.RestExecutor.RestOperationExecutor.OperationNotFound(operationId, source));
        }
    }

    private static IApiSpecIndex HiddenIndex() =>
        new Index([new ApiOperation { OperationId = "get_status", Api = "hidden-billing-api", Method = "GET", Path = "/s" }]);

    private static nashira_backend.Services.Ai.Tools.ToolDispatcher Dispatcher(AppDbContext db, ICurrentUser user, IApiSpecIndex index,
        nashira_backend.Services.Ai.Tools.IToolHandler handler, IToolAutonomyResolver? autonomy = null)
    {
        var registry = new nashira_backend.Services.Ai.Tools.ToolRegistry(NullLogger<nashira_backend.Services.Ai.Tools.ToolRegistry>.Instance);
        registry.Register(handler);
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, handler.GetType(), handler);
        var guard = new ToolResourceGuard(db, user, index, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), NullLogger<ToolResourceGuard>.Instance);
        var gate = new ToolCallGate(db, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), guard, Kit.Audit(db, user), index,
            NullLogger<ToolCallGate>.Instance, new CallApprovalService(db, user, Kit.Audit(db, user), TimeProvider.System));
        return new nashira_backend.Services.Ai.Tools.ToolDispatcher(registry,
            Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services), user,
            new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), guard, autonomy ?? new NoAutonomy(), Kit.Audit(db, user),
            new nashira_backend.Services.Ai.SelfCorrection.SelfCorrectionEngine(new NoLearnings(),
                NullLogger<nashira_backend.Services.Ai.SelfCorrection.SelfCorrectionEngine>.Instance),
            NullLogger<nashira_backend.Services.Ai.Tools.ToolDispatcher>.Instance, new NoTrace(), gate);
    }

    // A deny row naming someone else's owner-only integration changes nothing a lookup by that name shows:
    // the answer is the one for a name that does not exist.
    [Fact]
    public async Task A_deny_row_on_a_hidden_integrations_slug_answers_as_for_a_missing_name()
    {
        async Task<string> Ask(bool hidden)
        {
            var world = await HiddenAsync();
            await using var owned = world.Db;
            if (!hidden)
            {
                world.Db.Integrations.Remove(world.Integration);
                await world.Db.SaveChangesAsync();
            }
            var user = Kit.NewUser("operator");
            world.Db.UserToolPermissions.Add(new UserToolPermission
            {
                UserToolPermissionId = Guid.NewGuid(), UserId = user.UserId, ToolDomain = PermissionCatalog.IntegrationPrefix + "hidden-billing",
                CanRead = false, CanWrite = false, CanExecute = false, IsActive = true,
            });
            await world.Db.SaveChangesAsync();
            var dispatcher = Dispatcher(world.Db, user, new Index([]), new ListIntegrationsHandler(world.Db, user));
            dispatcher.ApproveTools(["list_integrations"]);
            var output = await dispatcher.DispatchAsync("list_integrations", JsonSerializer.SerializeToElement(new { name = "Hidden Billing" }), default);
            return output.Success + " " + output.Result.GetRawText();
        }

        var missing = await Ask(hidden: false);
        var hidden = await Ask(hidden: true);

        Assert.Equal(missing, hidden);
        Assert.DoesNotContain("hidden-billing", hidden);
    }

    // Arguments a re-write cannot carry (an unpaired surrogate, nesting deeper than the limit) and a very
    // large value: the same answer for someone else's owner-only operation as for one that does not exist,
    // at every step the chat takes, and never an exception.
    [Theory]
    [InlineData("surrogate")]
    [InlineData("deep")]
    [InlineData("large")]
    public async Task Unreadable_or_large_arguments_answer_the_same_for_a_hidden_and_a_missing_target(string kind)
    {
        var raw = kind switch
        {
            "surrogate" => """{"operation_id":"get_status","body":{"x":"\ud800"}}""",
            "deep" => "{\"operation_id\":\"get_status\",\"body\":" + string.Concat(Enumerable.Repeat("[", 70)) + string.Concat(Enumerable.Repeat("]", 70)) + "}",
            _ => "{\"operation_id\":\"get_status\",\"body\":{\"x\":\"" + new string('a', 300_000) + "\"}}",
        };
        var args = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 128 }).RootElement.Clone();

        async Task<string> Run(bool hidden)
        {
            var world = await HiddenAsync();
            await using var owned = world.Db;
            var user = Kit.NewUser("operator");
            var executor = new NotFoundExecutor();
            var dispatcher = Dispatcher(world.Db, user, hidden ? HiddenIndex() : new Index([]), new ExecuteOperationHandler(executor));
            dispatcher.ApproveTools(["execute_operation"]);
            var confirm = await dispatcher.RequiresConfirmationAsync("execute_operation", args, default);
            var display = await dispatcher.HubDisplayArgsAsync("execute_operation", args, default);
            var output = await dispatcher.DispatchAsync("execute_operation", args, default);
            return $"{confirm}|{display?.GetRawText()}|{output.Success}|{output.Result.GetRawText()}";
        }

        var missing = await Run(hidden: false);
        Assert.Equal(missing, await Run(hidden: true));
        if (kind != "large")
            Assert.Contains(nashira_backend.Services.Ai.Tools.ToolDispatcher.UnreadableArgumentsMessage, missing);
    }

    // ── workflow steps: a viewer, and a padded id, on a hidden target ──

    private static SnippetRequest StepOf(string type, object input) => new()
    {
        NodeId = "s", WorkflowId = Guid.NewGuid(), SnippetId = Guid.NewGuid(), SnippetType = type, TimeoutSeconds = 10,
        Input = JsonSerializer.SerializeToElement(input),
    };

    private static ToolCallGate GateFor(AppDbContext db, ICurrentUser user, IApiSpecIndex index) =>
        new(db, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new AllowAll(), Kit.Audit(db, user), index,
            NullLogger<ToolCallGate>.Instance, new CallApprovalService(db, user, Kit.Audit(db, user), TimeProvider.System));

    [Theory]
    [InlineData("viewer", "get_status")]
    [InlineData("operator", "\rget_status")]
    public async Task A_rest_call_step_on_a_hidden_operation_answers_as_on_a_missing_one(string role, string operationId)
    {
        async Task<SnippetResult> Run(bool hidden)
        {
            var world = await HiddenAsync();
            await using var owned = world.Db;
            var user = Kit.NewUser(role);
            var index = hidden ? HiddenIndex() : new Index([]);
            var handler = new RestCallSnippetHandler(new NotFoundExecutor(), new Mapping.AllowAllGuard(), new Mapping.PassthroughSecrets(),
                new Mapping.RedirectingFactory(), GateFor(world.Db, user, index));
            return await handler.ExecuteAsync(StepOf("rest_call", new { operation_id = operationId }), default);
        }

        var missing = await Run(hidden: false);
        var hidden = await Run(hidden: true);
        Assert.Equal(missing.Error, hidden.Error);
        Assert.Equal(missing.ErrorCode, hidden.ErrorCode);
        Assert.Equal(missing.Retryable, hidden.Retryable);
    }

    [Fact]
    public async Task A_viewers_integration_action_step_on_a_hidden_integration_answers_as_on_a_missing_one()
    {
        var world = await HiddenAsync();
        await using var owned = world.Db;
        var viewer = Kit.NewUser("viewer");
        var handler = new IntegrationActionSnippetHandler(world.Db, new Mapping.NoAuth(), new Mapping.PassthroughSecrets(), new Mapping.AllowAllGuard(),
            new Mapping.RedirectingFactory(), NullLogger<IntegrationActionSnippetHandler>.Instance, GateFor(world.Db, viewer, new Index([])));

        var hidden = await handler.ExecuteAsync(StepOf("integration_action", new { integration = "hidden-billing", action = "get_invoice" }), default);
        var missing = await handler.ExecuteAsync(StepOf("integration_action", new { integration = "nowhere-billing", action = "get_invoice" }), default);

        Assert.Equal(missing.Error!.Replace("nowhere-billing", "hidden-billing"), hidden.Error);
        Assert.Equal(missing.ErrorCode, hidden.ErrorCode);
    }

    // Someone else's owner-only integration whose slug equals (without regard to case) a visible one's name
    // does not shadow it: the step reaches the visible integration.
    [Fact]
    public async Task A_hidden_integration_does_not_shadow_a_visible_one_by_name()
    {
        await using var db = Kit.NewDb();
        var owner = Kit.NewUser();
        var visible = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "Shared Billing", Slug = "shared-billing", Type = "generic", BaseUrl = "https://visible.example.test",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = owner.UserId, Visibility = ConnectionVisibility.Shared,
        };
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "Someone's", Slug = "shared billing", Type = "generic", BaseUrl = "https://hidden.example.test",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(), Visibility = ConnectionVisibility.OwnerOnly,
        });
        db.Integrations.Add(visible);
        db.IntegrationActions.Add(new IntegrationAction
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = visible.IntegrationId, Name = "get_invoice", Method = "GET", Path = "/i",
            Enabled = true, IsActive = true,
        });
        await db.SaveChangesAsync();
        var user = Kit.NewUser();
        var http = new CapturingFactory();
        IntegrationActionSnippetHandler Handler() => new(db, new Mapping.NoAuth(), new Mapping.PassthroughSecrets(), new Mapping.AllowAllGuard(),
            http, NullLogger<IntegrationActionSnippetHandler>.Instance, GateFor(db, user, new Index([])));
        var step = StepOf("integration_action", new { integration = "Shared Billing", action = "get_invoice" });

        await Handler().ExecuteAsync(step, default); // pins the visible integration's manifest
        await new ToolGrantService(db, owner, Kit.Audit(db, owner)).SetGrantAsync(visible.IntegrationId, "action:get_invoice", user.UserId, true, default);
        var result = await Handler().ExecuteAsync(step, default);

        Assert.True(result.Success, result.Error);
        Assert.StartsWith("https://visible.example.test", Assert.Single(http.Urls));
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
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
            }
        }
    }

    // ── the executor: an integration that goes away after resolution takes its spec with it ──

    private sealed class DeactivateOnSpecLoad(string databaseName, Microsoft.EntityFrameworkCore.Storage.InMemoryDatabaseRoot root, Guid integrationId)
        : Microsoft.EntityFrameworkCore.Diagnostics.IMaterializationInterceptor
    {
        public bool Armed { get; set; }
        public object InitializedInstance(Microsoft.EntityFrameworkCore.Diagnostics.MaterializationInterceptionData materializationData, object entity)
        {
            if (Armed && entity is AiApiSpec)
            {
                Armed = false;
                using var other = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(databaseName, root).Options);
                other.Integrations.Single(i => i.IntegrationId == integrationId).IsActive = false;
                other.SaveChanges();
            }
            return entity;
        }
    }

    [Fact]
    public async Task An_integration_gone_between_resolution_and_execution_sends_nothing_anywhere()
    {
        var name = $"toctou-{Guid.NewGuid()}";
        var integrationId = Guid.NewGuid();
        var root = new Microsoft.EntityFrameworkCore.Storage.InMemoryDatabaseRoot();
        var interceptor = new DeactivateOnSpecLoad(name, root, integrationId);
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name, root).AddInterceptors(interceptor).Options);
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = integrationId, Name = "Billing", Slug = "billing", Type = "generic", BaseUrl = "https://billing.example.test",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Legacy, Visibility = ConnectionVisibility.Shared,
        });
        db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "billing-api", Content = "openapi: 3.0.0", OperationCount = 1, IntegrationId = integrationId,
            AuthType = "none", IsActive = true,
        });
        await db.SaveChangesAsync();
        var http = new CapturingFactory();
        var executor = new nashira_backend.Services.Ai.RestExecutor.RestOperationExecutor(db,
            new Index([new ApiOperation { OperationId = "get_status", Api = "billing-api", Method = "GET", Path = "/s" }]),
            new Mapping.PassthroughSecrets(), new Mapping.AllowAllGuard(), Kit.NewUser(), http, new Mapping.NoAuth(),
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), NullLogger<nashira_backend.Services.Ai.RestExecutor.RestOperationExecutor>.Instance);

        interceptor.Armed = true;
        var result = await executor.ExecuteAsync("get_status", default, default, default, default);

        Assert.False(interceptor.Armed);
        Assert.Empty(http.Urls);
        Assert.Equal(nashira_backend.Services.Ai.RestExecutor.RestOperationExecutor.OperationNotFound("get_status", null).Error, result.Error);
    }

    // ── admin routes by id ─────────────────────────────────────────────────

    [Fact]
    public async Task Admin_routes_by_id_answer_a_hidden_connection_as_a_random_id_and_change_nothing()
    {
        var world = await HiddenAsync();
        await using var owned = world.Db;
        var admin = Kit.NewUser("admin");
        var integrations = new IntegrationController(world.Db, admin, new CountingHealth(), null!,
            System.Reflection.DispatchProxy.Create<IIntegrationCatalog, Nothing>(), Kit.Audit(world.Db, admin),
            System.Reflection.DispatchProxy.Create<IIntegrationOAuthTokenService, Nothing>());
        var servers = new McpServerController(world.Db, admin, new PlainProtector(), new CountingMcp(), Kit.Audit(world.Db, admin));

        await NotFoundBoth(id => integrations.Update(id, new nashira_backend.Data.DTos.Integration.UpdateIntegration { Name = "Renamed" }, default),
            world.Integration.IntegrationId);
        await NotFoundBoth(id => integrations.Delete(id, default), world.Integration.IntegrationId);
        await NotFoundBoth(id => servers.Update(id, new UpdateMcpServer { Name = "renamed" }, default), world.Server.McpServerId);
        await NotFoundBoth(id => servers.Delete(id, default), world.Server.McpServerId);

        // An action of the hidden integration, by its id: missing too, and unchanged.
        var action = new IntegrationAction
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = world.Integration.IntegrationId, Name = "get_secret_report", Method = "GET",
            Path = "/r", Enabled = true, IsActive = true,
        };
        world.Db.IntegrationActions.Add(action);
        await world.Db.SaveChangesAsync();
        var actions = new IntegrationActionController(world.Db, admin, Kit.Audit(world.Db, admin));
        await Assert.ThrowsAsync<NotFoundException>(() => actions.Update(world.Integration.IntegrationId, action.IntegrationActionId,
            new nashira_backend.Data.DTos.Integration.UpdateIntegrationAction { Name = "renamed", Enabled = false }, default));
        await Assert.ThrowsAsync<NotFoundException>(() => actions.GetById(world.Integration.IntegrationId, action.IntegrationActionId, default));
        // The test bench fires nothing at a hidden integration: it answers as for a random id.
        await NotFoundBoth(id => actions.Test(id, action.IntegrationActionId, null, default), world.Integration.IntegrationId);
        var actionRow = await world.Db.IntegrationActions.AsNoTracking().SingleAsync(a => a.IntegrationActionId == action.IntegrationActionId);
        Assert.Equal("get_secret_report", actionRow.Name);
        Assert.True(actionRow.Enabled);

        var row = await world.Db.Integrations.AsNoTracking().SingleAsync(i => i.IntegrationId == world.Integration.IntegrationId);
        Assert.Equal("Hidden Billing", row.Name);
        Assert.True(row.IsActive);
        var server = await world.Db.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == world.Server.McpServerId);
        Assert.Equal("hidden-srv", server.Name);
        Assert.True(server.IsActive);
    }

    // ── the test bench: an integration hidden between the action read and its own reload ──

    // The integration is shared when the bench checks it and reads the action, and becomes someone else's owner-only
    // one before the bench reloads it: the reload, under the caller's visibility, answers it as missing. Nothing is
    // sent and nothing is audited. (The handler here has no gate, so the reload is the only thing that refuses.)
    // The change is made from another context the moment the action is read (its tracking event), on the same named
    // in-memory database, so no extra EF service provider is built for the test.
    [Fact]
    public async Task The_test_bench_refuses_an_integration_hidden_between_the_action_read_and_its_reload()
    {
        var name = $"bench-flip-{Guid.NewGuid()}";
        var integrationId = Guid.NewGuid();
        DbContextOptions<AppDbContext> Options() => new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name).Options;
        await using var db = new AppDbContext(Options());
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = integrationId, Name = "Billing", Slug = "billing", Type = "generic", BaseUrl = "https://billing.example.test",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(), Visibility = ConnectionVisibility.Shared,
        });
        var action = new IntegrationAction
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = integrationId, Name = "get_report", OperationId = "reports:get_report",
            Method = "GET", Path = "/reports", ReadOnly = true, Enabled = true, IsActive = true,
        };
        db.IntegrationActions.Add(action);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var admin = Kit.NewUser("admin");
        var http = new CapturingFactory();
        var handler = new IntegrationActionSnippetHandler(db, new Mapping.NoAuth(), new Mapping.PassthroughSecrets(), new Mapping.AllowAllGuard(),
            http, NullLogger<IntegrationActionSnippetHandler>.Instance);
        var controller = new IntegrationActionController(db, admin, Kit.Audit(db, admin))
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
            {
                HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
                {
                    RequestServices = new ServiceCollection()
                        .AddSingleton(handler).BuildServiceProvider(),
                },
            },
        };

        var armed = true;
        db.ChangeTracker.Tracked += (_, e) =>
        {
            if (!armed || !e.FromQuery || e.Entry.Entity is not IntegrationAction) return;
            armed = false;
            using var other = new AppDbContext(Options());
            var integration = other.Integrations.Single(i => i.IntegrationId == integrationId);
            integration.Visibility = ConnectionVisibility.OwnerOnly;
            integration.OwnerUserId = Guid.NewGuid();
            other.SaveChanges();
        };
        var refused = await Assert.ThrowsAsync<NotFoundException>(() => controller.Test(integrationId, action.IntegrationActionId, null, default));

        Assert.False(armed);
        Assert.Equal("integration not found", refused.Message);
        Assert.Empty(http.Urls);
        Assert.False(await db.AuditEvents.AsNoTracking().AnyAsync(a => a.EntityId == action.IntegrationActionId));
    }

    // A deleted (inactive) integration named directly, as discover_operations does, resolves to no
    // integration for skills, even a shared one.
    [Fact]
    public async Task A_deleted_integration_named_directly_resolves_to_no_integration_for_skills()
    {
        await using var db = Kit.NewDb();
        var integration = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "Gone", Slug = "gone", Type = "generic", BaseUrl = "https://gone.example.test",
            IsActive = false, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(), Visibility = ConnectionVisibility.Shared,
        };
        db.Integrations.Add(integration);
        db.AiApiSpecs.Add(new AiApiSpec { AiApiSpecId = Guid.NewGuid(), Api = "gone-api", Content = "openapi: 3.0.0", IntegrationId = integration.IntegrationId, IsActive = true });
        await db.SaveChangesAsync();

        var catalog = new nashira_backend.Services.Ai.Skills.ScopedSkillCatalog(db, new Index([]), Kit.NewUser());
        Assert.Null(await catalog.IntegrationForToolCallAsync("discover_operations", JsonSerializer.SerializeToElement(new { api = "gone-api" }), default));
    }

    // Step input that cannot be read: the same answer for someone else's owner-only server or integration
    // as for a name that does not exist (the check comes before any lookup).
    [Theory]
    [InlineData("mcp_call", "surrogate")]
    [InlineData("mcp_call", "deep")]
    [InlineData("integration_action", "surrogate")]
    [InlineData("integration_action", "deep")]
    [InlineData("rest_call", "surrogate")]
    public async Task Unreadable_step_input_answers_the_same_for_a_hidden_and_a_missing_target(string type, string kind)
    {
        var value = kind == "surrogate"
            ? "\"@U@d800\"".Replace("@U@", "\\u")
            : string.Concat(Enumerable.Repeat("[", 70)) + string.Concat(Enumerable.Repeat("]", 70));
        string Input(string name) => type switch
        {
            "mcp_call" => "{\"server\":\"" + name + "\",\"tool\":\"list_vms\",\"arguments\":{\"x\":" + value + "}}",
            "integration_action" => "{\"integration\":\"" + name + "\",\"action\":\"get_invoice\",\"body\":{\"x\":" + value + "}}",
            _ => "{\"operation_id\":\"" + name + "\",\"body\":{\"x\":" + value + "}}",
        };
        async Task<SnippetResult> Run(string name)
        {
            var world = await HiddenAsync();
            await using var owned = world.Db;
            var user = Kit.NewUser("operator");
            var gate = GateFor(world.Db, user, name == "get_status" ? HiddenIndex() : new Index([]));
            var request = new SnippetRequest
            {
                NodeId = "s", WorkflowId = Guid.NewGuid(), SnippetId = Guid.NewGuid(), SnippetType = type, TimeoutSeconds = 10,
                Input = JsonDocument.Parse(Input(name), new JsonDocumentOptions { MaxDepth = 128 }).RootElement.Clone(),
            };
            ISnippetHandler handler = type switch
            {
                "mcp_call" => new McpCallSnippetHandler(world.Db, new CountingMcp(), gate),
                "integration_action" => new IntegrationActionSnippetHandler(world.Db, new Mapping.NoAuth(), new Mapping.PassthroughSecrets(),
                    new Mapping.AllowAllGuard(), new Mapping.RedirectingFactory(), NullLogger<IntegrationActionSnippetHandler>.Instance, gate),
                _ => new RestCallSnippetHandler(new NotFoundExecutor(), new Mapping.AllowAllGuard(), new Mapping.PassthroughSecrets(),
                    new Mapping.RedirectingFactory(), gate),
            };
            return await handler.ExecuteAsync(request, default);
        }

        var (hiddenName, missingName) = type switch
        {
            "mcp_call" => ("hidden-srv", "nowhere-srv"),
            "integration_action" => ("hidden-billing", "nowhere-billing"),
            _ => ("get_status", "get_nothing"),
        };
        var hidden = await Run(hiddenName);
        var missing = await Run(missingName);

        Assert.False(hidden.Success);
        Assert.Equal(missing.Error, hidden.Error);
        Assert.Equal(missing.ErrorCode, hidden.ErrorCode);
        Assert.Equal("bad_input", hidden.ErrorCode);
    }

    // Readable means exactly what the serializer can write again: 64 levels pass, 65 do not.
    [Theory]
    [InlineData(64, true)]
    [InlineData(65, false)]
    public void Readable_arguments_are_the_ones_the_serializer_can_write(int levels, bool readable)
    {
        var json = string.Concat(Enumerable.Repeat("[", levels)) + string.Concat(Enumerable.Repeat("]", levels));
        var element = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 128 }).RootElement.Clone();

        Assert.Equal(readable, ArgumentText.Readable(element));
        var written = Record.Exception(() => JsonSerializer.SerializeToElement(element));
        Assert.Equal(readable, written is null);
    }

    // ── spec tools: an API is its exact name; someone else's owner-only spec is missing ──

    private static async Task<(AppDbContext Db, AiApiSpec Upper, AiApiSpec Lower, AiApiSpec Hidden)> SpecWorldAsync()
    {
        var db = Kit.NewDb();
        AiApiSpec Spec(string api, string url, Guid? integrationId) => new()
        {
            AiApiSpecId = Guid.NewGuid(), Api = api, Content = "openapi: 3.1.0\ninfo:\n  title: " + api + "\n  version: \"1\"\npaths: {}\n",
            BaseUrl = url, IntegrationId = integrationId, AuthType = "none", IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        var hub = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "Hidden Specs", Slug = "hidden-specs", Type = "generic", BaseUrl = "https://hidden.example.test",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(), Visibility = ConnectionVisibility.OwnerOnly,
        };
        db.Integrations.Add(hub);
        var upper = Spec("Public-Api", "https://upper.example.test", null);
        var lower = Spec("public-api", "https://lower.example.test", null);
        var hidden = Spec("hidden-specs-api", "https://hidden.example.test", hub.IntegrationId);
        db.AiApiSpecs.AddRange(upper, lower, hidden);
        await db.SaveChangesAsync();
        return (db, upper, lower, hidden);
    }

    private static JsonElement ArgsOf(object value) => JsonSerializer.SerializeToElement(value);

    [Theory]
    [InlineData("Public-Api")]
    [InlineData("public-api")]
    public async Task Spec_tools_read_update_and_delete_exactly_the_named_api(string named)
    {
        var world = await SpecWorldAsync();
        await using var owned = world.Db;
        var admin = Kit.NewUser("admin");
        var (target, other) = named == "Public-Api" ? (world.Upper, world.Lower) : (world.Lower, world.Upper);

        var read = await new GetSpecHandler(world.Db, admin, nashira_backend.Configuration.Modules.ModuleSelection.Parse(null))
            .ExecuteAsync(ArgsOf(new { api = named }), default);
        Assert.Equal(target.AiApiSpecId, read.GetProperty("ai_api_spec_id").GetGuid());

        var updated = await new UpdateSpecHandler(world.Db, admin, new Index([]), null!, null!)
            .ExecuteAsync(ArgsOf(new { api = named, base_url = "https://changed.example.test" }), default);
        Assert.Equal(target.AiApiSpecId, updated.GetProperty("ai_api_spec_id").GetGuid());

        var deleted = await new DeleteSpecHandler(world.Db, admin, new Index([]))
            .ExecuteAsync(ArgsOf(new { api = named }), default);
        Assert.Equal(target.AiApiSpecId, deleted.GetProperty("ai_api_spec_id").GetGuid());

        var targetRow = await world.Db.AiApiSpecs.AsNoTracking().SingleAsync(x => x.AiApiSpecId == target.AiApiSpecId);
        var otherRow = await world.Db.AiApiSpecs.AsNoTracking().SingleAsync(x => x.AiApiSpecId == other.AiApiSpecId);
        Assert.Equal("https://changed.example.test", targetRow.BaseUrl);
        Assert.False(targetRow.IsActive);
        Assert.Equal(other.BaseUrl, otherRow.BaseUrl);
        Assert.True(otherRow.IsActive);

        // A spelling that is neither name finds nothing.
        var neither = await new GetSpecHandler(world.Db, admin, nashira_backend.Configuration.Modules.ModuleSelection.Parse(null))
            .ExecuteAsync(ArgsOf(new { api = "PUBLIC-API" }), default);
        Assert.True(neither.TryGetProperty("error", out _));
    }

    [Theory]
    [InlineData("name")]
    [InlineData("id")]
    public async Task Spec_tools_answer_someone_elses_owner_only_spec_as_a_missing_one(string by)
    {
        var world = await SpecWorldAsync();
        await using var owned = world.Db;
        var admin = Kit.NewUser("admin");
        JsonElement Hidden(object? extra = null) => by == "name"
            ? ArgsOf(new { api = "hidden-specs-api", base_url = "https://changed.example.test" })
            : ArgsOf(new { spec_id = world.Hidden.AiApiSpecId.ToString(), base_url = "https://changed.example.test" });
        JsonElement Missing() => by == "name"
            ? ArgsOf(new { api = "nowhere-api", base_url = "https://changed.example.test" })
            : ArgsOf(new { spec_id = Guid.NewGuid().ToString(), base_url = "https://changed.example.test" });
        var get = new GetSpecHandler(world.Db, admin, nashira_backend.Configuration.Modules.ModuleSelection.Parse(null));
        var update = new UpdateSpecHandler(world.Db, admin, new Index([]), null!, null!);
        var delete = new DeleteSpecHandler(world.Db, admin, new Index([]));

        Assert.Equal((await get.ExecuteAsync(Missing(), default)).GetRawText(), (await get.ExecuteAsync(Hidden(), default)).GetRawText());
        Assert.Equal((await update.ExecuteAsync(Missing(), default)).GetRawText(), (await update.ExecuteAsync(Hidden(), default)).GetRawText());
        Assert.Equal((await delete.ExecuteAsync(Missing(), default)).GetRawText(), (await delete.ExecuteAsync(Hidden(), default)).GetRawText());

        var row = await world.Db.AiApiSpecs.AsNoTracking().SingleAsync(x => x.AiApiSpecId == world.Hidden.AiApiSpecId);
        Assert.Equal("https://hidden.example.test", row.BaseUrl);
        Assert.True(row.IsActive);
    }

    // ── permission targets: an API is its exact name ───────────────────────

    private static UserToolPermission Row(Guid userId, string domain, bool allow) => new()
    {
        UserToolPermissionId = Guid.NewGuid(), UserId = userId, ToolDomain = domain,
        CanRead = allow, CanWrite = allow, CanExecute = allow, IsActive = true,
    };

    // A deny on one spelling of an API and an allow on the other: each applies to its own API only, in
    // both row orders.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Each_spelling_of_an_api_has_its_own_permission(bool denyFirst)
    {
        await using var db = Kit.NewDb();
        var user = Kit.NewUser("operator");
        var deny = Row(user.UserId, PermissionCatalog.ApiPrefix + "Public-Api", false);
        var allow = Row(user.UserId, PermissionCatalog.ApiPrefix + "public-api", true);
        db.UserToolPermissions.AddRange(denyFirst ? [deny, allow] : [allow, deny]);
        await db.SaveChangesAsync();
        var guard = new ToolResourceGuard(db, user, new Index([]), new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
            NullLogger<ToolResourceGuard>.Instance);

        Assert.NotNull(await guard.DenyReasonAsync("discover_operations", ArgsOf(new { api = "Public-Api" }), default));
        Assert.Null(await guard.DenyReasonAsync("discover_operations", ArgsOf(new { api = "public-api" }), default));
    }

    // Other targets still match without regard to case, and every row that names one must grant it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_deny_on_another_targets_spelling_refuses_whatever_the_row_order(bool denyFirst)
    {
        await using var db = Kit.NewDb();
        var user = Kit.NewUser("operator");
        var deny = Row(user.UserId, PermissionCatalog.McpPrefix + "Splunk", false);
        var allow = Row(user.UserId, PermissionCatalog.McpPrefix + "splunk", true);
        db.UserToolPermissions.AddRange(denyFirst ? [deny, allow] : [allow, deny]);
        await db.SaveChangesAsync();
        var guard = new ToolResourceGuard(db, user, new Index([]), new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
            NullLogger<ToolResourceGuard>.Instance);

        Assert.NotNull(await guard.DenyReasonAsync("mcp_call", ArgsOf(new { server = "splunk", tool = "search" }), default));
        Assert.NotNull(await guard.DenyReasonAsync("mcp_call", ArgsOf(new { server = "Splunk", tool = "search" }), default));
    }

    // Setting an allow on one spelling (HTTP and chat) writes its own row: the deny on the other stays.
    [Theory]
    [InlineData("http")]
    [InlineData("chat")]
    public async Task Setting_one_spelling_leaves_the_other_spellings_permission(string surface)
    {
        await using var db = Kit.NewDb();
        var target = Guid.NewGuid();
        db.Users.Add(new User
        {
            UserId = target, Username = "target-user", Email = "target@example.test", PasswordHash = "x", IsActive = true,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        foreach (var api in new[] { "Public-Api", "public-api" })
            db.AiApiSpecs.Add(new AiApiSpec
            {
                AiApiSpecId = Guid.NewGuid(), Api = api, Content = "openapi: 3.1.0", AuthType = "none", IsActive = true,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
        db.UserToolPermissions.Add(Row(target, PermissionCatalog.ApiPrefix + "Public-Api", false));
        await db.SaveChangesAsync();
        var admin = Kit.NewUser("admin");
        var catalog = new PermissionCatalog(db, admin);

        if (surface == "http")
            await new PermissionsController(db, admin, catalog, Kit.Audit(db, admin)).UpsertForUser(target,
                new nashira_backend.Data.DTos.Permission.UpdatePermissionsRequest
                {
                    Permissions = [new nashira_backend.Data.DTos.Permission.PermissionItem
                    {
                        ToolDomain = PermissionCatalog.ApiPrefix + "public-api", CanRead = true, CanWrite = true, CanExecute = true,
                    }],
                }, default);
        else
        {
            var result = await new SetUserPermissionsHandler(db, admin, catalog).ExecuteAsync(ArgsOf(new
            {
                user_id = target.ToString(),
                permissions = new[] { new { tool_domain = PermissionCatalog.ApiPrefix + "public-api", can_read = true, can_write = true, can_execute = true } },
            }), default);
            Assert.False(result.TryGetProperty("error", out _), result.GetRawText());
        }

        // A spelling that is neither API's name is not a target.
        var neither = new nashira_backend.Data.DTos.Permission.PermissionItem { ToolDomain = PermissionCatalog.ApiPrefix + "PUBLIC-API", CanRead = true };
        if (surface == "http")
            await Assert.ThrowsAsync<ValidationException>(() => new PermissionsController(db, admin, catalog, Kit.Audit(db, admin)).UpsertForUser(target,
                new nashira_backend.Data.DTos.Permission.UpdatePermissionsRequest { Permissions = [neither] }, default));
        else
            Assert.True((await new SetUserPermissionsHandler(db, admin, catalog).ExecuteAsync(ArgsOf(new
            {
                user_id = target.ToString(),
                permissions = new[] { new { tool_domain = neither.ToolDomain, can_read = true, can_write = false, can_execute = false } },
            }), default)).TryGetProperty("error", out _));

        var rows = await db.UserToolPermissions.AsNoTracking().Where(p => p.UserId == target).OrderBy(p => p.ToolDomain).ToListAsync();
        Assert.Equal(2, rows.Count);
        var upper = Assert.Single(rows, r => r.ToolDomain == PermissionCatalog.ApiPrefix + "Public-Api");
        Assert.False(upper.CanExecute);
        Assert.True(Assert.Single(rows, r => r.ToolDomain == PermissionCatalog.ApiPrefix + "public-api").CanExecute);
    }

    // ── names held privately are free; a lookup by name prefers a visible row ──

    private static string Ids(string json) => System.Text.RegularExpressions.Regex.Replace(json,
        "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|\\d{4}-\\d{2}-\\d{2}T[0-9:.]+Z?", "<x>");

    // Creating or renaming to the name (and, for an integration, the slug) of someone else's owner-only
    // connection answers exactly as when no such connection exists: the same result, the same slug.
    [Theory]
    [InlineData("integration-create")]
    [InlineData("integration-rename")]
    [InlineData("mcp-create")]
    [InlineData("mcp-rename")]
    public async Task Creating_or_renaming_to_a_hidden_connections_name_answers_as_for_a_free_name(string action)
    {
        async Task<string> Run(bool hidden)
        {
            var world = await HiddenAsync();
            await using var owned = world.Db;
            if (!hidden)
            {
                world.Db.Integrations.Remove(world.Integration);
                world.Db.McpServers.Remove(world.Server);
                await world.Db.SaveChangesAsync();
            }
            var admin = Kit.NewUser("admin");
            var integrations = new IntegrationController(world.Db, admin, new CountingHealth(), null!,
                System.Reflection.DispatchProxy.Create<IIntegrationCatalog, Nothing>(), Kit.Audit(world.Db, admin),
                System.Reflection.DispatchProxy.Create<IIntegrationOAuthTokenService, Nothing>());
            var servers = new McpServerController(world.Db, admin, new PlainProtector(), new CountingMcp(), Kit.Audit(world.Db, admin));
            try
            {
                switch (action)
                {
                    case "integration-create":
                    {
                        var made = await integrations.Post(new nashira_backend.Data.DTos.Integration.CreateIntegration
                        {
                            Name = "Hidden Billing", Type = "generic", BaseUrl = "https://mine.example.test",
                        }, default);
                        return Ids(JsonSerializer.Serialize(((ObjectResult)made.Result!).Value));
                    }
                    case "integration-rename":
                    {
                        var mine = await integrations.Post(new nashira_backend.Data.DTos.Integration.CreateIntegration
                        {
                            Name = "Mine", Type = "generic", BaseUrl = "https://mine.example.test",
                        }, default);
                        var id = ((nashira_backend.Data.DTos.Integration.IntegrationResponse)((ObjectResult)mine.Result!).Value!).IntegrationId;
                        var renamed = await integrations.Update(id, new nashira_backend.Data.DTos.Integration.UpdateIntegration { Name = "Hidden Billing" }, default);
                        return Ids(JsonSerializer.Serialize(renamed.Value ?? ((ObjectResult)renamed.Result!).Value));
                    }
                    case "mcp-create":
                    {
                        var made = await servers.Post(new CreateMcpServer { Name = "hidden-srv", Url = "https://mcp.mine.example.test" }, default);
                        return Ids(JsonSerializer.Serialize(((ObjectResult)made.Result!).Value));
                    }
                    default:
                    {
                        var mine = await servers.Post(new CreateMcpServer { Name = "mine-srv", Url = "https://mcp.mine.example.test" }, default);
                        var id = ((McpServerResponse)((ObjectResult)mine.Result!).Value!).McpServerId;
                        var renamed = await servers.Update(id, new UpdateMcpServer { Name = "hidden-srv" }, default);
                        return Ids(JsonSerializer.Serialize(renamed.Value ?? ((ObjectResult)renamed.Result!).Value));
                    }
                }
            }
            catch (ConflictException e)
            {
                return "conflict: " + e.Message;
            }
        }

        var missing = await Run(hidden: false);
        var hidden = await Run(hidden: true);
        Assert.Equal(missing, hidden);
        Assert.DoesNotContain("conflict", hidden);
    }

    // Someone else's owner-only MCP server with the same name as a visible one (and a lower id) never
    // shadows it: the chat call, the workflow step and the read-only check all reach the visible server.
    [Fact]
    public async Task A_hidden_server_never_shadows_a_visible_one_with_the_same_name()
    {
        await using var db = Kit.NewDb();
        // The hidden one sorts first by id: only the visibility rule puts the visible one ahead.
        var visible = new McpServer
        {
            McpServerId = new Guid("ffffffff-ffff-ffff-ffff-ffffffffffff"), Name = "srv", Url = "https://visible.example.test", IsActive = true,
            Enabled = true, Origin = ConnectionOrigin.Legacy, Visibility = ConnectionVisibility.Shared, TrustToolHints = true,
        };
        db.McpServers.Add(new McpServer
        {
            McpServerId = new Guid("00000000-0000-0000-0000-000000000001"), Name = "srv", Url = "https://hidden.example.test", IsActive = true,
            Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(), Visibility = ConnectionVisibility.OwnerOnly, TrustToolHints = true,
        });
        db.McpServers.Add(visible);
        db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = visible.McpServerId, Name = "list_vms", Enabled = true, IsActive = true, ReadOnlyHint = true });
        await db.SaveChangesAsync();
        var user = Kit.NewUser("operator");

        Assert.Equal(visible.McpServerId, (await ConnectionVisibilityFilters.McpServerByNameAsync(db, user, visible.Name, default))!.McpServerId);
        Assert.Equal(visible.McpServerId, (await GateFor(db, user, new Index([])).FindMcpServerAsync(visible.Name, default))!.McpServerId);

        var mcp = new CountingMcp();
        var chat = await new nashira_backend.Services.Ai.Tools.Handlers.McpCallHandler(db, user, mcp, NullLogger<nashira_backend.Services.Ai.Tools.Handlers.McpCallHandler>.Instance)
            .ExecuteAsync(JsonSerializer.SerializeToElement(new { server = visible.Name, tool = "list_vms", arguments = new { } }), default);
        var step = await new McpCallSnippetHandler(db, mcp, GateFor(db, user, new Index([])))
            .ExecuteAsync(StepOf("mcp_call", new { server = visible.Name, tool = "list_vms", arguments = new { } }), default);
        Assert.Equal([visible.McpServerId, visible.McpServerId], mcp.CalledServers);
        Assert.True(await new ToolAutonomyResolver(db, new Index([]), NullLogger<ToolAutonomyResolver>.Instance, user)
            .IsReadOnlyCallAsync("mcp_call", JsonSerializer.SerializeToElement(new { server = visible.Name, tool = "list_vms" }), default));
    }

    // Direct dispatch (messaging, or any caller that does not come through the model's stream), with the
    // real read-only check: arguments that cannot be read are decided before anything is asked or looked
    // up, the same for someone else's owner-only server (which trusts its hints, with a read-only tool) as
    // for a missing one. Readable arguments are the control: both are asked about.
    [Theory]
    [InlineData("value")]
    [InlineData("server")]
    [InlineData("readable")]
    public async Task Direct_dispatch_decides_unreadable_arguments_before_anything_is_asked(string kind)
    {
        var raw = (kind switch
        {
            "value" => "{\"server\":\"hidden-srv\",\"tool\":\"list_vms\",\"arguments\":{\"x\":\"@U@d800\"}}",
            "server" => "{\"server\":\"@U@d800\",\"tool\":\"list_vms\",\"arguments\":{}}",
            _ => "{\"server\":\"hidden-srv\",\"tool\":\"list_vms\",\"arguments\":{}}",
        }).Replace("@U@", "\\u");
        var args = JsonDocument.Parse(raw).RootElement.Clone();

        async Task<string> Run(bool hidden)
        {
            var world = await HiddenAsync();
            await using var owned = world.Db;
            world.Server.TrustToolHints = true;
            world.Db.McpTools.Add(new McpTool
            {
                McpToolId = Guid.NewGuid(), McpServerId = world.Server.McpServerId, Name = "list_vms", Enabled = true, IsActive = true, ReadOnlyHint = true,
            });
            await world.Db.SaveChangesAsync();
            if (!hidden)
            {
                world.Db.McpServers.Remove(world.Server);
                await world.Db.SaveChangesAsync();
            }
            var user = Kit.NewUser("operator");
            var index = new Index([]);
            var mcp = new CountingMcp();
            var dispatcher = Dispatcher(world.Db, user, index,
                new nashira_backend.Services.Ai.Tools.Handlers.McpCallHandler(world.Db, user, mcp, NullLogger<nashira_backend.Services.Ai.Tools.Handlers.McpCallHandler>.Instance),
                new ToolAutonomyResolver(world.Db, index, NullLogger<ToolAutonomyResolver>.Instance, user));
            var tier = await dispatcher.RequiresConfirmationAsync("mcp_call", args, default);
            var output = await dispatcher.DispatchAsync("mcp_call", args, default);
            return $"{tier}|{output.Success}|{output.Result.GetRawText()}|{mcp.Calls}";
        }

        var missing = await Run(hidden: false);
        var hidden = await Run(hidden: true);
        Assert.Equal(missing, hidden);
        if (kind == "readable")
            Assert.StartsWith(PermissionClassifier.TierSingleConfirm + "|", hidden);
        else
        {
            Assert.StartsWith("|", hidden);
            Assert.Contains(nashira_backend.Services.Ai.Tools.ToolDispatcher.UnreadableArgumentsMessage, hidden);
        }
    }

    // The caller may see two integrations with one name (their own owner-only one and one everyone sees):
    // a deny on either one's slug refuses a lookup by that name, whichever has the lower id.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_deny_on_any_visible_integration_with_the_name_refuses_the_lookup(bool denyLowerId)
    {
        await using var db = Kit.NewDb();
        var user = Kit.NewUser("operator");
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = new Guid("00000000-0000-0000-0000-000000000001"), Name = "Billing", Slug = "billing-mine", Type = "generic",
            BaseUrl = "https://mine.example.test", IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = user.UserId,
            Visibility = ConnectionVisibility.OwnerOnly,
        });
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = new Guid("ffffffff-ffff-ffff-ffff-ffffffffffff"), Name = "Billing", Slug = "billing", Type = "generic",
            BaseUrl = "https://everyone.example.test", IsActive = true, Enabled = true,
        });
        db.UserToolPermissions.Add(Row(user.UserId, PermissionCatalog.IntegrationPrefix + (denyLowerId ? "billing-mine" : "billing"), false));
        await db.SaveChangesAsync();
        var guard = new ToolResourceGuard(db, user, new Index([]), new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
            NullLogger<ToolResourceGuard>.Instance);

        Assert.NotNull(await guard.DenyReasonAsync("list_integrations", ArgsOf(new { name = "Billing" }), default));
    }

    // ── the chat MCP handler never runs a server the caller may not see ──

    private static McpServer Server(Guid id, string origin, string visibility, Guid? owner, bool active = true) => new()
    {
        McpServerId = id, Name = "srv", Url = "https://" + id.ToString("N")[..6] + ".example.test", IsActive = active, Enabled = true,
        Origin = origin, OwnerUserId = owner, Visibility = visibility,
    };

    private static readonly Guid Low = new("00000000-0000-0000-0000-000000000001");
    private static readonly Guid High = new("ffffffff-ffff-ffff-ffff-ffffffffffff");

    private static nashira_backend.Services.Ai.Tools.Handlers.McpCallHandler McpHandler(AppDbContext db, ICurrentUser user, CountingMcp mcp) =>
        new(db, user, mcp, NullLogger<nashira_backend.Services.Ai.Tools.Handlers.McpCallHandler>.Instance);

    private static JsonElement SrvCall() => JsonSerializer.SerializeToElement(new { server = "srv", tool = "list_vms", arguments = new { } });

    // Only someone else's owner-only server has the name: the handler, called directly, answers as for a
    // name nobody has, and calls nothing.
    [Fact]
    public async Task The_chat_handler_answers_a_hidden_only_name_as_a_missing_one_and_calls_nothing()
    {
        async Task<(string Text, int Calls)> Run(bool hidden)
        {
            await using var db = Kit.NewDb();
            if (hidden) db.McpServers.Add(Server(Low, ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, Guid.NewGuid()));
            await db.SaveChangesAsync();
            var mcp = new CountingMcp();
            var result = await McpHandler(db, Kit.NewUser("operator"), mcp).ExecuteAsync(SrvCall(), default);
            return (result.GetRawText(), mcp.Calls);
        }

        var missing = await Run(hidden: false);
        var hidden = await Run(hidden: true);
        Assert.Equal(missing, hidden);
        Assert.Equal(0, hidden.Calls);
        Assert.Contains("no MCP server named \\u0027srv\\u0027", hidden.Text);
    }

    // The visible server the dispatcher classified is deactivated or renamed before the handler runs: the
    // handler refuses, and never runs someone else's owner-only server that has the same name. Through the
    // dispatcher (a legacy server, no hub gate) and on the hub path (by the id the gate allowed).
    [Theory]
    [InlineData("legacy", "deactivated")]
    [InlineData("legacy", "renamed")]
    [InlineData("hub", "deactivated")]
    [InlineData("hub", "renamed")]
    public async Task A_server_gone_between_the_dispatcher_and_the_handler_is_refused_never_replaced(string kind, string change)
    {
        await using var db = Kit.NewDb();
        var owner = Guid.NewGuid();
        var visible = kind == "legacy"
            ? Server(High, ConnectionOrigin.Legacy, ConnectionVisibility.Shared, null)
            : Server(High, ConnectionOrigin.Hub, ConnectionVisibility.Shared, owner);
        db.McpServers.Add(visible);
        db.McpServers.Add(Server(Low, ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, Guid.NewGuid()));
        await db.SaveChangesAsync();
        var user = Kit.NewUser("operator");
        var mcp = new CountingMcp();
        async Task Change()
        {
            var row = await db.McpServers.SingleAsync(s => s.McpServerId == High);
            if (change == "deactivated") row.IsActive = false; else row.Name = "srv-renamed";
            await db.SaveChangesAsync();
        }

        JsonElement result;
        if (kind == "legacy")
        {
            // As the dispatcher does: it saw a visible legacy server (no hub call), then runs the handler.
            Assert.Null(await GateFor(db, user, new Index([])).ResolveChatCallAsync("mcp_call", SrvCall(), default));
            await Change();
            result = await McpHandler(db, user, mcp).ExecuteAsync(SrvCall(), default);
        }
        else
        {
            var call = (await GateFor(db, user, new Index([])).ResolveChatCallAsync("mcp_call", SrvCall(), default))!;
            Assert.Equal(High, call.Connection.Id);
            await Change();
            result = await McpHandler(db, user, mcp).ExecuteOnServerAsync(call.Connection.Id, SrvCall(), default);
        }

        Assert.Equal("no MCP server named 'srv' is registered", result.GetProperty("error").GetString());
        Assert.Empty(mcp.CalledServers);
    }

    // On the ordinary path a hub server never runs (only the gate's path runs one), whoever may see it; the
    // hub path runs exactly the allowed id, and refuses an id the caller may not see.
    [Fact]
    public async Task A_hub_server_runs_only_by_the_id_the_gate_allowed()
    {
        await using var db = Kit.NewDb();
        var user = Kit.NewUser("operator");
        db.McpServers.Add(Server(High, ConnectionOrigin.Hub, ConnectionVisibility.Shared, Guid.NewGuid()));
        // Someone else's owner-only server under the same name: only its visibility tells it apart.
        db.McpServers.Add(Server(Low, ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, Guid.NewGuid()));
        await db.SaveChangesAsync();
        var mcp = new CountingMcp();

        Assert.Equal("no MCP server named 'srv' is registered", (await McpHandler(db, user, mcp).ExecuteAsync(SrvCall(), default)).GetProperty("error").GetString());
        Assert.Empty(mcp.CalledServers);
        Assert.Equal("no MCP server named 'srv' is registered", (await McpHandler(db, user, mcp).ExecuteOnServerAsync(Low, SrvCall(), default)).GetProperty("error").GetString());
        Assert.Empty(mcp.CalledServers);
        await McpHandler(db, user, mcp).ExecuteOnServerAsync(High, SrvCall(), default);
        Assert.Equal([High], mcp.CalledServers);
    }

    // The workflow step with no gate (nothing could check a hub server) answers one as missing.
    [Fact]
    public async Task A_workflow_step_without_the_gate_never_runs_a_hub_server()
    {
        await using var db = Kit.NewDb();
        db.McpServers.Add(Server(Low, ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, Guid.NewGuid()));
        await db.SaveChangesAsync();
        var mcp = new CountingMcp();
        var step = await new McpCallSnippetHandler(db, mcp).ExecuteAsync(StepOf("mcp_call", new { server = "srv", tool = "list_vms", arguments = new { } }), default);
        Assert.False(step.Success);
        Assert.Equal("not_found", step.ErrorCode);
        Assert.Equal(0, mcp.Calls);
    }

    // ── owner-only rows always have an owner ───────────────────────────────

    [Theory]
    [InlineData("integration")]
    [InlineData("mcp")]
    public async Task An_owner_only_hub_row_cannot_lose_its_owner(string kind)
    {
        var interceptor = new nashira_backend.Services.Integration.ConnectionOwnershipInterceptor(
            new nashira_backend.Configuration.IntegrationsOptions { Hub = true });
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"owner-{Guid.NewGuid()}").AddInterceptors(interceptor).Options);
        var owner = Guid.NewGuid();
        if (kind == "integration")
            db.Integrations.Add(new IntegrationEntity
            {
                IntegrationId = Low, Name = "Mine", Slug = "mine", Type = "generic", BaseUrl = "https://mine.example.test", IsActive = true,
                Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = owner, Visibility = ConnectionVisibility.OwnerOnly,
            });
        else db.McpServers.Add(Server(Low, ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, owner));
        await db.SaveChangesAsync();

        if (kind == "integration") (await db.Integrations.SingleAsync()).OwnerUserId = null;
        else (await db.McpServers.SingleAsync()).OwnerUserId = null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }

    // ── a soft-deleted private slug does not show through the suffix ───────

    [Fact]
    public async Task A_deleted_private_integration_with_the_slug_does_not_change_the_new_slug()
    {
        async Task<string> Create(bool withDeleted)
        {
            await using var db = Kit.NewDb();
            if (withDeleted)
                db.Integrations.Add(new IntegrationEntity
                {
                    IntegrationId = Low, Name = "Old Billing", Slug = "billing", Type = "generic", BaseUrl = "https://old.example.test",
                    IsActive = false, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(),
                    Visibility = ConnectionVisibility.OwnerOnly,
                });
            await db.SaveChangesAsync();
            var admin = Kit.NewUser("admin");
            var made = await new IntegrationController(db, admin, new CountingHealth(), null!,
                    System.Reflection.DispatchProxy.Create<IIntegrationCatalog, Nothing>(), Kit.Audit(db, admin),
                    System.Reflection.DispatchProxy.Create<IIntegrationOAuthTokenService, Nothing>())
                .Post(new nashira_backend.Data.DTos.Integration.CreateIntegration { Name = "Billing", Type = "generic", BaseUrl = "https://new.example.test" }, default);
            return ((nashira_backend.Data.DTos.Integration.IntegrationResponse)((ObjectResult)made.Result!).Value!).Slug;
        }

        Assert.Equal("billing", await Create(withDeleted: false));
        Assert.Equal("billing", await Create(withDeleted: true));
    }

    // ── a spec whose integration is gone or inactive is missing ────────────

    [Theory]
    [InlineData("gone")]
    [InlineData("inactive")]
    public async Task Spec_tools_answer_a_spec_whose_integration_is_gone_or_inactive_as_missing(string state)
    {
        await using var db = Kit.NewDb();
        var integrationId = Guid.NewGuid();
        if (state == "inactive")
            db.Integrations.Add(new IntegrationEntity
            {
                IntegrationId = integrationId, Name = "Old", Slug = "old", Type = "generic", BaseUrl = "https://old.example.test", IsActive = false,
                Enabled = true, Origin = ConnectionOrigin.Legacy, Visibility = ConnectionVisibility.Shared,
            });
        db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "orphan-api", Content = "openapi: 3.1.0", IntegrationId = integrationId, AuthType = "none", IsActive = true,
        });
        await db.SaveChangesAsync();
        var admin = Kit.NewUser("admin");
        var get = new GetSpecHandler(db, admin, nashira_backend.Configuration.Modules.ModuleSelection.Parse(null));

        Assert.Equal((await get.ExecuteAsync(ArgsOf(new { api = "nowhere-api" }), default)).GetRawText(),
            (await get.ExecuteAsync(ArgsOf(new { api = "orphan-api" }), default)).GetRawText());
        var deleted = await new DeleteSpecHandler(db, admin, new Index([])).ExecuteAsync(ArgsOf(new { api = "orphan-api" }), default);
        Assert.True(deleted.TryGetProperty("error", out _));
        var updated = await new UpdateSpecHandler(db, admin, new Index([]), null!, null!)
            .ExecuteAsync(ArgsOf(new { api = "orphan-api", base_url = "https://changed.example.test" }), default);
        Assert.True(updated.TryGetProperty("error", out _));
        var row = await db.AiApiSpecs.AsNoTracking().SingleAsync();
        Assert.True(row.IsActive);
        Assert.Null(row.BaseUrl);
    }

    // An update that keeps a connection's own name is not a conflict, even when the caller sees another
    // connection with that name (their own owner-only one and one everyone sees).
    [Theory]
    [InlineData("integration")]
    [InlineData("mcp")]
    public async Task An_update_that_keeps_its_own_name_is_never_a_conflict(string kind)
    {
        await using var db = Kit.NewDb();
        var owner = Kit.NewUser("admin");
        if (kind == "integration")
        {
            db.Integrations.Add(new IntegrationEntity
            {
                IntegrationId = Low, Name = "Billing", Slug = "billing-mine", Type = "generic", BaseUrl = "https://mine.example.test", IsActive = true,
                Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = owner.UserId, Visibility = ConnectionVisibility.OwnerOnly,
            });
            db.Integrations.Add(new IntegrationEntity
            {
                IntegrationId = High, Name = "Billing", Slug = "billing", Type = "generic", BaseUrl = "https://everyone.example.test", IsActive = true, Enabled = true,
            });
        }
        else
        {
            db.McpServers.Add(Server(Low, ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, owner.UserId));
            db.McpServers.Add(Server(High, ConnectionOrigin.Legacy, ConnectionVisibility.Shared, null));
        }
        await db.SaveChangesAsync();

        if (kind == "integration")
        {
            var updated = await new IntegrationController(db, owner, new CountingHealth(), null!,
                    System.Reflection.DispatchProxy.Create<IIntegrationCatalog, Nothing>(), Kit.Audit(db, owner),
                    System.Reflection.DispatchProxy.Create<IIntegrationOAuthTokenService, Nothing>())
                .Update(Low, new nashira_backend.Data.DTos.Integration.UpdateIntegration { Name = "Billing", Description = "changed" }, default);
            Assert.Equal("changed", (await db.Integrations.AsNoTracking().SingleAsync(i => i.IntegrationId == Low)).Description);
        }
        else
        {
            await new McpServerController(db, owner, new PlainProtector(), new CountingMcp(), Kit.Audit(db, owner))
                .Update(Low, new UpdateMcpServer { Name = "srv", Description = "changed" }, default);
            Assert.Equal("changed", (await db.McpServers.AsNoTracking().SingleAsync(s => s.McpServerId == Low)).Description);
        }
    }

    // Through the dispatcher, an allowed call on a visible hub server runs on exactly that server (the id the
    // gate allowed), with the real handler.
    [Fact]
    public async Task An_allowed_hub_call_runs_on_the_server_the_gate_allowed()
    {
        await using var db = Kit.NewDb();
        var owner = Kit.NewUser("admin");
        var server = Server(High, ConnectionOrigin.Hub, ConnectionVisibility.Shared, owner.UserId);
        db.McpServers.Add(server);
        db.McpServers.Add(Server(Low, ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, Guid.NewGuid()));
        db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = High, Name = "list_vms", Enabled = true, IsActive = true });
        await db.SaveChangesAsync();
        await Kit.PinAsync(db, ConnectionKind.Mcp, High, ("list_vms", null, ToolRiskTier.Read));
        await new ToolGrantService(db, owner, Kit.Audit(db, owner)).SetGrantAsync(High, "list_vms", null, true, default);
        var user = Kit.NewUser("operator");
        var mcp = new CountingMcp();
        var dispatcher = Dispatcher(db, user, new Index([]), McpHandler(db, user, mcp));
        dispatcher.ApproveTools(["mcp_call"]);

        var output = await dispatcher.DispatchAsync("mcp_call", SrvCall(), default);

        Assert.True(output.Success, output.Result.GetRawText());
        Assert.Equal([High], mcp.CalledServers);
    }
}
