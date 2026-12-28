using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using nashira_backend.Configuration.Modules;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Skills;
using nashira_backend.Tests.Security.Integrations;

namespace nashira_backend.Tests;

// Built-in skill overrides on a real Postgres: the Phase27 migration applies (and goes down and up
// again), an edit and a reset round-trip, the name is unique in the database itself, two loaders on
// one database (two replicas) see each other's edits and resets on their next load, and concurrent
// first edits of one skill end as one row. Skipped unless NASHIRA_TEST_PG names a Postgres.
public sealed class BuiltinSkillOverridePostgresTests(PostgresDatabase pg) : IClassFixture<PostgresDatabase>, IDisposable
{
    private const string Phase26 = "20261209090000_Phase26_HybridP1ConnectionUniqueness";
    private const string Phase27 = "20261226120000_Phase27_BuiltinSkillOverrides";
    private const string BaseText = "You are Nashira (shipped base, postgres test).";
    private const string RaceShipped = "# Race\nShipped.";

    private readonly string _root = CreateSkills();

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private static string CreateSkills()
    {
        var root = Path.Combine(Path.GetTempPath(), $"nashira-pg-skills-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "Skills"));
        File.WriteAllText(Path.Combine(root, "Skills", "base.md"), BaseText);
        File.WriteAllText(Path.Combine(root, "Skills", "extra.md"), "# Extra\nShipped.");
        File.WriteAllText(Path.Combine(root, "Skills", "workflows.md"), "# Skill: workflows\nShipped.");
        // Only the concurrency tests touch these, so the static lock hook can filter on them.
        File.WriteAllText(Path.Combine(root, "Skills", "race-first.md"), RaceShipped);
        File.WriteAllText(Path.Combine(root, "Skills", "race-mixed.md"), RaceShipped);
        File.WriteAllText(Path.Combine(root, "Skills", "race-api.md"), RaceShipped);
        return root;
    }

    private SkillPromptLoader Loader()
    {
        var services = new ServiceCollection()
            .AddDbContext<AppDbContext>(o => o.UseNpgsql(pg.ConnectionString))
            .BuildServiceProvider();
        return new SkillPromptLoader(new FakeEnv(_root), services.GetRequiredService<IServiceScopeFactory>(),
            ModuleSelection.Parse(null), NullLogger<SkillPromptLoader>.Instance);
    }

    private async Task CleanAsync()
    {
        await using var db = pg.NewContext();
        await db.BuiltinSkillOverrides.ExecuteDeleteAsync();
    }

    [PostgresFact]
    public async Task Phase27_is_applied_creates_the_table_with_a_unique_name_and_goes_down_and_up_again()
    {
        await using var db = pg.NewContext();
        var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
        // Later migrations (Phase28 and on) may follow it.
        Assert.Contains(Phase27, applied);
        Assert.Contains(Phase26, applied);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.Equal("CREATE UNIQUE INDEX \"IX_builtin_skill_overrides_Name\" ON public.builtin_skill_overrides USING btree (\"Name\")",
            await IndexDefAsync("IX_builtin_skill_overrides_Name"));

        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Phase26);
        Assert.Equal(Phase26, (await db.Database.GetAppliedMigrationsAsync()).Last());
        Assert.False(await TableExistsAsync());

        await migrator.MigrateAsync();
        Assert.Contains(Phase27, await db.Database.GetAppliedMigrationsAsync());
        Assert.True(await TableExistsAsync());
        Assert.NotNull(await IndexDefAsync("IX_builtin_skill_overrides_Name"));
    }

    [PostgresFact]
    public async Task An_edit_round_trips_through_the_database_and_a_reset_removes_it()
    {
        await CleanAsync();
        var loader = Loader();
        var editor = Guid.NewGuid();

        Assert.True(await loader.SaveBuiltinAsync("base.md", "EDITED on postgres", editor, default));
        await using (var db = pg.NewContext())
        {
            var row = await db.BuiltinSkillOverrides.AsNoTracking().SingleAsync();
            Assert.Equal(("base.md", "EDITED on postgres", editor), (row.Name, row.Content, row.UpdatedBy));
            Assert.Equal(DateTimeKind.Utc, row.UpdatedAt.Kind);
        }
        Assert.StartsWith("EDITED on postgres", await loader.LoadAsync("(tools)", default));
        var listed = (await loader.ListBuiltinsAsync(default)).Single(b => b.Name == "base.md");
        Assert.True(listed.Overridden);

        Assert.True(await loader.SaveBuiltinAsync("base.md", "EDITED twice", default));
        await using (var db = pg.NewContext())
            Assert.Equal("EDITED twice", (await db.BuiltinSkillOverrides.AsNoTracking().SingleAsync()).Content);

        Assert.Equal(BuiltinSkillReset.Reset, await loader.ResetBuiltinAsync("base.md", default));
        await using (var db = pg.NewContext())
            Assert.Equal(0, await db.BuiltinSkillOverrides.CountAsync());
        Assert.StartsWith(BaseText, await loader.LoadAsync("(tools)", default));
        Assert.Equal(BuiltinSkillReset.NoOverride, await loader.ResetBuiltinAsync("base.md", default));
    }

