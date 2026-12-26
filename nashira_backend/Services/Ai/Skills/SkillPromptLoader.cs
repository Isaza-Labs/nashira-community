using System.Collections.Concurrent;
using System.Text;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Configuration.Modules;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using Npgsql;
using NpgsqlTypes;
using nashira_backend.Services.Ai.Seed;

namespace nashira_backend.Services.Ai.Skills;

// Concatenates the built-in Skills/*.md files (base.md first) with the tenant's
// GLOBAL AiPromptSkill rows (IntegrationId null, ordered by priority), substitutes
// {tool_list} / {current_date}, and caches the result. The cache key is the files'
// max mtime, a version counter bumped on skill changes, and the override stamp (below),
// so uploads and built-in edits hot-reload.
//
// Built-in edits are rows in builtin_skill_overrides, never writes to Skills/: the
// directory is read-only as far as this class is concerned (the backend runs with a
// read-only root filesystem). A row is served in place of its shipped file while it
// exists; a reset deletes it. The override stamp is every row's (Name, Revision), read
// on each load: one small indexed query, and the price of an edit made on another
// replica showing up on the very next load here rather than whenever this process
// happens to restart. When that read fails the load fails (and is not cached): an
// admin's edit may be the thing keeping a rule out of the prompt, and quietly serving
// the shipped text instead would undo it without anyone being told.
//
// Rows tied to an integration are not here: ScopedSkillCatalog indexes them and the
// runner loads their text only when that integration is in play. Concatenating them
// all meant every integration's rules rode in every turn about anything else. The
// built-in domain skills listed in TopicSkillCatalog get the same treatment:
// LoadTopicsAsync hands them to the runner instead.
//
// Shipped skills of a disabled capability are left out of both the prompt and the
// listing (ModuleContentCatalog): the agent is told what it can do, and a page of rules
// about devices it cannot reach is an invitation to try. Rows an operator wrote are
// never filtered — those are theirs, and nothing here classifies them.
public sealed class SkillPromptLoader : ISkillPromptLoader
{
    private const string Fallback =
        "You are Nashira, a network automation assistant operated by natural language. " +
        "Answer concisely and act via the available tools when they help. Keep IDs verbatim.\n\n" +
        "Tools:\n{tool_list}\n\nToday: {current_date}";

    // Subdirectory of Skills/ that holds seed data rather than prompt text.
    private const string DataDir = "vendors";

    // The error code a turn or a tool call answers with when the stored edits of the built-in
    // skills could not be read. The message that goes with it is fixed and names nothing of the
    // database. Final: running the call again with other arguments cannot fix it.
    public const string UnavailableCode = "skills_unavailable";

    private static long _version;

    private readonly string _skillsDir;
    private readonly IServiceScopeFactory _scopes;
    private readonly ModuleSelection _modules;
    private readonly ILogger<SkillPromptLoader> _logger;
    private CacheEntry? _cache;

    private sealed record CacheEntry(
        long Version, DateTime FileStamp, string OverrideStamp, string Text, IReadOnlyList<TopicSkill> Topics);

    private sealed record Override(string Name, string Content, Guid Revision, DateTime UpdatedAt);

    // File names compare the way the filesystem does: a Linux path is case-sensitive.
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    public SkillPromptLoader(
        IWebHostEnvironment env, IServiceScopeFactory scopes, ModuleSelection modules,
        ILogger<SkillPromptLoader> logger)
    {
        _skillsDir = Path.Combine(env.ContentRootPath, "Skills");
        _scopes = scopes;
        _modules = modules;
        _logger = logger;
    }

    public async Task<string> LoadAsync(string toolList, CancellationToken ct)
    {
        var raw = (await LoadCacheAsync(ct)).Text;
        return raw
            .Replace("{tool_list}", toolList)
            .Replace("{current_date}", DateTime.UtcNow.ToString("yyyy-MM-dd"));
    }

    // The built-in skills listed in TopicSkillCatalog, left out of LoadAsync's text.
    // Same cache and the same module filter, so a skill of a disabled capability is
    // not a topic either.
    public async Task<IReadOnlyList<TopicSkill>> LoadTopicsAsync(CancellationToken ct)
        => (await LoadCacheAsync(ct)).Topics;

