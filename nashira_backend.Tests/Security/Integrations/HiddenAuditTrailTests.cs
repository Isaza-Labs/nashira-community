using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Controllers;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos;
using nashira_backend.Data.DTos.Audit;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Tools.Handlers;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Identity;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;

namespace nashira_backend.Tests.Security.Integrations;

// The audit trail, read through the audit API and through the chat audit tools: someone else's owner-only hub
// connection, and every row about what it holds (approvals, grants, actions, specs and skills, retired, revoked or
// inactive ones included), is absent for another administrator, and its events answer exactly as missing ones, restore
// included. The owner sees all of it; shared hub and legacy connections, and unbound specs and skills, are on the trail
// for everyone.
public class HiddenAuditTrailTests
{
    private sealed record Row(string EntityType, Guid Id);

    private sealed record World(AppDbContext Db, Kit.User Owner, Kit.User Other, IntegrationEntity Mine,
        IReadOnlyList<Row> Hidden, IReadOnlyList<Row> Visible);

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

    private static async Task<World> WorldAsync()
    {
        var db = Kit.NewDb();
        var owner = Kit.NewUser("admin");
        var other = Kit.NewUser("admin");
        var mine = Integration("private-billing", ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, owner.UserId);
        var shared = Integration("shared-billing", ConnectionOrigin.Hub, ConnectionVisibility.Shared, Guid.NewGuid());
        var legacy = Integration("legacy-billing", ConnectionOrigin.Legacy, ConnectionVisibility.Shared, null);
        var mineServer = Server("private-srv", ConnectionVisibility.OwnerOnly, owner.UserId);
        var sharedServer = Server("shared-srv", ConnectionVisibility.Shared, Guid.NewGuid());
        // Deleted ones stay hidden: their rows name them as much as before the delete.
        var retired = Integration("retired-billing", ConnectionOrigin.Hub, ConnectionVisibility.OwnerOnly, owner.UserId);
        retired.IsActive = false;
        var retiredServer = Server("retired-srv", ConnectionVisibility.OwnerOnly, owner.UserId);
        retiredServer.IsActive = false;
        db.Integrations.AddRange(mine, shared, legacy, retired);
        db.McpServers.AddRange(mineServer, sharedServer, retiredServer);

        var hidden = new List<Row>
        {
            new("integration", mine.IntegrationId), new("mcp_server", mineServer.McpServerId),
            new("integration", retired.IntegrationId), new("mcp_server", retiredServer.McpServerId),
        };
        var visible = new List<Row>
        {
            new("integration", shared.IntegrationId), new("integration", legacy.IntegrationId),
            new("mcp_server", sharedServer.McpServerId),
        };

        Guid Approval(string kind, Guid connection)
        {
            var row = new CallApproval
            {
                ApprovalId = Guid.NewGuid(), RequesterUserId = owner.UserId, ConnectionKind = kind, ConnectionId = connection,
                ToolName = "void_invoice", ExpiresAt = DateTime.UtcNow.AddMinutes(5),
            };
            db.CallApprovals.Add(row);
            return row.ApprovalId;
        }
        Guid Grant(string kind, Guid connection, bool revoked = false)
        {
            var row = new ToolGrant
            {
                ToolGrantId = Guid.NewGuid(), ConnectionKind = kind, ConnectionId = connection, ToolName = "void_invoice",
                PrincipalUserId = owner.UserId, GrantedBy = owner.UserId, RevokedAt = revoked ? DateTime.UtcNow : null,
            };
            db.ToolGrants.Add(row);
            return row.ToolGrantId;
        }
        Guid Action(IntegrationEntity i, bool active = true)
        {
            var row = new IntegrationAction
            {
                IntegrationActionId = Guid.NewGuid(), IntegrationId = i.IntegrationId, Name = "void_invoice", Method = "POST",
                Path = "/invoices/void", Enabled = true, IsActive = active,
            };
            db.IntegrationActions.Add(row);
            return row.IntegrationActionId;
        }
        Guid Spec(Guid? integrationId, bool active = true)
        {
            var row = new AiApiSpec
            {
                AiApiSpecId = Guid.NewGuid(), Api = "billing-" + Guid.NewGuid().ToString("N")[..6], Content = "openapi: 3.0.0",
                IntegrationId = integrationId, IsActive = active,
            };
            db.AiApiSpecs.Add(row);
            return row.AiApiSpecId;
        }
        Guid Skill(Guid? integrationId, bool active = true)
        {
            var row = new AiPromptSkill
            {
                AiPromptSkillId = Guid.NewGuid(), Name = "billing-guide-" + Guid.NewGuid().ToString("N")[..6],
                Content = "# Billing\nVoid invoices with care.", IntegrationId = integrationId, IsActive = active,
            };
            db.AiPromptSkills.Add(row);
            return row.AiPromptSkillId;
        }

        hidden.AddRange([
            new("approval", Approval(ConnectionKind.Api, mine.IntegrationId)),
            new("approval", Approval(ConnectionKind.Mcp, mineServer.McpServerId)),
            new("grant", Grant(ConnectionKind.Api, mine.IntegrationId)),
            new("grant", Grant(ConnectionKind.Api, mine.IntegrationId, revoked: true)),
            new("grant", Grant(ConnectionKind.Mcp, mineServer.McpServerId)),
            new("integration_action", Action(mine)),
            new("integration_action", Action(mine, active: false)),
            new("ai_api_spec", Spec(mine.IntegrationId)),
            new("ai_api_spec", Spec(mine.IntegrationId, active: false)),
            new("ai_prompt_skill", Skill(mine.IntegrationId)),
            new("ai_prompt_skill", Skill(mine.IntegrationId, active: false)),
        ]);
        visible.AddRange([
            new("approval", Approval(ConnectionKind.Api, shared.IntegrationId)),
            new("grant", Grant(ConnectionKind.Api, shared.IntegrationId)),
            new("grant", Grant(ConnectionKind.Mcp, sharedServer.McpServerId)),
            new("integration_action", Action(shared)),
            new("integration_action", Action(legacy)),
            new("ai_api_spec", Spec(shared.IntegrationId)),
            new("ai_api_spec", Spec(null)),
            new("ai_prompt_skill", Skill(shared.IntegrationId)),
            new("ai_prompt_skill", Skill(legacy.IntegrationId)),
            new("ai_prompt_skill", Skill(null)),
        ]);
        await db.SaveChangesAsync();

        // Rows written as the owner, each naming what it is about, in the order the trail keeps.
        foreach (var row in hidden.Concat(visible))
            await Kit.Audit(db, owner).LogAsync(row.EntityType, row.Id, "update", after: new { about = row.EntityType });
        return new World(db, owner, other, mine, hidden, visible);
    }

