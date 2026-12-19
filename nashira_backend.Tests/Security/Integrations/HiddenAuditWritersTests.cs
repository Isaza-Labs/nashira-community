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
using nashira_backend.Services.Ai.SelfCorrection;
using nashira_backend.Services.Ai.Skills;
using nashira_backend.Services.Ai.Tools;
using nashira_backend.Services.Ai.Tools.Handlers;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Trace;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;
using Mapping = nashira_backend.Tests.RedirectRefusalMappingTests;

namespace nashira_backend.Tests.Security.Integrations;

// The rows other writers put on the audit trail about someone else's owner-only hub connection, read through the audit
// API (list and detail) and the chat audit tools (list_audit_events, get_audit_event): a skill import, a chat tool's
// record of its arguments (refused calls included), and an exact-call approval id that authorized nothing. Each is keyed
// by the hidden record it is about, so another administrator reads nothing of it; the owner reads all of it; rows about
// shared, legacy and unbound records stay on everyone's trail.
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

    private sealed class McpCall() : Answering("mcp_call");
    private sealed class CreateCredential() : Answering("create_credential");

    // ── world ──────────────────────────────────────────────────────────────

    private sealed record World(AppDbContext Db, Kit.User Owner, Kit.User Other, Kit.User Second,
        IntegrationEntity Mine, McpServer MineServer, AiApiSpec MineSpec, AiPromptSkill MineSkill,
        IntegrationEntity Shared, IntegrationEntity Legacy, McpServer SharedServer, Guid Target);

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
            AiApiSpecId = Guid.NewGuid(), Api = "zq-private-api", Content = "openapi: 3.0.0", IntegrationId = mine.IntegrationId,
            AuthType = "none", IsActive = true,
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
        db.Integrations.AddRange(mine, secondMine, shared, legacy);
        db.McpServers.AddRange(mineServer, sharedServer);
        db.AiApiSpecs.Add(mineSpec);
        db.AiPromptSkills.AddRange(mineSkill, globalSkill);
        db.Users.Add(target);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return new World(db, owner, other, second, mine, mineServer, mineSpec, mineSkill, shared, legacy, sharedServer, target.UserId);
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

    // ── chat tools ─────────────────────────────────────────────────────────

    private static ToolDispatcher Dispatcher(World w, ICurrentUser user, ILearningsStore? learnings = null)
    {
        var classifier = new PermissionClassifier(NullLogger<PermissionClassifier>.Instance);
        var validator = new TemplateSecurityValidator();
        var recorder = new HiddenAdminRoutesTests.NoRecorder();
        var loader = new HiddenAdminRoutesTests.NoLoader();
        var index = new Mapping.OneOperationIndex();
        IToolHandler[] handlers =
        [
            new CreateSkillHandler(w.Db, user, validator, recorder, loader),
            new UpdateSkillHandler(w.Db, user, validator, recorder, loader),
            new DeleteSkillHandler(w.Db, user, loader),
            new CreateSpecHandler(w.Db, user, index, validator, recorder),
            new UpdateSpecHandler(w.Db, user, index, validator, recorder),
            new DeleteSpecHandler(w.Db, user, index),
            new SetUserPermissionsHandler(w.Db, user, new PermissionCatalog(w.Db, user)),
            new McpCall(),
            new CreateCredential(),
        ];
        var registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
        var services = new ServiceCollection();
        foreach (var handler in handlers)
        {
            registry.Register(handler);
            services.AddSingleton(handler.GetType(), handler);
        }
        services.AddSingleton(w.Db);
        var gate = new ToolCallGate(w.Db, user, classifier, new OpenGuard(), Kit.Audit(w.Db, user), index,
            NullLogger<ToolCallGate>.Instance, new CallApprovalService(w.Db, user, Kit.Audit(w.Db, user), TimeProvider.System));
        return new ToolDispatcher(registry, services.BuildServiceProvider(), user, classifier, new OpenGuard(), new NoAutonomy(),
            Kit.Audit(w.Db, user), new SelfCorrectionEngine(learnings ?? new NoLearnings(), NullLogger<SelfCorrectionEngine>.Instance),
            NullLogger<ToolDispatcher>.Instance, new NoTrace(), gate);
    }

    // Runs one chat call and returns the "agent.tool" rows it wrote (a corrected retry writes its own).
    private static async Task<List<AuditEvent>> CallAsync(World w, ICurrentUser user, string tool, object args,
        ILearningsStore? learnings = null)
    {
        var before = await LastSequenceAsync(w.Db);
        await Dispatcher(w, user, learnings).DispatchAsync(tool, JsonSerializer.SerializeToElement(args), default);
        w.Db.ChangeTracker.Clear();
        var rows = (await RowsAfterAsync(w.Db, before)).Where(r => r.EntityType == "agent.tool").ToList();
        Assert.NotEmpty(rows);
        return rows;
    }

    private sealed record ToolCase(Kit.User Caller, string Tool, object Args, Guid? Key, bool Ok);

    private static ToolCase Case(World w, string name) => name switch
    {
        // The owner's own calls on their private records.
        "owner updates their skill by id" => new(w.Owner, "update_skill",
            new { skill_id = w.MineSkill.AiPromptSkillId.ToString(), content = "# zq-new-content" }, w.MineSkill.AiPromptSkillId, true),
        "owner updates their skill by name" => new(w.Owner, "update_skill",
            new { name = "zq-private-guide", new_name = "zq-renamed-guide", priority = 5 }, w.MineSkill.AiPromptSkillId, true),
        "owner deletes their skill" => new(w.Owner, "delete_skill", new { name = "zq-private-guide" }, w.MineSkill.AiPromptSkillId, true),
        "owner changes their hub spec (refused)" => new(w.Owner, "update_spec",
            new { spec_id = w.MineSpec.AiApiSpecId.ToString(), base_url = "https://zq-new-host.example.test" }, w.MineSpec.AiApiSpecId, false),
        "owner restricts a user on their connections" => new(w.Owner, "set_user_permissions", new
        {
            user_id = w.Target.ToString(),
            permissions = new object[]
            {
                new { tool_domain = "integration:zq-private-billing", can_read = true },
                new { tool_domain = "mcp:zq-private-srv", can_read = false },
                new { tool_domain = "api:zq-private-api", can_read = true },
            },
        }, w.Mine.IntegrationId, true),
        // Another admin naming the owner's records: refused, answered as missing, and still recorded.
        "another admin updates the hidden skill (refused)" => new(w.Other, "update_skill",
            new { skill_id = w.MineSkill.AiPromptSkillId.ToString(), content = "# zq-probe" }, w.MineSkill.AiPromptSkillId, false),
        "another admin creates a skill with the hidden name (refused)" => new(w.Other, "create_skill",
            new { name = "zq-private-guide", content = "# zq-probe" }, w.MineSkill.AiPromptSkillId, false),
        "another admin deletes the hidden spec by name (refused)" => new(w.Other, "delete_spec",
            new { api = "zq-private-api" }, w.MineSpec.AiApiSpecId, false),
        "another admin creates a spec with the hidden name (refused)" => new(w.Other, "create_spec",
            new { api = "ZQ-PRIVATE-API", content = "openapi: 3.0.0" }, w.MineSpec.AiApiSpecId, false),
        "another admin restricts a user on the hidden server (refused)" => new(w.Other, "set_user_permissions", new
        {
            user_id = w.Target.ToString(), permissions = new object[] { new { tool_domain = "mcp:zq-private-srv", can_read = true } },
        }, w.MineServer.McpServerId, false),
        "another admin calls the hidden server" => new(w.Other, "mcp_call",
            new { server = "zq-private-srv", tool = "zq-wipe", arguments = new { } }, w.MineServer.McpServerId, false),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [InlineData("owner updates their skill by id")]
    [InlineData("owner updates their skill by name")]
    [InlineData("owner deletes their skill")]
    [InlineData("owner changes their hub spec (refused)")]
    [InlineData("owner restricts a user on their connections")]
    [InlineData("another admin updates the hidden skill (refused)")]
    [InlineData("another admin creates a skill with the hidden name (refused)")]
    [InlineData("another admin deletes the hidden spec by name (refused)")]
    [InlineData("another admin creates a spec with the hidden name (refused)")]
    [InlineData("another admin restricts a user on the hidden server (refused)")]
    [InlineData("another admin calls the hidden server")]
    public async Task A_chat_tools_record_of_a_call_naming_a_hidden_record_is_kept_from_another_admin(string name)
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        var c = Case(w, name);

        var rows = await CallAsync(w, c.Caller, c.Tool, c.Args);

        Assert.All(rows, r => Assert.Equal(c.Key, r.EntityId));
        Assert.Equal(c.Ok, rows[0].AfterJson!.Contains("\"ok\":true"));
        // The owner reads the record whole: nothing is masked, since everything it names is theirs.
        Assert.DoesNotContain(ToolAuditTarget.MaskedMarker, rows[0].AfterJson);
        var (own, ownEvents) = await TrailAsync(w.Db, w.Owner);
        Assert.All(rows, r => Assert.Contains(r.AuditEventId, ownEvents));
        Assert.Contains(c.Tool, own);

        // Another admin (the caller included, when it was them) reads nothing of it.
        var (seen, seenEvents) = await TrailAsync(w.Db, w.Other);
        Assert.DoesNotContain(rows, r => seenEvents.Contains(r.AuditEventId));
        Assert.DoesNotContain("zq-", seen);
        Assert.DoesNotContain("ZQ-", seen);
        Assert.DoesNotContain(c.Key!.Value.ToString(), seen);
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
            "visible targets" => ("set_user_permissions", new
            {
                user_id = w.Target.ToString(),
                permissions = new object[]
                {
                    new { tool_domain = "integration:shared-billing", can_read = true },
                    new { tool_domain = "integration:legacy-billing", can_read = false },
                    new { tool_domain = "mcp:shared-srv", can_read = true },
                },
            }, "shared-srv"),
            _ => ("create_credential", new { name = "visible-credential", password = "secret-value-1" }, "visible-credential"),
        };

        var row = Assert.Single(await CallAsync(w, w.Other, tool, args));

        Assert.Null(row.EntityId);
        Assert.Contains(marker, row.AfterJson);
        Assert.Contains("\"ok\":true", row.AfterJson);
        Assert.DoesNotContain(ToolAuditTarget.MaskedMarker, row.AfterJson);
        // Secret arguments stay redacted.
        Assert.DoesNotContain("secret-value-1", row.AfterJson);
        var (seen, events) = await TrailAsync(w.Db, w.Second);
        Assert.Contains(row.AuditEventId, events);
        Assert.Contains(marker, seen);
    }

    // A corrected retry is a call of its own: its record is keyed by what the corrected arguments name.
    [Fact]
    public async Task A_corrected_retry_onto_a_hidden_record_is_kept_from_another_admin()
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        var missing = Guid.NewGuid();

        var rows = await CallAsync(w, w.Other, "update_skill", new { skill_id = missing.ToString(), priority = 3 },
            new FixPointingAt(new { skill_id = w.MineSkill.AiPromptSkillId.ToString() }));

        Assert.Equal(2, rows.Count);
        Assert.Null(rows[0].EntityId);
        Assert.Contains(missing.ToString(), rows[0].AfterJson);
        Assert.Equal(w.MineSkill.AiPromptSkillId, rows[1].EntityId);
        var (seen, events) = await TrailAsync(w.Db, w.Other);
        Assert.Contains(rows[0].AuditEventId, events);
        Assert.DoesNotContain(rows[1].AuditEventId, events);
        Assert.DoesNotContain(w.MineSkill.AiPromptSkillId.ToString(), seen);
        var (_, ownEvents) = await TrailAsync(w.Db, w.Owner);
        Assert.Contains(rows[1].AuditEventId, ownEvents);
    }

    // One row has one key: a call naming records of two owners is keyed by the caller's own (else the first named), and
    // the other owner's names are masked in the arguments and in the error text.
    [Fact]
    public async Task A_call_naming_two_owners_hidden_records_masks_the_one_the_row_is_not_keyed_by()
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        object Args() => new
        {
            user_id = w.Target.ToString(),
            permissions = new object[]
            {
                new { tool_domain = "integration:zq-private-billing", can_read = true },
                new { tool_domain = "integration:zq-second-billing", can_read = true },
            },
        };

        // The owner names their own and the second user's (refused as unknown, and the error names it).
        var mine = Assert.Single(await CallAsync(w, w.Owner, "set_user_permissions", Args()));
        Assert.Equal(w.Mine.IntegrationId, mine.EntityId);
        Assert.Contains("zq-private-billing", mine.AfterJson);
        Assert.DoesNotContain("zq-second-billing", mine.AfterJson);
        Assert.Contains(ToolAuditTarget.MaskedMarker, mine.AfterJson);

        // Another admin names both (refused at the first): keyed by the first, the second one's masked.
        var theirs = Assert.Single(await CallAsync(w, w.Other, "set_user_permissions", Args()));
        Assert.Equal(w.Mine.IntegrationId, theirs.EntityId);
        Assert.DoesNotContain("zq-second-billing", theirs.AfterJson);

        var (own, ownEvents) = await TrailAsync(w.Db, w.Owner);
        Assert.Contains(mine.AuditEventId, ownEvents);
        Assert.Contains(theirs.AuditEventId, ownEvents);
        Assert.DoesNotContain("zq-second-billing", own);
        foreach (var reader in new[] { w.Second, w.Other })
        {
            var (seen, events) = await TrailAsync(w.Db, reader);
            Assert.DoesNotContain(mine.AuditEventId, events);
            Assert.DoesNotContain(theirs.AuditEventId, events);
            Assert.DoesNotContain("zq-private-billing", seen);
        }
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
