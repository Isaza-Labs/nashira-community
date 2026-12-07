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
}
