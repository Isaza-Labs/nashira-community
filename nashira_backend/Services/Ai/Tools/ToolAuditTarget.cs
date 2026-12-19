using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Identity;

namespace nashira_backend.Services.Ai.Tools;

/// <summary>
/// What a chat tool's audit row ("agent.tool", which holds the call's arguments) is about, when the arguments name a
/// record that is hidden from some readers: a skill or a spec bound to an owner-only hub integration, or an owner-only
/// hub connection (or a spec of one) named by a permission key. The row is keyed by that record's id, so the trail's
/// readers (<see cref="Audit.AuditVisibility"/>) leave it out for everyone who cannot see the record, exactly as they
/// leave out the record's own rows. Whether the call succeeded does not matter: a refused call's arguments name the
/// record as much. A call that names no such record keeps its row unkeyed, as before.
/// <para>
/// A record is looked up as the tool looks it up (an id, or a name: a live record with the name, else any record with
/// it), whoever the caller is, so a name or id of someone else's record that a caller typed is keyed by it as well. A
/// name that is also a live record everyone can see (a permission key spelled exactly as one) names that record.
/// </para>
/// <para>
/// One row has one key. When the arguments name hidden records of more than one owner, the row is keyed by one of the
/// caller's own when there is one (else by the first), and the values naming every other owner's records are masked,
/// in the arguments and in the error text, so the row tells no reader about a record they cannot see. When the records
/// cannot be looked up, the arguments and the error text are withheld altogether.
/// </para>
/// </summary>
internal sealed record ToolAuditTarget(Guid? EntityId, IReadOnlyList<string> Masked, bool Withheld)
{
    public const string MaskedMarker = "[hidden]";
    public const string WithheldMarker = "[withheld]";

    /// <summary>Names nothing hidden: the row is written as before.</summary>
    public static readonly ToolAuditTarget None = new(null, [], false);

    /// <summary>Could not be decided: the row keeps no argument values and no error text.</summary>
    public static readonly ToolAuditTarget Unresolved = new(null, [], true);

    /// <summary>A call on a hub connection the caller cannot see (answered as a missing one): keyed by that connection.</summary>
    public static ToolAuditTarget Connection(Guid connectionId) => new(connectionId, [], false);

    private static readonly HashSet<string> SkillTools = new(StringComparer.Ordinal) { "create_skill", "update_skill", "delete_skill" };
    private static readonly HashSet<string> SpecTools = new(StringComparer.Ordinal) { "create_spec", "update_spec", "delete_spec" };
    private const string PermissionTool = "set_user_permissions";

    /// <summary>Whether a tool's arguments can name a skill, a spec or a permission target.</summary>
    public static bool Applies(string toolName) =>
        SkillTools.Contains(toolName) || SpecTools.Contains(toolName) || toolName == PermissionTool;

    // A hidden record the arguments name: its id (a key the trail's readers hide it by), whose it is, and the argument
    // value that names it.
    private sealed record Named(Guid Id, Guid? Owner, string Value);

