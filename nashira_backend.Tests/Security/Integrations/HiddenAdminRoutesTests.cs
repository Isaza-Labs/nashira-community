using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Controllers;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos.AiApiSpec;
using nashira_backend.Data.DTos.Integration;
using nashira_backend.Data.DTos.Mcp;
using nashira_backend.Data.DTos.Permission;
using nashira_backend.Data.DTos.Skill;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Loader;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Ai.Skills;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Ai.Tools.Handlers;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Security;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Handlers;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;
using Nothing = nashira_backend.Tests.Security.Integrations.HiddenConnectionReadsTests.Nothing;

namespace nashira_backend.Tests.Security.Integrations;

// Admin routes, permission updates, restore, the list_integrations deny lookup, step selectors and the
// gateless MCP step: someone else's owner-only connection (and what it holds) is answered exactly as one
// that does not exist, before anything is read or changed.
public class HiddenAdminRoutesTests
{
    private static readonly Guid Low = new("00000000-0000-0000-0000-000000000001");
    private static readonly Guid High = new("ffffffff-ffff-ffff-ffff-ffffffffffff");
    private const string Yaml = "openapi: 3.0.0\ninfo:\n  title: t\n  version: \"1\"\npaths:\n  /w:\n    get:\n      operationId: list_widgets\n      summary: List widgets\n";

    private sealed class NoLoader : ISkillPromptLoader
    {
        public Task<string> LoadAsync(string toolList, CancellationToken ct) => Task.FromResult(string.Empty);
        public Task<IReadOnlyList<BuiltinSkill>> ListBuiltinsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<BuiltinSkill>>([]);
        public Task<bool> SaveBuiltinAsync(string name, string content, CancellationToken ct) => Task.FromResult(true);
        public void Invalidate() { }
    }

