using System.Text.Json;
using nashira_backend.Services.Ai.Enforcement;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Identity;
using SpecEntity = nashira_backend.Data.Models.AiApiSpec;

namespace nashira_backend.Services.Ai.Tools.Handlers;

// Soft-deletes an OpenAPI spec (resolved by id or api name), then reloads the index.
// Admin-only; write → single_confirm.
public sealed class DeleteSpecHandler : IToolHandler
{
    private static readonly JsonElement Schema = JsonDocument.Parse("""
        {"type":"object","properties":{
          "spec_id":{"type":"string","description":"Spec id (ai_api_spec_id) — or identify by api name"},
          "api":{"type":"string","description":"Spec api name if spec_id is omitted"}
        },"additionalProperties":false}
        """).RootElement.Clone();

    private readonly AppDbContext _db;
    private readonly ICurrentUser _user;
    private readonly IApiSpecIndex _index;

    public DeleteSpecHandler(AppDbContext db, ICurrentUser user, IApiSpecIndex index)
    {
        _db = db;
        _user = user;
        _index = index;
    }

    public string Name => "delete_spec";
    public string Description => "Removes an OpenAPI spec, identified by spec_id or api name. Admin only.";
    public JsonElement ParametersSchema => Schema;

    public async Task<JsonElement> ExecuteAsync(JsonElement args, CancellationToken ct)
    {
        // Which spec, and whose, first: the row is loaded only once the caller may reach it. An API is its
        // exact name: two names that differ only by case are two APIs.
        var live = _db.AiApiSpecs.AsNoTracking().Where(s => s.IsActive);
        var key = Str(args, "spec_id")?.Trim() is { Length: > 0 } sid && Guid.TryParse(sid, out var id)
            ? await live.Where(s => s.AiApiSpecId == id).Select(s => new { s.AiApiSpecId, s.IntegrationId }).FirstOrDefaultAsync(ct)
            : Str(args, "api")?.Trim() is { Length: > 0 } api
                ? await live.Where(s => s.Api == api).Select(s => new { s.AiApiSpecId, s.IntegrationId }).FirstOrDefaultAsync(ct)
                : null;
        // Someone else's owner-only hub spec, or one whose integration is gone, is a missing one.
        SpecEntity? row = null;
        if (key is not null && !await _db.SpecHiddenFromAsync(key.IntegrationId, _user, ct))
            // The load carries the same rule, so a spec hidden after the check is not removed.
            // Unlike the admin routes (ConnectionVisibilityFilters.NotHiddenFrom), the spec tools take no exception for
            // an inactive or deleted integration: its spec is a missing one here, for administrators too.
            row = await _db.AiApiSpecs.Where(s => s.AiApiSpecId == key.AiApiSpecId && s.IsActive)
                .VisibleTo(_db.Integrations, _user).FirstOrDefaultAsync(ct);

        if (row is null) return Err("api spec not found (pass a valid spec_id or api)");

        row.IsActive = false;
        row.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        await _index.ReloadAsync(ct);
        return JsonSerializer.SerializeToElement(new { ai_api_spec_id = row.AiApiSpecId, deleted = true });
    }

    private static string? Str(JsonElement a, string k) =>
        a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static JsonElement Err(string message) => JsonSerializer.SerializeToElement(new { error = message });
}
