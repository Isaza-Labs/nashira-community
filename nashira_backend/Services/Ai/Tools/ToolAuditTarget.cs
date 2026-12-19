using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Ai.Tools.Handlers;
using nashira_backend.Services.Identity;

namespace nashira_backend.Services.Ai.Tools;

/// <summary>
/// What a chat tool's audit row ("agent.tool", which holds the call's arguments) is about, when the arguments name a
/// record of the caller's own that is hidden from other readers: a skill or a spec bound to the caller's owner-only hub
/// integration, the caller's owner-only hub connection (an MCP server by name, or an integration through one of its
/// operations), or a permission key naming one of them. The row is keyed by that record's id, so the trail's readers
/// (<see cref="Audit.AuditVisibility"/>) leave it out for everyone who cannot see the record, exactly as they leave out
/// the record's own rows. Whether the call succeeded does not matter, except for a rename's new name and a permission
/// call's other entries (below). A call that names no such record keeps its row unkeyed, as before.
/// <para>
/// Decided from what the caller can see, as the tools and the gate decide (T6): a record hidden from the caller
/// (someone else's owner-only connection, or a spec or skill bound to one) is, for the caller, a record that does not
/// exist. So a call naming one is recorded exactly as a call naming nothing: unkeyed, with the arguments the caller
/// wrote, and the answer the tool gives for a missing record. No reader, the caller included, can tell the two apart on
/// the trail, and the row says nothing about the hidden record that the caller did not write. A row keyed by the
/// caller's own record is read by its owner, the caller, alone, so nothing in it is masked.
/// </para>
/// <para>
/// Skill and spec names are unique among live ones, whoever can see them, so a create or a rename onto a name a hidden
/// record holds is refused ("already exists") where the same call on a free name succeeds. That answer depends on the
/// hidden record, so its row is not written at all (<see cref="Omits"/>), as the gate writes no row for a call on a
/// connection missing for the caller. When the records cannot be looked up, the arguments and the error text are
/// withheld altogether.
/// </para>
/// <para>
/// A record counts only when the tool acts on it, decided exactly as its handler decides: a skill or spec tool by the
/// id when it is a valid one, else by the name (a create by its name alone), and a rename's new name only when the
/// rename is refused because a record holds it. Any other argument is text the caller wrote, so a call that changes a
/// record other readers can see stays on their trail whatever else its arguments name. A permission entry counts only
/// when every target the key it is stored under governs is the caller's own; when a call that succeeded also changed
/// other entries, they are written in a second, unkeyed row (<see cref="SharedArguments"/>).
/// </para>
/// </summary>
internal sealed record ToolAuditTarget(Guid? EntityId, bool Withheld)
{
    public const string WithheldMarker = "[withheld]";

    /// <summary>Names nothing of the caller's own that is hidden from others: the row is written as before.</summary>
    public static readonly ToolAuditTarget None = new(null, false);

    /// <summary>Could not be decided: the row keeps no argument values and no error text.</summary>
    public static readonly ToolAuditTarget Unresolved = new(null, true);

    /// <summary>Keyed by a record the caller can see (a hub connection, or a spec or skill bound to one).</summary>
    public static ToolAuditTarget Keyed(Guid id) => new(id, false);

    /// <summary>The tool's answer when a live record already holds the name a create or a rename asked for.</summary>
    public string? TakenError { get; init; }

    /// <summary>The record holding that name is hidden from the caller (and none the caller can see holds it).</summary>
    public bool TakenByHidden { get; init; }

    /// <summary>The caller's own record holding that name: it keys the row of a call refused for it.</summary>
    public Guid? TakenKey { get; init; }

    /// <summary>
    /// The arguments of a second, unkeyed row for a call that succeeded: the permission entries other readers can see,
    /// written apart from the caller's own entries.
    /// </summary>
    public JsonElement? SharedArguments { get; init; }