    [PostgresFact]
    public async Task The_database_refuses_a_second_row_for_the_same_skill()
    {
        await CleanAsync();
        await using var db = pg.NewContext();
        db.BuiltinSkillOverrides.Add(Row("base.md"));
        await db.SaveChangesAsync();

        await using var other = pg.NewContext();
        other.BuiltinSkillOverrides.Add(Row("base.md"));
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => other.SaveChangesAsync());
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(ex.InnerException).SqlState);

        // A different name is a different skill.
        await using var third = pg.NewContext();
        third.BuiltinSkillOverrides.Add(Row("extra.md"));
        await third.SaveChangesAsync();
    }

    // Two loaders, each with its own service provider and cache, on one database: replicas. No
    // write here calls Invalidate (it is the API's write path, ApplyBuiltinChangeAsync and a commit,
    // or plain SQL), so the process-wide cache version does not move and only the override stamp
    // read on each load can carry an edit or a reset to the other replica.
    [PostgresFact]
    public async Task Two_replicas_see_each_others_edits_and_resets_on_the_next_load()
    {
        await CleanAsync();
        var a = Loader();
        var b = Loader();
        Assert.StartsWith(BaseText, await a.LoadAsync("(tools)", default));
        Assert.StartsWith(BaseText, await b.LoadAsync("(tools)", default));

        await ChangeAsync(a, "base.md", "EDITED by A", Guid.NewGuid());
        Assert.StartsWith("EDITED by A", await b.LoadAsync("(tools)", default));

        await ChangeAsync(b, "base.md", "EDITED by B", Guid.NewGuid());
        Assert.StartsWith("EDITED by B", await a.LoadAsync("(tools)", default));

        // Changed in place by plain SQL, with no loader involved at all.
        await using (var db = pg.NewContext())
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE builtin_skill_overrides SET \"Content\" = 'EDITED by SQL', \"Revision\" = gen_random_uuid() WHERE \"Name\" = 'base.md'");
        Assert.StartsWith("EDITED by SQL", await a.LoadAsync("(tools)", default));
        Assert.StartsWith("EDITED by SQL", await b.LoadAsync("(tools)", default));

        await ChangeAsync(a, "workflows.md", "TOPIC by A", Guid.NewGuid());
        Assert.Equal("TOPIC by A", (await b.LoadTopicsAsync(default)).Single(t => t.Name == "workflows.md").Content);

        Assert.False((await ChangeAsync(b, "base.md", null, Guid.NewGuid())).After.Overridden);
        Assert.StartsWith(BaseText, await a.LoadAsync("(tools)", default));
        await using (var db = pg.NewContext())
            await db.Database.ExecuteSqlRawAsync("DELETE FROM builtin_skill_overrides WHERE \"Name\" = 'workflows.md'");
        Assert.Equal("# Skill: workflows\nShipped.", (await b.LoadTopicsAsync(default)).Single(t => t.Name == "workflows.md").Content);
    }

    // Two replicas (two loaders, two connections) change one skill at the same moment: both are
    // held at the point just before the skill's lock until both have arrived, then released
    // together. Both see no row at that point; without the lock both would read "no edit" and
    // insert. With it, they run one after the other: both succeed, one row remains, and the
    // second writer's "before" is exactly what the first one wrote.
    [PostgresFact]
    public async Task Concurrent_first_edits_from_two_replicas_are_serialized_and_each_sees_the_other()
    {
        var a = Loader();
        var b = Loader();
        for (var round = 0; round < 5; round++)
        {
            await CleanAsync();
            var (first, second) = await RaceAsync("race-first.md",
                () => ChangeAsync(a, "race-first.md", $"A{round}", Guid.NewGuid()),
                () => ChangeAsync(b, "race-first.md", $"B{round}", Guid.NewGuid()));

            Assert.True(first.Changed && second.Changed);
            Assert.Equal((RaceShipped, false), (first.Before.Content, first.Before.Overridden));
            Assert.True(second.Before.Overridden);
            Assert.Equal(first.After.Content, second.Before.Content);
            await using var db = pg.NewContext();
            var row = await db.BuiltinSkillOverrides.AsNoTracking().SingleAsync();
            Assert.Equal(second.After.Content, row.Content);
        }
        await CleanAsync();
    }

    // An existing edit (C0 by E0) and two concurrent writers: A writes the same content it found
    // (C0) as a different editor, B writes C1. Whatever the order, the row is entirely the last
    // writer's: its content, its editor, its time, a fresh revision. A partial UPDATE (only the
    // columns that changed from what one writer loaded) could pair B's content with A's editor
    // and revision; the single upsert that writes every column cannot.
    [PostgresFact]
    public async Task Concurrent_updates_never_mix_one_writers_content_with_another_writers_editor_or_revision()
    {
        var a = Loader();
        var b = Loader();
        for (var round = 0; round < 5; round++)
        {
            await CleanAsync();
            var e0 = Guid.NewGuid();
            Assert.True(await a.SaveBuiltinAsync("race-mixed.md", "C0", e0, default));
            Guid initialRevision;
            await using (var db = pg.NewContext())
                initialRevision = (await db.BuiltinSkillOverrides.AsNoTracking().SingleAsync()).Revision;

            var ea = Guid.NewGuid();
            var eb = Guid.NewGuid();
            var (first, second) = await RaceAsync("race-mixed.md",
                () => ChangeAsync(a, "race-mixed.md", "C0", ea),
                () => ChangeAsync(b, "race-mixed.md", "C1", eb));
            Assert.Equal(first.After.Content, second.Before.Content);

            await using (var db = pg.NewContext())
            {
                var row = await db.BuiltinSkillOverrides.AsNoTracking().SingleAsync();
                var lastEditor = second.After.Content == "C0" ? ea : eb;
                Assert.Equal((second.After.Content, (Guid?)lastEditor), (row.Content, row.UpdatedBy));
                Assert.NotEqual(initialRevision, row.Revision);
                Assert.True(Math.Abs((row.UpdatedAt - second.After.UpdatedAt!.Value).TotalMilliseconds) < 1,
                    "the row's time is the last writer's");
            }
        }
        await CleanAsync();
    }

    // Through the controller with the real AuditLogger on Postgres: the upsert runs as SQL inside
    // the audit logger's transaction, so it commits with its audit row; when the commit fails
    // (the save of the audit row throws), the already-executed upsert is rolled back with it.
    [PostgresFact]
    public async Task An_api_edit_commits_with_its_audit_row_and_a_failed_commit_rolls_the_upsert_back()
    {
        await CleanAsync();
        var marker = $"API EDIT {Guid.NewGuid():N}";
        var user = new HardeningTestUser();

        await using (var db = pg.NewContext())
        {
            var controller = Controller(db, user);
            await controller.UpdateBuiltin("race-api.md", new Data.DTos.Skill.UpdateBuiltinSkill { Content = marker }, default);
        }
        await using (var db = pg.NewContext())
        {
            var row = await db.BuiltinSkillOverrides.AsNoTracking().SingleAsync();
            Assert.Equal((marker, (Guid?)user.UserId), (row.Content, row.UpdatedBy));
            var audit = await db.AuditEvents.AsNoTracking()
                .SingleAsync(e => e.EntityType == "builtin_skill" && e.AfterJson!.Contains(marker));
            Assert.Equal("update", audit.Action);
            Assert.Contains(RaceShipped.Replace("\n", "\\n"), audit.BeforeJson);
        }

        var failed = $"NEVER COMMITTED {Guid.NewGuid():N}";
        await using (var db = pg.NewContext(new FailingSaves()))
        {
            var controller = Controller(db, user);
            await Assert.ThrowsAsync<DbUpdateException>(() => controller.UpdateBuiltin("race-api.md",
                new Data.DTos.Skill.UpdateBuiltinSkill { Content = failed }, default));
            await Assert.ThrowsAsync<DbUpdateException>(() => controller.ResetBuiltin("race-api.md", default));
        }
        await using (var db = pg.NewContext())
        {
            Assert.Equal(marker, (await db.BuiltinSkillOverrides.AsNoTracking().SingleAsync()).Content);
            Assert.False(await db.AuditEvents.AnyAsync(e => e.AfterJson!.Contains(failed)));
            Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.EntityType == "builtin_skill" && e.AfterJson!.Contains(marker)));
        }
        await CleanAsync();
    }

    // Runs both changes, holding each just before the skill's lock until both are there, and
    // returns them in the order they took the lock (the second one's "before" is the first
    // one's "after").
    private static async Task<(BuiltinSkillChange First, BuiltinSkillChange Second)> RaceAsync(
        string skill, Func<Task<BuiltinSkillChange>> one, Func<Task<BuiltinSkillChange>> two)
    {
        var arrived = 0;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SkillPromptLoader.BeforeChangeLockForTests = async name =>
        {
            if (name != skill) return;
            if (Interlocked.Increment(ref arrived) == 2) both.SetResult();
            await both.Task.WaitAsync(TimeSpan.FromSeconds(20));
        };
        try
        {
            var results = await Task.WhenAll(one(), two()).WaitAsync(TimeSpan.FromSeconds(60));
            Assert.Equal(2, arrived);
            // Exactly one of them read what the other wrote (content AND its stored time).
            var oneThenTwo = Follows(results[1], results[0]);
            var twoThenOne = Follows(results[0], results[1]);
            Assert.True(oneThenTwo ^ twoThenOne, "the two changes were not serialized");
            return oneThenTwo ? (results[0], results[1]) : (results[1], results[0]);
        }
        finally
        {
            SkillPromptLoader.BeforeChangeLockForTests = null;
        }
    }

    private static bool Follows(BuiltinSkillChange later, BuiltinSkillChange earlier) =>
        later.Before.Overridden && later.Before.Content == earlier.After.Content
        && later.Before.UpdatedAt is { } read && earlier.After.UpdatedAt is { } written
        && Math.Abs((read - written).TotalMilliseconds) < 1;

    // One replica's change in its own transaction, as the API does it (minus the audit row).
    private async Task<BuiltinSkillChange> ChangeAsync(SkillPromptLoader loader, string name, string? content, Guid editor)
    {
        await Task.Yield();
        await using var db = pg.NewContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var change = await loader.ApplyBuiltinChangeAsync(db, name, content, editor, default)
            ?? throw new InvalidOperationException($"{name} did not resolve");
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return change;
    }

    private Controllers.AiPromptSkillController Controller(AppDbContext db, HardeningTestUser user) =>
        new(db, user, new nashira_backend.Services.Ai.Loader.TemplateSecurityValidator(), new NoRecorder(), Loader(),
            new nashira_backend.Services.Audit.AuditLogger(db, user, new Microsoft.AspNetCore.Http.HttpContextAccessor(),
                NullLogger<nashira_backend.Services.Audit.AuditLogger>.Instance));

    private sealed class NoRecorder : nashira_backend.Services.Ai.Loader.IValidationRecorder
    {
        public Task RecordAsync(string kind, string targetName, nashira_backend.Services.Ai.Loader.TemplateValidationResult result,
            CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FailingSaves : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            throw new DbUpdateException("injected save failure");
    }

    private static BuiltinSkillOverride Row(string name) => new()
    {
        BuiltinSkillOverrideId = Guid.NewGuid(), Name = name, Content = "x", Revision = Guid.NewGuid(),
        CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
    };

    private async Task<bool> TableExistsAsync()
    {
        await using var conn = new NpgsqlConnection(pg.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT to_regclass('public.builtin_skill_overrides') IS NOT NULL", conn);
        return (bool)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task<string?> IndexDefAsync(string name)
    {
        await using var conn = new NpgsqlConnection(pg.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT indexdef FROM pg_indexes WHERE indexname = @n", conn);
        cmd.Parameters.AddWithValue("n", name);
        return (string?)await cmd.ExecuteScalarAsync();
    }

    private sealed class FakeEnv(string root) : IWebHostEnvironment
    {
        public string ContentRootPath { get; set; } = root;
        public string WebRootPath { get; set; } = root;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ApplicationName { get; set; } = "tests";
        public string EnvironmentName { get; set; } = "Testing";
    }
}