    private static Task<Guid> EventOf(World w, Guid entityId, string action = "update") =>
        w.Db.AuditEvents.AsNoTracking().Where(e => e.EntityId == entityId && e.Action == action).Select(e => e.AuditEventId).SingleAsync();

    private static AuditController Http(World w, ICurrentUser user) =>
        new(w.Db, user, new EntityRestoreService(w.Db, user), Kit.Audit(w.Db, user));

    // One way to read the trail: list (by entity type or not) and get by event id (null: answered as missing).
    private sealed record Surface(
        Func<ICurrentUser, string?, Task<List<Guid?>>> List,
        Func<ICurrentUser, Guid, Task<Guid?>> Get);

    private static Surface HttpSurface(World w) => new(
        async (user, entityType) =>
        {
            var r = await Http(w, user).Get(entityType: entityType, limit: 200);
            var page = Assert.IsType<ListResponse<AuditEventSummary>>(Assert.IsType<OkObjectResult>(r.Result).Value);
            // The total counts what the caller may see, as the page does.
            Assert.Equal((page.Items.Count, 200, 0), (page.Total, page.Limit, page.Offset));
            return page.Items.Select(e => e.EntityId).ToList();
        },
        async (user, eventId) =>
        {
            try
            {
                return (await Http(w, user).GetById(eventId, default)).Value!.EntityId;
            }
            catch (NotFoundException ex)
            {
                Assert.Equal("audit event not found", ex.Message);
                return null;
            }
        });

    private static Surface ChatSurface(World w) => new(
        async (user, entityType) =>
        {
            var args = entityType is null
                ? JsonSerializer.SerializeToElement(new { limit = 100 })
                : JsonSerializer.SerializeToElement(new { entity_type = entityType, limit = 100 });
            var r = await new ListAuditEventsHandler(w.Db, user).ExecuteAsync(args, default);
            return r.GetProperty("events").EnumerateArray()
                .Select(e => e.GetProperty("entity_id").ValueKind == JsonValueKind.Null ? (Guid?)null : e.GetProperty("entity_id").GetGuid())
                .ToList();
        },
        async (user, eventId) =>
        {
            var handler = new GetAuditEventHandler(w.Db, user);
            var r = await handler.ExecuteAsync(JsonSerializer.SerializeToElement(new { audit_event_id = eventId.ToString() }), default);
            if (r.TryGetProperty("error", out _))
            {
                // The same answer as for an id no event has: nothing says the event exists.
                var missing = await handler.ExecuteAsync(
                    JsonSerializer.SerializeToElement(new { audit_event_id = Guid.NewGuid().ToString() }), default);
                Assert.Equal(missing.GetRawText(), r.GetRawText());
                return null;
            }
            Assert.Equal(JsonValueKind.Object, r.GetProperty("after").ValueKind);
            return r.GetProperty("entity_id").GetGuid();
        });

