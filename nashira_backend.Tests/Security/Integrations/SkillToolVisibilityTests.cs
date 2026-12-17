using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Loader;
using nashira_backend.Services.Ai.Tools.Handlers;
using nashira_backend.Services.Identity;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;

namespace nashira_backend.Tests.Security.Integrations;

// The admin skill tools (list, get, update and delete_skill) never reach a skill of someone else's owner-only hub
// integration: it is left out of the list, and by id or by name it is answered exactly as a skill that does not exist,
// with nothing changed. The admin routes' deliberate exception holds for them too: a skill whose integration is inactive
// (and not hidden) is still reached by an administrator, and the integration's owner still reaches their own.
public class SkillToolVisibilityTests
{
    private static readonly Guid Private = new("00000000-0000-0000-0000-0000000000b1");
    private static readonly Guid Inactive = new("00000000-0000-0000-0000-0000000000b2");
    private static readonly Guid PrivateSkill = new("00000000-0000-0000-0000-0000000000b3");
    private static readonly Guid InactiveSkill = new("00000000-0000-0000-0000-0000000000b4");
    private const string PrivateText = "# private skill\nOnly for its owner.";
    private const string InactiveText = "# parked skill\nIts integration is switched off.";

    private sealed record World(AppDbContext Db, Kit.User Owner, Kit.User Admin);

    // An owner-only hub integration of one administrator (the owner) with a skill, and a shared hub integration that is
    // inactive with a skill; a second administrator owns neither.
    private static async Task<World> WorldAsync()
    {
        var db = Kit.NewDb();
        var owner = Kit.NewUser("admin");
        db.Integrations.AddRange(
            new IntegrationEntity
            {
                IntegrationId = Private, Name = "private", Slug = "private", Type = "generic", BaseUrl = "https://private.example.test",
                IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = owner.UserId, Visibility = ConnectionVisibility.OwnerOnly,
            },
            new IntegrationEntity
            {
                IntegrationId = Inactive, Name = "parked", Slug = "parked", Type = "generic", BaseUrl = "https://parked.example.test",
                IsActive = false, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(), Visibility = ConnectionVisibility.Shared,
            });
        db.AiPromptSkills.AddRange(
            new AiPromptSkill { AiPromptSkillId = PrivateSkill, Name = "private-skill", Content = PrivateText, Priority = 100, IntegrationId = Private, IsActive = true },
            new AiPromptSkill { AiPromptSkillId = InactiveSkill, Name = "parked-skill", Content = InactiveText, Priority = 100, IntegrationId = Inactive, IsActive = true });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return new World(db, owner, Kit.NewUser("admin"));
    }

    private static Task<JsonElement> Tool(AppDbContext db, ICurrentUser user, string tool, object args)
    {
        var json = JsonSerializer.SerializeToElement(args);
        return tool switch
        {
            "skill-get" => new GetSkillHandler(db, user).ExecuteAsync(json, default),
            "skill-update" => new UpdateSkillHandler(db, user, new TemplateSecurityValidator(), new HiddenAdminRoutesTests.NoRecorder(),
                new HiddenAdminRoutesTests.NoLoader()).ExecuteAsync(json, default),
            "skill-delete" => new DeleteSkillHandler(db, user, new HiddenAdminRoutesTests.NoLoader()).ExecuteAsync(json, default),
            "skill-list" => new ListSkillsHandler(db, user).ExecuteAsync(json, default),
            _ => throw new ArgumentOutOfRangeException(nameof(tool)),
        };
    }

    private static object Args(string by, Guid id, string name) =>
        by == "id" ? new { skill_id = id.ToString(), priority = 7 } : new { name, priority = 7 };

    private static object ArgsFor(string tool, string by, Guid id, string name) =>
        tool == "skill-get" || tool == "skill-delete"
            ? (by == "id" ? new { skill_id = id.ToString() } : new { name })
            : Args(by, id, name);

    private static async Task<AiPromptSkill> RowAsync(AppDbContext db, Guid id) =>
        await db.AiPromptSkills.AsNoTracking().SingleAsync(s => s.AiPromptSkillId == id);

    public static TheoryData<string, string> Calls()
    {
        var data = new TheoryData<string, string>();
        foreach (var tool in new[] { "skill-get", "skill-update", "skill-delete" })
            foreach (var by in new[] { "id", "name" })
                data.Add(tool, by);
        return data;
    }

    // A non-owner administrator: the private skill is a missing one (the same answer, byte for byte), its content is not
    // in the answer, and the row is exactly as it was (content, priority, still active).
    [Theory]
    [MemberData(nameof(Calls))]
    public async Task A_skill_tool_answers_a_hidden_integrations_skill_as_missing_and_changes_nothing(string tool, string by)
    {
        var world = await WorldAsync();
        await using var _db = world.Db;
        var missing = await Tool(world.Db, world.Admin, tool, ArgsFor(tool, by, Guid.NewGuid(), "nowhere-skill"));
        Assert.True(missing.TryGetProperty("error", out _));

        var answer = await Tool(world.Db, world.Admin, tool, ArgsFor(tool, by, PrivateSkill, "private-skill"));

        Assert.Equal(missing.GetRawText(), answer.GetRawText());
        Assert.DoesNotContain("Only for its owner", answer.GetRawText());
        var row = await RowAsync(world.Db, PrivateSkill);
        Assert.Equal(PrivateText, row.Content);
        Assert.Equal(100, row.Priority);
        Assert.True(row.IsActive);
    }

    // The controls: the owner reaches their own private skill, and the other administrator still reaches a skill whose
    // (shared) integration is inactive, as on the admin routes.
    [Theory]
    [MemberData(nameof(Calls))]
    public async Task The_owner_and_an_admin_on_an_inactive_integration_still_reach_the_skill(string tool, string by)
    {
        foreach (var (who, id, name) in new[] { ("owner", PrivateSkill, "private-skill"), ("admin", InactiveSkill, "parked-skill") })
        {
            var world = await WorldAsync();
            await using var _db = world.Db;
            var user = who == "owner" ? world.Owner : world.Admin;

            var answer = await Tool(world.Db, user, tool, ArgsFor(tool, by, id, name));

            Assert.False(answer.TryGetProperty("error", out _), $"{who}: {answer.GetRawText()}");
            Assert.Equal(id, answer.GetProperty("ai_prompt_skill_id").GetGuid());
            var row = await RowAsync(world.Db, id);
            switch (tool)
            {
                case "skill-get": Assert.Equal(row.Content, answer.GetProperty("content").GetString()); break;
                case "skill-update": Assert.Equal(7, row.Priority); break;
                case "skill-delete": Assert.False(row.IsActive); break;
            }
        }
    }

    [Fact]
    public async Task The_skill_list_leaves_out_a_hidden_integrations_skill_and_keeps_an_inactive_ones()
    {
        var world = await WorldAsync();
        await using var _db = world.Db;

        var admin = await Tool(world.Db, world.Admin, "skill-list", new { });
        var owner = await Tool(world.Db, world.Owner, "skill-list", new { });

        static List<Guid> Ids(JsonElement list) => list.GetProperty("skills").EnumerateArray().Select(s => s.GetProperty("ai_prompt_skill_id").GetGuid()).ToList();
        Assert.Equal([InactiveSkill], Ids(admin));
        Assert.Equal(1, admin.GetProperty("count").GetInt32());
        Assert.DoesNotContain("Only for its owner", admin.GetRawText());
        Assert.Equal(new[] { InactiveSkill, PrivateSkill }.Order(), Ids(owner).Order());
    }
}
