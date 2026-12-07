using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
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
        public Task<McpCallResult> CallAsync(Guid serverId, string toolName, JsonElement arguments, CancellationToken ct)
        {
            Calls++;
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

        var actions = new IntegrationActionController(world.Db, user);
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
        nashira_backend.Services.Ai.Tools.IToolHandler handler)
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
            new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), guard, new NoAutonomy(), Kit.Audit(db, user),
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
        var actions = new IntegrationActionController(world.Db, admin);
        await Assert.ThrowsAsync<NotFoundException>(() => actions.Update(world.Integration.IntegrationId, action.IntegrationActionId,
            new nashira_backend.Data.DTos.Integration.UpdateIntegrationAction { Name = "renamed", Enabled = false }, default));
        await Assert.ThrowsAsync<NotFoundException>(() => actions.GetById(world.Integration.IntegrationId, action.IntegrationActionId, default));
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
}