    private static readonly HashSet<string> SkillTools = new(StringComparer.Ordinal) { "create_skill", "update_skill", "delete_skill" };
    private static readonly HashSet<string> SpecTools = new(StringComparer.Ordinal) { "create_spec", "update_spec", "delete_spec" };
    private const string PermissionTool = "set_user_permissions";
    private const string McpTool = "mcp_call";
    private const string OperationTool = "execute_operation";

    /// <summary>Whether a tool's arguments can name a skill, a spec, a permission target or a hub connection.</summary>
    public static bool Applies(string toolName) =>
        SkillTools.Contains(toolName) || SpecTools.Contains(toolName)
        || toolName is PermissionTool or McpTool or OperationTool;

    /// <summary>
    /// True when the call's row is left off the trail: it was refused because a record hidden from the caller holds the
    /// name it asked for (the tool's "already exists" answer, with no record the caller can see holding the name).
    /// </summary>
    public bool Omits(string? error) => TakenByHidden && Taken(error);

    /// <summary>The record the row is keyed by, given how the call ended.</summary>
    public Guid? KeyFor(string? error) => EntityId ?? (TakenKey is { } key && Taken(error) ? key : null);

    private bool Taken(string? error) => TakenError is not null && string.Equals(error, TakenError, StringComparison.Ordinal);

