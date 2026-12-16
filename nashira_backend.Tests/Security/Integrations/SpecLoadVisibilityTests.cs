using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.DTos.AiApiSpec;
using nashira_backend.Data.DTos.Skill;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Ai.Tools.Handlers;
using nashira_backend.Services.Identity;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;

namespace nashira_backend.Tests.Security.Integrations;

// A spec or skill is loaded only while the caller may reach it, decided in the query that loads it: the admin routes
// and the spec tools first check whose it is, and the load itself carries the same rule. Each test re-links the row
// to someone else's owner-only integration at a fixed point, immediately before the load (never by timing): the answer
// is exactly a missing row's, nothing of the row is returned, and nothing is changed. A positive control with no
// change gets the row.
public class SpecLoadVisibilityTests
{
    private static readonly Guid Shared = new("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid SpecId = new("00000000-0000-0000-0000-0000000000a2");
    private static readonly Guid SkillId = new("00000000-0000-0000-0000-0000000000a3");
    private const string Content = "openapi: 3.1.0\ninfo:\n  title: relink\n  version: \"1\"\npaths: {}\n";
    private const string SkillText = "# relink skill\nUse the relink integration.";

    private sealed record World(SetWatchDb Db, Func<AppDbContext> Other, Kit.User Admin);

    // A shared hub integration someone else owns, with a spec and a skill bound to it.
    private static async Task<World> WorldAsync()
    {
        var (db, other) = SetWatchDb.Create();
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = Shared, Name = "relink", Slug = "relink", Type = "generic", BaseUrl = "https://relink.example.test",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(), Visibility = ConnectionVisibility.Shared,
        });
        db.AiApiSpecs.Add(new AiApiSpec
        {
            AiApiSpecId = SpecId, Api = "relink-api", Content = Content, BaseUrl = "https://relink.example.test", IntegrationId = Shared,
            AuthType = "none", IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        db.AiPromptSkills.Add(new AiPromptSkill
        {
            AiPromptSkillId = SkillId, Name = "relink-skill", Content = SkillText, Priority = 100, IntegrationId = Shared, IsActive = true,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return new World(db, other, Kit.NewUser("admin"));
    }

    // The spec and the skill now belong to someone else's owner-only integration.
    private static void Relink(Func<AppDbContext> other)
    {
        using var db = other();
        var hidden = Guid.NewGuid();
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = hidden, Name = "private", Slug = "private", Type = "generic", BaseUrl = "https://private.example.test",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(), Visibility = ConnectionVisibility.OwnerOnly,
        });
        db.AiApiSpecs.Single(s => s.AiApiSpecId == SpecId).IntegrationId = hidden;
        db.AiPromptSkills.Single(s => s.AiPromptSkillId == SkillId).IntegrationId = hidden;
        db.SaveChanges();
    }

    // How many times one call opens the set of T, measured on a world of its own with nothing changed: the last of
    // them is the load.
    private static async Task<int> OpeningsAsync<T>(Func<World, Task> call) where T : class
    {
        var world = await WorldAsync();
        await using var _db = world.Db;
        var before = world.Db.Opened<T>();
        await call(world);
        return world.Db.Opened<T>() - before;
    }

    // The re-link immediately before the call's last opening of the set of T (its load).
    private static async Task ArmAsync<T>(World world, Func<World, Task> call, bool change) where T : class
    {
        var n = await OpeningsAsync<T>(call);
        world.Db.Watch = typeof(T);
        world.Db.At = world.Db.Opened<T>() + n;
        world.Db.Then = () => { if (change) Relink(world.Other); };
    }

    private static async Task Unchanged(World world)
    {
        await using var db = world.Other();
        var spec = await db.AiApiSpecs.AsNoTracking().SingleAsync(s => s.AiApiSpecId == SpecId);
        Assert.True(spec.IsActive);
        Assert.Equal("https://relink.example.test", spec.BaseUrl);
        var skill = await db.AiPromptSkills.AsNoTracking().SingleAsync(s => s.AiPromptSkillId == SkillId);
        Assert.True(skill.IsActive);
        Assert.Equal(100, skill.Priority);
    }

    // ── the admin routes ───────────────────────────────────────────────────

    public static TheoryData<string, bool> Routes() => new()
    {
        { "spec-get", false }, { "spec-get", true }, { "spec-update", false }, { "spec-update", true }, { "spec-delete", false }, { "spec-delete", true },
        { "skill-get", false }, { "skill-get", true }, { "skill-update", false }, { "skill-update", true }, { "skill-delete", false }, { "skill-delete", true },
    };

    private static Task Route(World world, string route, Guid id)
    {
        var specs = HiddenAdminRoutesTests.Specs(world.Db, world.Admin);
        var skills = HiddenAdminRoutesTests.Skills(world.Db, world.Admin);
        return route switch
        {
            "spec-get" => specs.GetById(id, default),
            "spec-update" => specs.Update(id, new UpdateAiApiSpec { BaseUrl = "https://changed.example.test" }, default),
            "spec-delete" => specs.Delete(id, default),
            "skill-get" => skills.GetById(id, default),
            "skill-update" => skills.Update(id, new UpdateAiPromptSkill { Priority = 7 }, default),
            "skill-delete" => skills.Delete(id, default),
            _ => throw new ArgumentOutOfRangeException(nameof(route)),
        };
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task An_admin_route_loads_a_spec_or_skill_only_while_the_caller_may_still_reach_it(string route, bool change)
    {
        var skill = route.StartsWith("skill", StringComparison.Ordinal);
        var id = skill ? SkillId : SpecId;
        var world = await WorldAsync();
        await using var _db = world.Db;
        var missing = await Assert.ThrowsAsync<NotFoundException>(() => Route(world, route, Guid.NewGuid()));
        Func<World, Task> call = w => Route(w, route, id);
        if (skill) await ArmAsync<AiPromptSkill>(world, call, change);
        else await ArmAsync<AiApiSpec>(world, call, change);

        if (!change)
        {
            await call(world);
            Assert.True(world.Db.Fired);
            return;
        }
        var refused = await Assert.ThrowsAsync<NotFoundException>(() => call(world));

        Assert.True(world.Db.Fired);
        Assert.Equal(missing.Message, refused.Message);
        Assert.Equal(missing.Code, refused.Code);
        await Unchanged(world);
    }

    // ── the spec tools ─────────────────────────────────────────────────────

    private sealed class NoIndex : IApiSpecIndex
    {
        public Task EnsureLoadedAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ReloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<ApiOperation> All() => [];
        public IReadOnlyList<ApiOperation> Search(string keyword, string? api = null, string? method = null) => [];
        public ApiOperation? GetByOperationId(string operationId) => null;
    }

    private static Task<JsonElement> Tool(World world, string tool, object args)
    {
        var json = JsonSerializer.SerializeToElement(args);
        ICurrentUser admin = world.Admin;
        return tool switch
        {
            "get" => new GetSpecHandler(world.Db, admin, nashira_backend.Configuration.Modules.ModuleSelection.Parse(null)).ExecuteAsync(json, default),
            "update" => new UpdateSpecHandler(world.Db, admin, new NoIndex(), null!, null!).ExecuteAsync(json, default),
            "delete" => new DeleteSpecHandler(world.Db, admin, new NoIndex()).ExecuteAsync(json, default),
            _ => throw new ArgumentOutOfRangeException(nameof(tool)),
        };
    }

    [Theory]
    [InlineData("get", "id", false)]
    [InlineData("get", "id", true)]
    [InlineData("get", "name", true)]
    [InlineData("update", "id", false)]
    [InlineData("update", "id", true)]
    [InlineData("update", "name", true)]
    [InlineData("delete", "id", false)]
    [InlineData("delete", "id", true)]
    [InlineData("delete", "name", true)]
    public async Task A_spec_tool_loads_a_spec_only_while_the_caller_may_still_reach_it(string tool, string by, bool change)
    {
        var world = await WorldAsync();
        await using var _db = world.Db;
        object Args(bool real) => by == "id"
            ? new { spec_id = (real ? SpecId : Guid.NewGuid()).ToString(), base_url = "https://changed.example.test" }
            : new { api = real ? "relink-api" : "nowhere-api", base_url = "https://changed.example.test" };
        var missing = await Tool(world, tool, Args(real: false));
        Assert.True(missing.TryGetProperty("error", out _));
        Func<World, Task> call = w => Tool(w, tool, Args(real: true));
        await ArmAsync<AiApiSpec>(world, call, change);

        var answer = await Tool(world, tool, Args(real: true));

        Assert.True(world.Db.Fired);
        if (!change)
        {
            // The spec is bound to a hub connection: the legacy, name-approved update_spec tool may reach it (it was
            // loaded) but must not change it (that would move approved calls elsewhere). Other tools answer with it.
            if (tool == "update")
            {
                Assert.Contains("hub connection", answer.GetProperty("error").GetString());
                await Unchanged(world);
                return;
            }
            Assert.Equal(SpecId, answer.GetProperty("ai_api_spec_id").GetGuid());
            return;
        }
        Assert.Equal(missing.GetRawText(), answer.GetRawText());
        Assert.DoesNotContain("relink", answer.GetRawText());
        await Unchanged(world);
    }

    // ── what the operation tools read from a spec ──────────────────────────

    // A spec whose operation has a parameter only its YAML holds: what operation_detail and discover_operations (with
    // details) read from the spec after deciding the API is the caller's to see.
    private const string DetailYaml = "openapi: 3.0.0\ninfo:\n  title: relink\n  version: \"1\"\npaths:\n  /w:\n    get:\n"
        + "      operationId: relink_op\n      summary: List relinked widgets\n      parameters:\n        - name: relinkmarker\n"
        + "          in: query\n          schema:\n            type: string\n";

    private sealed class OneOperation : IApiSpecIndex
    {
        private readonly ApiOperation[] _ops = [new() { OperationId = "relink_op", Api = "relink-api", Method = "GET", Path = "/w", Summary = "List relinked widgets" }];
        public Task EnsureLoadedAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ReloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<ApiOperation> All() => _ops;
        public IReadOnlyList<ApiOperation> Search(string keyword, string? api = null, string? method = null) => _ops;
        public ApiOperation? GetByOperationId(string operationId) => _ops.FirstOrDefault(o => o.OperationId == operationId);
    }

    private static Task<JsonElement> Detail(World world, string tool)
    {
        ICurrentUser admin = world.Admin;
        return tool == "operation-detail"
            ? new OperationDetailHandler(new OneOperation(), world.Db, admin).ExecuteAsync(JsonSerializer.SerializeToElement(new { operation_id = "relink_op" }), default)
            : new DiscoverOperationsHandler(new OneOperation(), world.Db, admin).ExecuteAsync(JsonSerializer.SerializeToElement(new { keyword = "relink", include_details = true }), default);
    }

    // The spec is re-linked to someone else's owner-only integration immediately before the tool reads its YAML (after the
    // tool decided the API is visible): nothing of the YAML is in the answer. Without the re-link its details are there.
    [Theory]
    [InlineData("operation-detail", false)]
    [InlineData("operation-detail", true)]
    [InlineData("discover-details", false)]
    [InlineData("discover-details", true)]
    public async Task An_operation_tool_reads_a_specs_yaml_only_while_the_caller_may_still_reach_it(string tool, bool change)
    {
        var world = await WorldAsync();
        await using var _db = world.Db;
        await using (var db = world.Other())
        {
            (await db.AiApiSpecs.SingleAsync(s => s.AiApiSpecId == SpecId)).Content = DetailYaml;
            await db.SaveChangesAsync();
        }
        await ArmAsync<AiApiSpec>(world, w => Detail(w, tool), change);

        var answer = await Detail(world, tool);

        Assert.True(world.Db.Fired);
        if (!change)
        {
            Assert.Contains("relinkmarker", answer.GetRawText());
            return;
        }
        Assert.DoesNotContain("relinkmarker", answer.GetRawText());
        if (tool == "operation-detail") Assert.True(answer.TryGetProperty("error", out _));
    }

    // ── skill import over an existing name ─────────────────────────────────

    private static Task Import(World world) =>
        HiddenAdminRoutesTests.Skills(world.Db, world.Admin).Import(new ImportSkillsRequest
        {
            Files = [new ImportSkillFile { Name = "relink-skill", Content = "# relink skill\nReplaced by an import.", Priority = 7 }], Overwrite = true,
        }, default);

    // The existing skill is re-linked to someone else's owner-only integration immediately before the import loads it to
    // overwrite it (after the import's own check): it is skipped like any taken name and left exactly as it was. Without
    // the re-link it is overwritten.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_skill_import_overwrites_an_existing_skill_only_while_the_caller_may_still_reach_it(bool change)
    {
        var world = await WorldAsync();
        await using var _db = world.Db;
        await ArmAsync<AiPromptSkill>(world, Import, change);

        var response = (await HiddenAdminRoutesTests.Skills(world.Db, world.Admin).Import(new ImportSkillsRequest
        {
            Files = [new ImportSkillFile { Name = "relink-skill", Content = "# relink skill\nReplaced by an import.", Priority = 7 }], Overwrite = true,
        }, default)).Value!;

        Assert.True(world.Db.Fired);
        var result = Assert.Single(response.Results);
        await using var db = world.Other();
        var skills = await db.AiPromptSkills.AsNoTracking().Where(s => s.Name == "relink-skill").ToListAsync();
        var skill = Assert.Single(skills);
        if (!change)
        {
            Assert.Equal("updated", result.Status);
            Assert.Equal("# relink skill\nReplaced by an import.", skill.Content);
            return;
        }
        Assert.Equal("skipped", result.Status);
        Assert.Null(result.AiPromptSkillId);
        Assert.Equal(SkillText, skill.Content);
        Assert.Equal(100, skill.Priority);
    }

    // ── restore from the audit log ─────────────────────────────────────────

    private static readonly Guid RestoreIntegration = new("00000000-0000-0000-0000-0000000000a4");
    private static readonly Guid RestoreServer = new("00000000-0000-0000-0000-0000000000a5");
    private static readonly Guid RestoreAction = new("00000000-0000-0000-0000-0000000000a6");

    // Soft-deleted records of each restorable type that has an owner to check, all visible to the administrator: the spec
    // and the skill (deactivated), an inactive shared hub integration and MCP server, and an inactive action of the shared
    // integration.
    private static async Task SoftDeletedAsync(World world)
    {
        await using var db = world.Other();
        db.AiApiSpecs.Single(s => s.AiApiSpecId == SpecId).IsActive = false;
        db.AiPromptSkills.Single(s => s.AiPromptSkillId == SkillId).IsActive = false;
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = RestoreIntegration, Name = "parked", Slug = "parked", Type = "generic", BaseUrl = "https://parked.example.test",
            IsActive = false, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(), Visibility = ConnectionVisibility.Shared,
        });
        db.McpServers.Add(new McpServer
        {
            McpServerId = RestoreServer, Name = "parked-srv", Url = "https://parked-srv.example.test/mcp", IsActive = false, Enabled = true,
            Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(), Visibility = ConnectionVisibility.Shared,
        });
        db.IntegrationActions.Add(new IntegrationAction
        {
            IntegrationActionId = RestoreAction, IntegrationId = Shared, Name = "parked_action", Method = "GET", Path = "/parked", Enabled = true, IsActive = false,
        });
        await db.SaveChangesAsync();
    }