    public static async Task<ToolAuditTarget> ResolveAsync(
        AppDbContext db, ICurrentUser user, string toolName, JsonElement args, CancellationToken ct)
    {
        if (!Applies(toolName) || args.ValueKind != JsonValueKind.Object) return None;

        // Hub integrations that are not shared: hidden from everyone but their owner. Deleted ones included, as the
        // trail's readers include them.
        var privateIntegrations = (await db.Integrations.AsNoTracking()
                .Where(i => i.Origin == ConnectionOrigin.Hub && i.Visibility != ConnectionVisibility.Shared)
                .Select(i => new { i.IntegrationId, i.OwnerUserId })
                .ToListAsync(ct))
            .ToDictionary(i => i.IntegrationId, i => i.OwnerUserId);

        var named = new List<Named>();
        if (SkillTools.Contains(toolName))
        {
            foreach (var (key, value) in Strings(args, "skill_id", "name", "new_name"))
            {
                var text = value.Trim();
                var skills = db.AiPromptSkills.AsNoTracking();
                if (key == "skill_id")
                {
                    if (!Guid.TryParse(text, out var id)) continue;
                    skills = skills.Where(s => s.AiPromptSkillId == id);
                }
                else skills = skills.Where(s => s.Name == text);
                var rows = await skills.Select(s => new Row(s.AiPromptSkillId, s.IntegrationId, s.IsActive)).ToListAsync(ct);
                Add(named, rows, privateIntegrations, value);
            }
        }
        else if (SpecTools.Contains(toolName))
        {
            foreach (var (key, value) in Strings(args, "spec_id", "api"))
            {
                var text = value.Trim();
                var specs = db.AiApiSpecs.AsNoTracking();
                if (key == "spec_id")
                {
                    if (!Guid.TryParse(text, out var id)) continue;
                    specs = specs.Where(s => s.AiApiSpecId == id);
                }
                else
                {
                    // create_spec stores the name lowercased; the other tools look it up exactly.
                    var api = toolName == "create_spec" ? text.ToLowerInvariant() : text;
                    specs = specs.Where(s => s.Api == api);
                }
                var rows = await specs.Select(s => new Row(s.AiApiSpecId, s.IntegrationId, s.IsActive)).ToListAsync(ct);
                Add(named, rows, privateIntegrations, value);
            }
        }
        else if (args.TryGetProperty("permissions", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            var targets = await PermissionTargetsAsync(db, privateIntegrations, ct);
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                foreach (var (_, value) in Strings(item, "tool_domain"))
                {
                    var requested = value.Trim();
                    if (requested.Length == 0) continue;
                    // Spelled exactly as a live target everyone can see: it names that one.
                    if (targets.Any(t => t.Public && PermissionCatalog.SameSpelling(t.Key, requested))) continue;
                    foreach (var t in targets.Where(t => t.Private && PermissionCatalog.SameTarget(t.Key, requested)))
                        named.Add(new Named(t.Id, t.Owner, value));
                }
            }
        }

        if (named.Count == 0) return None;
        var me = ConnectionAccess.OwnerIdentity(user);
        var keyed = named.FirstOrDefault(n => me is not null && n.Owner == me) ?? named[0];
        var masked = named.Where(n => n.Owner != keyed.Owner)
            .Select(n => n.Value.Trim()).Where(v => v.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        return new ToolAuditTarget(keyed.Id, masked, false);
    }

    private sealed record Row(Guid Id, Guid? IntegrationId, bool IsActive);

    // The records a value names, as the tools look them up: the live ones when there are any, else every one with it.
    private static void Add(List<Named> named, List<Row> rows, Dictionary<Guid, Guid?> privateIntegrations, string value)
    {
        if (rows.Any(r => r.IsActive)) rows = rows.Where(r => r.IsActive).ToList();
        foreach (var r in rows)
            if (r.IntegrationId is { } iid && privateIntegrations.TryGetValue(iid, out var owner))
                named.Add(new Named(r.Id, owner, value));
    }

    private sealed record PermissionTarget(string Key, Guid Id, bool Private, bool Public, Guid? Owner);

    // Every target a permission key can name (deleted ones included): integrations by slug, MCP servers by name, specs by
    // their API. Private: a hub connection that is not shared, or a spec bound to one. Public: live and not private.
    private static async Task<List<PermissionTarget>> PermissionTargetsAsync(
        AppDbContext db, Dictionary<Guid, Guid?> privateIntegrations, CancellationToken ct)
    {
        var integrations = await db.Integrations.AsNoTracking()
            .Select(i => new { i.IntegrationId, i.Slug, i.IsActive }).ToListAsync(ct);
        var servers = await db.McpServers.AsNoTracking()
            .Select(s => new { s.McpServerId, s.Name, s.Origin, s.Visibility, s.OwnerUserId, s.IsActive }).ToListAsync(ct);
        var specs = await db.AiApiSpecs.AsNoTracking()
            .Select(s => new { s.AiApiSpecId, s.Api, s.IntegrationId, s.IsActive }).ToListAsync(ct);

        var result = new List<PermissionTarget>();
        foreach (var i in integrations)
        {
            var isPrivate = privateIntegrations.TryGetValue(i.IntegrationId, out var owner);
            result.Add(new(PermissionCatalog.IntegrationPrefix + i.Slug, i.IntegrationId, isPrivate, i.IsActive && !isPrivate, owner));
        }
        foreach (var s in servers)
        {
            var isPrivate = s.Origin == ConnectionOrigin.Hub && s.Visibility != ConnectionVisibility.Shared;
            result.Add(new(PermissionCatalog.McpPrefix + s.Name, s.McpServerId, isPrivate, s.IsActive && !isPrivate,
                isPrivate ? s.OwnerUserId : null));
        }
        foreach (var s in specs)
        {
            Guid? owner = null;
            var isPrivate = s.IntegrationId is { } iid && privateIntegrations.TryGetValue(iid, out owner);
            result.Add(new(PermissionCatalog.ApiPrefix + s.Api, s.AiApiSpecId, isPrivate, s.IsActive && !isPrivate, owner));
        }
        return result;
    }

    private static IEnumerable<(string Key, string Value)> Strings(JsonElement obj, params string[] keys)
    {
        foreach (var key in keys)
            if (obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s
                && s.Trim().Length > 0)
                yield return (key, s);
    }

    /// <summary>The arguments as the row keeps them: masked values replaced, or everything withheld.</summary>
    public JsonElement Arguments(JsonElement args)
    {
        if (Withheld) return JsonSerializer.SerializeToElement(WithheldMarker);
        if (Masked.Count == 0 || args.ValueKind is JsonValueKind.Undefined) return args;
        return JsonSerializer.SerializeToElement(MaskNode(args));
    }

    /// <summary>The error text as the row keeps it.</summary>
    public string? Error(string? error)
    {
        if (error is null) return null;
        if (Withheld) return WithheldMarker;
        foreach (var value in Masked) error = error.Replace(value, MaskedMarker, StringComparison.Ordinal);
        return error;
    }

    private JsonNode? MaskNode(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var obj = new JsonObject();
                foreach (var p in e.EnumerateObject()) obj[p.Name] = MaskNode(p.Value);
                return obj;
            }
            case JsonValueKind.Array:
            {
                var arr = new JsonArray();
                foreach (var item in e.EnumerateArray()) arr.Add(MaskNode(item));
                return arr;
            }
            case JsonValueKind.String:
            {
                var s = e.GetString() ?? string.Empty;
                return JsonValue.Create(Masked.Contains(s.Trim(), StringComparer.Ordinal) ? MaskedMarker : s);
            }
            default:
                return JsonNode.Parse(e.GetRawText());
        }
    }
}
