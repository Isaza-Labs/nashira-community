using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Loader;
using nashira_backend.Services.Ai.Skills;
using nashira_backend.Services.Identity;
using SkillEntity = nashira_backend.Data.Models.AiPromptSkill;
using ValidationRecordEntity = nashira_backend.Data.Models.ValidationRecord;

namespace nashira_backend.Services.Ai.Tools.Handlers;

// Updates a prompt skill (resolved by id or name). Only provided fields change; changed
// content is security-validated + recorded, and a successful write hot-reloads the agent
// prompt. Write → single_confirm.
public sealed class UpdateSkillHandler : IToolHandler
{
    private static readonly JsonElement Schema = JsonDocument.Parse("""
        {"type":"object","properties":{
          "skill_id":{"type":"string","description":"Prompt skill id (or identify by name)"},
          "name":{"type":"string","description":"Identify the skill by name if skill_id is omitted"},
          "new_name":{"type":"string","description":"Rename the skill"},
          "content":{"type":"string","description":"Replacement skill body (re-validated before save)"},
          "priority":{"type":"integer","description":"Load order; lower loads earlier"},
          "is_active":{"type":"boolean"}
        },"additionalProperties":false}
        """).RootElement.Clone();

    private readonly AppDbContext _db;
    private readonly ICurrentUser _user;
    private readonly ITemplateSecurityValidator _validator;
    private readonly IValidationRecorder _recorder;
    private readonly ISkillPromptLoader _loader;

    public UpdateSkillHandler(
        AppDbContext db, ICurrentUser user, ITemplateSecurityValidator validator,
        IValidationRecorder recorder, ISkillPromptLoader loader)
    {
        _db = db;
        _user = user;
        _validator = validator;
        _recorder = recorder;
        _loader = loader;
    }

    public string Name => "update_skill";
    public string Description =>
        "Updates a prompt skill identified by skill_id or name. Only provided fields change; use new_name to " +
        "rename. Changed content is re-validated; a successful write hot-reloads the agent prompt.";
    public JsonElement ParametersSchema => Schema;

    public async Task<JsonElement> ExecuteAsync(JsonElement args, CancellationToken ct)
    {
        var row = await ResolveAsync(args, ct);
        if (row is null) return Err("skill not found (pass a valid skill_id or name)");

        // The tracked row is changed only once every check has passed: the validation record is saved on the shared
        // context, and so is the audit row of a refused call, either of which would save a half-applied change with it.
        var newName = Str(args, "new_name")?.Trim() is { Length: > 0 } nn && nn != row.Name ? nn : null;
        string? content = null;
        if (args.TryGetProperty("content", out var cv) && cv.ValueKind == JsonValueKind.String)
        {
            content = cv.GetString() ?? string.Empty;
            var result = _validator.ValidateSkill(newName ?? row.Name, content);
            await _recorder.RecordAsync(ValidationRecordEntity.KindSkill, newName ?? row.Name, result, ct);
            if (!result.Ok)
            {
                var errors = string.Join("; ", result.Issues
                    .Where(i => i.Severity == TemplateSecurityValidator.Error).Select(i => i.Message));
                return Err($"skill failed security validation: {errors}");
            }
        }
        // Names are unique among live skills: a rename onto a taken name gets create_skill's answer, after the content
        // check as there, rather than failing when it is saved.
        if (newName is not null
            && await _db.AiPromptSkills.AnyAsync(s => s.IsActive && s.Name == newName && s.AiPromptSkillId != row.AiPromptSkillId, ct))
            return Err(CreateSkillHandler.NameTaken);
        if (newName is not null) row.Name = newName;
        if (content is not null) row.Content = content;
        if (Int(args, "priority") is { } p) row.Priority = p;
        if (args.TryGetProperty("is_active", out var ia) && ia.ValueKind is JsonValueKind.True or JsonValueKind.False)
            row.IsActive = ia.GetBoolean();
        row.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync(ct);
        _loader.Invalidate();
        return JsonSerializer.SerializeToElement(new { ai_prompt_skill_id = row.AiPromptSkillId, name = row.Name, updated = true });
    }

    private async Task<SkillEntity?> ResolveAsync(JsonElement args, CancellationToken ct)
    {
        // Never a skill of someone else's owner-only hub integration (hidden is answered as missing), decided in the query
        // that loads it. Like the admin routes (ConnectionVisibilityFilters.NotHiddenFrom), a skill whose integration is
        // inactive or gone is still reached, to fix or remove it.
        var reachable = _db.AiPromptSkills.Where(s => s.IsActive).NotHiddenFrom(_db.Integrations, _user);
        if (Str(args, "skill_id")?.Trim() is { Length: > 0 } sid && Guid.TryParse(sid, out var id))
            return await reachable.FirstOrDefaultAsync(s => s.AiPromptSkillId == id, ct);
        if (Str(args, "name")?.Trim() is { Length: > 0 } name)
            return await reachable.FirstOrDefaultAsync(s => s.Name == name, ct);
        return null;
    }

    private static string? Str(JsonElement a, string k) =>
        a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? Int(JsonElement a, string k) =>
        a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    private static JsonElement Err(string message) => JsonSerializer.SerializeToElement(new { error = message });
}
