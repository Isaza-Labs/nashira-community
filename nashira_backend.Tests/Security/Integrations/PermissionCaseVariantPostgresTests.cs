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
}