    public static async Task<ToolAuditTarget> ResolveAsync(
        AppDbContext db, IApiSpecIndex? index, ICurrentUser user, string toolName, JsonElement args, CancellationToken ct)
    {
        if (!Applies(toolName) || args.ValueKind != JsonValueKind.Object) return None;

        // Hub integrations that are not shared, deleted ones included (the trail's readers include them): the caller's
        // own, and the ones hidden from the caller (by the gate's rule, ConnectionAccess.CanSee).
        var integrations = await db.Integrations.AsNoTracking()
            .Where(i => i.Origin == ConnectionOrigin.Hub)
            .Select(i => new { i.IntegrationId, i.OwnerUserId, i.Visibility })
            .ToListAsync(ct);
        var own = new HashSet<Guid>();
        var hidden = new HashSet<Guid>();
        foreach (var i in integrations)
        {
            var c = new ConnectionRef(ConnectionKind.Api, i.IntegrationId, string.Empty, i.OwnerUserId, i.Visibility,
                string.Empty, ConnectionOrigin.Hub, true);
            if (!ConnectionAccess.CanSee(c, user)) hidden.Add(i.IntegrationId);
            else if (i.Visibility != ConnectionVisibility.Shared) own.Add(i.IntegrationId);
        }

        if (SkillTools.Contains(toolName))
        {
            // The skill the handler acts on: create_skill's name; update_skill's and delete_skill's skill_id when it is a
            // valid id, else their name (UpdateSkillHandler.ResolveAsync, DeleteSkillHandler).
            var create = toolName == "create_skill";
            var (id, name) = create ? (null, Text(args, "name")) : Identifier(args, "skill_id", "name");
            var target = new ToolAuditTarget(null, false) { TakenError = CreateSkillHandler.NameTaken };
            if (id is not null || name is not null)
            {
                var named = Named(await SkillRowsAsync(db, id, name, ct), hidden, liveOnly: create, out var hiddenHolder);
                target = target with { EntityId = OwnKey(named, own), TakenByHidden = create && hiddenHolder };
            }
            // A rename's new name: the handler refuses it with create_skill's answer when a live skill holds it.
            if (toolName == "update_skill" && Text(args, "new_name") is { } newName)
            {
                var named = Named(await SkillRowsAsync(db, null, newName, ct), hidden, liveOnly: true, out var hiddenHolder);
                target = target with { TakenKey = OwnKey(named, own), TakenByHidden = hiddenHolder };
            }
            return target;
        }

        if (SpecTools.Contains(toolName))
        {
            // The spec the handler acts on: create_spec's api, lowercased as it is stored; update_spec's and
            // delete_spec's spec_id when it is a valid id, else their api, exactly (UpdateSpecHandler.ResolveAsync,
            // DeleteSpecHandler).
            var create = toolName == "create_spec";
            var (id, api) = create ? (null, Text(args, "api")?.ToLowerInvariant()) : Identifier(args, "spec_id", "api");
            var target = new ToolAuditTarget(null, false) { TakenError = CreateSpecHandler.ApiTaken };
            if (id is null && api is null) return target;
            var specs = db.AiApiSpecs.AsNoTracking();
            specs = id is { } sid ? specs.Where(s => s.AiApiSpecId == sid) : specs.Where(s => s.Api == api);
            var rows = await specs.Select(s => new Row(s.AiApiSpecId, s.IntegrationId, s.IsActive)).ToListAsync(ct);
            var named = Named(rows, hidden, liveOnly: create, out var hiddenHolder);
            return target with { EntityId = OwnKey(named, own), TakenByHidden = create && hiddenHolder };
        }

        if (toolName == PermissionTool)
        {
            if (!args.TryGetProperty("permissions", out var items) || items.ValueKind != JsonValueKind.Array) return None;
            // What the handler may store under (the catalog it checks every entry against), and every target the caller
            // can see, deleted ones included.
            var known = await new PermissionCatalog(db, user).ListAsync(ct);
            var targets = await PermissionTargetsAsync(db, user, own, hidden, ct);
            Guid? key = null;
            var shared = new List<JsonElement>();
            foreach (var item in items.EnumerateArray())
            {
                if (OwnPermissionTarget(item, known, targets) is { } mine) key ??= mine;
                else shared.Add(item);
            }
            if (key is null) return None;
            return Keyed(key.Value) with { SharedArguments = shared.Count == 0 ? null : WithPermissions(args, shared) };
        }

        if (toolName == McpTool)
        {
            // The gate's and the handler's normalization of the name, and only the servers the caller can see: the
            // live ones when there are any, else the deleted ones too.
            if (ToolCallGate.CanonicalServerName(Str(args, "server")) is not { Length: > 0 } name) return None;
            var servers = (await db.McpServers.AsNoTracking()
                    .Where(s => s.Name == name)
                    .Select(s => new { s.McpServerId, s.Name, s.OwnerUserId, s.Visibility, s.TrustState, s.Origin, s.Enabled, s.IsActive })
                    .ToListAsync(ct))
                .Select(s => (s.McpServerId, s.IsActive, s.Origin, s.Visibility,
                    Ref: new ConnectionRef(ConnectionKind.Mcp, s.McpServerId, s.Name, s.OwnerUserId, s.Visibility, s.TrustState, s.Origin, s.Enabled)))
                .Where(s => s.Origin != ConnectionOrigin.Hub || ConnectionAccess.CanSee(s.Ref, user))
                .ToList();
            if (servers.Any(s => s.IsActive)) servers = servers.Where(s => s.IsActive).ToList();
            var mine = servers.Where(s => s.Origin == ConnectionOrigin.Hub && s.Visibility != ConnectionVisibility.Shared)
                .OrderBy(s => s.McpServerId).Select(s => (Guid?)s.McpServerId).FirstOrDefault();
            return mine is { } id ? Keyed(id) : None;
        }

        // execute_operation: the operation the handler runs (the shared resolution, visible specs only) names its
        // integration; when the caller can see no live operation with the id, one of the caller's own specs that
        // defines it (deleted, or of a deleted integration) does.
        if (Str(args, "operation_id") is not { } raw || YamlSpecIndex.NormalizeOperationId(raw) is not { Length: > 0 } operationId)
            return None;
        if (index is not null)
        {
            var op = await OperationResolution.ResolveAsync(db, index, user, operationId, null, includeHidden: false, ct)
                     ?? await OperationResolution.ResolveFoldedAsync(db, index, user, operationId, null, includeHidden: false, ct);
            if (op is not null)
            {
                var bound = await db.AiApiSpecs.AsNoTracking().Where(s => s.Api == op.Api && s.IsActive)
                    .Select(s => s.IntegrationId).FirstOrDefaultAsync(ct);
                return bound is { } iid && own.Contains(iid) ? Keyed(iid) : None;
            }
        }
        if (own.Count == 0) return None;
        var folded = YamlSpecIndex.FoldOperationId(operationId);
        var ownSpecs = await db.AiApiSpecs.AsNoTracking()
            .Where(s => s.IntegrationId != null && own.Contains(s.IntegrationId.Value))
            .Select(s => new { s.AiApiSpecId, s.Api, s.Content, IntegrationId = s.IntegrationId!.Value })
            .ToListAsync(ct);
        foreach (var s in ownSpecs.OrderBy(s => s.Api, StringComparer.Ordinal).ThenBy(s => s.AiApiSpecId))
        {
            ct.ThrowIfCancellationRequested();
            bool defines;
            try
            {
                defines = YamlSpecIndex.ParseOperations(s.Api, s.Content)
                    .Any(o => o.OperationId == operationId || YamlSpecIndex.FoldOperationId(o.OperationId) == folded);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A spec of the caller's own that cannot be read may define it: kept with the caller (fail closed).
                defines = true;
            }
            if (defines) return Keyed(s.IntegrationId);
        }
        return None;
    }

