using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Identity;

namespace nashira_backend.Services.Ai.Skills;

// One AiPromptSkill row that is tied to an integration. `AlwaysLoaded` marks a row
// whose integration no longer exists or is inactive: it was scoped to something
// that is gone, so it is treated as global — loaded every turn, exactly as every
// row was before scoping existed — rather than silently vanishing from the prompt.
public sealed record ScopedSkill(
    Guid SkillId,
    string Name,
    string Title,
    Guid IntegrationId,
    string IntegrationName,
    string IntegrationSlug,
    string Content,
    int Priority,
    bool AlwaysLoaded);

// The skills that ride with an integration, and the two-level scheme that keeps
// them out of the prompt until they are needed.
//
// Every skill used to go into every turn. That is fine for the built-ins and for
// tenant rows that describe house style, and wrong for the ones that document a
// single system: an Action1 skill is 25 KB of pagination and safety rules that a
// conversation about NetBox pays for on every round-trip, and each integration
// added costs the same again, forever. So a skill with an IntegrationId is not
// concatenated by SkillPromptLoader any more. Instead:
//
//   1. The prompt always carries an INDEX — one line per scoped skill naming the
//      integration and what the skill covers — so the model knows the knowledge
//      exists even when nobody says the system's name.
//   2. The full text enters when the integration is in play: named in the user's
//      message, loaded earlier in the same conversation (persisted on the
//      conversation row), called through execute_operation / operation_detail /
//      discover_operations against its API (auto-load, mid-turn), or asked for
//      with the load_skill tool.
//
// Scoped, not singleton: it reads through the request's AppDbContext. The two
// queries it runs per turn are small and indexed; caching them would only mean a
// second invalidation path to keep in step with the loader's.
public sealed class ScopedSkillCatalog
{
    private readonly AppDbContext _db;
    private readonly IApiSpecIndex _specs;
    // Whose prompt this is: a hub integration the caller may not see contributes nothing. Null (tests
    // that pass none) sees no hub integration at all.
    private readonly ICurrentUser? _user;

    public ScopedSkillCatalog(AppDbContext db, IApiSpecIndex specs, ICurrentUser? user = null)
    {
        _db = db;
        _specs = specs;
        _user = user;
    }

    // A hub integration the caller may not see does not exist for this prompt. Legacy integrations are
    // seen as before.
    private bool Hidden(string origin, Guid? owner, string visibility) =>
        origin == ConnectionOrigin.Hub
        && (_user is null || !ConnectionAccess.CanSee(
            new ConnectionRef(ConnectionKind.Api, Guid.Empty, string.Empty, owner, visibility, string.Empty, origin, true), _user));