    [Theory]
    [InlineData("http")]
    [InlineData("chat")]
    public async Task Another_admin_reads_nothing_about_a_hidden_connection_or_what_it_holds(string surface)
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        var read = surface == "http" ? HttpSurface(w) : ChatSurface(w);
        var hiddenIds = w.Hidden.Select(r => (Guid?)r.Id).ToHashSet();

        foreach (var entityType in w.Hidden.Concat(w.Visible).Select(r => r.EntityType).Distinct().Append(null))
        {
            var seen = await read.List(w.Other, entityType);
            Assert.DoesNotContain(seen, id => hiddenIds.Contains(id));
            foreach (var row in w.Visible.Where(r => entityType is null || r.EntityType == entityType))
                Assert.Contains((Guid?)row.Id, seen);

            var own = await read.List(w.Owner, entityType);
            foreach (var row in w.Hidden.Concat(w.Visible).Where(r => entityType is null || r.EntityType == entityType))
                Assert.Contains((Guid?)row.Id, own);
        }

        if (surface == "http")
        {
            // A page further in is cut from the same reduced set, and its total is that set's size.
            var all = await read.List(w.Other, null);
            var r = await Http(w, w.Other).Get(limit: 3, offset: 2);
            var page = Assert.IsType<ListResponse<AuditEventSummary>>(Assert.IsType<OkObjectResult>(r.Result).Value);
            Assert.Equal((all.Count, 3, 2), (page.Total, page.Limit, page.Offset));
            Assert.Equal(all.Skip(2).Take(3), page.Items.Select(e => e.EntityId));
        }

