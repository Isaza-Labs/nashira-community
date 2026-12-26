namespace nashira_backend.Data.Models;

// An administrator's edit of a shipped built-in skill (Skills/*.md). The shipped file is
// never written: SkillPromptLoader serves this content in its place while the row exists,
// and deleting the row (DELETE /api/skills/builtin/{name}) puts the shipped content back.
// Kept in the database so an edit survives a redeploy, is seen by every replica, and the
// backend can run with a read-only root filesystem.
//
// Not a BaseModel: there is no soft delete. A reset removes the row, so at most one row
// per skill exists and Name can be plainly unique.
public class BuiltinSkillOverride
{
    public Guid BuiltinSkillOverrideId { get; set; }

    // The skill's name as ListBuiltinsAsync returns it: the path relative to Skills/,
    // forward slashes (e.g. "base.md"). Unique.
    public string Name { get; set; } = string.Empty;

    public string Content { get; set; } = string.Empty;

    // A fresh value on every write. The prompt cache keys on the set of (Name, Revision)
    // pairs, so any edit or reset, from any replica, changes the key whatever the clocks say.
    public Guid Revision { get; set; }

    // UserId of the admin who last wrote this row. Null when no signed-in user did.
    public Guid? UpdatedBy { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