    // The record becomes someone else's owner-only one (a connection hidden, or a spec, skill or action re-linked to a
    // hidden integration).
    private static void Hide(Func<AppDbContext> other, string type)
    {
        using var db = other();
        var hidden = Guid.NewGuid();
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = hidden, Name = "private-" + type, Slug = "private-" + type, Type = "generic", BaseUrl = "https://private.example.test",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(), Visibility = ConnectionVisibility.OwnerOnly,
        });
        switch (type)
        {
            case "ai_api_spec": db.AiApiSpecs.Single(s => s.AiApiSpecId == SpecId).IntegrationId = hidden; break;
            case "ai_prompt_skill": db.AiPromptSkills.Single(s => s.AiPromptSkillId == SkillId).IntegrationId = hidden; break;
            case "integration_action": db.IntegrationActions.Single(a => a.IntegrationActionId == RestoreAction).IntegrationId = hidden; break;
            case "integration":
                var i = db.Integrations.Single(x => x.IntegrationId == RestoreIntegration);
                (i.Visibility, i.OwnerUserId) = (ConnectionVisibility.OwnerOnly, Guid.NewGuid());
                break;
            case "mcp_server":
                var m = db.McpServers.Single(x => x.McpServerId == RestoreServer);
                (m.Visibility, m.OwnerUserId) = (ConnectionVisibility.OwnerOnly, Guid.NewGuid());
                break;
        }
        db.SaveChanges();
    }

    private static Guid RestoreId(string type) => type switch
    {
        "ai_api_spec" => SpecId,
        "ai_prompt_skill" => SkillId,
        "integration_action" => RestoreAction,
        "integration" => RestoreIntegration,
        _ => RestoreServer,
    };

    private static async Task<bool> ActiveAsync(Func<AppDbContext> other, string type)
    {
        await using var db = other();
        var id = RestoreId(type);
        return type switch
        {
            "ai_api_spec" => (await db.AiApiSpecs.AsNoTracking().SingleAsync(s => s.AiApiSpecId == id)).IsActive,
            "ai_prompt_skill" => (await db.AiPromptSkills.AsNoTracking().SingleAsync(s => s.AiPromptSkillId == id)).IsActive,
            "integration_action" => (await db.IntegrationActions.AsNoTracking().SingleAsync(a => a.IntegrationActionId == id)).IsActive,
            "integration" => (await db.Integrations.AsNoTracking().SingleAsync(i => i.IntegrationId == id)).IsActive,
            _ => (await db.McpServers.AsNoTracking().SingleAsync(m => m.McpServerId == id)).IsActive,
        };
    }

    private static Task Restore(World world, string type, Guid id) =>
        new nashira_backend.Services.Audit.EntityRestoreService(world.Db, world.Admin).RestoreAsync(type, id, default);

    // How many queries one restore runs, on a world of its own with nothing hidden: the last of them is the load (however
    // it is written, a query of its own or a lookup by key).
    private static async Task<int> RestoreQueriesAsync(string type)
    {
        var world = await WorldAsync();
        await using var _db = world.Db;
        await SoftDeletedAsync(world);
        var before = world.Db.Queries;
        await Restore(world, type, RestoreId(type));
        return world.Db.Queries - before;
    }

    // The change immediately before the restore's last query (its load).
    private static async Task ArmRestoreAsync(World world, string type, bool change)
    {
        var n = await RestoreQueriesAsync(type);
        world.Db.AtQuery = world.Db.Queries + n;
        world.Db.ThenQuery = () => { if (change) Hide(world.Other, type); };
    }

    public static TheoryData<string, bool> Restores()
    {
        var data = new TheoryData<string, bool>();
        foreach (var type in new[] { "restore-ai_api_spec", "restore-ai_prompt_skill", "restore-integration_action", "restore-integration", "restore-mcp_server" })
            foreach (var change in new[] { false, true })
                data.Add(type, change);
        return data;
    }

    // The record is hidden from the administrator immediately before restore loads it (after restore's own check): the
    // answer is exactly a missing record's and it stays deleted. Without the change it is restored.
    [Theory]
    [MemberData(nameof(Restores))]
    public async Task A_restore_loads_a_record_only_while_the_caller_may_still_reach_it(string row, bool change)
    {
        var type = row["restore-".Length..];
        var world = await WorldAsync();
        await using var _db = world.Db;
        await SoftDeletedAsync(world);
        var missing = await Assert.ThrowsAsync<NotFoundException>(() => Restore(world, type, Guid.NewGuid()));
        await ArmRestoreAsync(world, type, change);

        if (!change)
        {
            await Restore(world, type, RestoreId(type));
            Assert.True(world.Db.Fired);
            Assert.True(await ActiveAsync(world.Other, type));
            return;
        }
        var refused = await Assert.ThrowsAsync<NotFoundException>(() => Restore(world, type, RestoreId(type)));

        Assert.True(world.Db.Fired);
        Assert.Equal(missing.Message, refused.Message);
        Assert.Equal(missing.Code, refused.Code);
        Assert.False(await ActiveAsync(world.Other, type));
    }
}