    // Active skills with an IntegrationId, joined to their integration. Ordered as
    // the loader orders global rows (priority, then name) so a loaded skill lands in
    // the prompt where it would have landed before scoping.
    public async Task<IReadOnlyList<ScopedSkill>> ListAsync(CancellationToken ct)
    {
        // A skill's content is selected only for a skill whose integration the caller may see, decided in the
        // query that reads it: a legacy integration (live or not, as before), or a live hub integration that is
        // shared or the caller's own (none without a caller). A skill whose integration row is gone is left out.
        var allowed = _user is null
            ? _db.Integrations.Where(i => i.Origin != ConnectionOrigin.Hub)
            : _db.Integrations.Where(i => i.Origin != ConnectionOrigin.Hub || i.IsActive).VisibleTo(_user);
        var rows = await _db.AiPromptSkills.AsNoTracking()
            .Where(s => s.IsActive && s.IntegrationId != null)
            .Where(s => allowed.Any(i => i.IntegrationId == s.IntegrationId))
            .OrderBy(s => s.Priority).ThenBy(s => s.Name)
            .Select(s => new { s.AiPromptSkillId, s.Name, s.Content, s.Priority, IntegrationId = s.IntegrationId!.Value })
            .ToListAsync(ct);
        if (rows.Count == 0) return [];

        var ids = rows.Select(r => r.IntegrationId).Distinct().ToList();
        // Every row, active or not: who may see an integration does not change when it is deleted.
        var found = await _db.Integrations.AsNoTracking()
            .Where(i => ids.Contains(i.IntegrationId))
            .Select(i => new { i.IntegrationId, i.Name, i.Slug, i.Origin, i.OwnerUserId, i.Visibility, i.IsActive })
            .ToListAsync(ct);
        // Left out altogether, never treated as orphans (which load for everyone): a skill whose
        // integration row is gone (nothing says whose it was), and every skill of a hub integration
        // that is hidden from the caller or deleted.
        var known = found.Select(i => i.IntegrationId).ToHashSet();
        var excluded = found.Where(i => Hidden(i.Origin, i.OwnerUserId, i.Visibility) || (i.Origin == ConnectionOrigin.Hub && !i.IsActive))
            .Select(i => i.IntegrationId).ToHashSet();
        excluded.UnionWith(rows.Select(r => r.IntegrationId).Where(id => !known.Contains(id)));
        var integrations = found.Where(i => i.IsActive && !excluded.Contains(i.IntegrationId)).ToDictionary(i => i.IntegrationId);

        return rows.Where(r => !excluded.Contains(r.IntegrationId)).Select(r => integrations.TryGetValue(r.IntegrationId, out var i)
                ? new ScopedSkill(r.AiPromptSkillId, r.Name, TitleOf(r.Content, r.Name), r.IntegrationId,
                    i.Name, i.Slug, r.Content, r.Priority, AlwaysLoaded: false)
                : new ScopedSkill(r.AiPromptSkillId, r.Name, TitleOf(r.Content, r.Name), r.IntegrationId,
                    string.Empty, string.Empty, r.Content, r.Priority, AlwaysLoaded: true))
            .ToList();
    }

    // The integration a tool call is about, when the call names an API operation or
    // an API. Null for every other tool and for APIs not bound to an integration.
    // Same resolution ToolResourceGuard uses for the permission check: the spec
    // index owns operation_id → api, the spec row owns api → integration.
    public async Task<Guid?> IntegrationForToolCallAsync(string toolName, JsonElement args, CancellationToken ct)
    {
        string? api = null;
        switch (toolName.ToLowerInvariant())
        {
            case "execute_operation":
            case "operation_detail":
                if (Str(args, "operation_id") is { Length: > 0 } operationId)
                {
                    api = (await OperationResolution.ResolveAsync(_db, _specs, _user, operationId, null, includeHidden: false, ct))?.Api;
                }
                break;
            case "discover_operations":
                api = Str(args, "api");
                break;
        }
        if (string.IsNullOrWhiteSpace(api)) return null;

        var integrationId = await _db.AiApiSpecs.AsNoTracking()
            .Where(s => s.Api == api && s.IsActive && s.IntegrationId != null)
            .Select(s => s.IntegrationId)
            .FirstOrDefaultAsync(ct);
        if (integrationId is not { } id) return null;
        var integration = await _db.Integrations.AsNoTracking()
            .Where(i => i.IntegrationId == id)
            .Select(i => new { i.Origin, i.OwnerUserId, i.Visibility, i.IsActive })
            .FirstOrDefaultAsync(ct);
        return integration is null || !integration.IsActive || Hidden(integration.Origin, integration.OwnerUserId, integration.Visibility)
            ? null : id;
    }

    // Integrations whose skill, integration name or slug appears in the text. A
    // three-character floor keeps a slug like "nb" from matching every sentence
    // with "number" in it; a real name is longer than that.
    public static IReadOnlySet<Guid> MatchMentions(string? text, IReadOnlyList<ScopedSkill> skills)
    {
        var hits = new HashSet<Guid>();
        if (string.IsNullOrWhiteSpace(text)) return hits;
        foreach (var s in skills)
        {
            if (s.AlwaysLoaded) continue;
            if (Mentions(text, s.IntegrationSlug) || Mentions(text, s.IntegrationName) || Mentions(text, s.Name))
                hits.Add(s.IntegrationId);
        }
        return hits;
    }

