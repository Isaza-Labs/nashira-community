using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Controllers;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos.Permission;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Audit;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;

namespace nashira_backend.Tests.Security.Integrations;

// MCP server names keep their case and are unique per audience by exact spelling, so someone's owner-only "Splunk"
// and a shared "splunk" are two servers side by side (the real unique indexes allow it, hence Postgres). A permission
// row stored as "mcp:Splunk" is the hidden server's: an admin who cannot see that server neither reads it from the
// target side or the user side, nor changes or removes it by writing the visible "mcp:splunk" (a setting, its
// dedupe, inherit, or the hidden spelling typed by hand).
public sealed class PermissionCaseVariantPostgresTests(PostgresDatabase pg) : IClassFixture<PostgresDatabase>
{
    private sealed class NoAudit : IAuditLogger
    {
        public Task LogAsync(string entityType, Guid? entityId, string action, object? before = null, object? after = null,
            CancellationToken ct = default) => Task.CompletedTask;
    }

    private static PermissionsController Controller(AppDbContext db, Kit.User admin) =>
        new(db, admin, new PermissionCatalog(db, admin), new NoAudit());

    private static List<T> Items<T>(ActionResult<IEnumerable<T>> result) =>
        Assert.IsAssignableFrom<IEnumerable<T>>(Assert.IsType<OkObjectResult>(result.Result).Value).ToList();

    [PostgresFact]
    public async Task Rows_on_a_hidden_server_whose_name_differs_only_by_case_from_a_visible_one_are_neither_read_nor_written()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var admin = Kit.NewUser("admin");
        var hiddenName = "Splunk" + tag;
        var visibleName = "splunk" + tag;
        var hiddenKey = "mcp:" + hiddenName;
        var visibleKey = "mcp:" + visibleName;
        var user = new User
        {
            UserId = Guid.NewGuid(), Username = "u" + tag, Email = $"u{tag}@example.test", PasswordHash = "x",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        var hiddenRowId = Guid.NewGuid();
        var stamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        await using (var db = pg.NewContext())
        {
            McpServer Server(string name, string visibility, Guid owner)
            {
                var s = new McpServer
                {
                    McpServerId = Guid.NewGuid(), Name = name, Transport = McpServer.TransportHttp, Url = "https://mcp.example.test", IsActive = true,
                    Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = owner, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                };
                s.Visibility = visibility;
                return s;
            }
            db.McpServers.AddRange(
                Server(hiddenName, ConnectionVisibility.OwnerOnly, Guid.NewGuid()),
                Server(visibleName, ConnectionVisibility.Shared, Guid.NewGuid()));
            db.Users.Add(user);
            db.UserToolPermissions.AddRange(
                new UserToolPermission
                {
                    UserToolPermissionId = hiddenRowId, UserId = user.UserId, ToolDomain = hiddenKey,
                    CanRead = false, CanWrite = false, CanExecute = false, CreatedAt = stamp, UpdatedAt = stamp,
                },
                new UserToolPermission
                {
                    UserToolPermissionId = Guid.NewGuid(), UserId = user.UserId, ToolDomain = visibleKey,
                    CanRead = true, CanWrite = false, CanExecute = false, CreatedAt = stamp, UpdatedAt = stamp,
                });
            await db.SaveChangesAsync();
        }

        async Task AssertHiddenRowUntouched()
        {
            await using var db = pg.NewContext();
            var row = await db.UserToolPermissions.AsNoTracking().SingleAsync(p => p.UserToolPermissionId == hiddenRowId);
            Assert.Equal(hiddenKey, row.ToolDomain);
            Assert.Equal((false, false, false), (row.CanRead, row.CanWrite, row.CanExecute));
            Assert.Equal(stamp, row.UpdatedAt);
        }

        // Reads, from the target side (by either spelling) and from the user side: the visible row only.
        await using (var db = pg.NewContext())
        {
            foreach (var key in new[] { visibleKey, hiddenKey })
            {
                var target = Items(await Controller(db, admin).GetForTarget(key, default));
                var only = Assert.Single(target);
                Assert.Equal(visibleKey, only.ToolDomain);
                Assert.True(only.CanRead);
            }
            var forUser = Items(await Controller(db, admin).GetForUser(user.UserId, default));
            Assert.Equal(visibleKey, Assert.Single(forUser).ToolDomain);
        }

        // A setting on the visible server: the visible row changes; the hidden row is not a duplicate to remove.
        await using (var db = pg.NewContext())
        {
            var after = Items(await Controller(db, admin).UpsertForUser(user.UserId, new UpdatePermissionsRequest
            {
                Permissions = [new PermissionItem { ToolDomain = visibleKey, CanRead = true, CanWrite = true }],
            }, default));
            var only = Assert.Single(after);
            Assert.Equal((visibleKey, true, true), (only.ToolDomain, only.CanRead, only.CanWrite));
        }
        await AssertHiddenRowUntouched();

        // The hidden spelling typed by hand: the visible server's row is the one written (no new row under the
        // hidden spelling, no clash with the hidden row), and the answer says nothing of the hidden one.
        await using (var db = pg.NewContext())
        {
            var after = Items(await Controller(db, admin).UpsertForUser(user.UserId, new UpdatePermissionsRequest
            {
                Permissions = [new PermissionItem { ToolDomain = hiddenKey, CanRead = false, CanExecute = true }],
            }, default));
            var only = Assert.Single(after);
            Assert.Equal((visibleKey, false, false, true), (only.ToolDomain, only.CanRead, only.CanWrite, only.CanExecute));
        }
        await AssertHiddenRowUntouched();

        // Inherit on the visible server removes its row only.
        await using (var db = pg.NewContext())
        {
            var after = Items(await Controller(db, admin).UpsertForUser(user.UserId, new UpdatePermissionsRequest
            {
                Permissions = [new PermissionItem { ToolDomain = visibleKey, Inherit = true }],
            }, default));
            Assert.Empty(after);
        }
        await AssertHiddenRowUntouched();
        await using (var db = pg.NewContext())
        {
            var rows = await db.UserToolPermissions.AsNoTracking().Where(p => p.UserId == user.UserId).Select(p => p.ToolDomain).ToListAsync();
            Assert.Equal(new[] { hiddenKey }, rows);
            // And the target side still shows nothing of it.
            Assert.Empty(Items(await Controller(db, admin).GetForTarget(visibleKey, default)));
        }
    }

