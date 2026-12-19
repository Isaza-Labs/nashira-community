using System.Globalization;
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

    internal sealed class NoLoader : ISkillPromptLoader
    {
        public Task<string> LoadAsync(string toolList, CancellationToken ct) => Task.FromResult(string.Empty);
        public Task<IReadOnlyList<BuiltinSkill>> ListBuiltinsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<BuiltinSkill>>([]);
        public Task<bool> SaveBuiltinAsync(string name, string content, CancellationToken ct) => Task.FromResult(true);
        public void Invalidate() { }
    }

    internal sealed class NoRecorder : IValidationRecorder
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
    [InlineData("spec")]
    public async Task An_update_to_an_unknown_visibility_is_refused_and_an_unrelated_update_saves(string kind)
    {
        var interceptor = new ConnectionOwnershipInterceptor(new nashira_backend.Configuration.IntegrationsOptions { Hub = true });
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"visibility-{Guid.NewGuid()}").AddInterceptors(interceptor).Options);
        if (kind == "integration") db.Integrations.Add(Integration(Low, "Legacy", "legacy", hidden: false));
        else if (kind == "mcp") db.McpServers.Add(Server(Low, "legacy-srv", ConnectionOrigin.Legacy, ConnectionVisibility.Shared, null));
        else db.AiApiSpecs.Add(new AiApiSpec { AiApiSpecId = Low, Api = "legacy-api", Content = Yaml, AuthType = "none", IsActive = true });
        await db.SaveChangesAsync();

        // Unrelated: saves as before.
        if (kind == "integration") (await db.Integrations.SingleAsync()).Description = "changed";
        else if (kind == "mcp") (await db.McpServers.SingleAsync()).Description = "changed";
        else (await db.AiApiSpecs.SingleAsync()).BaseUrl = "https://changed.example.test";
        await db.SaveChangesAsync();

        if (kind == "integration") (await db.Integrations.SingleAsync()).Visibility = "team";
        else if (kind == "mcp") (await db.McpServers.SingleAsync()).Visibility = "team";
        else (await db.AiApiSpecs.SingleAsync()).Visibility = "team";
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
        var catalog = new PermissionCatalog(db, admin);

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

    internal static AiApiSpecController Specs(AppDbContext db, ICurrentUser user) =>
        new(db, new Index([]), user, new TemplateSecurityValidator(), new NoRecorder(), Kit.Audit(db, user),
            nashira_backend.Configuration.Modules.ModuleSelection.Parse(null));

    internal static AiPromptSkillController Skills(AppDbContext db, ICurrentUser user) =>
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
    [InlineData("mcp_server")]
    [InlineData("integration_action")]
    [InlineData("ai_prompt_skill")]
    public async Task A_restore_answers_a_hidden_record_as_a_missing_one_and_changes_nothing(string type)
    {
        await using var db = Kit.NewDb();
        var (specId, serverId, actionId, skillId) = (High, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        db.Integrations.Add(Integration(Low, "Hidden", "hidden", hidden: true, active: type != "integration"));
        db.AiApiSpecs.Add(new AiApiSpec { AiApiSpecId = specId, Api = "hidden-api", Content = Yaml, IntegrationId = Low, AuthType = "none", IsActive = false });
        var server = Server(serverId, "hidden-srv", ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, Guid.NewGuid());
        server.IsActive = false;
        db.McpServers.Add(server);
        db.IntegrationActions.Add(new IntegrationAction { IntegrationActionId = actionId, IntegrationId = Low, Name = "get", Method = "GET", Path = "/g", Enabled = true, IsActive = false });
        db.AiPromptSkills.Add(new AiPromptSkill { AiPromptSkillId = skillId, Name = "hidden-guide", Content = "# Guide\nPrivate.", IntegrationId = Low, IsActive = false });
        await db.SaveChangesAsync();
        var restore = new EntityRestoreService(db, Kit.NewUser("admin"));
        var id = type switch { "integration" => Low, "ai_api_spec" => specId, "mcp_server" => serverId, "integration_action" => actionId, _ => skillId };

        var missing = await NotFound(() => restore.RestoreAsync(type, Guid.NewGuid(), default));
        Assert.Equal(missing, await NotFound(() => restore.RestoreAsync(type, id, default)));
        var active = type switch
        {
            "integration" => (await db.Integrations.AsNoTracking().SingleAsync()).IsActive,
            "ai_api_spec" => (await db.AiApiSpecs.AsNoTracking().SingleAsync()).IsActive,
            "mcp_server" => (await db.McpServers.AsNoTracking().SingleAsync()).IsActive,
            "integration_action" => (await db.IntegrationActions.AsNoTracking().SingleAsync()).IsActive,
            _ => (await db.AiPromptSkills.AsNoTracking().SingleAsync()).IsActive,
        };
        Assert.False(active);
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

    // ── 1. one skip body for a skill import, whoever holds the name ─────────

    [Fact]
    public async Task Every_skill_import_skip_is_one_body_whoever_holds_the_name()
    {
        await using var db = Kit.NewDb();
        db.Integrations.Add(Integration(Low, "Hidden", "hidden", hidden: true));
        db.AiPromptSkills.Add(new AiPromptSkill { AiPromptSkillId = Guid.NewGuid(), Name = "hidden-guide", Content = "# Guide\nPrivate.", IntegrationId = Low, IsActive = true });
        db.AiPromptSkills.Add(new AiPromptSkill { AiPromptSkillId = Guid.NewGuid(), Name = "visible-guide", Content = "# Guide\nShared.", IsActive = true });
        await db.SaveChangesAsync();
        var admin = Kit.NewUser("admin");
        async Task<ImportSkillResult> Import(string name, bool overwrite) =>
            Assert.Single((await Skills(db, admin).Import(new ImportSkillsRequest
            {
                Files = [new ImportSkillFile { Name = name, Content = "# Guide\nNew." }], Overwrite = overwrite,
            }, default)).Value!.Results);
        string Body(ImportSkillResult r, string name) => JsonSerializer.Serialize(r).Replace(name, "<name>");

        var visibleSkip = Body(await Import("visible-guide", overwrite: false), "visible-guide");
        var hiddenSkip = Body(await Import("hidden-guide", overwrite: false), "hidden-guide");
        var hiddenOverwrite = Body(await Import("hidden-guide", overwrite: true), "hidden-guide");

        Assert.Equal(visibleSkip, hiddenSkip);
        Assert.Equal(visibleSkip, hiddenOverwrite);
        var skip = await Import("visible-guide", overwrite: false);
        Assert.Equal("skipped", skip.Status);
        Assert.Null(skip.AiPromptSkillId);
        Assert.Equal("a skill with this name already exists", skip.Error);
        // A visible holder with overwrite is still updated.
        Assert.Equal("updated", (await Import("visible-guide", overwrite: true)).Status);
        Assert.Equal("# Guide\nPrivate.", (await db.AiPromptSkills.AsNoTracking().SingleAsync(x => x.Name == "hidden-guide")).Content);
    }

    // ── 2a. the gateless step: two legacy servers with one name, lowest id ──

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_gateless_step_takes_the_lowest_id_of_two_legacy_servers(bool lowFirst)
    {
        await using var db = Kit.NewDb();
        var rows = new[] { Server(Low, "srv", ConnectionOrigin.Legacy, ConnectionVisibility.Shared, null),
                           Server(High, "srv", ConnectionOrigin.Legacy, ConnectionVisibility.Shared, null) };
        db.McpServers.AddRange(lowFirst ? rows : rows.Reverse());
        await db.SaveChangesAsync();
        var mcp = new Mcp();
        await new McpCallSnippetHandler(db, mcp).ExecuteAsync(Step("mcp_call", new { server = "srv", tool = "list_vms", arguments = new { } }), default);
        Assert.Equal([Low], mcp.Calls);
    }

    // ── 2d. the spec admin update route ────────────────────────────────────

    [Fact]
    public async Task The_spec_admin_update_answers_a_hidden_integrations_spec_as_missing_and_saves_nothing()
    {
        await using var db = Kit.NewDb();
        db.Integrations.Add(Integration(Low, "Hidden", "hidden", hidden: true));
        db.AiApiSpecs.Add(new AiApiSpec { AiApiSpecId = High, Api = "hidden-api", Content = Yaml, IntegrationId = Low, AuthType = "none", IsActive = true });
        await db.SaveChangesAsync();
        var admin = Kit.NewUser("admin");
        var change = new UpdateAiApiSpec { BaseUrl = "https://changed.example.test" };

        Assert.Equal(await NotFound(() => Specs(db, admin).Update(Guid.NewGuid(), change, default)),
            await NotFound(() => Specs(db, admin).Update(High, change, default)));
        Assert.Null((await db.AiApiSpecs.AsNoTracking().SingleAsync()).BaseUrl);
    }

    // ── 2e. which case-variant permission row survives ─────────────────────

    // A request is stored under the visible target's own spelling when it is not spelled exactly as one
    // (PermissionCatalog.StoredKey): "mcp:splunk" for the server "Splunk" is written as "mcp:Splunk", so that row
    // is the one spelled as requested, and survives, whether its id is the lower or the higher one. With no row
    // spelled so, the lowest id survives, and takes that spelling.
    [Theory]
    [InlineData("http", "mcp:splunk", false, false)]
    [InlineData("http", "mcp:SPLUNK", false, false)]
    [InlineData("http", "mcp:SPLUNK", false, true)]
    [InlineData("http", "mcp:splunk", true, false)]
    [InlineData("http", "mcp:SPLUNK", true, true)]
    [InlineData("chat", "mcp:splunk", false, false)]
    [InlineData("chat", "mcp:SPLUNK", false, false)]
    [InlineData("chat", "mcp:SPLUNK", false, true)]
    [InlineData("chat", "mcp:splunk", true, false)]
    [InlineData("chat", "mcp:SPLUNK", true, true)]
    public async Task The_row_spelled_as_requested_survives_else_the_lowest_id(string surface, string requested, bool canonicalHigherId, bool higherIdFirst)
    {
        await using var db = Kit.NewDb();
        var target = Guid.NewGuid();
        db.Users.Add(new User { UserId = target, Username = "t", Email = "t@example.test", PasswordHash = "x", IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        db.McpServers.Add(Server(Low, "Splunk", ConnectionOrigin.Legacy, ConnectionVisibility.Shared, null));
        // The server's own spelling, "mcp:Splunk", has the lower id or the higher one; "mcp:splunk" has the other
        // (the two inserted in either order).
        var canonicalId = canonicalHigherId ? High : Low;
        var canonical = new UserToolPermission { UserToolPermissionId = canonicalId, UserId = target, ToolDomain = "mcp:Splunk", IsActive = true };
        var variant = new UserToolPermission { UserToolPermissionId = canonicalHigherId ? Low : High, UserId = target, ToolDomain = "mcp:splunk", IsActive = true };
        var (lower, higher) = canonicalHigherId ? (variant, canonical) : (canonical, variant);
        db.UserToolPermissions.AddRange(higherIdFirst ? [higher, lower] : [lower, higher]);
        await db.SaveChangesAsync();
        var admin = Kit.NewUser("admin");
        await WritePermissionAsync(db, admin, surface, target, requested);

        var kept = Assert.Single(await db.UserToolPermissions.AsNoTracking().Where(p => p.UserId == target).ToListAsync());
        Assert.Equal(("mcp:Splunk", canonicalId), (kept.ToolDomain, kept.UserToolPermissionId));
    }

    [Theory]
    [InlineData("http")]
    [InlineData("chat")]
    public async Task With_no_row_spelled_as_the_target_the_lowest_id_survives_and_takes_its_spelling(string surface)
    {
        await using var db = Kit.NewDb();
        var target = Guid.NewGuid();
        db.Users.Add(new User { UserId = target, Username = "t", Email = "t@example.test", PasswordHash = "x", IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        db.McpServers.Add(Server(Low, "Splunk", ConnectionOrigin.Legacy, ConnectionVisibility.Shared, null));
        db.UserToolPermissions.AddRange(
            new UserToolPermission { UserToolPermissionId = High, UserId = target, ToolDomain = "mcp:splunk", IsActive = true },
            new UserToolPermission { UserToolPermissionId = Low, UserId = target, ToolDomain = "mcp:SPLUNK", IsActive = true });
        await db.SaveChangesAsync();
        var admin = Kit.NewUser("admin");
        await WritePermissionAsync(db, admin, surface, target, "mcp:splunk");

        var kept = Assert.Single(await db.UserToolPermissions.AsNoTracking().Where(p => p.UserId == target).ToListAsync());
        Assert.Equal(("mcp:Splunk", Low), (kept.ToolDomain, kept.UserToolPermissionId));
    }

    // ── 2f. a written row takes the visible target's own spelling ──────────

    // One older row that differs only by case from the visible server "splunk" ("mcp:SPLUNK"), or none: a write by
    // either spelling, or with the kind prefix typed in capitals, leaves one row, stored as "mcp:splunk" (the old row
    // updated in place, not replaced). Left as "mcp:SPLUNK", it would read as someone else's as soon as someone
    // registers a private "SPLUNK".
    [Theory]
    [InlineData("http", "mcp:SPLUNK", "mcp:splunk")]
    [InlineData("http", "mcp:SPLUNK", "mcp:SPLUNK")]
    [InlineData("http", "mcp:SPLUNK", "MCP:splunk")]
    [InlineData("http", null, "MCP:splunk")]
    [InlineData("chat", "mcp:SPLUNK", "mcp:splunk")]
    [InlineData("chat", "mcp:SPLUNK", "mcp:SPLUNK")]
    [InlineData("chat", "mcp:SPLUNK", "MCP:splunk")]
    [InlineData("chat", null, "MCP:splunk")]
    public async Task A_write_stores_the_visible_targets_own_spelling_on_an_older_row_or_a_new_one(string surface, string? existing, string requested)
    {
        await using var db = Kit.NewDb();
        var target = Guid.NewGuid();
        db.Users.Add(new User { UserId = target, Username = "t", Email = "t@example.test", PasswordHash = "x", IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        db.McpServers.Add(Server(Low, "splunk", ConnectionOrigin.Legacy, ConnectionVisibility.Shared, null));
        if (existing is not null)
            db.UserToolPermissions.Add(new UserToolPermission { UserToolPermissionId = High, UserId = target, ToolDomain = existing, IsActive = true });
        await db.SaveChangesAsync();
        var admin = Kit.NewUser("admin");
        await WritePermissionAsync(db, admin, surface, target, requested);

        var row = Assert.Single(await db.UserToolPermissions.AsNoTracking().Where(p => p.UserId == target).ToListAsync());
        Assert.Equal("mcp:splunk", row.ToolDomain);
        Assert.True(row.CanRead);
        if (existing is not null) Assert.Equal(High, row.UserToolPermissionId);
    }

    // ── 2g. a deleted visible target does not unmask a live hidden one ─────

    // A shared "Splunk" was deleted; a shared "splunk" and someone else's owner-only "Splunk" are live. The row
    // "mcp:Splunk" is the hidden server's: the deleted shared one's spelling does not make it the caller's to read or
    // change, from either side, by a setting, by the hidden spelling typed by hand, or by inherit.
    [Theory]
    [InlineData("http")]
    [InlineData("chat")]
    public async Task A_deleted_shared_server_spelled_as_someones_private_one_does_not_unmask_its_rows(string surface)
    {
        await using var db = Kit.NewDb();
        var target = Guid.NewGuid();
        db.Users.Add(new User { UserId = target, Username = "t", Email = "t@example.test", PasswordHash = "x", IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        var deleted = Server(Guid.NewGuid(), "Splunk", ConnectionOrigin.Hub, ConnectionVisibility.Shared, Guid.NewGuid());
        deleted.IsActive = false;
        db.McpServers.AddRange(
            deleted,
            Server(Guid.NewGuid(), "splunk", ConnectionOrigin.Hub, ConnectionVisibility.Shared, Guid.NewGuid()),
            Server(Guid.NewGuid(), "Splunk", ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, Guid.NewGuid()));
        var stamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        db.UserToolPermissions.AddRange(
            new UserToolPermission { UserToolPermissionId = Low, UserId = target, ToolDomain = "mcp:Splunk", IsActive = true, UpdatedAt = stamp },
            new UserToolPermission { UserToolPermissionId = High, UserId = target, ToolDomain = "mcp:splunk", CanRead = true, IsActive = true, UpdatedAt = stamp });
        await db.SaveChangesAsync();
        var admin = Kit.NewUser("admin");
        var permissions = new PermissionsController(db, admin, new PermissionCatalog(db, admin), Kit.Audit(db, admin));
        async Task AssertHiddenRowUntouched()
        {
            var row = await db.UserToolPermissions.AsNoTracking().SingleAsync(p => p.UserToolPermissionId == Low);
            Assert.Equal(("mcp:Splunk", false, false, false, stamp), (row.ToolDomain, row.CanRead, row.CanWrite, row.CanExecute, row.UpdatedAt));
        }

        foreach (var key in new[] { "mcp:splunk", "mcp:Splunk" })
        {
            var only = Assert.Single(Assert.IsAssignableFrom<IEnumerable<TargetPermissionItem>>(
                Assert.IsType<OkObjectResult>((await permissions.GetForTarget(key, default)).Result).Value));
            Assert.Equal(("mcp:splunk", true), (only.ToolDomain, only.CanRead));
        }
        var forUser = Assert.IsAssignableFrom<IEnumerable<PermissionItem>>(Assert.IsType<OkObjectResult>((await permissions.GetForUser(target, default)).Result).Value);
        Assert.Equal("mcp:splunk", Assert.Single(forUser).ToolDomain);

        await WritePermissionAsync(db, admin, surface, target, "mcp:splunk", canWrite: true);
        await AssertHiddenRowUntouched();
        await WritePermissionAsync(db, admin, surface, target, "mcp:Splunk");
        await AssertHiddenRowUntouched();
        var visible = await db.UserToolPermissions.AsNoTracking().SingleAsync(p => p.UserToolPermissionId == High);
        Assert.Equal(("mcp:splunk", true, false), (visible.ToolDomain, visible.CanRead, visible.CanWrite));
        await WritePermissionAsync(db, admin, surface, target, "mcp:splunk", inherit: true);
        await AssertHiddenRowUntouched();
        Assert.Equal(new[] { "mcp:Splunk" }, await db.UserToolPermissions.AsNoTracking().Where(p => p.UserId == target).Select(p => p.ToolDomain).ToListAsync());
    }

    // A permission write for one user, through the HTTP endpoint or the chat tool.
    private static async Task WritePermissionAsync(AppDbContext db, ICurrentUser admin, string surface, Guid target, string requested,
        bool canWrite = false, bool inherit = false)
    {
        db.ChangeTracker.Clear();
        if (surface == "http")
            await new PermissionsController(db, admin, new PermissionCatalog(db, admin), Kit.Audit(db, admin)).UpsertForUser(target, new UpdatePermissionsRequest
            {
                Permissions = [new PermissionItem { ToolDomain = requested, CanRead = true, CanWrite = canWrite, Inherit = inherit ? true : null }],
            }, default);
        else
            await new SetUserPermissionsHandler(db, admin, new PermissionCatalog(db, admin)).ExecuteAsync(JsonSerializer.SerializeToElement(new
            {
                user_id = target.ToString(), permissions = new[] { new { tool_domain = requested, can_read = true, can_write = canWrite, inherit } },
            }), default);
        db.ChangeTracker.Clear();
    }

    // ── 2h. the audit trail leaves out a hidden integration's actions ──────

    // An admin's own owner-only hub integration: the test bench's rows about its actions (which name the integration,
    // the action, its method and path) are on the trail for that admin, and absent for another admin, by entity type
    // or not, and by id. A shared hub integration's action rows are there for both.
    [Fact]
    public async Task The_audit_trail_leaves_out_rows_about_a_hidden_integrations_actions()
    {
        await using var db = Kit.NewDb();
        var owner = Kit.NewUser("admin");
        var other = Kit.NewUser("admin");
        var mine = Integration(Low, "Private Billing", "private-billing", hidden: true);
        mine.OwnerUserId = owner.UserId;
        var shared = Integration(High, "Shared Billing", "shared-billing", hidden: true);
        shared.Visibility = ConnectionVisibility.Shared;
        db.Integrations.AddRange(mine, shared);
        IntegrationAction ActionOf(IntegrationEntity i, bool active) => new()
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = i.IntegrationId, Name = "void_invoice", Method = "POST",
            Path = "/invoices/void", Enabled = true, IsActive = active,
        };
        var (mineLive, mineRetired, sharedAction) = (ActionOf(mine, true), ActionOf(mine, false), ActionOf(shared, true));
        db.IntegrationActions.AddRange(mineLive, mineRetired, sharedAction);
        await db.SaveChangesAsync();
        foreach (var a in new[] { mineLive, mineRetired, sharedAction })
            await Kit.Audit(db, owner).LogAsync("integration_action", a.IntegrationActionId, "test",
                after: new { integration = a.IntegrationId == Low ? mine.Name : shared.Name, action = a.Name, method = a.Method, path = a.Path });
        var hiddenIds = new Guid?[] { mineLive.IntegrationActionId, mineRetired.IntegrationActionId };
        var hiddenEvent = await db.AuditEvents.AsNoTracking().Where(e => e.EntityId == mineLive.IntegrationActionId).Select(e => e.AuditEventId).SingleAsync();

        AuditController Audit(ICurrentUser user) => new(db, user, new EntityRestoreService(db, user), Kit.Audit(db, user));
        static List<nashira_backend.Data.DTos.Audit.AuditEventSummary> Items(ActionResult<nashira_backend.Data.DTos.ListResponse<nashira_backend.Data.DTos.Audit.AuditEventSummary>> r) =>
            Assert.IsType<nashira_backend.Data.DTos.ListResponse<nashira_backend.Data.DTos.Audit.AuditEventSummary>>(Assert.IsType<OkObjectResult>(r.Result).Value).Items.ToList();

        foreach (var entityType in new[] { "integration_action", null })
        {
            var seen = Items(await Audit(other).Get(entityType: entityType, limit: 200));
            Assert.DoesNotContain(seen, e => hiddenIds.Contains(e.EntityId));
            Assert.Contains(seen, e => e.EntityId == sharedAction.IntegrationActionId);
            var own = Items(await Audit(owner).Get(entityType: entityType, limit: 200));
            Assert.Contains(own, e => e.EntityId == mineLive.IntegrationActionId);
            Assert.Contains(own, e => e.EntityId == mineRetired.IntegrationActionId);
            Assert.Contains(own, e => e.EntityId == sharedAction.IntegrationActionId);
        }
        Assert.Empty(Items(await Audit(other).Get(entityId: mineLive.IntegrationActionId)));
        await Assert.ThrowsAsync<NotFoundException>(() => Audit(other).GetById(hiddenEvent, default));
        Assert.NotNull((await Audit(owner).GetById(hiddenEvent, default)).Value);
    }

    // ── 2 (optional): nothing of a hidden row is read before the decision ──

    private sealed class Reads : IMaterializationInterceptor
    {
        public int Specs, Skills, Servers, Integrations;
        public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
        {
            switch (entity)
            {
                case AiApiSpec: Specs++; break;
                case AiPromptSkill: Skills++; break;
                case McpServer: Servers++; break;
                case IntegrationEntity: Integrations++; break;
            }
            return entity;
        }
    }

    [Fact]
    public async Task Admin_routes_and_restore_read_nothing_of_a_hidden_row()
    {
        var reads = new Reads();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"reads-{Guid.NewGuid()}").AddInterceptors(reads).Options);
        db.Integrations.Add(Integration(Low, "Hidden", "hidden", hidden: true));
        db.AiApiSpecs.Add(new AiApiSpec { AiApiSpecId = High, Api = "hidden-api", Content = Yaml, IntegrationId = Low, AuthType = "none", IsActive = true });
        var skillId = Guid.NewGuid();
        db.AiPromptSkills.Add(new AiPromptSkill { AiPromptSkillId = skillId, Name = "hidden-guide", Content = "# Guide\nPrivate.", IntegrationId = Low, IsActive = true });
        var serverId = Guid.NewGuid();
        db.McpServers.Add(Server(serverId, "hidden-srv", ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, Guid.NewGuid()));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var admin = Kit.NewUser("admin");

        await NotFound(() => Specs(db, admin).GetById(High, default));
        await NotFound(() => Skills(db, admin).GetById(skillId, default));
        await NotFound(() => Servers(db, admin, new Mcp()).GetById(serverId, default));
        var restore = new EntityRestoreService(db, admin);
        await NotFound(() => restore.RestoreAsync("integration", Low, default));
        await NotFound(() => restore.RestoreAsync("mcp_server", serverId, default));

        Assert.Equal((0, 0, 0, 0), (reads.Specs, reads.Skills, reads.Servers, reads.Integrations));
    }

    // ── 2 (optional): one 409 sentence for a taken API name ────────────────

    [Fact]
    public async Task A_taken_api_name_reads_the_same_whoever_holds_it()
    {
        async Task<string> Attempt(bool hiddenOwner)
        {
            await using var db = Kit.NewDb();
            db.Integrations.Add(Integration(Low, "Owner", "owner", hidden: hiddenOwner));
            db.Integrations.Add(Integration(High, "Mine", "mine", hidden: false));
            db.AiApiSpecs.Add(new AiApiSpec { AiApiSpecId = Guid.NewGuid(), Api = "w-api", Content = Yaml, IntegrationId = Low, AuthType = "none", IsActive = true });
            await db.SaveChangesAsync();
            return (await Assert.ThrowsAsync<ConflictException>(() => Catalog(db, Kit.NewUser("admin"))
                .AttachSpecAsync(High, new AttachSpecRequest { Api = "w-api", Content = Yaml }, default))).Message;
        }
        Assert.Equal(await Attempt(hiddenOwner: false), await Attempt(hiddenOwner: true));
        Assert.DoesNotContain("Owner", await Attempt(hiddenOwner: false));
    }

    // ── 2 (optional): a revived skill belongs to whoever revives it ────────

    [Fact]
    public async Task A_revived_skill_does_not_keep_or_show_its_old_author()
    {
        await using var db = Kit.NewDb();
        db.Integrations.Add(Integration(High, "Mine", "mine", hidden: false));
        var oldAuthor = Guid.NewGuid();
        db.AiPromptSkills.Add(new AiPromptSkill { AiPromptSkillId = Guid.NewGuid(), Name = "guide", Content = "# Old\nGone.", CreatedBy = oldAuthor, IsActive = false });
        await db.SaveChangesAsync();
        var admin = Kit.NewUser("admin");

        var revived = await Catalog(db, admin).AttachSkillAsync(High, new AttachSkillRequest { Name = "guide", Content = "# Guide\nRead first." }, default);
        Assert.Equal(admin.UserId, revived.CreatedBy);
        Assert.Equal(admin.UserId, (await db.AiPromptSkills.AsNoTracking().SingleAsync()).CreatedBy);
    }

    // A live skill with the name is found before a deleted one: attaching the name elsewhere is a conflict,
    // not a revival of the deleted row next to the live one.
    [Fact]
    public async Task A_live_skill_is_found_before_a_deleted_one_with_its_name()
    {
        await using var db = Kit.NewDb();
        db.Integrations.Add(Integration(High, "Mine", "mine", hidden: false));
        var other = Guid.NewGuid();
        db.Integrations.Add(Integration(other, "Other", "other", hidden: false));
        // The deleted one sorts first by id.
        db.AiPromptSkills.Add(new AiPromptSkill { AiPromptSkillId = Low, Name = "guide", Content = "# Old\nGone.", IsActive = false });
        db.AiPromptSkills.Add(new AiPromptSkill { AiPromptSkillId = Guid.NewGuid(), Name = "guide", Content = "# Live\nHere.", IntegrationId = other, IsActive = true });
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<ConflictException>(() => Catalog(db, Kit.NewUser("admin"))
            .AttachSkillAsync(High, new AttachSkillRequest { Name = "guide", Content = "# Guide\nRead first." }, default));
        Assert.False((await db.AiPromptSkills.AsNoTracking().SingleAsync(x => x.AiPromptSkillId == Low)).IsActive);
    }

    // ── 2 (optional): the slug query counts a caller's own rows only when signed in ──

    private sealed class Anonymous : ICurrentUser
    {
        public Guid UserId => Guid.Empty;
        public string? Username => null;
        public IReadOnlyList<string> Roles => [];
        public bool IsAuthenticated => false;
    }

    [Fact]
    public async Task A_caller_who_is_not_signed_in_owns_no_private_slug()
    {
        await using var db = Kit.NewDb();
        var row = Integration(Low, "Old Billing", "billing", hidden: true);
        row.OwnerUserId = Guid.Empty;
        db.Integrations.Add(row);
        await db.SaveChangesAsync();
        var anonymous = new Anonymous();
        var made = await new IntegrationController(db, anonymous, Proxy<IIntegrationHealthChecker>(), null!, Catalog(db, anonymous), Kit.Audit(db, anonymous),
            Proxy<IIntegrationOAuthTokenService>()).Post(new CreateIntegration { Name = "Billing", Type = "generic", BaseUrl = "https://new.example.test" }, default);
        Assert.Equal("billing", ((IntegrationResponse)((ObjectResult)made.Result!).Value!).Slug);
    }

    // ── 3. F3: an admin works only on permission targets they can see ──────

    private static async Task<(AppDbContext Db, Guid Target, Kit.User Owner)> PermissionWorldAsync()
    {
        var db = Kit.NewDb();
        var owner = Kit.NewUser("operator");
        var target = owner.UserId;
        db.Users.Add(new User { UserId = target, Username = "owner", Email = "o@example.test", PasswordHash = "x", IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        var hidden = Integration(Low, "Private Billing", "private-billing", hidden: true);
        hidden.OwnerUserId = owner.UserId;
        db.Integrations.Add(hidden);
        db.McpServers.Add(Server(High, "private-srv", ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, owner.UserId));
        db.AiApiSpecs.Add(new AiApiSpec { AiApiSpecId = Guid.NewGuid(), Api = "private-api", Content = Yaml, IntegrationId = Low, AuthType = "none", IsActive = true });
        db.Integrations.Add(Integration(Guid.NewGuid(), "Shared Billing", "shared-billing", hidden: false));
        // A restriction the owner's own admin set earlier, on the owner's private integration.
        db.UserToolPermissions.Add(new UserToolPermission { UserToolPermissionId = Guid.NewGuid(), UserId = target, ToolDomain = "integration:private-billing", IsActive = true });
        db.UserToolPermissions.Add(new UserToolPermission { UserToolPermissionId = Guid.NewGuid(), UserId = target, ToolDomain = "integration:shared-billing", IsActive = true });
        await db.SaveChangesAsync();
        return (db, target, owner);
    }

    [Fact]
    public async Task Permission_lists_leave_out_targets_the_admin_cannot_see()
    {
        var (db, _, _) = await PermissionWorldAsync();
        await using var owned = db;
        var admin = Kit.NewUser("admin");
        var catalog = new PermissionCatalog(db, admin);

        var http = JsonSerializer.Serialize(((OkObjectResult)(await new PermissionsController(db, admin, catalog, Kit.Audit(db, admin)).GetDomains(default)).Result!).Value);
        var chat = (await new ListPermissionDomainsHandler(catalog).ExecuteAsync(JsonSerializer.SerializeToElement(new { }), default)).GetRawText();
        foreach (var text in new[] { http, chat })
        {
            Assert.DoesNotContain("private-billing", text);
            Assert.DoesNotContain("private-srv", text);
            Assert.DoesNotContain("private-api", text);
            Assert.Contains("shared-billing", text);
        }
        foreach (var key in new[] { "integration:private-billing", "mcp:private-srv", "api:private-api" })
            Assert.False(await catalog.ExistsAsync(key, default));
    }

    [Theory]
    [InlineData("http", false)]
    [InlineData("http", true)]
    [InlineData("chat", false)]
    [InlineData("chat", true)]
    public async Task Setting_or_clearing_a_hidden_target_answers_as_for_an_unknown_one(string surface, bool inherit)
    {
        async Task<string> Attempt(string key)
        {
            var (db, target, _) = await PermissionWorldAsync();
            await using var owned = db;
            var admin = Kit.NewUser("admin");
            var catalog = new PermissionCatalog(db, admin);
            string answer;
            if (surface == "http")
            {
                var e = await Assert.ThrowsAsync<ValidationException>(() => new PermissionsController(db, admin, catalog, Kit.Audit(db, admin)).UpsertForUser(target,
                    new UpdatePermissionsRequest { Permissions = [new PermissionItem { ToolDomain = key, Inherit = inherit ? true : null }] }, default));
                answer = $"{e.Status}|{e.Code}|{e.Message}";
            }
            else
                answer = (await new SetUserPermissionsHandler(db, admin, catalog).ExecuteAsync(JsonSerializer.SerializeToElement(new
                {
                    user_id = target.ToString(), permissions = new[] { new { tool_domain = key, can_read = true, inherit } },
                }), default)).GetRawText();
            // The stored rows did not change.
            Assert.Equal(2, await db.UserToolPermissions.CountAsync(p => p.UserId == target));
            return answer.Replace(key, "<key>");
        }

        Assert.Equal(await Attempt("integration:nowhere-billing"), await Attempt("integration:private-billing"));
        Assert.Equal(await Attempt("mcp:nowhere-srv"), await Attempt("mcp:private-srv"));
        Assert.Equal(await Attempt("api:nowhere-api"), await Attempt("api:private-api"));
    }

    // Reading a user's permissions (HTTP, chat, and the update's own response and audit record) leaves out
    // rows on targets the admin cannot see; the guard still enforces them for the user.
    [Fact]
    public async Task Rows_on_hidden_targets_are_not_shown_and_stay_enforced()
    {
        var (db, target, owner) = await PermissionWorldAsync();
        await using var owned = db;
        var admin = Kit.NewUser("admin");
        var catalog = new PermissionCatalog(db, admin);
        var controller = new PermissionsController(db, admin, catalog, Kit.Audit(db, admin));

        var read = JsonSerializer.Serialize(((OkObjectResult)(await controller.GetForUser(target, default)).Result!).Value);
        var chatRead = (await new GetUserPermissionsHandler(db, admin, catalog).ExecuteAsync(JsonSerializer.SerializeToElement(new { user_id = target.ToString() }), default)).GetRawText();
        var written = JsonSerializer.Serialize(((OkObjectResult)(await controller.UpsertForUser(target, new UpdatePermissionsRequest
        {
            Permissions = [new PermissionItem { ToolDomain = "integration:shared-billing", CanRead = true }],
        }, default)).Result!).Value);
        var chatWritten = (await new SetUserPermissionsHandler(db, admin, catalog).ExecuteAsync(JsonSerializer.SerializeToElement(new
        {
            user_id = target.ToString(), permissions = new[] { new { tool_domain = "integration:shared-billing", can_read = true } },
        }), default)).GetRawText();
        var audit = string.Join("\n", await db.AuditEvents.AsNoTracking().Select(e => (e.BeforeJson ?? "") + (e.AfterJson ?? "")).ToListAsync());
        foreach (var text in new[] { read, chatRead, written, chatWritten, audit })
        {
            Assert.DoesNotContain("private-billing", text);
            Assert.Contains("shared-billing", text);
        }

        // Still in force for the user it restricts (the owner, who can see the integration).
        Assert.Equal(2, await db.UserToolPermissions.CountAsync(p => p.UserId == target));
        var guard = new ToolResourceGuard(db, owner, new Index([]), new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), NullLogger<ToolResourceGuard>.Instance);
        Assert.NotNull(await guard.DenyReasonAsync("list_integrations", JsonSerializer.SerializeToElement(new { name = "Private Billing" }), default));
    }

    // ── 4. F5: two visible connections with one name are ambiguous ─────────

    [Fact]
    public async Task Two_visible_servers_with_one_name_are_ambiguous_and_a_hidden_one_never_is()
    {
        var me = Kit.NewUser("operator");
        async Task<(string Chat, SnippetResult Step, bool ReadOnly, List<Guid> Calls)> Run(bool secondVisible)
        {
            await using var db = Kit.NewDb();
            var shared = Server(High, "srv", ConnectionOrigin.Legacy, ConnectionVisibility.Shared, null);
            shared.TrustToolHints = true;
            db.McpServers.Add(shared);
            // Visible: a shared hub server (someone else's). Not visible: someone else's owner-only one. (The caller's own
            // owner-only server is not ambiguous with a shared one: it wins; see Own_server_wins_over_a_shared_one_with_its_name.)
            db.McpServers.Add(Server(Low, "srv", ConnectionOrigin.Hub,
                secondVisible ? ConnectionVisibility.Shared : ConnectionVisibility.OwnerOnly, Guid.NewGuid()));
            db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = High, Name = "list_vms", Enabled = true, IsActive = true, ReadOnlyHint = true });
            await db.SaveChangesAsync();
            var mcp = new Mcp();
            var args = JsonSerializer.SerializeToElement(new { server = "srv", tool = "list_vms", arguments = new { } });
            var chat = (await new McpCallHandler(db, me, mcp, NullLogger<McpCallHandler>.Instance).ExecuteAsync(args, default)).GetRawText();
            var gate = new ToolCallGate(db, me, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new AllowAll(), Kit.Audit(db, me),
                new Index([]), NullLogger<ToolCallGate>.Instance, new CallApprovalService(db, me, Kit.Audit(db, me), TimeProvider.System));
            var step = await new McpCallSnippetHandler(db, mcp, gate).ExecuteAsync(Step("mcp_call", new { server = "srv", tool = "list_vms", arguments = new { } }), default);
            var readOnly = await new ToolAutonomyResolver(db, new Index([]), NullLogger<ToolAutonomyResolver>.Instance, me).IsReadOnlyCallAsync("mcp_call", args, default);
            return (chat, step, readOnly, mcp.Calls);
        }

        var ambiguous = await Run(secondVisible: true);
        var message = "MCP server reference 'srv' is ambiguous: more than one visible MCP server matches";
        Assert.Equal(message, JsonDocument.Parse(ambiguous.Chat).RootElement.GetProperty("error").GetString());
        Assert.Equal("ambiguous_reference", JsonDocument.Parse(ambiguous.Chat).RootElement.GetProperty("error_code").GetString());
        Assert.True(nashira_backend.Services.Ai.Tools.ToolFailure.IsFinalCode(JsonDocument.Parse(ambiguous.Chat).RootElement.GetProperty("error_code").GetString()));
        Assert.Equal(message, ambiguous.Step.Error);
        Assert.Equal("ambiguous_reference", ambiguous.Step.ErrorCode);
        Assert.False(ambiguous.ReadOnly);
        Assert.Empty(ambiguous.Calls);

        var single = await Run(secondVisible: false);
        Assert.DoesNotContain("ambiguous", single.Chat);
        Assert.True(single.Step.Success, single.Step.Error);
        Assert.True(single.ReadOnly);
        Assert.Equal([High, High], single.Calls);
    }

    [Theory]
    [InlineData("slug")]
    [InlineData("name")]
    public async Task Two_visible_integrations_for_one_reference_are_ambiguous_in_a_step_and_a_hidden_one_never_is(string by)
    {
        var me = Kit.NewUser("operator");
        async Task<SnippetResult> Run(bool secondVisible)
        {
            await using var db = Kit.NewDb();
            // By slug: both carry the slug "billing". By name: both are named "billing" (any case) and neither
            // slug is "billing", so the name step decides.
            var shared = Integration(High, "Billing", by == "slug" ? "billing" : "billing-shared", hidden: false);
            var other = Integration(Low, by == "name" ? "billing" : "Other", by == "slug" ? "billing" : "billing-mine", hidden: true);
            other.OwnerUserId = secondVisible ? me.UserId : Guid.NewGuid();
            db.Integrations.AddRange(shared, other);
            db.IntegrationActions.Add(new IntegrationAction { IntegrationActionId = Guid.NewGuid(), IntegrationId = High, Name = "get", Method = "GET", Path = "/g", Enabled = true, IsActive = true });
            await db.SaveChangesAsync();
            var gate = new ToolCallGate(db, me, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new AllowAll(), Kit.Audit(db, me),
                new Index([]), NullLogger<ToolCallGate>.Instance, new CallApprovalService(db, me, Kit.Audit(db, me), TimeProvider.System));
            return await new IntegrationActionSnippetHandler(db, new RedirectRefusalMappingTests.NoAuth(), new RedirectRefusalMappingTests.PassthroughSecrets(),
                    new RedirectRefusalMappingTests.AllowAllGuard(), new RedirectRefusalMappingTests.RedirectingFactory(), NullLogger<IntegrationActionSnippetHandler>.Instance, gate)
                .ExecuteAsync(Step("integration_action", new { integration = "billing", action = "get" }), default);
        }

        var ambiguous = await Run(secondVisible: true);
        Assert.Equal("integration reference 'billing' is ambiguous: more than one visible integration matches", ambiguous.Error);
        Assert.Equal("ambiguous_reference", ambiguous.ErrorCode);
        var single = await Run(secondVisible: false);
        Assert.DoesNotContain("ambiguous", single.Error ?? "");
        Assert.NotEqual("not_found", single.ErrorCode);
    }

    // ── G1: a deleted private target stays hidden in every read ───────────

    private static async Task<(AppDbContext Db, Guid Target, Kit.User Owner)> DeletedTargetsWorldAsync()
    {
        var db = Kit.NewDb();
        var owner = Kit.NewUser("admin");
        var target = owner.UserId;
        db.Users.Add(new User { UserId = target, Username = "owner", Email = "o@example.test", PasswordHash = "x", IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        // Deleted: the owner's private integration, the owner's private MCP server, and a spec of the owner's
        // (live) private integration.
        var gone = Integration(Low, "Deleted Billing", "deleted-billing", hidden: true, active: false);
        gone.OwnerUserId = owner.UserId;
        var live = Integration(High, "Live Private", "live-private", hidden: true);
        live.OwnerUserId = owner.UserId;
        db.Integrations.AddRange(gone, live);
        var server = Server(Guid.NewGuid(), "deleted-srv", ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, owner.UserId);
        server.IsActive = false;
        db.McpServers.Add(server);
        db.AiApiSpecs.Add(new AiApiSpec { AiApiSpecId = Guid.NewGuid(), Api = "deleted-api", Content = Yaml, IntegrationId = High, AuthType = "none", IsActive = false });
        db.Integrations.Add(Integration(Guid.NewGuid(), "Shared Billing", "shared-billing", hidden: false));
        foreach (var key in new[] { "integration:deleted-billing", "mcp:deleted-srv", "api:deleted-api", "integration:shared-billing" })
            db.UserToolPermissions.Add(new UserToolPermission { UserToolPermissionId = Guid.NewGuid(), UserId = target, ToolDomain = key, IsActive = true });
        await db.SaveChangesAsync();
        return (db, target, owner);
    }

    [Fact]
    public async Task Rows_on_deleted_private_targets_stay_hidden_from_another_admin_and_shown_to_the_owner()
    {
        var (db, target, owner) = await DeletedTargetsWorldAsync();
        await using var owned = db;
        async Task<string> Reads(ICurrentUser caller)
        {
            var catalog = new PermissionCatalog(db, caller);
            var controller = new PermissionsController(db, caller, catalog, Kit.Audit(db, caller));
            var http = JsonSerializer.Serialize(((OkObjectResult)(await controller.GetForUser(target, default)).Result!).Value);
            var chat = (await new GetUserPermissionsHandler(db, caller, catalog).ExecuteAsync(JsonSerializer.SerializeToElement(new { user_id = target.ToString() }), default)).GetRawText();
            var put = JsonSerializer.Serialize(((OkObjectResult)(await controller.UpsertForUser(target, new UpdatePermissionsRequest
            {
                Permissions = [new PermissionItem { ToolDomain = "integration:shared-billing", CanRead = true }],
            }, default)).Result!).Value);
            var set = (await new SetUserPermissionsHandler(db, caller, catalog).ExecuteAsync(JsonSerializer.SerializeToElement(new
            {
                user_id = target.ToString(), permissions = new[] { new { tool_domain = "integration:shared-billing", can_read = true } },
            }), default)).GetRawText();
            var audit = string.Join("\n", await db.AuditEvents.AsNoTracking().Where(e => e.UserId == caller.UserId).Select(e => (e.BeforeJson ?? "") + (e.AfterJson ?? "")).ToListAsync());
            return string.Join("\n", http, chat, put, set, audit);
        }

        var other = await Reads(Kit.NewUser("admin"));
        foreach (var key in new[] { "deleted-billing", "deleted-srv", "deleted-api" })
            Assert.DoesNotContain(key, other);
        Assert.Contains("shared-billing", other);

        var mine = await Reads(owner);
        foreach (var key in new[] { "deleted-billing", "deleted-srv", "deleted-api" })
            Assert.Contains(key, mine);
        // Still stored, and still in force.
        Assert.Equal(4, await db.UserToolPermissions.CountAsync(p => p.UserId == target));
    }

    [Theory]
    [InlineData("http")]
    [InlineData("chat")]
    public async Task Setting_a_deleted_private_target_answers_as_for_an_unknown_one(string surface)
    {
        async Task<string> Attempt(string key)
        {
            var (db, target, _) = await DeletedTargetsWorldAsync();
            await using var owned = db;
            var admin = Kit.NewUser("admin");
            var catalog = new PermissionCatalog(db, admin);
            string answer;
            if (surface == "http")
            {
                var e = await Assert.ThrowsAsync<ValidationException>(() => new PermissionsController(db, admin, catalog, Kit.Audit(db, admin)).UpsertForUser(target,
                    new UpdatePermissionsRequest { Permissions = [new PermissionItem { ToolDomain = key, Inherit = true }] }, default));
                answer = $"{e.Status}|{e.Code}|{e.Message}";
            }
            else
                answer = (await new SetUserPermissionsHandler(db, admin, catalog).ExecuteAsync(JsonSerializer.SerializeToElement(new
                {
                    user_id = target.ToString(), permissions = new[] { new { tool_domain = key, can_read = true, inherit = true } },
                }), default)).GetRawText();
            Assert.Equal(4, await db.UserToolPermissions.CountAsync(p => p.UserId == target));
            return answer.Replace(key, "<key>");
        }
        Assert.Equal(await Attempt("integration:nowhere"), await Attempt("integration:deleted-billing"));
        Assert.Equal(await Attempt("mcp:nowhere"), await Attempt("mcp:deleted-srv"));
        Assert.Equal(await Attempt("api:nowhere"), await Attempt("api:deleted-api"));
    }

    // ── G2: one refused item changes nothing (chat and HTTP) ───────────────

    [Theory]
    [InlineData("valid,hidden")]
    [InlineData("valid,unknown")]
    [InlineData("hidden,valid")]
    [InlineData("valid,shape")]
    public async Task A_bulk_update_with_one_refused_item_saves_nothing(string items)
    {
        async Task<string> Run(string surface)
        {
            var (db, target, _) = await PermissionWorldAsync();
            await using var owned = db;
            var admin = Kit.NewUser("admin");
            var catalog = new PermissionCatalog(db, admin);
            var before = string.Join(",", await db.UserToolPermissions.AsNoTracking().Where(p => p.UserId == target)
                .OrderBy(p => p.ToolDomain).Select(p => $"{p.ToolDomain}:{p.CanRead}{p.CanWrite}{p.CanExecute}").ToListAsync());
            var keys = items.Split(',').Select(k => k switch
            {
                "valid" => "integration:shared-billing",
                "hidden" => "integration:private-billing",
                "unknown" => "integration:nowhere-billing",
                _ => null,
            }).ToList();
            string answer;
            if (surface == "chat")
            {
                var perms = keys.Select(k => k is null ? (object)"not an object" : new { tool_domain = k, can_read = true, can_write = true, can_execute = true }).ToArray();
                answer = (await new SetUserPermissionsHandler(db, admin, catalog).ExecuteAsync(JsonSerializer.SerializeToElement(new
                {
                    user_id = target.ToString(), permissions = perms,
                }), default)).GetRawText();
            }
            else
            {
                var e = await Assert.ThrowsAsync<ValidationException>(() => new PermissionsController(db, admin, catalog, Kit.Audit(db, admin)).UpsertForUser(target,
                    new UpdatePermissionsRequest { Permissions = keys.Select(k => k is null ? null! : new PermissionItem { ToolDomain = k, CanRead = true, CanWrite = true, CanExecute = true }).ToList() }, default));
                answer = e.Message;
            }
            // What the dispatcher's audit record (or anything else in the request) would save next.
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var after = string.Join(",", await db.UserToolPermissions.AsNoTracking().Where(p => p.UserId == target)
                .OrderBy(p => p.ToolDomain).Select(p => $"{p.ToolDomain}:{p.CanRead}{p.CanWrite}{p.CanExecute}").ToListAsync());
            Assert.Equal(before, after);
            return answer;
        }

        // Refused on both surfaces (a hidden item reads as an unknown one: the next test), nothing saved.
        Assert.Contains("\"error\"", await Run("chat"));
        Assert.NotEmpty(await Run("http"));
    }

    [Fact]
    public async Task A_hidden_item_in_a_bulk_update_reads_as_an_unknown_one()
    {
        async Task<(string Chat, string Http)> Run(string bad)
        {
            var (db, target, _) = await PermissionWorldAsync();
            await using var owned = db;
            var admin = Kit.NewUser("admin");
            var catalog = new PermissionCatalog(db, admin);
            var chat = (await new SetUserPermissionsHandler(db, admin, catalog).ExecuteAsync(JsonSerializer.SerializeToElement(new
            {
                user_id = target.ToString(),
                permissions = new[] { new { tool_domain = "integration:shared-billing", can_read = true }, new { tool_domain = bad, can_read = true } },
            }), default)).GetRawText();
            var http = (await Assert.ThrowsAsync<ValidationException>(() => new PermissionsController(db, admin, catalog, Kit.Audit(db, admin)).UpsertForUser(target,
                new UpdatePermissionsRequest { Permissions = [new PermissionItem { ToolDomain = "integration:shared-billing", CanRead = true }, new PermissionItem { ToolDomain = bad, CanRead = true }] }, default))).Message;
            return (chat.Replace(bad, "<key>"), http.Replace(bad, "<key>"));
        }
        Assert.Equal(await Run("integration:nowhere-billing"), await Run("integration:private-billing"));
    }

    [Theory]
    [InlineData("chat")]
    [InlineData("http")]
    public async Task A_fully_valid_bulk_update_still_applies_every_item(string surface)
    {
        var (db, target, _) = await PermissionWorldAsync();
        await using var owned = db;
        db.Integrations.Add(Integration(Guid.NewGuid(), "Second", "second", hidden: false));
        await db.SaveChangesAsync();
        var admin = Kit.NewUser("admin");
        var catalog = new PermissionCatalog(db, admin);
        if (surface == "chat")
            await new SetUserPermissionsHandler(db, admin, catalog).ExecuteAsync(JsonSerializer.SerializeToElement(new
            {
                user_id = target.ToString(),
                permissions = new[] { new { tool_domain = "integration:shared-billing", can_read = true }, new { tool_domain = "integration:second", can_read = true } },
            }), default);
        else
            await new PermissionsController(db, admin, catalog, Kit.Audit(db, admin)).UpsertForUser(target, new UpdatePermissionsRequest
            {
                Permissions = [new PermissionItem { ToolDomain = "integration:shared-billing", CanRead = true }, new PermissionItem { ToolDomain = "integration:second", CanRead = true }],
            }, default);
        db.ChangeTracker.Clear();
        var rows = await db.UserToolPermissions.AsNoTracking().Where(p => p.UserId == target).ToListAsync();
        Assert.True(rows.Single(p => p.ToolDomain == "integration:shared-billing").CanRead);
        Assert.True(rows.Single(p => p.ToolDomain == "integration:second").CanRead);
        // The pre-existing row on the hidden target is untouched.
        Assert.Contains(rows, p => p.ToolDomain == "integration:private-billing");
    }

    // ── G4 and the load-before-deciding sites: a hidden row is never materialized ──

    private sealed class Seen : IMaterializationInterceptor
    {
        public List<Guid> Ids { get; } = [];
        public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
        {
            switch (entity)
            {
                case McpServer m: Ids.Add(m.McpServerId); break;
                case IntegrationEntity i: Ids.Add(i.IntegrationId); break;
                case AiPromptSkill k: Ids.Add(k.AiPromptSkillId); break;
                case IntegrationAction a: Ids.Add(a.IntegrationActionId); break;
            }
            return entity;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_name_lookup_never_materializes_a_hidden_server(bool visibleToo)
    {
        var seen = new Seen();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"seen-{Guid.NewGuid()}").AddInterceptors(seen).Options);
        db.McpServers.Add(Server(Low, "srv", ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, Guid.NewGuid()));
        if (visibleToo) db.McpServers.Add(Server(High, "srv", ConnectionOrigin.Legacy, ConnectionVisibility.Shared, null));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var me = Kit.NewUser("operator");

        var lookup = await ConnectionVisibilityFilters.LookupMcpServerAsync(db, me, "srv", default);
        Assert.False(lookup.Ambiguous);
        Assert.Equal(visibleToo ? High : Low, lookup.Server!.McpServerId);
        // The chat handler, the gate and the manual call on the hidden id too.
        await new McpCallHandler(db, me, new Mcp(), NullLogger<McpCallHandler>.Instance).ExecuteAsync(JsonSerializer.SerializeToElement(new { server = "srv", tool = "t", arguments = new { } }), default);
        var gate = new ToolCallGate(db, me, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new AllowAll(), Kit.Audit(db, me),
            new Index([]), NullLogger<ToolCallGate>.Instance, new CallApprovalService(db, me, Kit.Audit(db, me), TimeProvider.System));
        await gate.ResolveChatCallAsync("mcp_call", JsonSerializer.SerializeToElement(new { server = "srv", tool = "t", arguments = new { } }), default);
        await NotFound(() => Servers(db, me, new Mcp()).Call(Low, new McpCallRequest { Tool = "t" }, NullLogger<McpServerController>.Instance, gate, default));

        Assert.DoesNotContain(Low, seen.Ids);
        Assert.Equal(visibleToo, seen.Ids.Contains(High));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_integration_step_never_materializes_a_hidden_integration(bool visibleToo)
    {
        var seen = new Seen();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"seen-{Guid.NewGuid()}").AddInterceptors(seen).Options);
        db.Integrations.Add(Integration(Low, "Billing", "billing", hidden: true));
        if (visibleToo)
        {
            db.Integrations.Add(Integration(High, "Billing", "billing-shared", hidden: false));
            db.IntegrationActions.Add(new IntegrationAction { IntegrationActionId = Guid.NewGuid(), IntegrationId = High, Name = "get", Method = "GET", Path = "/g", Enabled = true, IsActive = true });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var me = Kit.NewUser("operator");
        var gate = new ToolCallGate(db, me, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new AllowAll(), Kit.Audit(db, me),
            new Index([]), NullLogger<ToolCallGate>.Instance, new CallApprovalService(db, me, Kit.Audit(db, me), TimeProvider.System));

        var step = await new IntegrationActionSnippetHandler(db, new RedirectRefusalMappingTests.NoAuth(), new RedirectRefusalMappingTests.PassthroughSecrets(),
                new RedirectRefusalMappingTests.AllowAllGuard(), new RedirectRefusalMappingTests.RedirectingFactory(), NullLogger<IntegrationActionSnippetHandler>.Instance, gate)
            .ExecuteAsync(Step("integration_action", new { integration = "Billing", action = "get" }), default);

        Assert.DoesNotContain(Low, seen.Ids);
        if (visibleToo) Assert.Contains(High, seen.Ids);
        else Assert.Equal("not_found", step.ErrorCode);
    }

    [Fact]
    public async Task Integration_find_and_skill_import_never_materialize_a_hidden_row()
    {
        var seen = new Seen();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"seen-{Guid.NewGuid()}").AddInterceptors(seen).Options);
        db.Integrations.Add(Integration(Low, "Hidden", "hidden", hidden: true));
        var skillId = Guid.NewGuid();
        db.AiPromptSkills.Add(new AiPromptSkill { AiPromptSkillId = skillId, Name = "hidden-guide", Content = "# Guide\nPrivate.", IntegrationId = Low, IsActive = true });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var admin = Kit.NewUser("admin");

        await NotFound(() => Integrations(db, admin).GetById(Low, default));
        await Skills(db, admin).Import(new ImportSkillsRequest { Files = [new ImportSkillFile { Name = "hidden-guide", Content = "# Guide\nNew." }], Overwrite = true }, default);

        Assert.DoesNotContain(Low, seen.Ids);
        Assert.DoesNotContain(skillId, seen.Ids);
    }

    // ── nits: one rule for integration references (slug first, then name, case folded) ──

    [Fact]
    public async Task A_secret_reference_by_name_folds_case_and_two_visible_spellings_are_ambiguous()
    {
        await using var db = Kit.NewDb();
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = Low, Name = "NetBox", Slug = "netbox", Type = "generic", BaseUrl = "https://a.example.test", AuthConfig = "{\"token\":\"tok_a\"}",
            IsActive = true, Enabled = true,
        });
        await db.SaveChangesAsync();
        var me = Kit.NewUser("admin");
        var resolver = new nashira_backend.Services.Ai.Secrets.SecretResolver(db, Proxy<ISecretProtector>(), me, new Microsoft.AspNetCore.Http.HttpContextAccessor(),
            Proxy<nashira_backend.Services.Auth.IJwtTokenService>(), Proxy<nashira_backend.Services.Trace.ITraceLogger>(),
            NullLogger<nashira_backend.Services.Ai.Secrets.SecretResolver>.Instance);

        Assert.Equal("tok_a", await resolver.ResolveAsync("integration", "netbox", "token", default));
        // Another visible integration whose name differs only by case: ambiguous for every spelling.
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = High, Name = "netbox", Slug = "netbox-2", Type = "generic", BaseUrl = "https://b.example.test", AuthConfig = "{\"token\":\"tok_b\"}",
            IsActive = true, Enabled = true,
        });
        await db.SaveChangesAsync();
        Assert.Null(await resolver.ResolveAsync("integration", "NetBox", "token", default));
        Assert.Null(await resolver.ResolveAsync("integration", "netbox", "token", default));
    }

    // ── the gate's operation resolution, the step's hidden answer and the gated MCP call ──

    private static ToolCallGate Gate(AppDbContext db, ICurrentUser me, IReadOnlyList<ApiOperation> ops) =>
        new(db, me, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new AllowAll(), Kit.Audit(db, me),
            new Index(ops), NullLogger<ToolCallGate>.Instance, new CallApprovalService(db, me, Kit.Audit(db, me), TimeProvider.System));

    private static AppDbContext SeenDb(Seen seen) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"seen-{Guid.NewGuid()}").AddInterceptors(seen).Options);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_operation_on_a_hidden_integration_never_materializes_it(bool visibleToo)
    {
        var seen = new Seen();
        await using var db = SeenDb(seen);
        db.Integrations.Add(Integration(Low, "Hidden", "hidden", hidden: true));
        db.AiApiSpecs.Add(new AiApiSpec { AiApiSpecId = Guid.NewGuid(), Api = "hidden-api", Content = Yaml, IntegrationId = Low, AuthType = "none", IsActive = true });
        var ops = new List<ApiOperation> { new() { OperationId = "list_widgets", Api = "hidden-api", Method = "GET", Path = "/w" } };
        if (visibleToo)
        {
            db.Integrations.Add(new IntegrationEntity
            {
                IntegrationId = High, Name = "Shared", Slug = "shared", Type = "generic", BaseUrl = "https://shared.example.test", IsActive = true, Enabled = true,
                Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(), Visibility = ConnectionVisibility.Shared,
            });
            db.AiApiSpecs.Add(new AiApiSpec { AiApiSpecId = Guid.NewGuid(), Api = "shared-api", Content = Yaml, IntegrationId = High, AuthType = "none", IsActive = true });
            ops.Add(new() { OperationId = "list_widgets", Api = "shared-api", Method = "GET", Path = "/w" });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var me = Kit.NewUser("operator");
        var gate = Gate(db, me, ops);

        var call = await gate.ResolveOperationAsync("list_widgets", null, JsonSerializer.SerializeToElement(new { }), default);
        Assert.NotNull(call);
        // The same resolution as before: the visible operation wins, else the hidden one (refused as missing).
        Assert.Equal(visibleToo ? High : Low, call!.Connection.Id);
        Assert.Equal(visibleToo ? "shared-api" : "hidden-api", call.Source);
        Assert.Equal(visibleToo ? "shared" : "hidden", call.GateArgs.GetProperty("integration").GetString());
        Assert.Equal(visibleToo ? "Shared" : "Hidden", call.Connection.Name);
        Assert.Equal(!visibleToo, await gate.IsHiddenAsync(call, default));
        // The chat entry point too.
        await gate.ResolveChatCallAsync("execute_operation", JsonSerializer.SerializeToElement(new { operation_id = "list_widgets" }), default);

        Assert.DoesNotContain(Low, seen.Ids);
    }

    private static IntegrationActionSnippetHandler StepHandler(AppDbContext db, ToolCallGate gate) =>
        new(db, new RedirectRefusalMappingTests.NoAuth(), new RedirectRefusalMappingTests.PassthroughSecrets(), new RedirectRefusalMappingTests.AllowAllGuard(),
            new RedirectRefusalMappingTests.RedirectingFactory(), NullLogger<IntegrationActionSnippetHandler>.Instance, gate);

    [Theory]
    [InlineData("get")]
    [InlineData("get_op")]
    public async Task A_step_on_a_hidden_integration_reads_none_of_its_actions_and_answers_as_an_unknown_one(string action)
    {
        var seen = new Seen();
        await using var db = SeenDb(seen);
        db.Integrations.Add(Integration(Low, "Billing", "billing", hidden: true));
        var actionId = Guid.NewGuid();
        db.IntegrationActions.Add(new IntegrationAction
        {
            IntegrationActionId = actionId, IntegrationId = Low, Name = "get", OperationId = "get_op", Method = "GET", Path = "/g", Enabled = true, IsActive = true,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var me = Kit.NewUser("operator");
        var gate = Gate(db, me, []);

        var hidden = await StepHandler(db, gate).ExecuteAsync(Step("integration_action", new { integration = "Billing", action }), default);
        var unknown = await StepHandler(db, gate).ExecuteAsync(Step("integration_action", new { integration = "Nowhere", action }), default);

        Assert.False(hidden.Success);
        Assert.Equal("not_found", hidden.ErrorCode);
        Assert.Equal(unknown.ErrorCode, hidden.ErrorCode);
        Assert.Equal(unknown.Error.Replace("Nowhere", "Billing"), hidden.Error);
        Assert.Equal(unknown.Retryable, hidden.Retryable);
        // No trail row names the hidden integration: the caller can read the trail filtered by their own id, and a row
        // naming it would tell them it exists (a missing one leaves none). The refusal is in the log only.
        Assert.Empty(await db.AuditEvents.Where(a => a.EntityId == Low).ToListAsync());
        Assert.DoesNotContain(actionId, seen.Ids);
        Assert.DoesNotContain(Low, seen.Ids);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_gated_mcp_call_never_materializes_the_server_and_answers_a_hidden_one_as_missing(bool hidden)
    {
        var seen = new Seen();
        await using var db = SeenDb(seen);
        db.McpServers.Add(Server(Low, "srv", ConnectionOrigin.Hub, hidden ? ConnectionVisibility.OwnerOnly : ConnectionVisibility.Shared, Guid.NewGuid()));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var me = Kit.NewUser("operator");
        var mcp = new Mcp();
        var handler = new McpCallHandler(db, me, mcp, NullLogger<McpCallHandler>.Instance);
        var args = JsonSerializer.SerializeToElement(new { server = "srv", tool = "t", arguments = new { } });

        var result = await handler.ExecuteOnServerAsync(Low, args, default);
        var missing = await handler.ExecuteOnServerAsync(Guid.NewGuid(), args, default);

        if (hidden)
        {
            Assert.Equal(missing.GetRawText(), result.GetRawText());
            Assert.Empty(mcp.Calls);
        }
        else
        {
            Assert.False(result.TryGetProperty("error", out _));
            Assert.Equal([Low], mcp.Calls);
        }
        Assert.DoesNotContain(Low, seen.Ids);
    }

    // ── a culture that folds I differently changes nothing ──

    internal static async Task InCultureAsync(string culture, Func<Task> act)
    {
        var (before, beforeUi) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        var c = culture.Length == 0 ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(culture);
        CultureInfo.CurrentCulture = c;
        CultureInfo.CurrentUICulture = c;
        try
        {
            // The test means something only where the culture folds I differently.
            if (culture == "tr-TR") Assert.Equal("ı", "I".ToLower());
            await act();
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
            CultureInfo.CurrentUICulture = beforeUi;
        }
    }

    private static nashira_backend.Services.Ai.Secrets.SecretResolver Resolver(AppDbContext db, ICurrentUser me) =>
        new(db, Proxy<ISecretProtector>(), me, new Microsoft.AspNetCore.Http.HttpContextAccessor(),
            Proxy<nashira_backend.Services.Auth.IJwtTokenService>(), Proxy<nashira_backend.Services.Trace.ITraceLogger>(),
            NullLogger<nashira_backend.Services.Ai.Secrets.SecretResolver>.Instance);

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("")]
    public async Task A_step_and_a_secret_reference_fold_case_the_same_in_every_culture(string culture) => await InCultureAsync(culture, async () =>
    {
        await using var db = Kit.NewDb();
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = Low, Name = "BILLING", Slug = "BILLING-API", Type = "generic", BaseUrl = "https://a.example.test", AuthConfig = "{\"token\":\"tok_a\"}",
            IsActive = true, Enabled = true,
        });
        await db.SaveChangesAsync();
        var me = Kit.NewUser("admin");
        var gate = Gate(db, me, []);

        Assert.Equal("tok_a", await Resolver(db, me).ResolveAsync("integration", "billing", "token", default));
        // Found by slug and by name (no such action: the step got past the integration lookup).
        foreach (var reference in new[] { "billing-api", "billing" })
        {
            var step = await StepHandler(db, gate).ExecuteAsync(Step("integration_action", new { integration = reference, action = "nope" }), default);
            Assert.False(step.Success);
            Assert.DoesNotContain("no integration with the slug or name", step.Error);
            Assert.Contains("nope", step.Error);
        }

        // Another visible integration whose name differs only by case: ambiguous in both.
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = High, Name = "billing", Slug = "billing-2", Type = "generic", BaseUrl = "https://b.example.test", AuthConfig = "{\"token\":\"tok_b\"}",
            IsActive = true, Enabled = true,
        });
        await db.SaveChangesAsync();
        Assert.Null(await Resolver(db, me).ResolveAsync("integration", "Billing", "token", default));
        var ambiguous = await StepHandler(db, gate).ExecuteAsync(Step("integration_action", new { integration = "Billing", action = "nope" }), default);
        Assert.Equal(ConnectionVisibilityFilters.AmbiguousCode, ambiguous.ErrorCode);
    });

    // ── an explicit null list of permissions is bad input ──

    private static NavigationPermissionsController Navigation(AppDbContext db, ICurrentUser admin) =>
        new(new nashira_backend.Services.Navigation.NavigationPermissionService(db), admin, Kit.Audit(db, admin));

    private static async Task<List<string>> Domains(AppDbContext db, Guid user) =>
        (await db.UserToolPermissions.Where(p => p.UserId == user && p.IsActive).Select(p => p.ToolDomain).ToListAsync()).Order(StringComparer.Ordinal).ToList();

    [Theory]
    [InlineData("tools")]
    [InlineData("navigation-role")]
    [InlineData("navigation-user")]
    public async Task A_null_permissions_list_is_refused_before_anything_is_looked_up(string surface)
    {
        var (db, target, _) = await PermissionWorldAsync();
        await using var _db = db;
        var admin = Kit.NewUser("admin");
        var rows = await Domains(db, target);
        var audits = await db.AuditEvents.CountAsync();
        const string body = "{\"permissions\":null}";
        // An id no user has: the refusal is the bad input, not the unknown user.
        var nobody = Guid.NewGuid();

        Func<Task> act = surface switch
        {
            "tools" => () => new PermissionsController(db, admin, new PermissionCatalog(db, admin), Kit.Audit(db, admin))
                .UpsertForUser(nobody, JsonSerializer.Deserialize<UpdatePermissionsRequest>(body, JsonSerializerOptions.Web)!, default),
            "navigation-role" => () => Navigation(db, admin)
                .UpdateRole("operator", JsonSerializer.Deserialize<UpdateNavigationVisibilityRequest>(body, JsonSerializerOptions.Web)!, default),
            _ => () => Navigation(db, admin)
                .UpdateUser(nobody, JsonSerializer.Deserialize<UpdateNavigationVisibilityRequest>(body, JsonSerializerOptions.Web)!, default),
        };
        var e = await Assert.ThrowsAsync<ValidationException>(act);
        Assert.Equal(400, e.Status);
        Assert.Equal("permissions (an array) is required", e.Message);
        Assert.DoesNotContain("Exception", e.Message);

        db.ChangeTracker.Clear();
        Assert.Equal(rows, await Domains(db, target));
        Assert.Empty(await db.NavigationPermissions.ToListAsync());
        Assert.Equal(audits, await db.AuditEvents.CountAsync());
    }

    [Fact]
    public async Task An_absent_permissions_list_still_changes_nothing_and_answers_the_current_rows()
    {
        var (db, target, _) = await PermissionWorldAsync();
        await using var _db = db;
        var admin = Kit.NewUser("admin");
        var rows = await Domains(db, target);

        var request = JsonSerializer.Deserialize<UpdatePermissionsRequest>("{}", JsonSerializerOptions.Web)!;
        var result = await new PermissionsController(db, admin, new PermissionCatalog(db, admin), Kit.Audit(db, admin)).UpsertForUser(target, request, default);
        Assert.IsType<OkObjectResult>(result.Result);
        db.ChangeTracker.Clear();
        Assert.Equal(rows, await Domains(db, target));

        var nav = await Navigation(db, admin).UpdateRole("operator", JsonSerializer.Deserialize<UpdateNavigationVisibilityRequest>("{}", JsonSerializerOptions.Web)!, default);
        Assert.IsType<OkObjectResult>(nav.Result);
    }

    // ── a connection the caller cannot use: nothing about its tools is read ──

    [Theory]
    [InlineData("get")]
    [InlineData("get_op")]
    public async Task A_step_on_a_hidden_integration_with_a_manifest_never_opens_its_actions(string action)
    {
        var (db, _) = SetWatchDb.Create();
        await using var _db = db;
        db.Integrations.Add(Integration(Low, "Billing", "billing", hidden: true));
        db.IntegrationActions.Add(new IntegrationAction
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = Low, Name = "get", OperationId = "get_op", Method = "GET", Path = "/g", Enabled = true, IsActive = true,
        });
        // An active manifest whose entry is the tool the caller's string names.
        db.ToolManifests.Add(new ToolManifest
        {
            ToolManifestId = Guid.NewGuid(), ConnectionKind = ConnectionKind.Api, ConnectionId = Low, VersionSeq = 1, ManifestSha256 = "m",
            Entries = [new ToolManifestEntry { ToolName = "action:" + action, ToolSha256 = "entry-sha" }],
        });
        db.ToolPolicies.Add(new ToolPolicy { ConnectionKind = ConnectionKind.Api, ConnectionId = Low, ToolName = "action:" + action, RiskTier = ToolRiskTier.Read });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var opened = (Actions: db.Opened<IntegrationAction>(), Manifests: db.Opened<ToolManifest>(), Policies: db.Opened<ToolPolicy>(), Grants: db.Opened<ToolGrant>());
        var me = Kit.NewUser("operator");
        var gate = Gate(db, me, []);

        var hidden = await StepHandler(db, gate).ExecuteAsync(Step("integration_action", new { integration = "Billing", action }), default);

        Assert.Equal(opened, (db.Opened<IntegrationAction>(), db.Opened<ToolManifest>(), db.Opened<ToolPolicy>(), db.Opened<ToolGrant>()));
        var unknown = await StepHandler(db, gate).ExecuteAsync(Step("integration_action", new { integration = "Nowhere", action }), default);
        Assert.Equal(unknown.ErrorCode, hidden.ErrorCode);
        Assert.Equal(unknown.Error.Replace("Nowhere", "Billing"), hidden.Error);
        Assert.Equal(unknown.Retryable, hidden.Retryable);
        // No trail row names the hidden integration (see above).
        Assert.Empty(await db.AuditEvents.Where(a => a.EntityId == Low).ToListAsync());
    }

    [Theory]
    [InlineData(true, ToolCallRefusal.NotFound)]
    [InlineData(false, ToolCallRefusal.RoleDenied)]
    public async Task The_gate_refuses_an_unusable_connection_in_its_usual_order_without_reading_its_tools(bool signedIn, string code)
    {
        var (db, _) = SetWatchDb.Create();
        await using var _db = db;
        db.Integrations.Add(Integration(Low, "Billing", "billing", hidden: true));
        db.ToolManifests.Add(new ToolManifest
        {
            ToolManifestId = Guid.NewGuid(), ConnectionKind = ConnectionKind.Api, ConnectionId = Low, VersionSeq = 1, ManifestSha256 = "m",
            Entries = [new ToolManifestEntry { ToolName = "action:get", ToolSha256 = "entry-sha" }],
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        ICurrentUser me = signedIn ? Kit.NewUser("operator") : new Anonymous();
        var gate = Gate(db, me, []);
        var integration = await db.Integrations.AsNoTracking().SingleAsync(i => i.IntegrationId == Low);
        var call = (await gate.ResolveActionAsync(integration, "get", null, JsonSerializer.SerializeToElement(new { }), default))!;
        var opened = (db.Opened<IntegrationAction>(), db.Opened<ToolManifest>(), db.Opened<ToolPolicy>(), db.Opened<ToolGrant>());

        var result = await gate.EvaluateAsync(call, ToolCallSurface.Chat, default);

        Assert.False(result.Allowed);
        Assert.Equal(code, result.RefusalCode);
        Assert.Equal(opened, (db.Opened<IntegrationAction>(), db.Opened<ToolManifest>(), db.Opened<ToolPolicy>(), db.Opened<ToolGrant>()));
    }

    // ── the real MCP service: the gated call runs only on the server the gate allowed ──

    private sealed class Transport : IMcpClient
    {
        public List<Guid> Calls { get; } = [];
        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(McpServer server, CancellationToken ct) => Task.FromResult<IReadOnlyList<McpToolDescriptor>>([]);
        public Task<McpCallResult> CallToolAsync(McpServer server, string toolName, JsonElement arguments, CancellationToken ct)
        {
            Calls.Add(server.McpServerId);
            return Task.FromResult(new McpCallResult("ok", null, false));
        }
    }

    private static void ChangeServer(Func<AppDbContext> other, Guid id, string change)
    {
        using var db = other();
        var row = db.McpServers.Single(s => s.McpServerId == id);
        switch (change)
        {
            case "none": return;
            case "hide": row.Visibility = ConnectionVisibility.OwnerOnly; row.OwnerUserId = Guid.NewGuid(); break;
            case "rename": row.Name = "srv-renamed"; break;
            case "legacy": row.Origin = ConnectionOrigin.Legacy; break;
            case "deactivate": row.IsActive = false; break;
            case "delete": db.McpServers.Remove(row); break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }
        db.SaveChanges();
    }

    [Theory]
    [InlineData("none")]
    [InlineData("hide")]
    [InlineData("rename")]
    [InlineData("legacy")]
    [InlineData("deactivate")]
    [InlineData("delete")]
    public async Task The_real_mcp_service_runs_a_gated_call_only_on_the_server_the_gate_allowed(string change)
    {
        var seen = MaterializedIds.Record();
        var (db, other) = SetWatchDb.Create();
        await using var _db = db;
        db.McpServers.Add(Server(Low, "srv", ConnectionOrigin.Hub, ConnectionVisibility.Shared, Guid.NewGuid()));
        db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = Low, Name = "t", IsActive = true, Enabled = true });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        seen.Clear();
        var me = Kit.NewUser("operator");
        var transport = new Transport();
        var handler = new McpCallHandler(db, me, new McpServerService(db, transport, NullLogger<McpServerService>.Instance), NullLogger<McpCallHandler>.Instance);
        var args = JsonSerializer.SerializeToElement(new { server = "srv", tool = "t", arguments = new { } });
        // The handler reads the server's head (first opening), then the service reads it again (second).
        db.Watch = typeof(McpServer);
        db.At = db.Opened<McpServer>() + 2;
        db.Then = () => ChangeServer(other, Low, change);

        var result = await handler.ExecuteOnServerAsync(Low, args, default);

        Assert.True(db.Fired);
        if (change == "none")
        {
            Assert.False(result.TryGetProperty("error", out _));
            Assert.Equal([Low], transport.Calls);
            return;
        }
        var missing = await handler.ExecuteOnServerAsync(Guid.NewGuid(), args, default);
        Assert.Equal(missing.GetRawText(), result.GetRawText());
        Assert.Empty(transport.Calls);
        Assert.DoesNotContain(Low, seen);
    }

    // ── the step's integration changes between its head and its full read ──

    private static void ChangeIntegration(Func<AppDbContext> other, Guid id, string change)
    {
        using var db = other();
        var row = db.Integrations.Single(i => i.IntegrationId == id);
        switch (change)
        {
            case "none": return;
            case "hide":
                row.Origin = ConnectionOrigin.Hub;
                row.Visibility = ConnectionVisibility.OwnerOnly;
                row.OwnerUserId = Guid.NewGuid();
                break;
            case "deactivate": row.IsActive = false; break;
            case "delete": db.Integrations.Remove(row); break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }
        db.SaveChanges();
    }

    [Theory]
    [InlineData(ConnectionOrigin.Hub, "none")]
    [InlineData(ConnectionOrigin.Hub, "hide")]
    [InlineData(ConnectionOrigin.Hub, "deactivate")]
    [InlineData(ConnectionOrigin.Hub, "delete")]
    [InlineData(ConnectionOrigin.Legacy, "none")]
    [InlineData(ConnectionOrigin.Legacy, "hide")]
    [InlineData(ConnectionOrigin.Legacy, "deactivate")]
    [InlineData(ConnectionOrigin.Legacy, "delete")]
    public async Task A_step_integration_that_changes_after_its_visibility_is_decided_is_answered_as_an_unknown_one(string origin, string change)
    {
        var seen = MaterializedIds.Record();
        var (db, other) = SetWatchDb.Create();
        await using var _db = db;
        var row = Integration(Low, "Billing", "billing", hidden: false);
        row.Origin = origin;
        if (origin == ConnectionOrigin.Hub) row.OwnerUserId = Guid.NewGuid();
        db.Integrations.Add(row);
        db.IntegrationActions.Add(new IntegrationAction { IntegrationActionId = Guid.NewGuid(), IntegrationId = Low, Name = "get", Method = "GET", Path = "/g", Enabled = true, IsActive = true });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var me = Kit.NewUser("operator");
        var gate = Gate(db, me, []);
        var unknown = await StepHandler(db, gate).ExecuteAsync(Step("integration_action", new { integration = "Nowhere", action = "get" }), default);
        seen.Clear();
        // The heads are the first opening of Integrations; for a hub row the gate's visibility check reads it
        // again (the second); the full read is the next one.
        db.Watch = typeof(IntegrationEntity);
        db.At = db.Opened<IntegrationEntity>() + (origin == ConnectionOrigin.Hub ? 3 : 2);
        db.Then = () => ChangeIntegration(other, Low, change);

        var step = await StepHandler(db, gate).ExecuteAsync(Step("integration_action", new { integration = "Billing", action = "get" }), default);

        Assert.True(db.Fired);
        var recorded = await db.AuditEvents.CountAsync(a => a.EntityType == HybridAuditEvents.Tool.EntityType && a.EntityId == Low);
        if (change == "none")
        {
            Assert.NotEqual("not_found", step.ErrorCode);
            Assert.Contains(Low, seen);
            return;
        }
        Assert.Equal("not_found", unknown.ErrorCode);
        Assert.Equal(unknown.ErrorCode, step.ErrorCode);
        Assert.Equal(unknown.Error.Replace("Nowhere", "Billing"), step.Error);
        Assert.Equal(unknown.Retryable, step.Retryable);
        Assert.DoesNotContain(Low, seen);
        // Decided by the full read, after the visibility check: as for an unknown reference, nothing was
        // evaluated or recorded for it.
        Assert.Equal(0, recorded);
    }

    // One ownership column at a time: each change alone hides the row from the caller after its head was read.
    [Theory]
    [InlineData("visibility")]
    [InlineData("owner")]
    [InlineData("origin")]
    public async Task A_step_integration_hidden_by_one_ownership_column_after_its_head_is_read_is_answered_as_an_unknown_one(string column)
    {
        var seen = MaterializedIds.Record();
        var (db, other) = SetWatchDb.Create();
        await using var _db = db;
        var me = Kit.NewUser("operator");
        var row = Integration(Low, "Billing", "billing", hidden: false);
        (row.Origin, row.Visibility, row.OwnerUserId) = column switch
        {
            "visibility" => (ConnectionOrigin.Hub, ConnectionVisibility.Shared, Guid.NewGuid()),
            "owner" => (ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, me.UserId),
            "origin" => (ConnectionOrigin.Legacy, ConnectionVisibility.OwnerOnly, Guid.NewGuid()),
            _ => throw new ArgumentOutOfRangeException(nameof(column)),
        };
        db.Integrations.Add(row);
        db.IntegrationActions.Add(new IntegrationAction { IntegrationActionId = Guid.NewGuid(), IntegrationId = Low, Name = "get", Method = "GET", Path = "/g", Enabled = true, IsActive = true });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var gate = Gate(db, me, []);
        var unknown = await StepHandler(db, gate).ExecuteAsync(Step("integration_action", new { integration = "Nowhere", action = "get" }), default);
        seen.Clear();
        db.Watch = typeof(IntegrationEntity);
        db.At = db.Opened<IntegrationEntity>() + (column == "origin" ? 2 : 3);
        db.Then = () =>
        {
            using var side = other();
            var changed = side.Integrations.Single(i => i.IntegrationId == Low);
            switch (column)
            {
                case "visibility": changed.Visibility = ConnectionVisibility.OwnerOnly; break;
                case "owner": changed.OwnerUserId = Guid.NewGuid(); break;
                case "origin": changed.Origin = ConnectionOrigin.Hub; break;
            }
            side.SaveChanges();
        };

        var step = await StepHandler(db, gate).ExecuteAsync(Step("integration_action", new { integration = "Billing", action = "get" }), default);

        Assert.True(db.Fired);
        Assert.Equal("not_found", step.ErrorCode);
        Assert.Equal(unknown.Error.Replace("Nowhere", "Billing"), step.Error);
        Assert.Equal(unknown.Retryable, step.Retryable);
        Assert.DoesNotContain(Low, seen);
        Assert.Equal(0, await db.AuditEvents.CountAsync(a => a.EntityType == HybridAuditEvents.Tool.EntityType && a.EntityId == Low));
    }

    // ── the full read decides by the caller's visibility at that moment, not by an earlier head ──

    // A hub integration someone else owns (owner-only) is made shared just before the gate's visibility read,
    // then put back just before the full read: the gate saw it visible, the head and the row at the full read
    // agree column for column, and still it is hidden at the moment it is read. Answered as an unknown reference.
    [Fact]
    public async Task A_step_integration_hidden_again_before_its_full_read_is_answered_as_an_unknown_one()
    {
        var seen = MaterializedIds.Record();
        var (db, other) = SetWatchDb.Create();
        await using var _db = db;
        var owner = Guid.NewGuid();
        db.Integrations.Add(Integration(Low, "Billing", "billing", hidden: true));
        db.IntegrationActions.Add(new IntegrationAction { IntegrationActionId = Guid.NewGuid(), IntegrationId = Low, Name = "get", Method = "GET", Path = "/g", Enabled = true, IsActive = true });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await SetOwnership(other, Low, ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, owner);
        var me = Kit.NewUser("operator");
        var gate = Gate(db, me, []);
        var unknown = await StepHandler(db, gate).ExecuteAsync(Step("integration_action", new { integration = "Nowhere", action = "get" }), default);
        var http = new RedirectRefusalMappingTests.RedirectingFactory();
        seen.Clear();
        // Openings of Integrations: the heads (1), the gate's visibility read (2), the full read (3).
        db.Watch = typeof(IntegrationEntity);
        var at = db.Opened<IntegrationEntity>();
        db.AlsoAt[at + 2] = () => SetOwnership(other, Low, ConnectionOrigin.Hub, ConnectionVisibility.Shared, owner).GetAwaiter().GetResult();
        db.AlsoAt[at + 3] = () => SetOwnership(other, Low, ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, owner).GetAwaiter().GetResult();

        var step = await new IntegrationActionSnippetHandler(db, new RedirectRefusalMappingTests.NoAuth(), new RedirectRefusalMappingTests.PassthroughSecrets(),
                new RedirectRefusalMappingTests.AllowAllGuard(), http, NullLogger<IntegrationActionSnippetHandler>.Instance, gate)
            .ExecuteAsync(Step("integration_action", new { integration = "Billing", action = "get" }), default);

        Assert.Equal(2, db.AlsoFired);
        Assert.Equal("not_found", unknown.ErrorCode);
        Assert.Equal(unknown.ErrorCode, step.ErrorCode);
        Assert.Equal(unknown.Error.Replace("Nowhere", "Billing"), step.Error);
        Assert.Equal(unknown.Retryable, step.Retryable);
        Assert.DoesNotContain(Low, seen);
        Assert.Equal(0, await db.AuditEvents.CountAsync(a => a.EntityType == HybridAuditEvents.Tool.EntityType && a.EntityId == Low));
        Assert.Equal(0, http.Requests);
    }

    private static async Task SetOwnership(Func<AppDbContext> other, Guid id, string origin, string visibility, Guid? owner)
    {
        await using var db = other();
        var row = await db.Integrations.SingleAsync(i => i.IntegrationId == id);
        (row.Origin, row.Visibility, row.OwnerUserId) = (origin, visibility, owner);
        await db.SaveChangesAsync();
    }

    // Ownership changes between the heads and the full read, and the row is still visible to the caller when it is
    // read: it is loaded and the step runs it (a granted read, so it reaches the upstream). A legacy row with
    // owner-only columns is seen by everyone, as before.
    [Theory]
    [InlineData("shared-before-the-gate")]
    [InlineData("mine-before-the-gate")]
    [InlineData("mine-before-the-full-read")]
    [InlineData("legacy-private-unchanged")]
    public async Task A_step_integration_still_visible_at_its_full_read_is_loaded_and_run(string change)
    {
        var seen = MaterializedIds.Record();
        var (db, other) = SetWatchDb.Create();
        await using var _db = db;
        var owner = Kit.NewUser("operator");
        var me = Kit.NewUser("operator");
        var legacy = change.StartsWith("legacy", StringComparison.Ordinal);
        var row = Integration(Low, "Billing", "billing", hidden: false);
        row.Origin = legacy ? ConnectionOrigin.Legacy : ConnectionOrigin.Hub;
        row.OwnerUserId = owner.UserId;
        db.Integrations.Add(row);
        db.IntegrationActions.Add(new IntegrationAction { IntegrationActionId = Guid.NewGuid(), IntegrationId = Low, Name = "get", Method = "GET", Path = "/g", Enabled = true, IsActive = true });
        await db.SaveChangesAsync();
        if (!legacy)
        {
            // Pinned exactly as the gate pins an API connection's actions (so it finds the manifest current), and
            // granted to the caller while shared, as the owner would.
            await ToolManifests.StageAsync(db, ConnectionKind.Api, Low,
                [new ToolManifestInput(ToolCallGate.ActionTool("get"), null, JsonSerializer.Serialize(new { method = "GET", path = "/g" }), null,
                    TierHeuristic.ForApiOperation("GET", "get"))], DateTime.UtcNow, default);
            await db.SaveChangesAsync();
            await new ToolGrantService(db, owner, Kit.Audit(db, owner)).SetGrantAsync(Low, "action:get", me.UserId, true, default);
        }
        db.ChangeTracker.Clear();
        // Where it starts: someone else's owner-only row, except for the change made at the full read.
        if (change != "mine-before-the-full-read")
            await SetOwnership(other, Low, row.Origin, ConnectionVisibility.OwnerOnly, owner.UserId);
        var gate = Gate(db, me, []);
        var http = new RedirectRefusalMappingTests.RedirectingFactory();
        seen.Clear();
        db.Watch = typeof(IntegrationEntity);
        var at = db.Opened<IntegrationEntity>();
        Action? change2 = change switch
        {
            "shared-before-the-gate" => () => SetOwnership(other, Low, ConnectionOrigin.Hub, ConnectionVisibility.Shared, owner.UserId).GetAwaiter().GetResult(),
            "mine-before-the-gate" => () => SetOwnership(other, Low, ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, me.UserId).GetAwaiter().GetResult(),
            _ => null,
        };
        if (change2 is not null) db.AlsoAt[at + 2] = change2;
        if (change == "mine-before-the-full-read")
            db.AlsoAt[at + 3] = () => SetOwnership(other, Low, ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, me.UserId).GetAwaiter().GetResult();

        var step = await new IntegrationActionSnippetHandler(db, new RedirectRefusalMappingTests.NoAuth(), new RedirectRefusalMappingTests.PassthroughSecrets(),
                new RedirectRefusalMappingTests.AllowAllGuard(), http, NullLogger<IntegrationActionSnippetHandler>.Instance, gate)
            .ExecuteAsync(Step("integration_action", new { integration = "Billing", action = "get" }), default);

        Assert.Equal(legacy ? 0 : 1, db.AlsoFired);
        Assert.Contains(Low, seen);
        Assert.NotEqual("not_found", step.ErrorCode);
        Assert.Equal(1, http.Requests);
    }
}