    private sealed record Row(Guid Id, Guid? IntegrationId, bool IsActive);

    // The records a value names, for this caller: only the ones the caller can see (unbound, or bound to an integration
    // that is not hidden from them); the live ones when there are any, else every one (only the live ones, for a name a
    // create or a rename takes). hiddenHolder: a live record hidden from the caller holds the name and none the caller can
    // see does, so a create or a rename onto it is refused because of a record the caller cannot see.
    private static List<Row> Named(List<Row> rows, HashSet<Guid> hidden, bool liveOnly, out bool hiddenHolder)
    {
        var visible = rows.Where(r => r.IntegrationId is not { } iid || !hidden.Contains(iid)).ToList();
        hiddenHolder = !visible.Any(r => r.IsActive) && rows.Any(r => r.IsActive);
        if (liveOnly || visible.Any(r => r.IsActive)) visible = visible.Where(r => r.IsActive).ToList();
        return visible;
    }

    // The caller's own record among the ones a value names.
    private static Guid? OwnKey(List<Row> named, HashSet<Guid> own) =>
        named.FirstOrDefault(r => r.IntegrationId is { } iid && own.Contains(iid))?.Id;

    private static Task<List<Row>> SkillRowsAsync(AppDbContext db, Guid? id, string? name, CancellationToken ct)
    {
        var skills = db.AiPromptSkills.AsNoTracking();
        skills = id is { } sid ? skills.Where(s => s.AiPromptSkillId == sid) : skills.Where(s => s.Name == name);
        return skills.Select(s => new Row(s.AiPromptSkillId, s.IntegrationId, s.IsActive)).ToListAsync(ct);
    }

    // How the skill and spec tools that take an id or a name pick their record: the id when it is a valid one (trimmed),
    // else the name (trimmed); an id that is not one falls back to the name.
    private static (Guid? Id, string? Name) Identifier(JsonElement args, string idArg, string nameArg)
    {
        if (Text(args, idArg) is { } raw && Guid.TryParse(raw, out var id)) return (id, null);
        return (null, Text(args, nameArg));
    }

    private sealed record PermissionTarget(string Key, Guid Id, bool Own, bool IsActive);