    public void Invalidate() => Interlocked.Increment(ref _version);

    // After the caller's commit, never before: a change that was rolled back is not logged.
    public void BuiltinChangeCommitted(BuiltinSkillChange change)
    {
        if (!change.Changed) return;
        if (change.After.Overridden)
            _logger.LogInformation("ai.skills.builtin_saved file={File} bytes={Bytes}", change.After.Name, change.After.Content.Length);
        else
            _logger.LogInformation("ai.skills.builtin_reset file={File}", change.After.Name);
        Invalidate();
    }

    // Each shipped skill with what the prompt actually uses: the stored edit when there
    // is one, the shipped file otherwise. Throws when the edits cannot be read, rather
    // than presenting shipped text as the current content.
    public async Task<IReadOnlyList<BuiltinSkill>> ListBuiltinsAsync(CancellationToken ct)
    {
        var (files, _) = FileSkills();
        var overrides = await ReadOverridesAsync(ct);
        var result = new List<BuiltinSkill>(files.Count);
        foreach (var f in files)
        {
            var name = RelativeName(f);
            if (overrides.TryGetValue(name, out var o))
            {
                result.Add(new BuiltinSkill(name, o.Content, Overridden: true, UpdatedAt: o.UpdatedAt));
                continue;
            }
            try
            {
                result.Add(new BuiltinSkill(name, await File.ReadAllTextAsync(f, ct)));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "ai.skills.file_read_failed file={File}", f);
            }
        }
        return result;
    }

    public async Task<BuiltinSkill?> GetBuiltinAsync(string name, CancellationToken ct)
    {
        var canonical = ResolveBuiltin(name, out var file);
        if (canonical is null) return null;
        var overrides = await ReadOverridesAsync(ct, canonical);
        if (overrides.TryGetValue(canonical, out var o))
            return new BuiltinSkill(canonical, o.Content, Overridden: true, UpdatedAt: o.UpdatedAt);
        return new BuiltinSkill(canonical, await File.ReadAllTextAsync(file!, ct));
    }

    public Task<bool> SaveBuiltinAsync(string name, string content, CancellationToken ct)
        => SaveBuiltinAsync(name, content, null, ct);

    // Stores the edit in the database in a transaction of its own (no audit row: the
    // controller goes through ApplyBuiltinChangeAsync and the audit logger instead). The
    // shipped file is not touched. False when the name is not an available shipped skill.
    // A database failure throws: an edit that was not stored is never reported as saved.
    public async Task<bool> SaveBuiltinAsync(string name, string content, Guid? editedBy, CancellationToken ct)
        => await RunChangeAsync(name, content, editedBy, ct) is not null;

    // Puts the shipped content back by deleting the stored edit. The file is not touched.
    public async Task<BuiltinSkillReset> ResetBuiltinAsync(string name, CancellationToken ct)
        => await RunChangeAsync(name, null, null, ct) switch
        {
            null => BuiltinSkillReset.NotFound,
            { Changed: false } => BuiltinSkillReset.NoOverride,
            _ => BuiltinSkillReset.Reset,
        };

    private async Task<BuiltinSkillChange?> RunChangeAsync(string name, string? content, Guid? editedBy, CancellationToken ct)
    {
        if (ResolveBuiltin(name, out _) is null) return null;
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        var change = await ApplyBuiltinChangeAsync(db, name, content, editedBy, ct);
        if (change is null) return null;
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        BuiltinChangeCommitted(change);
        return change;
    }

    // Tests only (null in production): awaited with the canonical name just before a change
    // takes the skill's lock, so a test can line two writers up at the same point.
    internal static Func<string, Task>? BeforeChangeLockForTests;

    // Applies an edit (content not null) or a reset (content null) to `db`, inside the
    // caller's transaction; the caller saves and commits, with its audit row when it has
    // one, so the change and its record land together or not at all. Before and After are
    // read and computed inside that transaction:
    //   - On PostgreSQL every change of one skill first takes a transaction-scoped advisory
    //     lock on its name, so changes of the same skill from any replica run one after the
    //     other and "before" is exactly what this change replaces (no misattribution).
    //   - The edit is one INSERT ... ON CONFLICT DO UPDATE that writes every mutable column
    //     (content, revision, editor, time) whatever was there, so a row can never pair one
    //     writer's content with another writer's revision or editor; a reset is one DELETE.
    //   - Other providers (the in-memory one in tests) write every column of the tracked row.
    // Null when the name is not an available shipped skill. Logging the change and dropping
    // the cache are the caller's, after the commit (BuiltinChangeCommitted).
    public async Task<BuiltinSkillChange?> ApplyBuiltinChangeAsync(
        AppDbContext db, string name, string? content, Guid? editedBy, CancellationToken ct)
    {
        var canonical = ResolveBuiltin(name, out var file);
        if (canonical is null) return null;
        var npgsql = db.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true;
        if (db.Database.IsRelational() && db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("a built-in skill change must run inside the caller's transaction");

        if (BeforeChangeLockForTests is { } hook) await hook(canonical);
        if (npgsql)
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))",
                [new NpgsqlParameter("key", NpgsqlDbType.Text) { Value = "nashira.builtin_skill:" + canonical }], ct);

        var existing = await db.BuiltinSkillOverrides.AsNoTracking()
            .Where(o => o.Name == canonical)
            .Select(o => new Override(o.Name, o.Content, o.Revision, o.UpdatedAt))
            .FirstOrDefaultAsync(ct);
        string? shipped = null;
        async Task<string> Shipped() => shipped ??= await File.ReadAllTextAsync(file!, ct);
        var before = existing is not null
            ? new BuiltinSkill(canonical, existing.Content, Overridden: true, UpdatedAt: existing.UpdatedAt)
            : new BuiltinSkill(canonical, await Shipped());

        if (content is null)
        {
            if (existing is null) return new BuiltinSkillChange(before, before, Changed: false);
            if (npgsql)
                await db.Database.ExecuteSqlRawAsync("DELETE FROM builtin_skill_overrides WHERE \"Name\" = @name",
                    [new NpgsqlParameter("name", NpgsqlDbType.Text) { Value = canonical }], ct);
            else
                db.BuiltinSkillOverrides.Remove(await db.BuiltinSkillOverrides.FirstAsync(o => o.Name == canonical, ct));
            return new BuiltinSkillChange(before, new BuiltinSkill(canonical, await Shipped()), Changed: true);
        }

        var now = DateTime.UtcNow;
        var revision = Guid.NewGuid();
        if (npgsql)
        {
            await db.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO builtin_skill_overrides
                    ("BuiltinSkillOverrideId", "Name", "Content", "Revision", "UpdatedBy", "CreatedAt", "UpdatedAt")
                VALUES (@id, @name, @content, @revision, @editor, @now, @now)
                ON CONFLICT ("Name") DO UPDATE SET
                    "Content" = EXCLUDED."Content", "Revision" = EXCLUDED."Revision",
                    "UpdatedBy" = EXCLUDED."UpdatedBy", "UpdatedAt" = EXCLUDED."UpdatedAt"
                """,
                [
                    new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = Guid.NewGuid() },
                    new NpgsqlParameter("name", NpgsqlDbType.Text) { Value = canonical },
                    new NpgsqlParameter("content", NpgsqlDbType.Text) { Value = content },
                    new NpgsqlParameter("revision", NpgsqlDbType.Uuid) { Value = revision },
                    new NpgsqlParameter("editor", NpgsqlDbType.Uuid) { Value = (object?)editedBy ?? DBNull.Value },
                    new NpgsqlParameter("now", NpgsqlDbType.TimestampTz) { Value = now },
                ], ct);
        }
        else
        {
            var row = await db.BuiltinSkillOverrides.FirstOrDefaultAsync(o => o.Name == canonical, ct);
            if (row is null)
            {
                row = new BuiltinSkillOverride { BuiltinSkillOverrideId = Guid.NewGuid(), Name = canonical, CreatedAt = now };
                db.BuiltinSkillOverrides.Add(row);
            }
            else
            {
                // Every column is written, not only the ones that differ from what was loaded.
                db.Entry(row).State = EntityState.Modified;
            }
            row.Content = content;
            row.Revision = revision;
            row.UpdatedBy = editedBy;
            row.UpdatedAt = now;
        }
        return new BuiltinSkillChange(before, new BuiltinSkill(canonical, content, Overridden: true, UpdatedAt: now), Changed: true);
    }

    // Maps a builtin name (relative path, forward slashes) to the canonical name of a
    // shipped skill, the key its override is stored under. Null unless it lands INSIDE
    // the Skills dir, ends in .md, is not under Skills/vendors, and is one of the files
    // the listing offers (so it exists and its capability is enabled). The API can only
    // edit shipped skills, never name anything else.
    private string? ResolveBuiltin(string name, out string? file)
    {
        file = null;
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (!ModuleContentCatalog.IsSkillAvailable(name, _modules)) return null;
        try
        {
            var root = Path.GetFullPath(_skillsDir);
            var full = Path.GetFullPath(Path.Combine(root, name));
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
            if (!full.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) return null;
            // Nothing under Skills/vendors is a skill, so nothing there is editable as
            // one: the listing hides it and this keeps the API from reaching it by name.
            if (IsData(full)) return null;
            // One of the enumerated files, compared by full path: "./git.md" or
            // "x/../git.md" resolve to git.md's key and pass its module check, not a
            // spelling of their own.
            var (files, _) = FileSkills();
            file = files.FirstOrDefault(f => string.Equals(Path.GetFullPath(f), full, PathComparison));
            return file is null ? null : RelativeName(file);
        }
        catch (Exception)
        {
            return null;
        }
    }

    // Every stored edit (or the one for `only`), by name. Logged and rethrown on failure:
    // callers fail rather than serve the shipped text in place of an edit.
    private async Task<Dictionary<string, Override>> ReadOverridesAsync(CancellationToken ct, string? only = null)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var q = db.BuiltinSkillOverrides.AsNoTracking();
            if (only is not null) q = q.Where(o => o.Name == only);
            var rows = await q
                .Select(o => new Override(o.Name, o.Content, o.Revision, o.UpdatedAt))
                .ToListAsync(ct);
            return rows.ToDictionary(o => o.Name, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "ai.skills.override_read_failed");
            throw;
        }
    }

    // The (Name, Revision) of every stored edit, in name order: changes on every edit or
    // reset, from any replica.
    private async Task<string> ReadOverrideStampAsync(CancellationToken ct)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rows = await db.BuiltinSkillOverrides.AsNoTracking()
                .Select(o => new { o.Name, o.Revision })
                .ToListAsync(ct);
            return Stamp(rows.Select(r => (r.Name, r.Revision)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "ai.skills.override_read_failed");
            throw;
        }
    }

    private static string Stamp(IEnumerable<(string Name, Guid Revision)> rows) =>
        string.Join("|", rows.OrderBy(r => r.Name, StringComparer.Ordinal).Select(r => $"{r.Name}={r.Revision:N}"));

    private async Task<CacheEntry> LoadCacheAsync(CancellationToken ct)
    {
        var (files, fileStamp) = FileSkills();
        var version = Interlocked.Read(ref _version);
        var overrideStamp = await ReadOverrideStampAsync(ct);
        if (_cache is { } cached && cached.Version == version && cached.FileStamp == fileStamp
            && cached.OverrideStamp == overrideStamp)
            return cached;

        // Read again with the content, and key the entry on what was read: an edit landing
        // between the two reads then costs one more rebuild, never a stale entry.
        var overrides = await ReadOverridesAsync(ct);
        overrideStamp = Stamp(overrides.Values.Select(o => (o.Name, o.Revision)));

        var sb = new StringBuilder();
        var topics = new List<TopicSkill>();
        // A build that lost a file or the uploaded rows is served (logged) but not cached,
        // so the next load tries again instead of serving the gap until something changes.
        var complete = true;
        foreach (var f in files)
        {
            try
            {
                var name = RelativeName(f);
                var content = overrides.TryGetValue(name, out var o)
                    ? o.Content
                    : await File.ReadAllTextAsync(f, ct);
                if (TopicSkillCatalog.From(name, content) is { } topic)
                {
                    topics.Add(topic);
                    continue;
                }
                sb.AppendLine(content);
                sb.AppendLine("\n---\n");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "ai.skills.file_read_failed file={File}", f);
                complete = false;
            }
        }

        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var dbSkills = await db.AiPromptSkills.AsNoTracking()
                .Where(s => s.IsActive && s.IntegrationId == null)
                .OrderBy(s => s.Priority).ThenBy(s => s.Name)
                .Select(s => s.Content)
                .ToListAsync(ct);
            foreach (var content in dbSkills)
            {
                sb.AppendLine(content);
                sb.AppendLine("\n---\n");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "ai.skills.db_read_failed");
            complete = false;
        }

        var text = sb.Length == 0 ? Fallback : sb.ToString();
        var entry = new CacheEntry(version, fileStamp, overrideStamp, text, topics);
        if (CacheStageForTests is { } hook) await hook("built");
        // Published for the next load, but this load returns what IT built: another load
        // that started earlier (before an edit) may overwrite the field in between, and
        // returning the field would hand this request that older entry. A stale entry left
        // in the field is harmless: the next load compares stamps and rebuilds.
        if (complete) _cache = entry;
        if (CacheStageForTests is { } after) await after("published");
        _logger.LogInformation(
            "ai.skills.loaded prompt_chars={PromptChars} topic_skills={TopicCount} topic_chars={TopicChars} cached={Cached}",
            text.Length, topics.Count, topics.Sum(t => t.Content.Length), complete);
        return entry;
    }

    // Tests only (null in production): awaited with "built" just before a rebuilt entry is
    // published and with "published" just after, so a test can interleave two rebuilds.
    internal Func<string, Task>? CacheStageForTests { get; set; }

    private (List<string> Files, DateTime Stamp) FileSkills()
    {
        try
        {
            if (!Directory.Exists(_skillsDir)) return ([], DateTime.MinValue);
            var files = RegularMarkdownFiles(_skillsDir)
                .Where(f => !IsData(f))
                .Where(f => ModuleContentCatalog.IsSkillAvailable(RelativeName(f), _modules))
                .OrderBy(f => Path.GetFileName(f).Equals("base.md", StringComparison.OrdinalIgnoreCase) ? "" : Path.GetFileName(f))
                .ToList();
            var stamp = files.Count == 0 ? DateTime.MinValue : files.Max(File.GetLastWriteTimeUtc);
            return (files, stamp);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ai.skills.enumerate_failed dir={Dir}", _skillsDir);
            return ([], DateTime.MinValue);
        }
    }

    // Every *.md under `dir`, recursively, that is a regular file reached only through real
    // directories. A symbolic link (to a file or a directory) is never followed: a mounted
    // Skills tree could otherwise offer Skills/vendors content, a disabled capability's
    // skill or anything outside the tree under an allowed alias, and an edit would then be
    // stored for that alias. The Skills directory itself may be a link or a mount.
    private static IEnumerable<string> RegularMarkdownFiles(string dir)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = 0 };
        foreach (var file in Directory.EnumerateFiles(dir, "*.md", options).Order(StringComparer.Ordinal))
            if (!IsLink(new FileInfo(file))) yield return file;
        foreach (var sub in Directory.EnumerateDirectories(dir, "*", options).Order(StringComparer.Ordinal))
        {
            if (IsLink(new DirectoryInfo(sub))) continue;
            foreach (var file in RegularMarkdownFiles(sub)) yield return file;
        }
    }

    private static bool IsLink(FileSystemInfo entry) =>
        entry.LinkTarget is not null || entry.Attributes.HasFlag(FileAttributes.ReparsePoint);

    // The name a shipped skill is known by: its path relative to Skills/, forward
    // slashes — the same one ListBuiltinsAsync returns and the catalog is keyed on.
    private string RelativeName(string file) =>
        Path.GetRelativePath(_skillsDir, file).Replace('\\', '/');

    // Skills/vendors holds seed data for VendorCommandSeeder, not prompt text. Its
    // README documents that schema for whoever adds a platform, and the enumeration
    // above is recursive — without this the README would land in every system prompt
    // and show up in Admin → Skills as an editable built-in.
    private bool IsData(string file)
    {
        var relative = Path.GetRelativePath(_skillsDir, file);
        return relative.StartsWith(DataDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || relative.StartsWith(DataDir + '/', StringComparison.OrdinalIgnoreCase);
    }
}