    private static bool Mentions(string text, string needle)
        => needle.Trim().Length >= 3 && text.Contains(needle.Trim(), StringComparison.OrdinalIgnoreCase);

    // The first Markdown heading, which is how skills introduce themselves
    // ("# Action1 — Patch Management & RMM"); the row name when there is none.
    public static string TitleOf(string content, string fallback)
    {
        foreach (var raw in content.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('#'))
            {
                var title = line.TrimStart('#').Trim();
                if (title.Length > 0) return title;
            }
        }
        return fallback;
    }

    // The system prompt for a turn: the loader's text, then the index, then the full
    // text of every skill that is loaded — orphaned rows always, the rest by id.
    public static string ComposePrompt(string basePrompt, IReadOnlyList<ScopedSkill> skills, IReadOnlySet<Guid> loaded)
    {
        if (skills.Count == 0) return basePrompt;
        return basePrompt.TrimEnd() + "\n\n---\n\n" + RenderScoped(skills, loaded);
    }

    // The integration-skill part of the prompt on its own: the index plus the text of
    // every skill in play. It changes whenever a skill loads, so the runner sends it as
    // a system message of its own after the base prompt — kept inside the base prompt
    // it would change the bytes of the cached prefix and every load would pay for the
    // whole prompt again. Empty when there are no scoped skills.
    public static string RenderScoped(IReadOnlyList<ScopedSkill> skills, IReadOnlySet<Guid> loaded)
    {
        if (skills.Count == 0) return string.Empty;

        var sb = new StringBuilder(RenderIndex(skills, loaded));
        foreach (var s in skills)
        {
            if (!s.AlwaysLoaded && !loaded.Contains(s.IntegrationId)) continue;
            sb.Append("\n\n---\n\n").Append(RenderLoaded(s));
        }
        return sb.ToString();
    }

    // What the model reads about skills it does NOT have yet. Written for the model:
    // it says how a skill gets loaded and why to load it before calling the API.
    public static string RenderIndex(IReadOnlyList<ScopedSkill> skills, IReadOnlySet<Guid> loaded)
    {
        var listed = skills.Where(s => !s.AlwaysLoaded).ToList();
        if (listed.Count == 0) return string.Empty;

        var sb = new StringBuilder();
        sb.Append("## Integration skills\n\n");
        sb.Append("Knowledge specific to one integration lives in a skill that is loaded only when that ");
        sb.Append("integration is in play, so this prompt stays small. Available:\n\n");
        foreach (var s in listed)
        {
            var state = loaded.Contains(s.IntegrationId) ? "loaded — its text follows below" : "not loaded";
            sb.Append("- `").Append(s.Name).Append("` → integration \"").Append(s.IntegrationName)
              .Append("\" (`").Append(s.IntegrationSlug).Append("`): ").Append(s.Title)
              .Append(" — ").Append(state).Append('\n');
        }
        sb.Append('\n');
        sb.Append("A skill loads by itself the first time you call `execute_operation`, `operation_detail` ");
        sb.Append("or `discover_operations` against that integration's API, and it stays loaded for the rest ");
        sb.Append("of the conversation. When the user's request concerns one of these systems, load its skill ");
        sb.Append("FIRST with `load_skill` (by skill name or integration slug): it holds the pagination, ");
        sb.Append("filtering and safety rules for that API, and calls made without it tend to be wrong.");
        return sb.ToString();
    }

    // A loaded skill, labelled so the model can tell which integration it governs.
    public static string RenderLoaded(ScopedSkill s)
        => s.AlwaysLoaded
            ? s.Content
            : $"[Integration skill `{s.Name}` — applies to integration \"{s.IntegrationName}\" (`{s.IntegrationSlug}`)]\n\n{s.Content}";

    private static string? Str(JsonElement a, string k) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}
