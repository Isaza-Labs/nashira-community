using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Controllers;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Identity;

namespace nashira_backend.Services.Ai.Tools.Handlers;

// Upserts a user's per-domain tool permissions. Admin-only; changes access control →
// elevated_confirm. Mirrors PermissionsController.UpsertForUser.
public sealed class SetUserPermissionsHandler : IToolHandler
{
    private static readonly JsonElement Schema = JsonDocument.Parse("""
        {"type":"object","properties":{
          "user_id":{"type":"string","description":"User id from list_users"},
          "permissions":{"type":"array","items":{"type":"object","properties":{
            "tool_domain":{"type":"string"},
            "can_read":{"type":"boolean"},
            "can_write":{"type":"boolean"},
            "can_execute":{"type":"boolean"},
            "inherit":{"type":"boolean","description":"Remove the restriction on this target so the user's role decides again"}
          },"required":["tool_domain"]},"description":"One entry per target to restrict or release"}
        },"required":["user_id","permissions"],"additionalProperties":false}
        """).RootElement.Clone();

    private readonly AppDbContext _db;
    private readonly ICurrentUser _user;
    private readonly Permissions.IPermissionCatalog _catalog;

    public SetUserPermissionsHandler(AppDbContext db, ICurrentUser user, Permissions.IPermissionCatalog catalog)
    {
        _db = db;
        _user = user;
        _catalog = catalog;
    }

    public string Name => "set_user_permissions";
    public string Description =>
        "Grants/revokes a user's tool permissions (admin). Takes user_id and a permissions array of " +
        "{ tool_domain, can_read, can_write, can_execute }, where tool_domain is a capability domain " +
        "or a specific system (integration:<slug>, mcp:<server>, api:<api>). A grant is a restriction: " +
        "a target with no row falls back to the user's role. Use list_permission_domains for valid keys.";
    public JsonElement ParametersSchema => Schema;

    public async Task<JsonElement> ExecuteAsync(JsonElement args, CancellationToken ct)
    {
        if (Str(args, "user_id")?.Trim() is not { Length: > 0 } sid || !Guid.TryParse(sid, out var id))
            return Err("user_id (a uuid from list_users) is required");
        if (!args.TryGetProperty("permissions", out var permsEl) || permsEl.ValueKind != JsonValueKind.Array)
            return Err("permissions (an array) is required");

        var exists = await _db.Users.AnyAsync(u => u.UserId == id && u.IsActive, ct);
        if (!exists) return Err("user not found");

        // Every item is checked, against one snapshot of what the caller may grant on, before anything
        // changes: one refused item (malformed, unknown, or a target the caller cannot see, which reads as
        // unknown) leaves every row as it was. The audit record the dispatcher writes afterwards saves this
        // context, so nothing may be staged before the last item is accepted.
        var known = await _catalog.ListAsync(ct);
        var items = new List<(JsonElement Item, string Domain)>();
        foreach (var item in permsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                return Err("each entry of permissions must be an object with a tool_domain");
            // Case preserved: an MCP key carries the server's name as it was registered. A spelling that is not
            // exactly a visible target's is stored as that target's own (PermissionCatalog.StoredKey), as the HTTP
            // endpoint does.
            var requested = (Str(item, "tool_domain") ?? string.Empty).Trim();
            var domain = requested.Length == 0 ? null : Permissions.PermissionCatalog.StoredKey(known, requested);
            if (domain is null)
                return Err($"unknown tool_domain '{requested}' — call list_permission_domains for valid keys");
            items.Add((item, domain));
        }

        var existing = await _db.UserToolPermissions
            .Where(p => p.UserId == id)
            .ToListAsync(ct);
        // Rows on targets the caller cannot see are neither changed nor shown (they stay in force for the user).
        var hidden = await _catalog.HiddenTargetTestAsync(ct);

        var now = DateTime.UtcNow;
        foreach (var (item, domain) in items)
        {

            // The guard's rule for which row this is: an API is its exact name.
            // Every row that names it (older rows may differ only by case), as the HTTP endpoint does,
            // except a row on a target the caller cannot see, which is never changed.
            // The row kept is the one spelled exactly as requested, else the lowest id.
            var rows = Permissions.PermissionCatalog.RowsForWrite(existing, domain, hidden);
            var row = rows.FirstOrDefault();

            // Same three states as the HTTP endpoint: inherit removes the restriction,
            // which is not the same as granting nothing.
            var inherit = Bool(item, "inherit");
            foreach (var extra in inherit ? rows : rows.Skip(1))
            {
                _db.UserToolPermissions.Remove(extra);
                existing.Remove(extra);
            }
            if (inherit) continue;

            if (row is null)
            {
                row = new UserToolPermission
                {
                    UserToolPermissionId = Guid.NewGuid(),
                    UserId = id,
                    ToolDomain = domain,
                    CreatedAt = now,
                };
                _db.UserToolPermissions.Add(row);
                existing.Add(row);
            }
            // A kept older row takes the visible target's spelling too, as the HTTP endpoint does.
            row.ToolDomain = domain;
            row.CanRead = Bool(item, "can_read");
            row.CanWrite = Bool(item, "can_write");
            row.CanExecute = Bool(item, "can_execute");
            row.UpdatedAt = now;
        }

        await _db.SaveChangesAsync(ct);
        var result = existing.Where(p => !hidden(p.ToolDomain)).Select(p => new
        {
            tool_domain = p.ToolDomain, can_read = p.CanRead, can_write = p.CanWrite, can_execute = p.CanExecute,
        });
        return JsonSerializer.SerializeToElement(new { user_id = id, permissions = result });
    }

    private static string? Str(JsonElement a, string k) =>
        a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Bool(JsonElement a, string k) =>
        a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;

    private static JsonElement Err(string message) => JsonSerializer.SerializeToElement(new { error = message });
}
