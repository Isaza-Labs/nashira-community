using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos.Permission;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Audit;
using Microsoft.AspNetCore.RateLimiting;
using nashira_backend.Services.Security;

namespace nashira_backend.Controllers;

// Admin-only per-user tool permissions, on capability domains and on specific systems.
//
// A stored row is a RESTRICTION, not a grant: the platform's posture here is the same
// default-allow / opt-in-deny as the Policy engine. A target nobody has written a row
// for falls back to the user's role, which is how every installation behaves; a row that
// grants nothing denies that target outright; and `inherit` removes the row. Those three
// states are distinct on purpose — "deny everything on NetBox" and "no opinion about
// NetBox" are different answers and must not share a representation.
//
// These rows are enforced by ToolResourceGuard on every agent tool call. Until it
// existed they were written here and read by nothing.
[ApiController]
[Route("api/permissions")]
[Authorize(Policy = "Admin")]
[EnableRateLimiting(RateLimitingConfiguration.ReadHeavy)]
public class PermissionsController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ICurrentUser _user;
    private readonly IPermissionCatalog _catalog;
    private readonly IAuditLogger _audit;

    public PermissionsController(
        AppDbContext db, ICurrentUser user, IPermissionCatalog catalog, IAuditLogger audit)
    {
        _db = db;
        _user = user;
        _catalog = catalog;
        _audit = audit;
    }

    // Everything a permission can be granted on: the capability domains the tools
    // actually carry, plus every registered integration, MCP server and API spec.
    //
    // This used to be a fixed list naming four vendors — awx, netbox, infoblox,
    // servicenow — which meant an administrator could grant "netbox" whether or not one
    // was registered, could not grant the NetBox that was, and could not name any of the
    // domains the tool matrix uses. The list is now built from what exists.
    [HttpGet("domains")]
    public async Task<ActionResult<IEnumerable<PermissionResourceItem>>> GetDomains(CancellationToken ct)
    {
        var resources = await _catalog.ListAsync(ct);
        return new OkObjectResult(resources.Select(r => new PermissionResourceItem
        {
            Key = r.Key,
            Kind = r.Kind,
            Label = r.Label,
            Description = r.Description,
        }).ToList());
    }

    [HttpGet("users/{userId:guid}")]
    public async Task<ActionResult<IEnumerable<PermissionItem>>> GetForUser(Guid userId, CancellationToken ct)
    {
        await EnsureUserAsync(userId, ct);
        var perms = await _db.UserToolPermissions.AsNoTracking()
            .Where(p => p.UserId == userId)
            .ToListAsync(ct);
        // Rows on targets the caller cannot see are left out (they stay in force for the user).
        var hidden = await _catalog.HiddenTargetTestAsync(ct);
        // Materialized, not deferred: a Select evaluated during serialization fails
        // after the 200 is already on the wire. Same call as SecretsController.Get.
        return new OkObjectResult(perms.Where(p => !hidden(p.ToolDomain)).Select(ToItem).ToList());
    }

    // The same rows read from the target's side: every user restricted on one
    // integration, MCP server or API spec. What an integration's own Permissions view
    // shows — "who is restricted on NetBox" is the question asked there, and answering
    // it through GET users/{id} meant one request per user. Writes still go through
    // PUT users/{id}, so there is one write path and one audit entry shape.
    [HttpGet("targets")]
    public async Task<ActionResult<IEnumerable<TargetPermissionItem>>> GetForTarget(
        [FromQuery] string key, CancellationToken ct)
    {
        var k = (key ?? string.Empty).Trim();
        if (!await _catalog.ExistsAsync(k, ct))
            throw new NotFoundException($"unknown permission target '{key}'");

        // Case-insensitive, like the guard: the stored key was typed in another screen.
        var lowered = k.ToLowerInvariant();
        var rows = await _db.UserToolPermissions.AsNoTracking()
            .Where(p => p.ToolDomain.ToLower() == lowered)
            .Join(_db.Users.AsNoTracking().Where(u => u.IsActive),
                p => p.UserId, u => u.UserId, (p, _) => p)
            .ToListAsync(ct);

        return new OkObjectResult(rows.Select(p => new TargetPermissionItem
        {
            UserId = p.UserId,
            ToolDomain = p.ToolDomain,
            CanRead = p.CanRead,
            CanWrite = p.CanWrite,
            CanExecute = p.CanExecute,
        }).ToList());
    }

    [SkipAudit] // self-audits below, with a real before/after
    [HttpPut("users/{userId:guid}")]
    [EnableRateLimiting(RateLimitingConfiguration.WriteNormal)]
    public async Task<ActionResult<IEnumerable<PermissionItem>>> UpsertForUser(
        Guid userId, [FromBody] UpdatePermissionsRequest? request, CancellationToken ct)
    {
        // An explicit null list, a null body or no body is bad input, before anything is looked up or changed;
        // the body is optional (a nullable parameter) so that all three get this one answer, not the binder's.
        if (request?.Permissions is null) throw new ValidationException("permissions (an array) is required");
        await EnsureUserAsync(userId, ct);

        var existing = await _db.UserToolPermissions
            .Where(p => p.UserId == userId)
            .ToListAsync(ct);

        // Captured before anything is touched. A PUT carrying `inherit: true` REVOKES a
        // grant, and this is the one entity type where "what was taken away, and by
        // whom" is the entire question — with only the resulting set recorded, a
        // revocation appears nowhere in the trail at all.
        // Rows on targets the caller cannot see are neither changed nor shown, in the response or the audit
        // record (they are the same before and after, so the record of this change loses nothing).
        var hidden = await _catalog.HiddenTargetTestAsync(ct);
        var before = Grants(existing.Where(p => !hidden(p.ToolDomain)));

        // Every item is checked, against one snapshot of what the caller may grant on, before anything
        // changes: one refused item (unknown, or a target the caller cannot see, which reads as unknown)
        // leaves every row as it was.
        var known = await _catalog.ListAsync(ct);
        foreach (var item in request.Permissions)
        {
            if (item is null) throw new ValidationException("each entry of permissions must be an object with a tool_domain");
            var candidate = (item.ToolDomain ?? string.Empty).Trim();
            if (candidate.Length == 0 || !known.Any(r => PermissionCatalog.SameTarget(r.Key, candidate)))
                throw new ValidationException(
                    $"unknown permission target '{item.ToolDomain}' — see GET /api/permissions/domains");
        }

        var now = DateTime.UtcNow;
        foreach (var item in request.Permissions)
        {
            // Case is preserved: an MCP server's key carries its name, and "Splunk" is
            // not "splunk" on the screen. Which row this is follows the guard's rule
            // (PermissionCatalog.SameTarget): an API is its exact name.
            var domain = (item.ToolDomain ?? string.Empty).Trim();

            // Every row that names the target (older rows may differ only by case): inherit removes them all;
            // a setting keeps the first and removes the rest, so no leftover row keeps deciding.
            // The row kept is the one spelled exactly as requested, else the lowest id.
            var rows = existing.Where(p => PermissionCatalog.SameTarget(p.ToolDomain, domain))
                .OrderBy(p => string.Equals(p.ToolDomain, domain, StringComparison.Ordinal) ? 0 : 1)
                .ThenBy(p => p.UserToolPermissionId)
                .ToList();
            var row = rows.FirstOrDefault();
            foreach (var extra in item.Inherit == true ? rows : rows.Skip(1))
            {
                _db.UserToolPermissions.Remove(extra);
                existing.Remove(extra);
            }
            if (item.Inherit == true) continue;

            if (row is null)
            {
                row = new UserToolPermission
                {
                    UserToolPermissionId = Guid.NewGuid(),
                    UserId = userId,
                    ToolDomain = domain,
                    CreatedAt = now,
                };
                _db.UserToolPermissions.Add(row);
                existing.Add(row);
            }
            row.CanRead = item.CanRead;
            row.CanWrite = item.CanWrite;
            row.CanExecute = item.CanExecute;
            row.UpdatedAt = now;
        }

        await _db.SaveChangesAsync(ct);

        // The whole resulting grant set, not the delta that was sent: a PUT replaces
        // what a user may reach, and reconstructing that from a series of partial
        // payloads is exactly the work an audit trail exists to save.
        await _audit.LogAsync("permission", userId, "set",
            before: new { user_id = userId, grants = before },
            after: new { user_id = userId, grants = Grants(existing.Where(p => !hidden(p.ToolDomain))) },
            ct: ct);

        return new OkObjectResult(existing.Where(p => !hidden(p.ToolDomain)).Select(ToItem).ToList());
    }

    // The whole grant set, not a delta: a PUT replaces what a user may reach, and
    // reconstructing that from a series of partial payloads is the work an audit trail
    // exists to save.
    private static List<object> Grants(IEnumerable<UserToolPermission> rows) => rows
        .Where(r => r.IsActive)
        .Select(r => (object)new
        {
            domain = r.ToolDomain,
            read = r.CanRead,
            write = r.CanWrite,
            execute = r.CanExecute,
        })
        .ToList();

    private async Task EnsureUserAsync(Guid userId, CancellationToken ct)
    {
        var exists = await _db.Users.AnyAsync(
            u => u.UserId == userId && u.IsActive, ct);
        if (!exists) throw new NotFoundException("user not found");
    }

    private static PermissionItem ToItem(UserToolPermission p) => new()
    {
        ToolDomain = p.ToolDomain,
        CanRead = p.CanRead,
        CanWrite = p.CanWrite,
        CanExecute = p.CanExecute,
    };
}
