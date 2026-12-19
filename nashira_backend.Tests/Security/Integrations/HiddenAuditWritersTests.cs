using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Controllers;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos;
using nashira_backend.Data.DTos.Audit;
using nashira_backend.Data.DTos.Skill;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Loader;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Ai.SelfCorrection;
using nashira_backend.Services.Ai.Skills;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Ai.Tools;
using nashira_backend.Services.Ai.Tools.Handlers;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Trace;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;
using Mapping = nashira_backend.Tests.RedirectRefusalMappingTests;

namespace nashira_backend.Tests.Security.Integrations;

// The rows other writers put on the audit trail about someone's owner-only hub connection, read through the audit API
// (list and detail) and the chat audit tools (list_audit_events, get_audit_event): a skill import, a chat tool's record
// of its arguments (refused calls included), and an exact-call approval id that authorized nothing. Each is keyed by the
// hidden record it is about, so another administrator reads nothing of it; the owner reads all of it; rows about shared,
// legacy and unbound records stay on everyone's trail. A chat call naming a record hidden from its caller is recorded as
// one naming nothing, so no reader can tell the two apart.
public class HiddenAuditWritersTests
{
    // ── doubles ────────────────────────────────────────────────────────────

    private sealed class OpenGuard : IToolResourceGuard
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

    // A known fix that points the call at another record: the corrected call is retried, and recorded, by itself.
    private sealed class FixPointingAt(object fix) : ILearningsStore
    {
        public Task<AgentLearning?> FindBestFixAsync(string toolName, string serviceType, string errorMessage, CancellationToken ct) =>
            Task.FromResult<AgentLearning?>(new AgentLearning
            {
                AgentLearningId = Guid.NewGuid(), FixStrategy = AgentLearning.StrategyParameterAdjust,
                FixParamsJson = JsonSerializer.Serialize(fix), Confidence = 0.9,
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

    private abstract class Answering(string name) : IToolHandler
    {
        public string Name => name;
        public string Description => name;
        public JsonElement ParametersSchema { get; } = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();
        public Task<JsonElement> ExecuteAsync(JsonElement args, CancellationToken ct) =>
            Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true }));
    }

    private sealed class CreateCredential() : Answering("create_credential");