    private sealed class NoRecorder : IValidationRecorder
    {
        public Task RecordAsync(string kind, string targetName, TemplateValidationResult result, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Mcp : IMcpServerService
    {
        public List<Guid> Calls { get; } = [];
        public Task<McpSyncResult> SyncToolsAsync(Guid serverId, CancellationToken ct) => throw new InvalidOperationException("synced");
        public Task<IntegrationHealthLike> CheckAsync(Guid serverId, CancellationToken ct) => throw new InvalidOperationException("checked");
        public Task<McpCallResult> CallAsync(Guid serverId, string toolName, JsonElement arguments, CancellationToken ct)
        {
            Calls.Add(serverId);
            return Task.FromResult(new McpCallResult("ok", null, false));
        }
    }

    private sealed class AllowAll : IToolResourceGuard
    {
        public Task<string?> DenyReasonAsync(string toolName, JsonElement args, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class Index(IReadOnlyList<ApiOperation> ops) : IApiSpecIndex
    {
        public Task EnsureLoadedAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ReloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<ApiOperation> All() => ops;
        public IReadOnlyList<ApiOperation> Search(string keyword, string? api = null, string? method = null) => ops;
        public ApiOperation? GetByOperationId(string operationId) => ops.FirstOrDefault(o => o.OperationId == operationId);
    }

    private static T Proxy<T>() where T : class => System.Reflection.DispatchProxy.Create<T, Nothing>();

    private static IntegrationEntity Integration(Guid id, string name, string slug, bool hidden, bool active = true) => new()
    {
        IntegrationId = id, Name = name, Slug = slug, Type = "generic", BaseUrl = "https://" + slug + ".example.test", IsActive = active, Enabled = true,
        Origin = hidden ? ConnectionOrigin.Hub : ConnectionOrigin.Legacy, OwnerUserId = hidden ? Guid.NewGuid() : null,
        Visibility = hidden ? ConnectionVisibility.OwnerOnly : ConnectionVisibility.Shared,
    };

    private static McpServer Server(Guid id, string name, string origin, string visibility, Guid? owner) => new()
    {
        McpServerId = id, Name = name, Url = "https://" + id.ToString("N")[..6] + ".example.test", IsActive = true, Enabled = true,
        Origin = origin, OwnerUserId = owner, Visibility = visibility,
    };

    private static IntegrationCatalog Catalog(AppDbContext db, ICurrentUser user) =>
        new(db, user, new Index([]), new NoLoader(),
            new IntegrationActionSync(db, NullLogger<IntegrationActionSync>.Instance), new TemplateSecurityValidator(), new NoRecorder(),
            NullLogger<IntegrationCatalog>.Instance);

    private static IntegrationController Integrations(AppDbContext db, ICurrentUser user) =>
        new(db, user, Proxy<IIntegrationHealthChecker>(), null!, Catalog(db, user), Kit.Audit(db, user), Proxy<IIntegrationOAuthTokenService>());

    private static McpServerController Servers(AppDbContext db, ICurrentUser user, Mcp mcp) =>
        new(db, user, Proxy<ISecretProtector>(), mcp, Kit.Audit(db, user));

    private static async Task<string> NotFound(Func<Task> act) => (await Assert.ThrowsAsync<NotFoundException>(act)).Message;

    // ── 1. the MCP step without a gate ─────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_gateless_step_runs_the_legacy_server_whatever_the_order_and_never_a_hub_one(bool legacyFirst)
    {
        await using var db = Kit.NewDb();
        var legacyId = legacyFirst ? Low : High;
        var hubId = legacyFirst ? High : Low;
        var rows = new[] { Server(legacyId, "srv", ConnectionOrigin.Legacy, ConnectionVisibility.Shared, null),
                           Server(hubId, "srv", ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, Guid.NewGuid()) };
        db.McpServers.AddRange(legacyFirst ? rows : rows.Reverse());
        await db.SaveChangesAsync();
        var mcp = new Mcp();
        var step = await new McpCallSnippetHandler(db, mcp).ExecuteAsync(Step("mcp_call", new { server = "srv", tool = "list_vms", arguments = new { } }), default);

        Assert.True(step.Success, step.Error);
        Assert.Equal([legacyId], mcp.Calls);
    }

    [Fact]
    public async Task The_gateless_step_answers_a_hub_only_name_as_missing()
    {
        await using var db = Kit.NewDb();
        db.McpServers.Add(Server(Low, "srv", ConnectionOrigin.Hub, ConnectionVisibility.Shared, Guid.NewGuid()));
        await db.SaveChangesAsync();
        var mcp = new Mcp();
        var step = await new McpCallSnippetHandler(db, mcp).ExecuteAsync(Step("mcp_call", new { server = "srv", tool = "list_vms", arguments = new { } }), default);
        Assert.Equal("not_found", step.ErrorCode);
        Assert.Empty(mcp.Calls);
    }

    private static SnippetRequest Step(string type, object input) => new()
    {
        NodeId = "s", WorkflowId = Guid.NewGuid(), SnippetId = Guid.NewGuid(), SnippetType = type, TimeoutSeconds = 10,
        Input = JsonSerializer.SerializeToElement(input),
    };

    // ── 2. visibility is a known value on update ───────────────────────────

    [Theory]
    [InlineData("integration")]
    [InlineData("mcp")]
    public async Task An_update_to_an_unknown_visibility_is_refused_and_an_unrelated_update_saves(string kind)
    {
        var interceptor = new ConnectionOwnershipInterceptor(new nashira_backend.Configuration.IntegrationsOptions { Hub = true });
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"visibility-{Guid.NewGuid()}").AddInterceptors(interceptor).Options);
        if (kind == "integration") db.Integrations.Add(Integration(Low, "Legacy", "legacy", hidden: false));
        else db.McpServers.Add(Server(Low, "legacy-srv", ConnectionOrigin.Legacy, ConnectionVisibility.Shared, null));
        await db.SaveChangesAsync();

        // Unrelated: saves as before.
        if (kind == "integration") (await db.Integrations.SingleAsync()).Description = "changed";
        else (await db.McpServers.SingleAsync()).Description = "changed";
        await db.SaveChangesAsync();

        if (kind == "integration") (await db.Integrations.SingleAsync()).Visibility = "team";
        else (await db.McpServers.SingleAsync()).Visibility = "team";
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }

    // ── permission updates: every row that names the target ────────────────

    [Theory]
    [InlineData("http", false)]
    [InlineData("http", true)]
    [InlineData("chat", false)]
    [InlineData("chat", true)]
    public async Task A_permission_update_replaces_every_case_variant_row_of_a_target(string surface, bool inherit)
    {
        await using var db = Kit.NewDb();
        var target = Guid.NewGuid();
        db.Users.Add(new User { UserId = target, Username = "t", Email = "t@example.test", PasswordHash = "x", IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        db.McpServers.Add(Server(Low, "Splunk", ConnectionOrigin.Legacy, ConnectionVisibility.Shared, null));
        foreach (var domain in new[] { "mcp:Splunk", "mcp:splunk" })
            db.UserToolPermissions.Add(new UserToolPermission
            {
                UserToolPermissionId = Guid.NewGuid(), UserId = target, ToolDomain = domain, CanRead = false, CanWrite = false, CanExecute = false, IsActive = true,
            });
        await db.SaveChangesAsync();
        var admin = Kit.NewUser("admin");
        var catalog = new PermissionCatalog(db);

        if (surface == "http")
            await new PermissionsController(db, admin, catalog, Kit.Audit(db, admin)).UpsertForUser(target, new UpdatePermissionsRequest
            {
                Permissions = [new PermissionItem { ToolDomain = "mcp:Splunk", CanRead = true, CanWrite = true, CanExecute = true, Inherit = inherit ? true : null }],
            }, default);
        else
            await new SetUserPermissionsHandler(db, admin, catalog).ExecuteAsync(JsonSerializer.SerializeToElement(new
            {
                user_id = target.ToString(),
                permissions = new[] { new { tool_domain = "mcp:Splunk", can_read = true, can_write = true, can_execute = true, inherit } },
            }), default);

        var rows = await db.UserToolPermissions.AsNoTracking().Where(p => p.UserId == target).ToListAsync();
        if (inherit) Assert.Empty(rows);
        else Assert.True(Assert.Single(rows).CanExecute);
        var user = new Kit.User(target, "operator");
        var guard = new ToolResourceGuard(db, user, new Index([]), new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
            NullLogger<ToolResourceGuard>.Instance);
        Assert.Null(await guard.DenyReasonAsync("mcp_call", JsonSerializer.SerializeToElement(new { server = "Splunk", tool = "search" }), default));
    }

    // ── routes by id ───────────────────────────────────────────────────────

    [Fact]
    public async Task Routes_by_id_answer_a_hidden_connection_as_a_random_id_and_change_nothing()
    {
        await using var db = Kit.NewDb();
        db.Integrations.Add(Integration(Low, "Hidden", "hidden", hidden: true));
        db.McpServers.Add(Server(High, "hidden-srv", ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, Guid.NewGuid()));
        var tool = new McpTool { McpToolId = Guid.NewGuid(), McpServerId = High, Name = "list_vms", Enabled = true, IsActive = true };
        db.McpTools.Add(tool);
        await db.SaveChangesAsync();
        var admin = Kit.NewUser("admin");
        var mcp = new Mcp();
        var random = Guid.NewGuid();

        foreach (var id in new[] { Low, random })
        {
            Assert.Equal("integration not found", await NotFound(() => Integrations(db, admin).AttachSpec(id, new AttachSpecRequest { Api = "w-api", Content = Yaml }, default)));
            Assert.Equal("integration not found", await NotFound(() => Integrations(db, admin).AttachSkill(id, new AttachSkillRequest { Name = "guide", Content = "# Guide\nRead first." }, default)));
        }
        foreach (var id in new[] { High, random })
        {
            Assert.Equal("mcp server not found", await NotFound(() => Servers(db, admin, mcp).OAuthStart(id, Proxy<IMcpOAuthFlowService>(), default)));
            Assert.Equal("mcp server not found", await NotFound(() => Servers(db, admin, mcp).Sync(id, default)));
            Assert.Equal("mcp server not found", await NotFound(() => Servers(db, admin, mcp).UpdateTool(id, tool.McpToolId, new UpdateMcpTool { Enabled = false }, default)));
        }
        Assert.True((await db.McpTools.AsNoTracking().SingleAsync()).Enabled);
        Assert.Empty(await db.AiApiSpecs.ToListAsync());
        Assert.Empty(await db.AiPromptSkills.ToListAsync());
        // The catalog itself refuses too (any caller of it).
        Assert.Equal("integration not found", await NotFound(() => Catalog(db, admin).AttachSkillAsync(Low, new AttachSkillRequest { Name = "guide", Content = "# Guide\nRead first." }, default)));
    }

    // The controller checks the id itself, whatever the catalog behind it does (here one that accepts anything).
    [Fact]
    public async Task Attach_routes_refuse_a_hidden_id_before_the_catalog_is_asked()
    {
        await using var db = Kit.NewDb();
        db.Integrations.Add(Integration(Low, "Hidden", "hidden", hidden: true));
        await db.SaveChangesAsync();
        var admin = Kit.NewUser("admin");
        var controller = new IntegrationController(db, admin, Proxy<IIntegrationHealthChecker>(), null!, Proxy<IIntegrationCatalog>(), Kit.Audit(db, admin),
            Proxy<IIntegrationOAuthTokenService>());

        await NotFound(() => controller.AttachSpec(Low, new AttachSpecRequest { Api = "w-api", Content = Yaml }, default));
        await NotFound(() => controller.AttachSkill(Low, new AttachSkillRequest { Name = "guide", Content = "# Guide\nRead first." }, default));
    }

    [Fact]
    public async Task A_taken_api_name_never_names_a_hidden_integration()
    {
        await using var db = Kit.NewDb();
        db.Integrations.Add(Integration(Low, "Secret Billing", "secret-billing", hidden: true));
        db.Integrations.Add(Integration(High, "Mine", "mine", hidden: false));
        db.AiApiSpecs.Add(new AiApiSpec { AiApiSpecId = Guid.NewGuid(), Api = "w-api", Content = Yaml, IntegrationId = Low, AuthType = "none", IsActive = true });
        await db.SaveChangesAsync();

        var e = await Assert.ThrowsAsync<ConflictException>(() => Catalog(db, Kit.NewUser("admin")).AttachSpecAsync(High, new AttachSpecRequest { Api = "w-api", Content = Yaml }, default));
        Assert.DoesNotContain("Secret Billing", e.Message);
        Assert.Contains("another integration", e.Message);
    }

    // ── spec and skill admin routes ────────────────────────────────────────

    private static AiApiSpecController Specs(AppDbContext db, ICurrentUser user) =>
        new(db, new Index([]), user, new TemplateSecurityValidator(), new NoRecorder(), Kit.Audit(db, user),
            nashira_backend.Configuration.Modules.ModuleSelection.Parse(null));

    private static AiPromptSkillController Skills(AppDbContext db, ICurrentUser user) =>
        new(db, user, new TemplateSecurityValidator(), new NoRecorder(), new NoLoader(), Kit.Audit(db, user));

    [Fact]
    public async Task Spec_admin_routes_answer_a_hidden_integrations_spec_as_missing_and_keep_orphans_listed()
    {
        await using var db = Kit.NewDb();
        db.Integrations.Add(Integration(Low, "Hidden", "hidden", hidden: true));
        var hiddenSpec = new AiApiSpec { AiApiSpecId = Guid.NewGuid(), Api = "hidden-api", Content = Yaml, IntegrationId = Low, AuthType = "none", IsActive = true };
        var orphan = new AiApiSpec { AiApiSpecId = Guid.NewGuid(), Api = "orphan-api", Content = Yaml, IntegrationId = Guid.NewGuid(), AuthType = "none", IsActive = true };
        db.AiApiSpecs.AddRange(hiddenSpec, orphan);
        await db.SaveChangesAsync();
        var admin = Kit.NewUser("admin");

        var listed = (await Specs(db, admin).Get(ct: default)).Result as OkObjectResult;
        var apis = JsonSerializer.Serialize(listed!.Value);
        Assert.DoesNotContain("hidden-api", apis);
        Assert.Contains("orphan-api", apis);
        Assert.Equal(await NotFound(() => Specs(db, admin).GetById(Guid.NewGuid(), default)), await NotFound(() => Specs(db, admin).GetById(hiddenSpec.AiApiSpecId, default)));
        await NotFound(() => Specs(db, admin).Delete(hiddenSpec.AiApiSpecId, default));
        Assert.True((await db.AiApiSpecs.AsNoTracking().SingleAsync(s => s.AiApiSpecId == hiddenSpec.AiApiSpecId)).IsActive);

        var random = await Assert.ThrowsAsync<ValidationException>(() => Specs(db, admin).Post(new CreateAiApiSpec { Api = "new-api", Content = Yaml, IntegrationId = Guid.NewGuid() }, default));
        var hidden = await Assert.ThrowsAsync<ValidationException>(() => Specs(db, admin).Post(new CreateAiApiSpec { Api = "new-api", Content = Yaml, IntegrationId = Low }, default));
        Assert.Equal(random.Message, hidden.Message);
    }

    [Fact]
    public async Task Skill_admin_routes_answer_a_hidden_integrations_skill_as_missing_and_never_bind_to_one()
    {
        await using var db = Kit.NewDb();
        db.Integrations.Add(Integration(Low, "Hidden", "hidden", hidden: true));
        db.Integrations.Add(Integration(High, "Mine", "mine", hidden: false));
        var hiddenSkill = new AiPromptSkill { AiPromptSkillId = Guid.NewGuid(), Name = "hidden-guide", Content = "# Guide\nPrivate.", IntegrationId = Low, IsActive = true };
        db.AiPromptSkills.Add(hiddenSkill);
        await db.SaveChangesAsync();
        var admin = Kit.NewUser("admin");

        var listed = JsonSerializer.Serialize(((await Skills(db, admin).Get(ct: default)).Result as OkObjectResult)!.Value);
        Assert.DoesNotContain("hidden-guide", listed);
        Assert.Equal(await NotFound(() => Skills(db, admin).GetById(Guid.NewGuid(), default)), await NotFound(() => Skills(db, admin).GetById(hiddenSkill.AiPromptSkillId, default)));

        var random = await Assert.ThrowsAsync<ValidationException>(() => Skills(db, admin).Post(new CreateAiPromptSkill { Name = "new-guide", Content = "# Guide\nRead.", IntegrationId = Guid.NewGuid() }, default));
        var hidden = await Assert.ThrowsAsync<ValidationException>(() => Skills(db, admin).Post(new CreateAiPromptSkill { Name = "new-guide", Content = "# Guide\nRead.", IntegrationId = Low }, default));
        Assert.Equal(random.Message, hidden.Message);

        // An existing skill cannot be moved onto the hidden integration either.
        var mine = new AiPromptSkill { AiPromptSkillId = Guid.NewGuid(), Name = "my-guide", Content = "# Guide\nMine.", IntegrationId = High, IsActive = true };
        db.AiPromptSkills.Add(mine);
        await db.SaveChangesAsync();
        var movedRandom = await Assert.ThrowsAsync<ValidationException>(() => Skills(db, admin).Update(mine.AiPromptSkillId, new UpdateAiPromptSkill { IntegrationId = Guid.NewGuid() }, default));
        var movedHidden = await Assert.ThrowsAsync<ValidationException>(() => Skills(db, admin).Update(mine.AiPromptSkillId, new UpdateAiPromptSkill { IntegrationId = Low }, default));
        Assert.Equal(movedRandom.Message, movedHidden.Message);
        Assert.Equal(High, (await db.AiPromptSkills.AsNoTracking().SingleAsync(x => x.AiPromptSkillId == mine.AiPromptSkillId)).IntegrationId);

        // An import over the hidden skill's name changes nothing and shows no id.
        var imported = (await Skills(db, admin).Import(new ImportSkillsRequest
        {
            Files = [new ImportSkillFile { Name = "hidden-guide", Content = "# Guide\nReplaced." }], Overwrite = true,
        }, default)).Value!;
        var result = Assert.Single(imported.Results);
        Assert.Equal("skipped", result.Status);
        Assert.Null(result.AiPromptSkillId);
        Assert.Equal("# Guide\nPrivate.", (await db.AiPromptSkills.AsNoTracking().SingleAsync(s => s.AiPromptSkillId == hiddenSkill.AiPromptSkillId)).Content);
    }

    // ── restore from the audit log ─────────────────────────────────────────

    [Theory]
    [InlineData("integration")]
    [InlineData("ai_api_spec")]
    public async Task A_restore_answers_a_hidden_record_as_a_missing_one_and_changes_nothing(string type)
    {
        await using var db = Kit.NewDb();
        db.Integrations.Add(Integration(Low, "Hidden", "hidden", hidden: true, active: type != "integration"));
        var spec = new AiApiSpec { AiApiSpecId = High, Api = "hidden-api", Content = Yaml, IntegrationId = Low, AuthType = "none", IsActive = false };
        db.AiApiSpecs.Add(spec);
        await db.SaveChangesAsync();
        var restore = new EntityRestoreService(db, Kit.NewUser("admin"));
        var id = type == "integration" ? Low : High;

        var missing = await NotFound(() => restore.RestoreAsync(type, Guid.NewGuid(), default));
        Assert.Equal(missing, await NotFound(() => restore.RestoreAsync(type, id, default)));
        Assert.False(type == "integration"
            ? (await db.Integrations.AsNoTracking().SingleAsync()).IsActive
            : (await db.AiApiSpecs.AsNoTracking().SingleAsync()).IsActive);
    }

    // ── list_integrations: the deny rows see what the tool lists ───────────

    [Theory]
    [InlineData("name", "bill")]
    [InlineData("type", "billing-system")]
    public async Task A_deny_on_an_integration_the_tool_would_list_refuses_the_lookup(string field, string value)
    {
        await using var db = Kit.NewDb();
        var row = Integration(Low, "Billing", "billing", hidden: false);
        row.Type = "billing-system";
        db.Integrations.Add(row);
        var user = Kit.NewUser("operator");
        db.UserToolPermissions.Add(new UserToolPermission
        {
            UserToolPermissionId = Guid.NewGuid(), UserId = user.UserId, ToolDomain = PermissionCatalog.IntegrationPrefix + "billing",
            CanRead = false, CanWrite = false, CanExecute = false, IsActive = true,
        });
        await db.SaveChangesAsync();
        var guard = new ToolResourceGuard(db, user, new Index([]), new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
            NullLogger<ToolResourceGuard>.Instance);
        var args = JsonSerializer.SerializeToElement(new Dictionary<string, string> { [field] = value });

        Assert.NotNull(await guard.DenyReasonAsync("list_integrations", args, default));
        Assert.Null(await guard.DenyReasonAsync("list_integrations", JsonSerializer.SerializeToElement(new { name = "nothing-like-it" }), default));
    }

    // ── spec tools: nothing of a hidden spec is read ───────────────────────

    private sealed class SpecReads : IMaterializationInterceptor
    {
        public int Count;
        public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
        {
            if (entity is AiApiSpec) Count++;
            return entity;
        }
    }

    [Theory]
    [InlineData("get")]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task Spec_tools_read_nothing_of_a_hidden_spec(string tool)
    {
        var reads = new SpecReads();
        var name = $"spec-reads-{Guid.NewGuid()}";
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name).AddInterceptors(reads).Options);
        db.Integrations.Add(Integration(Low, "Hidden", "hidden", hidden: true));
        db.AiApiSpecs.Add(new AiApiSpec { AiApiSpecId = High, Api = "hidden-api", Content = Yaml, IntegrationId = Low, AuthType = "none", IsActive = true });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var admin = Kit.NewUser("admin");
        var args = JsonSerializer.SerializeToElement(new { api = "hidden-api", base_url = "https://changed.example.test" });

        var result = tool switch
        {
            "get" => await new GetSpecHandler(db, admin, nashira_backend.Configuration.Modules.ModuleSelection.Parse(null)).ExecuteAsync(args, default),
            "update" => await new UpdateSpecHandler(db, admin, new Index([]), null!, null!).ExecuteAsync(args, default),
            _ => await new DeleteSpecHandler(db, admin, new Index([])).ExecuteAsync(args, default),
        };

        Assert.True(result.TryGetProperty("error", out _));
        Assert.Equal(0, reads.Count);
    }

    // ── step selectors that cannot be read ─────────────────────────────────

    [Theory]
    [InlineData("rest_call", "operation_id", true)]
    [InlineData("rest_call", "operation_id", false)]
    [InlineData("rest_call", "url", false)]
    [InlineData("mcp_call", "server", true)]
    [InlineData("mcp_call", "tool", true)]
    [InlineData("integration_action", "integration", true)]
    [InlineData("integration_action", "action", true)]
    public async Task An_unreadable_selector_is_bad_input_never_an_exception(string type, string field, bool gated)
    {
        await using var db = Kit.NewDb();
        var fields = type switch
        {
            "rest_call" => new Dictionary<string, string> { ["operation_id"] = "get_status" },
            "mcp_call" => new Dictionary<string, string> { ["server"] = "srv", ["tool"] = "list_vms" },
            _ => new Dictionary<string, string> { ["integration"] = "billing", ["action"] = "get" },
        };
        fields[field] = "@";
        var raw = JsonSerializer.Serialize(fields).Replace("\"@\"", "\"\\ud800\"");
        var input = JsonDocument.Parse(raw).RootElement.Clone();
        var user = Kit.NewUser("operator");
        var gate = new ToolCallGate(db, user, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new AllowAll(), Kit.Audit(db, user),
            new Index([]), NullLogger<ToolCallGate>.Instance, new CallApprovalService(db, user, Kit.Audit(db, user), TimeProvider.System));
        ISnippetHandler handler = type switch
        {
            "rest_call" => gated
                ? new RestCallSnippetHandler(Proxy<nashira_backend.Services.Ai.RestExecutor.IRestOperationExecutor>(), new RedirectRefusalMappingTests.AllowAllGuard(),
                    new RedirectRefusalMappingTests.PassthroughSecrets(), new RedirectRefusalMappingTests.RedirectingFactory(), gate)
                : new RestCallSnippetHandler(Proxy<nashira_backend.Services.Ai.RestExecutor.IRestOperationExecutor>(), new RedirectRefusalMappingTests.AllowAllGuard(),
                    new RedirectRefusalMappingTests.PassthroughSecrets(), new RedirectRefusalMappingTests.RedirectingFactory()),
            "mcp_call" => new McpCallSnippetHandler(db, new Mcp(), gate),
            _ => new IntegrationActionSnippetHandler(db, new RedirectRefusalMappingTests.NoAuth(), new RedirectRefusalMappingTests.PassthroughSecrets(),
                new RedirectRefusalMappingTests.AllowAllGuard(), new RedirectRefusalMappingTests.RedirectingFactory(), NullLogger<IntegrationActionSnippetHandler>.Instance, gate),
        };

        var step = await handler.ExecuteAsync(new SnippetRequest
        {
            NodeId = "s", WorkflowId = Guid.NewGuid(), SnippetId = Guid.NewGuid(), SnippetType = type, TimeoutSeconds = 10, Input = input,
        }, default);

        Assert.False(step.Success);
        Assert.Equal("bad_input", step.ErrorCode);
        Assert.Equal(RestCallSnippetHandler.UnreadableInput, step.Error);
    }
}
