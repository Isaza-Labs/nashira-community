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
            Assert.Equal(SpecId, answer.GetProperty("ai_api_spec_id").GetGuid());
            return;
        }
        Assert.Equal(missing.GetRawText(), answer.GetRawText());
        Assert.DoesNotContain("relink", answer.GetRawText());
        await Unchanged(world);
    }
}
