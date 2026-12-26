using nashira_backend.Data.Db;

namespace nashira_backend.Services.Ai.Skills;

// A built-in file skill from the Skills/*.md catalog (Name = path relative to
// Skills/, forward slashes). Content is what the prompt uses: an admin's stored edit
// when Overridden (UpdatedAt is then when it was stored), the shipped file otherwise.
public sealed record BuiltinSkill(string Name, string Content, bool Overridden = false, DateTime? UpdatedAt = null);

// A built-in skill edit or reset as applied inside the caller's transaction: what the skill
// served before it and what it serves after. Changed is false for a reset with nothing to remove.
public sealed record BuiltinSkillChange(BuiltinSkill Before, BuiltinSkill After, bool Changed);

// What a reset of a built-in skill did.
public enum BuiltinSkillReset
{
    // The name is not an available shipped skill (unknown, traversal, Skills/vendors,
    // or its capability is disabled).
    NotFound,
    // A stored edit was deleted; the shipped content is served again.
    Reset,
    // There was no stored edit: the shipped content was already being served.
    NoOverride,
}

// Builds the agent system prompt from the built-in Skills/*.md catalog plus the
// uploaded AiPromptSkill rows, injecting the live tool list and current date.
public interface ISkillPromptLoader
{
    // The every-turn prompt. Topic skills (TopicSkillCatalog) are not in it; they
    // come from LoadTopicsAsync.
    Task<string> LoadAsync(string toolList, CancellationToken ct);

    // The built-in skills that are loaded on demand, in prompt order. Empty by
    // default so a loader that knows nothing about topics keeps every skill in the
    // prompt.
    Task<IReadOnlyList<TopicSkill>> LoadTopicsAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<TopicSkill>>([]);

    // Lists the built-in file skills that prefix the prompt (base.md first,
    // matching prompt order). They ship with the backend image; an admin's edit, when
    // there is one, replaces a file's content here and in the prompt.
    Task<IReadOnlyList<BuiltinSkill>> ListBuiltinsAsync(CancellationToken ct);

    // One built-in skill by name, under its canonical name, or null when the name is
    // not an available shipped skill.
    async Task<BuiltinSkill?> GetBuiltinAsync(string name, CancellationToken ct) =>
        (await ListBuiltinsAsync(ct)).FirstOrDefault(b => b.Name == name);

    // Stores an edit of an EXISTING built-in skill (in the database; the shipped file
    // is never written). Returns false when the name does not resolve to an available
    // .md file inside the Skills directory (traversal attempts included). Throws when
    // the edit cannot be stored. Takes effect on the next prompt load.
    Task<bool> SaveBuiltinAsync(string name, string content, CancellationToken ct);

    // The same, recording who made the edit.
    Task<bool> SaveBuiltinAsync(string name, string content, Guid? editedBy, CancellationToken ct) =>
        SaveBuiltinAsync(name, content, ct);

    // Deletes the stored edit of a built-in skill so the shipped content is served
    // again. NotFound for a name SaveBuiltinAsync would refuse. A loader that stores
    // no edits has nothing to reset.
    Task<BuiltinSkillReset> ResetBuiltinAsync(string name, CancellationToken ct) =>
        Task.FromResult(BuiltinSkillReset.NotFound);

    // Applies an edit (content not null) or a reset (content null) to `db` inside the
    // caller's transaction, returning the before and after it read and wrote there; the
    // caller saves and commits (with its audit row) and then calls BuiltinChangeCommitted. Null when
    // the name is not an available shipped skill. A loader that stores no edits refuses
    // every name.
    Task<BuiltinSkillChange?> ApplyBuiltinChangeAsync(
        AppDbContext db, string name, string? content, Guid? editedBy, CancellationToken ct) =>
        Task.FromResult<BuiltinSkillChange?>(null);

    // Drops the cached prompt after skills change (hot-reload).
    void Invalidate();

    // Called with a change from ApplyBuiltinChangeAsync once the caller has committed it, and
    // only then: a change that was rolled back is never reported as made. Drops the cached
    // prompt when something changed.
    void BuiltinChangeCommitted(BuiltinSkillChange change)
    {
        if (change.Changed) Invalidate();
    }
}