    // The caller's own target a permission entry is about, or null when the entry reaches anything else. The key is the
    // one the handler stores (PermissionCatalog.StoredKey; a key it cannot store refuses the whole call, and is then
    // compared as written). A stored row governs every target its key names by the guard's rule (SameTarget: an MCP
    // server's or an integration's name without regard to case), so a key that also names a target other readers can
    // see, say "mcp:SPLUNK" with a shared "splunk" and the caller's own "Splunk", is about that target too and is not
    // the caller's own.
    private static Guid? OwnPermissionTarget(JsonElement item, IReadOnlyList<PermissionResource> known, List<PermissionTarget> targets)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        var requested = (Str(item, "tool_domain") ?? string.Empty).Trim();
        if (requested.Length == 0) return null;
        var key = PermissionCatalog.StoredKey(known, requested) ?? requested;
        var named = targets.Where(t => PermissionCatalog.SameTarget(t.Key, key)).ToList();
        if (named.Count == 0 || named.Any(t => !t.Own)) return null;
        return named.OrderBy(t => PermissionCatalog.SameSpelling(t.Key, key) ? 0 : 1)
            .ThenBy(t => t.IsActive ? 0 : 1).ThenBy(t => t.Id).First().Id;
    }

    // The arguments with only the given permission entries.
    private static JsonElement WithPermissions(JsonElement args, List<JsonElement> entries)
    {
        var copy = JsonNode.Parse(args.GetRawText())!.AsObject();
        copy["permissions"] = new JsonArray(entries.Select(e => JsonNode.Parse(e.GetRawText())).ToArray());
        return JsonSerializer.SerializeToElement(copy);
    }

    // Every target a permission key can name that the caller can see (deleted ones included): integrations by slug, MCP
    // servers by name, specs by their API. Own: the caller's owner-only hub connection, or a spec bound to one.
    private static async Task<List<PermissionTarget>> PermissionTargetsAsync(
        AppDbContext db, ICurrentUser user, HashSet<Guid> own, HashSet<Guid> hidden, CancellationToken ct)
    {
        var integrations = await db.Integrations.AsNoTracking()
            .Select(i => new { i.IntegrationId, i.Slug, i.IsActive }).ToListAsync(ct);
        var servers = await db.McpServers.AsNoTracking()
            .Select(s => new { s.McpServerId, s.Name, s.Origin, s.Visibility, s.OwnerUserId, s.TrustState, s.Enabled, s.IsActive })
            .ToListAsync(ct);
        var specs = await db.AiApiSpecs.AsNoTracking()
            .Select(s => new { s.AiApiSpecId, s.Api, s.IntegrationId, s.IsActive }).ToListAsync(ct);

        var result = new List<PermissionTarget>();
        foreach (var i in integrations.Where(i => !hidden.Contains(i.IntegrationId)))
        {
            var isOwn = own.Contains(i.IntegrationId);
            result.Add(new(PermissionCatalog.IntegrationPrefix + i.Slug, i.IntegrationId, isOwn, i.IsActive));
        }
        foreach (var s in servers)
        {
            var isHub = s.Origin == ConnectionOrigin.Hub;
            if (isHub && !ConnectionAccess.CanSee(new ConnectionRef(ConnectionKind.Mcp, s.McpServerId, s.Name, s.OwnerUserId,
                    s.Visibility, s.TrustState, s.Origin, s.Enabled), user))
                continue;
            var isOwn = isHub && s.Visibility != ConnectionVisibility.Shared;
            result.Add(new(PermissionCatalog.McpPrefix + s.Name, s.McpServerId, isOwn, s.IsActive));
        }
        foreach (var s in specs.Where(s => s.IntegrationId is not { } iid || !hidden.Contains(iid)))
        {
            var isOwn = s.IntegrationId is { } iid && own.Contains(iid);
            result.Add(new(PermissionCatalog.ApiPrefix + s.Api, s.AiApiSpecId, isOwn, s.IsActive));
        }
        return result;
    }

    private static string? Str(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // A string argument as the handlers read it: trimmed, and null when missing or blank.
    private static string? Text(JsonElement obj, string key) => Str(obj, key)?.Trim() is { Length: > 0 } s ? s : null;

    /// <summary>The arguments as the row keeps them: as written, or everything withheld.</summary>
    public JsonElement Arguments(JsonElement args) => Withheld ? JsonSerializer.SerializeToElement(WithheldMarker) : args;

    /// <summary>The error text as the row keeps it.</summary>
    public string? Error(string? error) => error is null ? null : Withheld ? WithheldMarker : error;
}