    private static McpServer Server(string name, string visibility, Guid owner, bool active = true)
    {
        var s = new McpServer
        {
            McpServerId = Guid.NewGuid(), Name = name, Transport = McpServer.TransportHttp, Url = "https://mcp.example.test", IsActive = active,
            Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = owner, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        s.Visibility = visibility;
        return s;
    }

    private static User NewUser(string tag) => new()
    {
        UserId = Guid.NewGuid(), Username = "u" + tag, Email = $"u{tag}@example.test", PasswordHash = "x",
        CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
    };

    // A deleted shared server spelled exactly as someone else's live owner-only one (the real indexes allow both, and a
    // live shared server that differs only by case) does not make that one's row the caller's: it is neither read nor
    // written through the live shared server.
    [PostgresFact]
    public async Task A_deleted_shared_server_spelled_as_a_hidden_one_does_not_unmask_its_rows()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var admin = Kit.NewUser("admin");
        var hiddenKey = "mcp:Splunk" + tag;
        var visibleKey = "mcp:splunk" + tag;
        var user = NewUser(tag);
        var hiddenRowId = Guid.NewGuid();
        var stamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        await using (var db = pg.NewContext())
        {
            db.McpServers.AddRange(
                Server("Splunk" + tag, ConnectionVisibility.Shared, Guid.NewGuid(), active: false),
                Server("splunk" + tag, ConnectionVisibility.Shared, Guid.NewGuid()),
                Server("Splunk" + tag, ConnectionVisibility.OwnerOnly, Guid.NewGuid()));
            db.Users.Add(user);
            db.UserToolPermissions.AddRange(
                new UserToolPermission
                {
                    UserToolPermissionId = hiddenRowId, UserId = user.UserId, ToolDomain = hiddenKey,
                    CanRead = false, CanWrite = false, CanExecute = false, CreatedAt = stamp, UpdatedAt = stamp,
                },
                new UserToolPermission
                {
                    UserToolPermissionId = Guid.NewGuid(), UserId = user.UserId, ToolDomain = visibleKey,
                    CanRead = true, CanWrite = false, CanExecute = false, CreatedAt = stamp, UpdatedAt = stamp,
                });
            await db.SaveChangesAsync();
        }

        async Task AssertHiddenRowUntouched()
        {
            await using var db = pg.NewContext();
            var row = await db.UserToolPermissions.AsNoTracking().SingleAsync(p => p.UserToolPermissionId == hiddenRowId);
            Assert.Equal((hiddenKey, false, false, false, stamp), (row.ToolDomain, row.CanRead, row.CanWrite, row.CanExecute, row.UpdatedAt));
        }

        await using (var db = pg.NewContext())
        {
            foreach (var key in new[] { visibleKey, hiddenKey })
            {
                var only = Assert.Single(Items(await Controller(db, admin).GetForTarget(key, default)));
                Assert.Equal((visibleKey, true), (only.ToolDomain, only.CanRead));
            }
            Assert.Equal(visibleKey, Assert.Single(Items(await Controller(db, admin).GetForUser(user.UserId, default))).ToolDomain);
        }

        foreach (var item in new[]
        {
            new PermissionItem { ToolDomain = visibleKey, CanRead = true, CanWrite = true },
            new PermissionItem { ToolDomain = hiddenKey, CanRead = true },
            new PermissionItem { ToolDomain = visibleKey, Inherit = true },
        })
        {
            await using (var db = pg.NewContext())
                await Controller(db, admin).UpsertForUser(user.UserId, new UpdatePermissionsRequest { Permissions = [item] }, default);
            await AssertHiddenRowUntouched();
        }
        await using (var db = pg.NewContext())
        {
            var rows = await db.UserToolPermissions.AsNoTracking().Where(p => p.UserId == user.UserId).Select(p => p.ToolDomain).ToListAsync();
            Assert.Equal(new[] { hiddenKey }, rows);
        }
    }