    // Nothing in these tests reaches an MCP server or sends a request.
    private sealed class NoMcp : IMcpServerService
    {
        public Task<McpSyncResult> SyncToolsAsync(Guid serverId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IntegrationHealthLike> CheckAsync(Guid serverId, CancellationToken ct) => throw new NotSupportedException();
        public Task<McpCallResult> CallAsync(Guid serverId, string toolName, JsonElement arguments, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new NotSupportedException();
    }

    // The operations of the live specs, as the index holds them.
    private sealed class LiveSpecIndex(AppDbContext db) : IApiSpecIndex
    {
        public Task EnsureLoadedAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ReloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<ApiOperation> All() => db.AiApiSpecs.AsNoTracking().Where(s => s.IsActive).ToList()
            .SelectMany(s => YamlSpecIndex.ParseOperations(s.Api, s.Content)).ToList();
        public IReadOnlyList<ApiOperation> Search(string keyword, string? api = null, string? method = null) => All();
        public ApiOperation? GetByOperationId(string operationId) => All().FirstOrDefault(o => o.OperationId == operationId);
    }

    private static string Spec(string operationId) => $"""
        openapi: 3.0.0
        info:
          title: t
          version: '1'
        paths:
          /run:
            post:
              operationId: {operationId}
              responses:
                '200':
                  description: ok
        """;

    // ── world ──────────────────────────────────────────────────────────────

    private sealed record World(AppDbContext Db, Kit.User Owner, Kit.User Other, Kit.User Second,
        IntegrationEntity Mine, McpServer MineServer, AiApiSpec MineSpec, AiPromptSkill MineSkill,
        IntegrationEntity Shared, IntegrationEntity Legacy, McpServer SharedServer, Guid Target,
        McpServer GoneServer, IntegrationEntity GoneIntegration);

    private static IntegrationEntity Integration(string slug, string origin, string visibility, Guid? owner) => new()
    {
        IntegrationId = Guid.NewGuid(), Name = slug, Slug = slug, Type = "generic", BaseUrl = "https://" + slug + ".example.test",
        IsActive = true, Enabled = true, Origin = origin, OwnerUserId = owner, Visibility = visibility,
    };

    private static McpServer Server(string name, string visibility, Guid owner) => new()
    {
        McpServerId = Guid.NewGuid(), Name = name, Url = "https://" + name + ".example.test", IsActive = true, Enabled = true,
        Origin = ConnectionOrigin.Hub, OwnerUserId = owner, Visibility = visibility,
    };

    // The owner's private integration, server, spec and skill carry "zq-" in every name; nothing another admin may read
    // does, until a test writes it.
    private static async Task<World> WorldAsync()
    {
        var db = Kit.NewDb();
        var owner = Kit.NewUser("admin");
        var other = Kit.NewUser("admin");
        var second = Kit.NewUser("admin");
        var mine = Integration("zq-private-billing", ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, owner.UserId);
        var secondMine = Integration("zq-second-billing", ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, second.UserId);
        var shared = Integration("shared-billing", ConnectionOrigin.Hub, ConnectionVisibility.Shared, Guid.NewGuid());
        var legacy = Integration("legacy-billing", ConnectionOrigin.Legacy, ConnectionVisibility.Shared, null);
        var mineServer = Server("zq-private-srv", ConnectionVisibility.OwnerOnly, owner.UserId);
        var sharedServer = Server("shared-srv", ConnectionVisibility.Shared, Guid.NewGuid());
        var mineSpec = new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "zq-private-api", Content = Spec("zq-private-op"), IntegrationId = mine.IntegrationId,
            AuthType = "none", IsActive = true,
        };
        // Deleted: the owner's server, an integration (its spec still live) and a spec of the live integration.
        var goneServer = Server("zq-gone-srv", ConnectionVisibility.OwnerOnly, owner.UserId);
        goneServer.IsActive = false;
        var gone = Integration("zq-gone-billing", ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, owner.UserId);
        gone.IsActive = false;
        var goneSpec = new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "zq-gone-api", Content = Spec("zq-gone-op"), IntegrationId = gone.IntegrationId,
            AuthType = "none", IsActive = true,
        };
        var deletedSpec = new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "zq-deleted-api", Content = Spec("zq-deleted-op"), IntegrationId = mine.IntegrationId,
            AuthType = "none", IsActive = false,
        };
        var mineSkill = new AiPromptSkill
        {
            AiPromptSkillId = Guid.NewGuid(), Name = "zq-private-guide", Content = "# zq-private-content", Priority = 100,
            IntegrationId = mine.IntegrationId, IsActive = true,
        };
        var globalSkill = new AiPromptSkill
        {
            AiPromptSkillId = Guid.NewGuid(), Name = "global-guide", Content = "# Global", Priority = 100, IsActive = true,
        };
        var target = new User { UserId = Guid.NewGuid(), Username = "target-user", Email = "target@example.test", IsActive = true };
        db.Integrations.AddRange(mine, secondMine, shared, legacy, gone);
        db.McpServers.AddRange(mineServer, sharedServer, goneServer);
        db.AiApiSpecs.AddRange(mineSpec, goneSpec, deletedSpec);
        db.AiPromptSkills.AddRange(mineSkill, globalSkill);
        db.Users.Add(target);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return new World(db, owner, other, second, mine, mineServer, mineSpec, mineSkill, shared, legacy, sharedServer, target.UserId,
            goneServer, gone);
    }

    // Everything a reader gets from the trail: the HTTP list (whose total, limit and offset agree with it), the chat list
    // (the same events), and each event's detail through both. Every other event answers as a missing one on both.
    private static async Task<(string Text, HashSet<Guid> Events)> TrailAsync(AppDbContext db, ICurrentUser user)
    {
        var http = new AuditController(db, user, new EntityRestoreService(db, user), Kit.Audit(db, user));
        var page = Assert.IsType<ListResponse<AuditEventSummary>>(Assert.IsType<OkObjectResult>((await http.Get(limit: 200)).Result).Value);
        Assert.Equal(page.Items.Count, page.Total);
        Assert.Equal((200, 0), (page.Limit, page.Offset));
        var events = page.Items.Select(i => i.AuditEventId).ToHashSet();

        var chat = await new ListAuditEventsHandler(db, user).ExecuteAsync(JsonSerializer.SerializeToElement(new { limit = 100 }), default);
        Assert.True(events.Count < 100);
        Assert.True(events.SetEquals(chat.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("audit_event_id").GetGuid())));

        var text = new StringBuilder(JsonSerializer.Serialize(page)).Append(chat.GetRawText());
        var get = new GetAuditEventHandler(db, user);
        foreach (var id in await db.AuditEvents.AsNoTracking().Select(e => e.AuditEventId).ToListAsync())
        {
            var detail = await get.ExecuteAsync(JsonSerializer.SerializeToElement(new { audit_event_id = id.ToString() }), default);
            if (events.Contains(id))
            {
                text.Append(JsonSerializer.Serialize((await http.GetById(id, default)).Value)).Append(detail.GetRawText());
                continue;
            }
            await Assert.ThrowsAsync<NotFoundException>(() => http.GetById(id, default));
            Assert.Equal("audit event not found", detail.GetProperty("error").GetString());
        }
        return (text.ToString(), events);
    }

    private static Task<List<AuditEvent>> RowsAfterAsync(AppDbContext db, long sequence) =>
        db.AuditEvents.AsNoTracking().Where(e => e.Sequence > sequence).OrderBy(e => e.Sequence).ToListAsync();

    private static async Task<long> LastSequenceAsync(AppDbContext db) =>
        await db.AuditEvents.AsNoTracking().MaxAsync(e => (long?)e.Sequence) ?? 0;

    // ── skill import ───────────────────────────────────────────────────────

    // The import as a request runs it: through the global mutation filter, with the route's own attributes.
    private static async Task<ImportSkillsResponse> ImportAsync(World w, ICurrentUser user, ImportSkillsRequest dto)
    {
        var controller = HiddenAdminRoutesTests.Skills(w.Db, user);
        var services = new ServiceCollection();
        services.AddSingleton(Kit.Audit(w.Db, user));
        services.AddSingleton(user);
        var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        http.Request.Method = "POST";
        var method = typeof(AiPromptSkillController).GetMethod(nameof(AiPromptSkillController.Import))!;
        var descriptor = new ControllerActionDescriptor
        {
            ControllerName = "AiPromptSkill", ActionName = method.Name, MethodInfo = method,
            ControllerTypeInfo = typeof(AiPromptSkillController).GetTypeInfo(),
            EndpointMetadata = typeof(AiPromptSkillController).GetCustomAttributes(true).Concat(method.GetCustomAttributes(true)).ToList(),
        };
        var action = new ActionContext(http, new RouteData(), descriptor);
        var executing = new ActionExecutingContext(action, [], new Dictionary<string, object?>(), controller);
        ImportSkillsResponse? answer = null;
        await new AuditMutationFilter().OnActionExecutionAsync(executing, async () =>
        {
            var result = await controller.Import(dto, default);
            answer = result.Value;
            return new ActionExecutedContext(action, [], controller) { Result = ((IConvertToActionResult)result).Convert() };
        });
        w.Db.ChangeTracker.Clear();
        return answer!;
    }

    [Fact]
    public async Task Skills_imported_onto_a_hidden_integration_leave_nothing_another_admin_can_read()
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        var before = await LastSequenceAsync(w.Db);

        var response = await ImportAsync(w, w.Owner, new ImportSkillsRequest
        {
            IntegrationId = w.Mine.IntegrationId, Overwrite = true,
            Files =
            [
                new ImportSkillFile { Name = "zq-imported-one.md", Content = "# Imported one" },
                new ImportSkillFile { Name = "zq-imported-two.md", Content = "# Imported two" },
                new ImportSkillFile { Name = "zq-private-guide.md", Content = "# zq-overwritten-content" },
                new ImportSkillFile { Name = "zq-broken.md", Content = " " },
            ],
        });

        Assert.Equal((2, 1, 0, 1), (response.Created, response.Updated, response.Skipped, response.Failed));
        var ids = response.Results.Where(r => r.AiPromptSkillId is not null).Select(r => (Guid?)r.AiPromptSkillId).ToList();
        Assert.Contains(w.MineSkill.AiPromptSkillId, ids);

        // One row per skill changed, keyed by it, with the snapshots a single create or update writes; no row for the
        // import as a whole and none for the file that failed.
        var rows = await RowsAfterAsync(w.Db, before);
        Assert.Equal(ids.Order(), rows.Select(r => r.EntityId).Order());
        Assert.All(rows, r => Assert.Equal("ai_prompt_skill", r.EntityType));
        var update = Assert.Single(rows, r => r.EntityId == w.MineSkill.AiPromptSkillId);
        Assert.Equal("update", update.Action);
        Assert.Contains("zq-private-content", update.BeforeJson);
        Assert.Contains("zq-overwritten-content", update.AfterJson);
        Assert.All(rows.Where(r => r.EntityId != w.MineSkill.AiPromptSkillId), r =>
        {
            Assert.Equal("create", r.Action);
            Assert.Null(r.BeforeJson);
            Assert.Contains(w.Mine.IntegrationId.ToString(), r.AfterJson);
        });

        var (seen, seenEvents) = await TrailAsync(w.Db, w.Other);
        Assert.DoesNotContain("zq-", seen);
        foreach (var id in ids) Assert.DoesNotContain(id!.Value.ToString(), seen);
        Assert.DoesNotContain(rows, r => seenEvents.Contains(r.AuditEventId));

        var (own, ownEvents) = await TrailAsync(w.Db, w.Owner);
        Assert.All(rows, r => Assert.Contains(r.AuditEventId, ownEvents));
        Assert.Contains("zq-imported-one", own);
        Assert.Contains("zq-imported-two", own);
    }

    [Theory]
    [InlineData("shared")]
    [InlineData("legacy")]
    [InlineData("global")]
    public async Task Skills_imported_onto_a_visible_scope_stay_on_everyones_trail(string scope)
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        var integrationId = scope switch
        {
            "shared" => w.Shared.IntegrationId,
            "legacy" => w.Legacy.IntegrationId,
            _ => (Guid?)null,
        };
        var before = await LastSequenceAsync(w.Db);

        var response = await ImportAsync(w, w.Owner, new ImportSkillsRequest
        {
            IntegrationId = integrationId, Files = [new ImportSkillFile { Name = $"visible-{scope}.md", Content = "# Visible" }],
        });

        var id = Assert.Single(response.Results).AiPromptSkillId!.Value;
        var row = Assert.Single(await RowsAfterAsync(w.Db, before));
        Assert.Equal(("ai_prompt_skill", (Guid?)id, "create"), (row.EntityType, row.EntityId, row.Action));
        var (seen, events) = await TrailAsync(w.Db, w.Other);
        Assert.Contains(row.AuditEventId, events);
        Assert.Contains($"visible-{scope}", seen);
        Assert.Contains(id.ToString(), seen);
    }

    // A file whose name a skill already holds is skipped, whoever holds it (one answer, no id): nothing changed, so no row.
    [Fact]
    public async Task Skipped_import_files_leave_no_row()
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        var before = await LastSequenceAsync(w.Db);

        var response = await ImportAsync(w, w.Other, new ImportSkillsRequest
        {
            Files =
            [
                new ImportSkillFile { Name = "zq-private-guide.md", Content = "# zq-probe" },
                new ImportSkillFile { Name = "global-guide.md", Content = "# Not overwritten" },
            ],
        });

        Assert.Equal((0, 0, 2, 0), (response.Created, response.Updated, response.Skipped, response.Failed));
        Assert.All(response.Results, r => Assert.Null(r.AiPromptSkillId));
        Assert.Empty(await RowsAfterAsync(w.Db, before));
    }

    private sealed class CountingLoader : ISkillPromptLoader
    {
        public int Invalidated;
        public Task<string> LoadAsync(string toolList, CancellationToken ct) => Task.FromResult(string.Empty);
        public Task<IReadOnlyList<BuiltinSkill>> ListBuiltinsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<BuiltinSkill>>([]);
        public Task<bool> SaveBuiltinAsync(string name, string content, CancellationToken ct) => Task.FromResult(true);
        public void Invalidate() => Interlocked.Increment(ref Invalidated);
    }

    // The caller stops waiting while a saved skill's row is written.
    private sealed class CancelledAudit : IAuditLogger
    {
        public Task LogAsync(string entityType, Guid? entityId, string action, object? before = null, object? after = null,
            CancellationToken ct = default) => throw new OperationCanceledException();
    }

    // A skill saved before the import was cancelled is in the prompt: the cache is invalidated before the row is written.
    [Fact]
    public async Task An_import_cancelled_while_auditing_a_saved_skill_still_refreshes_the_prompt()
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        var loader = new CountingLoader();
        var controller = new AiPromptSkillController(w.Db, w.Owner, new TemplateSecurityValidator(), new HiddenAdminRoutesTests.NoRecorder(),
            loader, new CancelledAudit());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => controller.Import(new ImportSkillsRequest
        {
            Files = [new ImportSkillFile { Name = "saved-first.md", Content = "# Saved" }],
        }, default));

        Assert.True(await w.Db.AiPromptSkills.AsNoTracking().AnyAsync(s => s.Name == "saved-first" && s.IsActive));
        Assert.Equal(1, loader.Invalidated);
    }

    // ── chat tools ─────────────────────────────────────────────────────────

    private static ToolDispatcher Dispatcher(World w, ICurrentUser user, ILearningsStore? learnings = null, bool lookups = true)
    {
        var classifier = new PermissionClassifier(NullLogger<PermissionClassifier>.Instance);
        var validator = new TemplateSecurityValidator();
        var recorder = new HiddenAdminRoutesTests.NoRecorder();
        var loader = new HiddenAdminRoutesTests.NoLoader();
        var index = new LiveSpecIndex(w.Db);
        var executor = new RestOperationExecutor(w.Db, index, new Mapping.PassthroughSecrets(), new Mapping.AllowAllGuard(), user,
            new NoHttp(), new Mapping.NoAuth(), new ConfigurationBuilder().Build(), NullLogger<RestOperationExecutor>.Instance);
        IToolHandler[] handlers =
        [
            new CreateSkillHandler(w.Db, user, validator, recorder, loader),
            new UpdateSkillHandler(w.Db, user, validator, recorder, loader),
            new DeleteSkillHandler(w.Db, user, loader),
            new CreateSpecHandler(w.Db, user, index, validator, recorder),
            new UpdateSpecHandler(w.Db, user, index, validator, recorder),
            new DeleteSpecHandler(w.Db, user, index),
            new SetUserPermissionsHandler(w.Db, user, new PermissionCatalog(w.Db, user)),
            new McpCallHandler(w.Db, user, new NoMcp(), NullLogger<McpCallHandler>.Instance),
            new ExecuteOperationHandler(executor),
            new CreateCredential(),
        ];
        var registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
        var services = new ServiceCollection();
        foreach (var handler in handlers)
        {
            registry.Register(handler);
            services.AddSingleton(handler.GetType(), handler);
        }
        // Without them, what a row is about cannot be looked up.
        if (lookups)
        {
            services.AddSingleton(w.Db);
            services.AddSingleton<IApiSpecIndex>(index);
        }
        var gate = new ToolCallGate(w.Db, user, classifier, new OpenGuard(), Kit.Audit(w.Db, user), index,
            NullLogger<ToolCallGate>.Instance, new CallApprovalService(w.Db, user, Kit.Audit(w.Db, user), TimeProvider.System));
        return new ToolDispatcher(registry, services.BuildServiceProvider(), user, classifier, new OpenGuard(), new NoAutonomy(),
            Kit.Audit(w.Db, user), new SelfCorrectionEngine(learnings ?? new NoLearnings(), NullLogger<SelfCorrectionEngine>.Instance),
            NullLogger<ToolDispatcher>.Instance, new NoTrace(), gate);
    }

    // Runs one chat call and returns its answer and the "agent.tool" rows it wrote (a corrected retry writes its own).
    private static async Task<(ToolCallOutput Answer, List<AuditEvent> Rows)> RunAsync(World w, ICurrentUser user, string tool, object args,
        ILearningsStore? learnings = null, bool lookups = true)
    {
        var before = await LastSequenceAsync(w.Db);
        var answer = await Dispatcher(w, user, learnings, lookups).DispatchAsync(tool, JsonSerializer.SerializeToElement(args), default);
        w.Db.ChangeTracker.Clear();
        return (answer, (await RowsAfterAsync(w.Db, before)).Where(r => r.EntityType == "agent.tool").ToList());
    }

    private static async Task<List<AuditEvent>> CallAsync(World w, ICurrentUser user, string tool, object args,
        ILearningsStore? learnings = null, bool lookups = true)
    {
        var (_, rows) = await RunAsync(w, user, tool, args, learnings, lookups);
        Assert.NotEmpty(rows);
        return rows;
    }

    private sealed record ToolCase(string Tool, object Args, Guid Key, bool Ok);

    private static object Permissions(World w, params string[] keys) => new
    {
        user_id = w.Target.ToString(),
        permissions = keys.Select(k => (object)new { tool_domain = k, can_read = true }).ToArray(),
    };

    // The owner's own calls naming their own private records, refused ones included.
    private static ToolCase OwnerCase(World w, string name) => name switch
    {
        "updates their skill by id" => new("update_skill",
            new { skill_id = w.MineSkill.AiPromptSkillId.ToString(), content = "# zq-new-content" }, w.MineSkill.AiPromptSkillId, true),
        "updates their skill by name" => new("update_skill",
            new { name = "zq-private-guide", new_name = "zq-renamed-guide", priority = 5 }, w.MineSkill.AiPromptSkillId, true),
        "updates their skill by name after an id that is not one" => new("update_skill",
            new { skill_id = "zq-not-an-id", name = "zq-private-guide", priority = 7 }, w.MineSkill.AiPromptSkillId, true),
        "renames a skill onto their skill's name (refused)" => new("update_skill",
            new { name = "global-guide", new_name = "zq-private-guide" }, w.MineSkill.AiPromptSkillId, false),
        "deletes their skill" => new("delete_skill", new { name = "zq-private-guide" }, w.MineSkill.AiPromptSkillId, true),
        "creates a skill with their skill's name (refused)" => new("create_skill",
            new { name = "zq-private-guide", content = "# zq-probe" }, w.MineSkill.AiPromptSkillId, false),
        "changes their hub spec (refused)" => new("update_spec",
            new { spec_id = w.MineSpec.AiApiSpecId.ToString(), base_url = "https://zq-new-host.example.test" }, w.MineSpec.AiApiSpecId, false),
        "restricts a user on their connections" => new("set_user_permissions",
            Permissions(w, "integration:zq-private-billing", "mcp:zq-private-srv", "api:zq-private-api"), w.Mine.IntegrationId, true),
        // Another owner's key first: the row is still keyed by the caller's own, the only one the caller can see.
        "restricts a user naming another owner's integration first (refused)" => new("set_user_permissions",
            Permissions(w, "integration:zq-second-billing", "integration:zq-private-billing"), w.Mine.IntegrationId, false),
        "calls their server with no tool (refused)" => new("mcp_call", new { server = "zq-private-srv" }, w.MineServer.McpServerId, false),
        "calls their server with a blank tool (refused)" => new("mcp_call",
            new { server = " zq-private-srv ", tool = " ", arguments = new { note = "zq-argument" } }, w.MineServer.McpServerId, false),
        "calls their deleted server (refused)" => new("mcp_call",
            new { server = "zq-gone-srv", tool = "zq-wipe", arguments = new { note = "zq-argument" } }, w.GoneServer.McpServerId, false),
        "runs an operation of their deleted integration (refused)" => new("execute_operation",
            new { operation_id = "zq-gone-op", body = new { note = "zq-argument" } }, w.GoneIntegration.IntegrationId, false),
        "runs an operation of their deleted spec (refused)" => new("execute_operation",
            new { operation_id = " ZQ-DELETED-OP " }, w.Mine.IntegrationId, false),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [InlineData("updates their skill by id")]
    [InlineData("updates their skill by name")]
    [InlineData("updates their skill by name after an id that is not one")]
    [InlineData("renames a skill onto their skill's name (refused)")]
    [InlineData("deletes their skill")]
    [InlineData("creates a skill with their skill's name (refused)")]
    [InlineData("changes their hub spec (refused)")]
    [InlineData("restricts a user on their connections")]
    [InlineData("restricts a user naming another owner's integration first (refused)")]
    [InlineData("calls their server with no tool (refused)")]
    [InlineData("calls their server with a blank tool (refused)")]
    [InlineData("calls their deleted server (refused)")]
    [InlineData("runs an operation of their deleted integration (refused)")]
    [InlineData("runs an operation of their deleted spec (refused)")]
    public async Task The_owners_call_naming_their_private_record_is_kept_from_every_other_admin(string name)
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        var c = OwnerCase(w, name);

        var rows = await CallAsync(w, w.Owner, c.Tool, c.Args);

        Assert.All(rows, r => Assert.Equal(c.Key, r.EntityId));
        Assert.Equal(c.Ok, rows[0].AfterJson!.Contains("\"ok\":true"));
        // The owner reads their record whole: it holds what they wrote.
        var (own, ownEvents) = await TrailAsync(w.Db, w.Owner);
        Assert.All(rows, r => Assert.Contains(r.AuditEventId, ownEvents));
        Assert.Contains(c.Tool, own);
        Assert.Contains("zq-", own, StringComparison.OrdinalIgnoreCase);

        foreach (var reader in new[] { w.Other, w.Second })
        {
            var (seen, seenEvents) = await TrailAsync(w.Db, reader);
            Assert.DoesNotContain(rows, r => seenEvents.Contains(r.AuditEventId));
            Assert.DoesNotContain("zq-", seen, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(c.Key.ToString(), seen);
        }
    }

    // A record hidden from the caller does not exist for them (T6): a call naming it is recorded exactly as the same call
    // naming nothing. Pairs of calls by another admin, the same but for the name: (name of a hidden record, name of none).
    private static (string Tool, Func<string, object> Args, string Hidden, string Absent) ProbeCase(World w, string name) => name switch
    {
        "update a hidden skill by id" => ("update_skill", v => new { skill_id = v, content = "# probe" },
            w.MineSkill.AiPromptSkillId.ToString(), Guid.NewGuid().ToString()),
        "update a hidden skill by name" => ("update_skill", v => new { name = v, new_name = "probe-renamed" }, "zq-private-guide", "zq-absent-guide"),
        "delete a hidden skill" => ("delete_skill", v => new { name = v }, "zq-private-guide", "zq-absent-guide"),
        "create a skill with a hidden name and invalid content" => ("create_skill", v => new { name = v, content = "   " },
            "zq-private-guide", "zq-absent-guide"),
        "update a hidden spec by id" => ("update_spec", v => new { spec_id = v, base_url = "https://probe.example.test" },
            w.MineSpec.AiApiSpecId.ToString(), Guid.NewGuid().ToString()),
        "delete a hidden spec by api" => ("delete_spec", v => new { api = v }, "zq-private-api", "zq-absent-api"),
        "restrict a user on a hidden integration" => ("set_user_permissions", v => Permissions(w, v),
            "integration:zq-private-billing", "integration:zq-absent-billing"),
        "restrict a user on a hidden server" => ("set_user_permissions", v => Permissions(w, v), "mcp:zq-private-srv", "mcp:zq-absent-srv"),
        "restrict a user on a hidden api" => ("set_user_permissions", v => Permissions(w, v), "api:zq-private-api", "api:zq-absent-api"),
        "restrict a user on a deleted hidden server" => ("set_user_permissions", v => Permissions(w, v), "mcp:zq-gone-srv", "mcp:zq-absent-srv"),
        "call a hidden server" => ("mcp_call", v => new { server = v, tool = "zq-wipe", arguments = new { } }, "zq-private-srv", "zq-absent-srv"),
        "call a hidden server with a blank tool" => ("mcp_call", v => new { server = v, tool = " " }, "zq-private-srv", "zq-absent-srv"),
        "call a deleted hidden server" => ("mcp_call", v => new { server = v, tool = "zq-wipe" }, "zq-gone-srv", "zq-absent-srv"),
        "run a hidden operation" => ("execute_operation", v => new { operation_id = v }, "zq-private-op", "zq-absent-op"),
        "run an operation of a deleted hidden integration" => ("execute_operation", v => new { operation_id = v }, "zq-gone-op", "zq-absent-op"),
        "run an operation of a deleted hidden spec" => ("execute_operation", v => new { operation_id = v }, "zq-deleted-op", "zq-absent-op"),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [InlineData("update a hidden skill by id")]
    [InlineData("update a hidden skill by name")]
    [InlineData("delete a hidden skill")]
    [InlineData("create a skill with a hidden name and invalid content")]
    [InlineData("update a hidden spec by id")]
    [InlineData("delete a hidden spec by api")]
    [InlineData("restrict a user on a hidden integration")]
    [InlineData("restrict a user on a hidden server")]
    [InlineData("restrict a user on a hidden api")]
    [InlineData("restrict a user on a deleted hidden server")]
    [InlineData("call a hidden server")]
    [InlineData("call a hidden server with a blank tool")]
    [InlineData("call a deleted hidden server")]
    [InlineData("run a hidden operation")]
    [InlineData("run an operation of a deleted hidden integration")]
    [InlineData("run an operation of a deleted hidden spec")]
    public async Task A_call_naming_a_record_hidden_from_the_caller_reads_as_one_naming_nothing(string name)
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        var (tool, args, hidden, absent) = ProbeCase(w, name);

        var (probeAnswer, probeRows) = await RunAsync(w, w.Other, tool, args(hidden));
        var (controlAnswer, controlRows) = await RunAsync(w, w.Other, tool, args(absent));

        // The caller gets the same answer, and the trail holds the same row: unkeyed, the arguments as written.
        Assert.Equal(controlAnswer.Result.GetRawText(), probeAnswer.Result.GetRawText().Replace(hidden, absent));
        var probe = Assert.Single(probeRows);
        var control = Assert.Single(controlRows);
        Assert.Null(probe.EntityId);
        Assert.Null(control.EntityId);
        Assert.Equal((control.UserId, control.Action), (probe.UserId, probe.Action));
        Assert.Equal(control.AfterJson, probe.AfterJson!.Replace(hidden, absent));
        Assert.Contains(hidden, probe.AfterJson);

        // Every reader sees both or neither: the caller (their own rows included), another admin, and the owner.
        foreach (var reader in new[] { w.Other, w.Second, w.Owner })
        {
            var (_, events) = await TrailAsync(w.Db, reader);
            Assert.Contains(control.AuditEventId, events);
            Assert.Contains(probe.AuditEventId, events);
        }
        var mine = await w.Db.AuditEvents.AsNoTracking().Where(e => e.UserId == w.Other.UserId && e.EntityType == "agent.tool")
            .Select(e => e.AuditEventId).ToListAsync();
        Assert.Equal(new[] { probe.AuditEventId, control.AuditEventId }.Order(), mine.Order());
    }

    // Skill and spec names are unique among live ones whoever can see them, so a create or a rename onto a name only a
    // hidden record holds is refused where a free name would succeed. Its row would tell its readers the record exists:
    // none is written. Onto a name a record the caller can see holds, the refusal is recorded as before.
    [Theory]
    [InlineData("create_skill")]
    [InlineData("create_spec")]
    [InlineData("update_skill")]
    public async Task A_create_or_rename_refused_over_a_hidden_holder_leaves_no_row(string tool)
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        var visibleHolder = new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "visible-api", Content = "openapi: 3.0.0", AuthType = "none", IsActive = true,
        };
        w.Db.AiApiSpecs.Add(visibleHolder);
        await w.Db.SaveChangesAsync();
        w.Db.ChangeTracker.Clear();
        Func<string, object> args = tool switch
        {
            "create_skill" => v => new { name = v, content = "# probe" },
            "create_spec" => v => new { api = v.ToUpperInvariant(), content = "openapi: 3.0.0" },
            _ => v => new { name = "global-guide", new_name = v },
        };
        var (hiddenName, visibleName) = tool == "create_spec" ? ("zq-private-api", "visible-api") : ("zq-private-guide", "global-guide");
        var taken = tool == "create_spec" ? CreateSpecHandler.ApiTaken : CreateSkillHandler.NameTaken;
        if (tool == "update_skill")
        {
            w.Db.AiPromptSkills.Add(new AiPromptSkill
            {
                AiPromptSkillId = Guid.NewGuid(), Name = "visible-guide", Content = "# Visible", Priority = 100, IsActive = true,
            });
            await w.Db.SaveChangesAsync();
            w.Db.ChangeTracker.Clear();
            visibleName = "visible-guide";
        }

        var (answer, rows) = await RunAsync(w, w.Other, tool, args(hiddenName));

        Assert.False(answer.Success);
        Assert.Equal(taken, answer.Result.GetProperty("error").GetString());
        Assert.Empty(rows);
        Assert.Equal("global-guide", (await w.Db.AiPromptSkills.AsNoTracking().SingleAsync(s => s.Name == "global-guide")).Name);

        var (visibleAnswer, visibleRows) = await RunAsync(w, w.Other, tool, args(visibleName));
        Assert.Equal(taken, visibleAnswer.Result.GetProperty("error").GetString());
        var row = Assert.Single(visibleRows);
        Assert.Null(row.EntityId);
        var (seen, events) = await TrailAsync(w.Db, w.Second);
        Assert.Contains(row.AuditEventId, events);
        Assert.DoesNotContain("zq-", seen, StringComparison.OrdinalIgnoreCase);
    }

    // A name only a deleted record held is free: a create with it makes a new global skill or spec, whose record is not
    // keyed by the old record (here the owner's own deleted private one) and stays on everyone's trail.
    [Theory]
    [InlineData("create_skill")]
    [InlineData("create_spec")]
    public async Task A_create_with_the_name_of_the_callers_deleted_private_record_is_recorded_as_a_global_one(string tool)
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        w.Db.AiPromptSkills.Add(new AiPromptSkill
        {
            AiPromptSkillId = Guid.NewGuid(), Name = "zq-old-guide", Content = "# Old", Priority = 100,
            IntegrationId = w.Mine.IntegrationId, IsActive = false,
        });
        await w.Db.SaveChangesAsync();
        w.Db.ChangeTracker.Clear();
        object args = tool == "create_skill"
            ? new { name = "zq-old-guide", content = "# New global" }
            : new { api = "zq-deleted-api", content = "openapi: 3.0.0" };

        var row = Assert.Single(await CallAsync(w, w.Owner, tool, args));

        Assert.Contains("\"ok\":true", row.AfterJson);
        Assert.Null(row.EntityId);
        var (_, events) = await TrailAsync(w.Db, w.Other);
        Assert.Contains(row.AuditEventId, events);
    }

    // Owner-only names are unique per owner, so two owners may each have a private record by one name. Each owner's
    // record of their own call keeps the name as written, keyed by their own record, and neither reads the other's.
    [Fact]
    public async Task Two_owners_private_records_with_one_name_keep_each_owners_rows_whole_and_apart()
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        var secondSame = Integration("zq-private-billing", ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, w.Second.UserId);
        var secondServer = Server("zq-private-srv", ConnectionVisibility.OwnerOnly, w.Second.UserId);
        w.Db.Integrations.Add(secondSame);
        w.Db.McpServers.Add(secondServer);
        await w.Db.SaveChangesAsync();
        w.Db.ChangeTracker.Clear();
        object Restrict() => Permissions(w, "integration:zq-private-billing", "mcp:zq-private-srv");
        object Call() => new { server = "zq-private-srv", tool = " " };

        var ownerRows = new[]
        {
            Assert.Single(await CallAsync(w, w.Owner, "set_user_permissions", Restrict())),
            Assert.Single(await CallAsync(w, w.Owner, "mcp_call", Call())),
        };
        var secondRows = new[]
        {
            Assert.Single(await CallAsync(w, w.Second, "set_user_permissions", Restrict())),
            Assert.Single(await CallAsync(w, w.Second, "mcp_call", Call())),
        };

        Assert.Equal(new Guid?[] { w.Mine.IntegrationId, w.MineServer.McpServerId }, ownerRows.Select(r => r.EntityId));
        Assert.Equal(new Guid?[] { secondSame.IntegrationId, secondServer.McpServerId }, secondRows.Select(r => r.EntityId));
        Assert.Contains("\"ok\":true", ownerRows[0].AfterJson);
        Assert.Contains("\"ok\":true", secondRows[0].AfterJson);
        foreach (var row in ownerRows.Concat(secondRows))
        {
            Assert.Contains("zq-private-", row.AfterJson);
            Assert.DoesNotContain("[hidden]", row.AfterJson);
        }

        var (_, ownerEvents) = await TrailAsync(w.Db, w.Owner);
        var (secondSeen, secondEvents) = await TrailAsync(w.Db, w.Second);
        var (otherSeen, otherEvents) = await TrailAsync(w.Db, w.Other);
        Assert.All(ownerRows, r => Assert.Contains(r.AuditEventId, ownerEvents));
        Assert.All(secondRows, r => Assert.DoesNotContain(r.AuditEventId, ownerEvents));
        Assert.All(secondRows, r => Assert.Contains(r.AuditEventId, secondEvents));
        Assert.All(ownerRows, r => Assert.DoesNotContain(r.AuditEventId, secondEvents));
        Assert.DoesNotContain(w.Mine.IntegrationId.ToString(), secondSeen);
        Assert.All(ownerRows.Concat(secondRows), r => Assert.DoesNotContain(r.AuditEventId, otherEvents));
        Assert.DoesNotContain("zq-", otherSeen, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("global skill")]
    [InlineData("visible targets")]
    [InlineData("other tool")]
    public async Task A_chat_tools_record_of_a_call_on_visible_records_is_unchanged(string name)
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        var (tool, args, marker) = name switch
        {
            "global skill" => ("update_skill", (object)new { name = "global-guide", content = "# visible-content" }, "visible-content"),
            "visible targets" => ("set_user_permissions",
                Permissions(w, "integration:shared-billing", "integration:legacy-billing", "mcp:shared-srv"), "shared-srv"),
            _ => ("create_credential", new { name = "visible-credential", password = "secret-value-1" }, "visible-credential"),
        };

        var row = Assert.Single(await CallAsync(w, w.Other, tool, args));

        Assert.Null(row.EntityId);
        Assert.Contains(marker, row.AfterJson);
        Assert.Contains("\"ok\":true", row.AfterJson);
        // Secret arguments stay redacted.
        Assert.DoesNotContain("secret-value-1", row.AfterJson);
        var (seen, events) = await TrailAsync(w.Db, w.Second);
        Assert.Contains(row.AuditEventId, events);
        Assert.Contains(marker, seen);
    }

    // A skill or spec tool acts on the record its id names when the id is a valid one, else on the one its name names; a
    // create takes its name alone. Whatever else the arguments name, the owner's own private records included, a change
    // to a record other readers can see stays on their trail.
    private static (string Tool, object Args, Func<AppDbContext, Task<bool>> Changed) VisibleChangeCase(
        World w, Guid skill, Guid spec, string name) => name switch
    {
        "updates a global skill by id, naming their skill" => ("update_skill",
            new { skill_id = skill.ToString(), name = "zq-private-guide", content = "# changed-content" },
            async db => (await db.AiPromptSkills.AsNoTracking().SingleAsync(s => s.AiPromptSkillId == skill)).Content == "# changed-content"),
        "deletes a global skill by id, naming their skill" => ("delete_skill",
            new { skill_id = skill.ToString(), name = "zq-private-guide" },
            async db => !(await db.AiPromptSkills.AsNoTracking().SingleAsync(s => s.AiPromptSkillId == skill)).IsActive),
        "deletes a global skill by name, with their skill as an extra field" => ("delete_skill",
            new { name = "global-guide", new_name = "zq-private-guide" },
            async db => !(await db.AiPromptSkills.AsNoTracking().SingleAsync(s => s.AiPromptSkillId == skill)).IsActive),
        "updates a global spec by id, naming their api" => ("update_spec",
            new { spec_id = spec.ToString(), api = "zq-private-api", base_url = "https://changed.example.test" },
            async db => (await db.AiApiSpecs.AsNoTracking().SingleAsync(s => s.AiApiSpecId == spec)).BaseUrl == "https://changed.example.test"),
        "deletes a global spec by id, naming their api" => ("delete_spec",
            new { spec_id = spec.ToString(), api = "zq-private-api" },
            async db => !(await db.AiApiSpecs.AsNoTracking().SingleAsync(s => s.AiApiSpecId == spec)).IsActive),
        "creates a skill with their skill as extra fields" => ("create_skill",
            new { name = "new-guide", content = "# New", skill_id = w.MineSkill.AiPromptSkillId.ToString(), new_name = "zq-private-guide" },
            db => db.AiPromptSkills.AsNoTracking().AnyAsync(s => s.Name == "new-guide" && s.IsActive)),
        "creates a spec with their spec as an extra field" => ("create_spec",
            new { api = "new-api", content = "openapi: 3.0.0", spec_id = w.MineSpec.AiApiSpecId.ToString() },
            db => db.AiApiSpecs.AsNoTracking().AnyAsync(s => s.Api == "new-api" && s.IsActive)),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [InlineData("updates a global skill by id, naming their skill")]
    [InlineData("deletes a global skill by id, naming their skill")]
    [InlineData("deletes a global skill by name, with their skill as an extra field")]
    [InlineData("updates a global spec by id, naming their api")]
    [InlineData("deletes a global spec by id, naming their api")]
    [InlineData("creates a skill with their skill as extra fields")]
    [InlineData("creates a spec with their spec as an extra field")]
    public async Task A_change_to_a_visible_record_stays_on_everyones_trail_whatever_else_the_arguments_name(string name)
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        var spec = new AiApiSpec
        {
            AiApiSpecId = Guid.NewGuid(), Api = "visible-api", Content = Spec("visible-op"), AuthType = "none", IsActive = true,
        };
        w.Db.AiApiSpecs.Add(spec);
        await w.Db.SaveChangesAsync();
        w.Db.ChangeTracker.Clear();
        var skill = (await w.Db.AiPromptSkills.AsNoTracking().SingleAsync(s => s.Name == "global-guide")).AiPromptSkillId;
        var (tool, args, changed) = VisibleChangeCase(w, skill, spec.AiApiSpecId, name);

        var row = Assert.Single(await CallAsync(w, w.Owner, tool, args));

        Assert.Contains("\"ok\":true", row.AfterJson);
        Assert.True(await changed(w.Db));
        Assert.Null(row.EntityId);
        foreach (var reader in new[] { w.Other, w.Second, w.Owner })
        {
            var (_, events) = await TrailAsync(w.Db, reader);
            Assert.Contains(row.AuditEventId, events);
        }
    }

    // A corrected retry keeps the arguments it does not replace: one that changes a global skill stays on everyone's trail,
    // though the first call's arguments also named the owner's own skill.
    [Fact]
    public async Task A_corrected_retry_that_changes_a_visible_record_stays_on_everyones_trail()
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        var global = (await w.Db.AiPromptSkills.AsNoTracking().SingleAsync(s => s.Name == "global-guide")).AiPromptSkillId;

        var rows = await CallAsync(w, w.Owner, "update_skill",
            new { skill_id = Guid.NewGuid().ToString(), name = "zq-private-guide", priority = 3 },
            new FixPointingAt(new { skill_id = global.ToString() }));

        Assert.Equal(2, rows.Count);
        Assert.Contains("\"ok\":true", rows[1].AfterJson);
        Assert.Contains(global.ToString(), rows[1].AfterJson);
        Assert.Equal(3, (await w.Db.AiPromptSkills.AsNoTracking().SingleAsync(s => s.AiPromptSkillId == global)).Priority);
        Assert.Equal(100, (await w.Db.AiPromptSkills.AsNoTracking().SingleAsync(s => s.AiPromptSkillId == w.MineSkill.AiPromptSkillId)).Priority);
        Assert.All(rows, r => Assert.Null(r.EntityId));
        var (_, events) = await TrailAsync(w.Db, w.Other);
        Assert.All(rows, r => Assert.Contains(r.AuditEventId, events));
    }

    // A permission row applies to every target its key names by the guard's rule, where an MCP server's name matches
    // without regard to case. A key stored for the owner's own "Splunk" that also names a shared "splunk" is about the
    // shared one too, so its record stays on everyone's trail.
    [Theory]
    [InlineData("mcp:SPLUNK")]
    [InlineData("mcp:Splunk")]
    [InlineData("mcp:splunk")]
    public async Task A_permission_key_that_also_names_a_shared_target_stays_on_everyones_trail(string key)
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        w.Db.McpServers.AddRange(Server("splunk", ConnectionVisibility.Shared, Guid.NewGuid()),
            Server("Splunk", ConnectionVisibility.OwnerOnly, w.Owner.UserId));
        await w.Db.SaveChangesAsync();
        w.Db.ChangeTracker.Clear();

        var row = Assert.Single(await CallAsync(w, w.Owner, "set_user_permissions", Permissions(w, key)));

        Assert.Contains("\"ok\":true", row.AfterJson);
        var stored = Assert.Single(await w.Db.UserToolPermissions.AsNoTracking().Where(p => p.UserId == w.Target).ToListAsync());
        Assert.True(PermissionCatalog.SameTarget(stored.ToolDomain, "mcp:splunk"));
        Assert.Null(row.EntityId);
        foreach (var reader in new[] { w.Other, w.Second })
        {
            var (seen, events) = await TrailAsync(w.Db, reader);
            Assert.Contains(row.AuditEventId, events);
            Assert.Contains(key, seen);
        }
    }

    // One call may restrict a user on the owner's own private targets and on targets everyone can see. The changes to the
    // visible ones stay on everyone's trail, in an unkeyed row that holds only those entries; the whole call is recorded
    // for the owner alone, keyed by their record. A call refused before anything changed is recorded for the owner alone.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_permission_call_mixing_the_callers_private_targets_with_visible_ones_keeps_the_visible_part_on_everyones_trail(
        bool refused)
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        var keys = new List<string> { "integration:shared-billing", "integration:zq-private-billing", "mcp:shared-srv", "mcp:zq-private-srv" };
        if (refused) keys.Add("integration:zq-absent-billing");

        var rows = await CallAsync(w, w.Owner, "set_user_permissions", Permissions(w, keys.ToArray()));

        var keyed = Assert.Single(rows, r => r.EntityId is not null);
        Assert.Equal(w.Mine.IntegrationId, keyed.EntityId);
        Assert.All(keys, k => Assert.Contains(k, keyed.AfterJson));
        var stored = await w.Db.UserToolPermissions.AsNoTracking().Where(p => p.UserId == w.Target).Select(p => p.ToolDomain).ToListAsync();
        AuditEvent? visible = null;
        if (refused)
        {
            Assert.Single(rows);
            Assert.Contains("\"ok\":false", keyed.AfterJson);
            Assert.Empty(stored);
        }
        else
        {
            Assert.Equal(2, rows.Count);
            Assert.Contains("\"ok\":true", keyed.AfterJson);
            Assert.Equal(keys.Order(), stored.Order());
            visible = Assert.Single(rows, r => r.EntityId is null);
            Assert.Contains("\"ok\":true", visible.AfterJson);
            Assert.Contains("integration:shared-billing", visible.AfterJson);
            Assert.Contains("mcp:shared-srv", visible.AfterJson);
            Assert.DoesNotContain("zq-", visible.AfterJson);
        }

        var (_, ownEvents) = await TrailAsync(w.Db, w.Owner);
        Assert.All(rows, r => Assert.Contains(r.AuditEventId, ownEvents));
        foreach (var reader in new[] { w.Other, w.Second })
        {
            var (seen, events) = await TrailAsync(w.Db, reader);
            Assert.DoesNotContain(keyed.AuditEventId, events);
            Assert.DoesNotContain("zq-", seen, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(w.Mine.IntegrationId.ToString(), seen);
            if (visible is not null)
            {
                Assert.Contains(visible.AuditEventId, events);
                Assert.Contains("mcp:shared-srv", seen);
            }
        }
    }

    // A skill update whose content is rejected changes nothing, though the validation record and the call's audit row are
    // saved on the same context; the content is checked before a rename onto a taken name, as a create checks it.
    [Theory]
    [InlineData("renamed-guide")]
    [InlineData("visible-guide")]
    public async Task A_skill_update_rejected_for_its_content_changes_nothing(string newName)
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        w.Db.AiPromptSkills.Add(new AiPromptSkill
        {
            AiPromptSkillId = Guid.NewGuid(), Name = "visible-guide", Content = "# Visible", Priority = 100, IsActive = true,
        });
        await w.Db.SaveChangesAsync();
        w.Db.ChangeTracker.Clear();
        var global = (await w.Db.AiPromptSkills.AsNoTracking().SingleAsync(s => s.Name == "global-guide")).AiPromptSkillId;

        var (answer, rows) = await RunAsync(w, w.Other, "update_skill", new { skill_id = global.ToString(), new_name = newName, content = "   " });

        Assert.False(answer.Success);
        Assert.StartsWith("skill failed security validation", answer.Result.GetProperty("error").GetString());
        Assert.NotEmpty(rows);
        var skill = await w.Db.AiPromptSkills.AsNoTracking().SingleAsync(s => s.AiPromptSkillId == global);
        Assert.Equal(("global-guide", "# Global"), (skill.Name, skill.Content));
    }

    // A corrected retry is a call of its own: its record is keyed by what the corrected arguments name, for the caller. The
    // owner's retry onto their skill is kept from other admins; another admin's retry onto it reads as a retry onto none.
    [Fact]
    public async Task A_corrected_retry_is_keyed_by_what_it_names_for_the_caller()
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        var missing = Guid.NewGuid();
        var alsoMissing = Guid.NewGuid();
        object First() => new { skill_id = missing.ToString(), priority = 3 };

        var own = await CallAsync(w, w.Owner, "update_skill", First(),
            new FixPointingAt(new { skill_id = w.MineSkill.AiPromptSkillId.ToString() }));
        var probe = await CallAsync(w, w.Other, "update_skill", First(),
            new FixPointingAt(new { skill_id = w.MineSkill.AiPromptSkillId.ToString() }));
        var control = await CallAsync(w, w.Other, "update_skill", First(), new FixPointingAt(new { skill_id = alsoMissing.ToString() }));

        Assert.Equal(2, own.Count);
        Assert.Null(own[0].EntityId);
        Assert.Equal(w.MineSkill.AiPromptSkillId, own[1].EntityId);
        Assert.Contains("\"ok\":true", own[1].AfterJson);
        Assert.Equal(2, probe.Count);
        Assert.Equal(2, control.Count);
        Assert.All(probe.Concat(control), r => Assert.Null(r.EntityId));
        Assert.Equal(control[1].AfterJson, probe[1].AfterJson!.Replace(w.MineSkill.AiPromptSkillId.ToString(), alsoMissing.ToString()));

        var (seen, events) = await TrailAsync(w.Db, w.Other);
        Assert.DoesNotContain(own[1].AuditEventId, events);
        Assert.All(probe.Concat(control), r => Assert.Contains(r.AuditEventId, events));
        var (_, ownEvents) = await TrailAsync(w.Db, w.Owner);
        Assert.Contains(own[1].AuditEventId, ownEvents);
    }

    // When what a row is about cannot be looked up, it keeps neither the arguments nor the error text.
    [Fact]
    public async Task A_call_whose_records_cannot_be_looked_up_is_recorded_without_its_arguments()
    {
        var w = await WorldAsync();
        await using var _ = w.Db;

        var row = Assert.Single(await CallAsync(w, w.Owner, "update_spec",
            new { spec_id = w.MineSpec.AiApiSpecId.ToString(), base_url = "https://zq-new-host.example.test" }, lookups: false));

        Assert.Null(row.EntityId);
        Assert.DoesNotContain("zq-", row.AfterJson);
        Assert.DoesNotContain(w.MineSpec.AiApiSpecId.ToString(), row.AfterJson);
        using var body = JsonDocument.Parse(row.AfterJson!);
        Assert.Equal(ToolAuditTarget.WithheldMarker, body.RootElement.GetProperty("arguments").GetString());
        Assert.Equal(ToolAuditTarget.WithheldMarker, body.RootElement.GetProperty("error").GetString());
        Assert.False(body.RootElement.GetProperty("ok").GetBoolean());
    }

    // ── approval ids that authorized nothing ───────────────────────────────

    private static ApprovalBinding Binding(Kit.User requester, string kind, Guid connection) => new(
        requester.UserId, Guid.NewGuid(), null, null, kind, connection, null, "zq-wipe", "tool-sha", "args-sha", ToolRiskTier.Write);

    private static CallApproval Approval(Kit.User requester, string kind, Guid connection, DateTime expiresAt) => new()
    {
        ApprovalId = Guid.NewGuid(), RequesterUserId = requester.UserId, ApproverUserId = requester.UserId,
        ConnectionKind = kind, ConnectionId = connection, ToolName = "zq-wipe", ToolSha256 = "tool-sha", ArgsSha256 = "args-sha",
        Tier = ToolRiskTier.Write, Status = CallApprovalStatus.Approved, ExpiresAt = expiresAt,
    };

    private static Task<List<AuditEvent>> ApprovalRowsAsync(AppDbContext db, Guid offered) =>
        db.AuditEvents.AsNoTracking().Where(e => e.EntityType == HybridAuditEvents.Approval.EntityType
            && (e.Action == HybridAuditEvents.Approval.Mismatch || e.Action == HybridAuditEvents.Approval.Expired)
            && e.AfterJson!.Contains(offered.ToString())).ToListAsync();

    [Fact]
    public async Task An_approval_id_that_authorizes_nothing_on_a_hidden_connection_is_kept_from_another_admin()
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        var onShared = Approval(w.Owner, ConnectionKind.Mcp, w.SharedServer.McpServerId, DateTime.UtcNow.AddMinutes(5));
        var expired = Approval(w.Owner, ConnectionKind.Mcp, w.MineServer.McpServerId, DateTime.UtcNow.AddMinutes(-1));
        w.Db.CallApprovals.AddRange(onShared, expired);
        await w.Db.SaveChangesAsync();
        w.Db.ChangeTracker.Clear();
        var approvals = new CallApprovalService(w.Db, w.Owner, Kit.Audit(w.Db, w.Owner), TimeProvider.System);
        var unknown = Guid.NewGuid();
        var unknownOnShared = Guid.NewGuid();
        var hidden = Binding(w.Owner, ConnectionKind.Mcp, w.MineServer.McpServerId);

        // Offered for a call on the hidden server: an unknown id, an approval on a shared server, and one of its own that expired.
        Assert.False(await approvals.ConsumeAsync(unknown, hidden, default));
        Assert.False(await approvals.ConsumeAsync(onShared.ApprovalId, hidden, default));
        Assert.False(await approvals.ConsumeAsync(expired.ApprovalId, hidden, default));
        // Control: an unknown id offered for a call on the shared server.
        Assert.False(await approvals.ConsumeAsync(unknownOnShared, Binding(w.Owner, ConnectionKind.Mcp, w.SharedServer.McpServerId), default));

        var unknownRow = Assert.Single(await ApprovalRowsAsync(w.Db, unknown));
        var crossRow = Assert.Single(await ApprovalRowsAsync(w.Db, onShared.ApprovalId));
        var expiredRow = Assert.Single(await ApprovalRowsAsync(w.Db, expired.ApprovalId));
        var visibleRow = Assert.Single(await ApprovalRowsAsync(w.Db, unknownOnShared));
        Assert.Equal(w.MineServer.McpServerId, unknownRow.EntityId);
        Assert.Equal(w.MineServer.McpServerId, crossRow.EntityId);
        Assert.Equal((expired.ApprovalId, HybridAuditEvents.Approval.Expired), (expiredRow.EntityId!.Value, expiredRow.Action));
        Assert.Equal(w.SharedServer.McpServerId, visibleRow.EntityId);

        var (_, ownEvents) = await TrailAsync(w.Db, w.Owner);
        var (seen, seenEvents) = await TrailAsync(w.Db, w.Other);
        foreach (var row in new[] { unknownRow, crossRow, expiredRow })
        {
            Assert.Contains(row.AuditEventId, ownEvents);
            Assert.DoesNotContain(row.AuditEventId, seenEvents);
        }
        Assert.Contains(visibleRow.AuditEventId, seenEvents);
        Assert.DoesNotContain(w.MineServer.McpServerId.ToString(), seen);
        Assert.DoesNotContain(unknown.ToString(), seen);
    }

    // The gate records every offered id that authorized nothing before it asks for a new approval: the same keys.
    [Fact]
    public async Task Offered_ids_the_gate_records_for_a_call_on_a_hidden_connection_are_kept_from_another_admin()
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        w.Db.McpTools.Add(new McpTool { McpToolId = Guid.NewGuid(), McpServerId = w.MineServer.McpServerId, Name = "zq-wipe", Enabled = true, IsActive = true });
        await w.Db.SaveChangesAsync();
        await Kit.PinAsync(w.Db, ConnectionKind.Mcp, w.MineServer.McpServerId, ("zq-wipe", null, ToolRiskTier.Write));
        await new ToolGrantService(w.Db, w.Owner, Kit.Audit(w.Db, w.Owner))
            .SetGrantAsync(w.MineServer.McpServerId, "zq-wipe", w.Owner.UserId, true, default);
        var onShared = Approval(w.Owner, ConnectionKind.Mcp, w.SharedServer.McpServerId, DateTime.UtcNow.AddMinutes(5));
        w.Db.CallApprovals.Add(onShared);
        await w.Db.SaveChangesAsync();
        var gate = new ToolCallGate(w.Db, w.Owner, new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new OpenGuard(),
            Kit.Audit(w.Db, w.Owner), new Mapping.OneOperationIndex(), NullLogger<ToolCallGate>.Instance,
            new CallApprovalService(w.Db, w.Owner, Kit.Audit(w.Db, w.Owner), TimeProvider.System));
        var call = (await gate.ResolveChatCallAsync("mcp_call",
            JsonSerializer.SerializeToElement(new { server = "zq-private-srv", tool = "zq-wipe", arguments = new { } }), default))!;
        var unknown = Guid.NewGuid();

        var outcome = await gate.AuthorizeOrRequestAsync(call, await gate.EvaluateAsync(call, ToolCallSurface.Chat, default),
            [unknown, onShared.ApprovalId], Guid.NewGuid(), default);

        Assert.NotNull(outcome.Ticket);
        var rows = new[] { Assert.Single(await ApprovalRowsAsync(w.Db, unknown)), Assert.Single(await ApprovalRowsAsync(w.Db, onShared.ApprovalId)) };
        Assert.All(rows, r => Assert.Equal(w.MineServer.McpServerId, r.EntityId));
        var (_, ownEvents) = await TrailAsync(w.Db, w.Owner);
        var (seen, seenEvents) = await TrailAsync(w.Db, w.Other);
        Assert.All(rows, r => Assert.Contains(r.AuditEventId, ownEvents));
        Assert.All(rows, r => Assert.DoesNotContain(r.AuditEventId, seenEvents));
        Assert.DoesNotContain("zq-", seen);
        Assert.DoesNotContain(w.MineServer.McpServerId.ToString(), seen);
    }
}