        foreach (var row in w.Hidden)
        {
            var eventId = await EventOf(w, row.Id);
            Assert.Null(await read.Get(w.Other, eventId));
            Assert.Equal(row.Id, await read.Get(w.Owner, eventId));
        }
        foreach (var row in w.Visible)
        {
            var eventId = await EventOf(w, row.Id);
            Assert.Equal(row.Id, await read.Get(w.Other, eventId));
            Assert.Equal(row.Id, await read.Get(w.Owner, eventId));
        }
    }

    // The audit API's entity filter answers the history of one record: a hidden one has none for another admin.
    [Fact]
    public async Task Another_admin_gets_no_history_for_a_hidden_record_by_its_id()
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        async Task<List<Guid?>> HistoryAsync(ICurrentUser user, Guid entityId)
        {
            var r = await Http(w, user).Get(entityId: entityId, limit: 200);
            return Assert.IsType<ListResponse<AuditEventSummary>>(Assert.IsType<OkObjectResult>(r.Result).Value)
                .Items.Select(e => e.EntityId).ToList();
        }

        foreach (var row in w.Hidden)
        {
            Assert.Empty(await HistoryAsync(w.Other, row.Id));
            Assert.Equal(new Guid?[] { row.Id }, await HistoryAsync(w.Owner, row.Id));
        }
        foreach (var row in w.Visible)
            Assert.Equal(new Guid?[] { row.Id }, await HistoryAsync(w.Other, row.Id));
    }

    // Leaving hidden rows out happens before the newest rows are taken: a page holds up to its limit of rows the caller
    // may see, however many hidden rows are newer.
    [Fact]
    public async Task The_chat_list_fills_its_limit_with_rows_the_caller_may_see()
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        for (var i = 0; i < 8; i++)
            await Kit.Audit(w.Db, w.Owner).LogAsync("integration", w.Mine.IntegrationId, "update", after: new { round = i });

        var seen = await ListAsync(w.Other, 5);
        Assert.Equal(5, seen.Count);
        Assert.All(seen, id => Assert.Contains(w.Visible, r => r.Id == id));
        var own = await ListAsync(w.Owner, 5);
        Assert.All(own, id => Assert.Equal(w.Mine.IntegrationId, id));

        async Task<List<Guid?>> ListAsync(ICurrentUser user, int limit)
        {
            var r = await new ListAuditEventsHandler(w.Db, user).ExecuteAsync(JsonSerializer.SerializeToElement(new { limit }), default);
            Assert.Equal(limit, r.GetProperty("count").GetInt32());
            return r.GetProperty("events").EnumerateArray().Select(e => (Guid?)e.GetProperty("entity_id").GetGuid()).ToList();
        }
    }

    // Restoring goes through the same visibility: an event about a hidden record answers exactly as a missing event,
    // whatever its action (never "only delete events can be restored"), and nothing changes.
    [Theory]
    [InlineData("ai_prompt_skill", "delete")]
    [InlineData("ai_api_spec", "delete")]
    [InlineData("integration_action", "delete")]
    [InlineData("integration", "update")]
    [InlineData("grant", "update")]
    [InlineData("approval", "update")]
    [InlineData("ai_api_spec", "update")]
    public async Task Restoring_an_event_about_a_hidden_record_answers_as_a_missing_event(string entityType, string action)
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        // Deleted records are the inactive ones.
        var row = action == "delete"
            ? w.Hidden.First(r => r.EntityType == entityType && !IsActive(w.Db, r))
            : w.Hidden.First(r => r.EntityType == entityType);
        if (action == "delete")
            await Kit.Audit(w.Db, w.Owner).LogAsync(entityType, row.Id, "delete", before: new { is_active = true });
        var eventId = await EventOf(w, row.Id, action);
        var events = await w.Db.AuditEvents.CountAsync();

        var missing = await Assert.ThrowsAsync<NotFoundException>(() => Http(w, w.Other).Restore(Guid.NewGuid(), default));
        var hidden = await Assert.ThrowsAsync<NotFoundException>(() => Http(w, w.Other).Restore(eventId, default));

        Assert.Equal("audit event not found", hidden.Message);
        Assert.Equal(missing.Message, hidden.Message);
        Assert.Equal(missing.Code, hidden.Code);
        Assert.Equal(events, await w.Db.AuditEvents.CountAsync());
        w.Db.ChangeTracker.Clear();
        if (action == "delete") Assert.False(IsActive(w.Db, row));

        // The owner can still restore their own record from the same event.
        if (action == "delete")
        {
            var restored = Assert.IsType<AuditRestoreResponse>(Assert.IsType<OkObjectResult>(
                (await Http(w, w.Owner).Restore(eventId, default)).Result).Value);
            Assert.Equal(row.Id, restored.EntityId);
            w.Db.ChangeTracker.Clear();
            Assert.True(IsActive(w.Db, row));
        }
    }

    // A visible delete event is restored for another admin as before, with its own "restore" row on the trail.
    [Fact]
    public async Task Restoring_a_visible_delete_event_still_works()
    {
        var w = await WorldAsync();
        await using var _ = w.Db;
        var skill = new AiPromptSkill
        {
            AiPromptSkillId = Guid.NewGuid(), Name = "retired-guide", Content = "# Retired", IntegrationId = null, IsActive = false,
        };
        w.Db.AiPromptSkills.Add(skill);
        await w.Db.SaveChangesAsync();
        await Kit.Audit(w.Db, w.Owner).LogAsync("ai_prompt_skill", skill.AiPromptSkillId, "delete", before: new { is_active = true });
        var eventId = await EventOf(w, skill.AiPromptSkillId, "delete");

        var restored = Assert.IsType<AuditRestoreResponse>(Assert.IsType<OkObjectResult>(
            (await Http(w, w.Other).Restore(eventId, default)).Result).Value);

        Assert.Equal(skill.AiPromptSkillId, restored.EntityId);
        w.Db.ChangeTracker.Clear();
        Assert.True((await w.Db.AiPromptSkills.AsNoTracking().SingleAsync(s => s.AiPromptSkillId == skill.AiPromptSkillId)).IsActive);
        Assert.Single(await w.Db.AuditEvents.AsNoTracking()
            .Where(e => e.EntityId == skill.AiPromptSkillId && e.Action == "restore" && e.UserId == w.Other.UserId).ToListAsync());
    }

    private static bool IsActive(AppDbContext db, Row row) => row.EntityType switch
    {
        "ai_prompt_skill" => db.AiPromptSkills.AsNoTracking().Single(s => s.AiPromptSkillId == row.Id).IsActive,
        "ai_api_spec" => db.AiApiSpecs.AsNoTracking().Single(s => s.AiApiSpecId == row.Id).IsActive,
        "integration_action" => db.IntegrationActions.AsNoTracking().Single(a => a.IntegrationActionId == row.Id).IsActive,
        _ => true,
    };
}