    // An older row that differs only by case from the visible server is updated in place under the server's own
    // spelling, and its duplicate removed, in one save against the real unique index on (user, key).
    [PostgresFact]
    public async Task An_older_case_variant_row_is_stored_under_the_visible_servers_spelling()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var admin = Kit.NewUser("admin");
        var user = NewUser(tag);
        // Which of the two rows has the lower id, as the write orders them.
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() }.Order().ToArray();
        var low = ids[0];
        await using (var db = pg.NewContext())
        {
            db.McpServers.Add(Server("splunk" + tag, ConnectionVisibility.Shared, Guid.NewGuid()));
            db.Users.Add(user);
            db.UserToolPermissions.AddRange(
                new UserToolPermission { UserToolPermissionId = ids[1], UserId = user.UserId, ToolDomain = "mcp:sPlunk" + tag },
                new UserToolPermission { UserToolPermissionId = low, UserId = user.UserId, ToolDomain = "MCP:SPLUNK" + tag });
            await db.SaveChangesAsync();
        }

        await using (var db = pg.NewContext())
        {
            var after = Items(await Controller(db, admin).UpsertForUser(user.UserId, new UpdatePermissionsRequest
            {
                Permissions = [new PermissionItem { ToolDomain = "MCP:splunk" + tag, CanRead = true }],
            }, default));
            Assert.Equal("mcp:splunk" + tag, Assert.Single(after).ToolDomain);
        }
        await using (var db = pg.NewContext())
        {
            var row = await db.UserToolPermissions.AsNoTracking().SingleAsync(p => p.UserId == user.UserId);
            Assert.Equal((low, "mcp:splunk" + tag, true), (row.UserToolPermissionId, row.ToolDomain, row.CanRead));
        }
    }
}
