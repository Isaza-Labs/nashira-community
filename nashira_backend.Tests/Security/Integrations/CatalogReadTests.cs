using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using nashira_backend.Configuration.Modules;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Skills;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Ai.Tools.Handlers;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;

namespace nashira_backend.Tests.Security.Integrations;

// The spec list and the skill catalog decide who may see a row in the query that reads it, before any
// protected column (a spec's content or auth configuration, a skill's content) is selected: a hidden row
// is never read, not merely left out of the answer. Shown twice: no hidden entity is materialized (in
// memory), and the SQL the relational provider generates selects the protected columns only under the
// caller's visibility predicate (Npgsql, with the connection and the reader stubbed: no server).
public class CatalogReadTests
{
    private static readonly Guid VisibleSpec = new("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid SharedSpec = new("00000000-0000-0000-0000-0000000000a2");
    private static readonly Guid HiddenSpec = new("00000000-0000-0000-0000-0000000000a3");
    private static readonly Guid GoneSpec = new("00000000-0000-0000-0000-0000000000a4");
    private static readonly Guid SharedHub = new("00000000-0000-0000-0000-0000000000b2");
    private static readonly Guid HiddenHub = new("00000000-0000-0000-0000-0000000000b3");
    private static readonly Guid GoneHub = new("00000000-0000-0000-0000-0000000000b4");
    private static readonly Guid LegacyOld = new("00000000-0000-0000-0000-0000000000b5");

    private sealed class NoOperations : IApiSpecIndex
    {
        public Task EnsureLoadedAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ReloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<ApiOperation> All() => [];
        public IReadOnlyList<ApiOperation> Search(string keyword, string? api = null, string? method = null) => [];
        public ApiOperation? GetByOperationId(string operationId) => null;
    }

    private static IntegrationEntity Hub(Guid id, string name, string visibility, bool active = true) => new()
    {
        IntegrationId = id, Name = name, Slug = name, Type = "generic", BaseUrl = "https://" + name + ".example.test", IsActive = active, Enabled = true,
        Origin = ConnectionOrigin.Hub, OwnerUserId = Guid.NewGuid(), Visibility = visibility, AuthConfig = """{"token":"integration-secret"}""",
    };

    private static AiApiSpec Spec(Guid id, string api, Guid? integration) => new()
    {
        AiApiSpecId = id, Api = api, Content = "openapi: 3.0.0 # content-of-" + api, OperationCount = 1, IntegrationId = integration,
        BaseUrl = "https://" + api + ".example.test", AuthType = "bearer", AuthConfig = """{"token":"spec-secret-""" + api + "\"}", IsActive = true,
    };

    // An unbound spec, one of a shared hub integration, one of someone else's owner-only integration, one of a deleted integration.
    private static void Seed(AppDbContext db)
    {
        db.Integrations.AddRange(Hub(SharedHub, "shared", ConnectionVisibility.Shared), Hub(HiddenHub, "hidden", ConnectionVisibility.OwnerOnly),
            Hub(GoneHub, "gone", ConnectionVisibility.Shared, active: false));
        db.AiApiSpecs.AddRange(Spec(VisibleSpec, "visible-api", null), Spec(SharedSpec, "shared-api", SharedHub),
            Spec(HiddenSpec, "hidden-api", HiddenHub), Spec(GoneSpec, "gone-api", GoneHub));
    }

    [Fact]
    public async Task The_spec_list_never_reads_a_hidden_spec_and_lists_the_visible_ones_as_before()
    {
        var seen = MaterializedIds.Record();
        var (db, _) = SetWatchDb.Create();
        await using var _db = db;
        Seed(db);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        seen.Clear();

        var result = await new ListSpecsHandler(db, Kit.NewUser("operator"), ModuleSelection.Parse(null), new NoOperations())
            .ExecuteAsync(JsonSerializer.SerializeToElement(new { }), default);

        var specs = result.GetProperty("specs").EnumerateArray().ToList();
        Assert.Equal(["shared-api", "visible-api"], specs.Select(s => s.GetProperty("api").GetString()));
        Assert.Equal(2, result.GetProperty("count").GetInt32());
        var shared = specs[0];
        Assert.Equal(SharedSpec, shared.GetProperty("ai_api_spec_id").GetGuid());
        Assert.Equal("https://shared-api.example.test", shared.GetProperty("base_url").GetString());
        Assert.Equal("bearer", shared.GetProperty("auth_type").GetString());
        Assert.True(shared.GetProperty("verify_ssl").GetBoolean());
        Assert.DoesNotContain("secret", result.GetRawText());
        Assert.DoesNotContain("content-of", result.GetRawText());
        // Never read: not the hidden one, not the one whose integration is gone.
        Assert.DoesNotContain(HiddenSpec, seen);
        Assert.DoesNotContain(GoneSpec, seen);
    }

    [Fact]
    public async Task The_skill_catalog_never_reads_a_hidden_skill_and_lists_the_others_as_before()
    {
        var (db, _) = SetWatchDb.Create();
        await using var _db = db;
        Seed(db);
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = LegacyOld, Name = "legacy-old", Slug = "legacy-old", Type = "generic", IsActive = false, Enabled = true,
        });
        foreach (var (name, integration) in new[] { ("shared-skill", SharedHub), ("hidden-skill", HiddenHub), ("gone-skill", GoneHub), ("legacy-old-skill", LegacyOld) })
            db.AiPromptSkills.Add(new AiPromptSkill { AiPromptSkillId = Guid.NewGuid(), Name = name, Content = "# " + name + "\nbody-of-" + name, IntegrationId = integration, IsActive = true });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var skills = await new ScopedSkillCatalog(db, new NoOperations(), Kit.NewUser("operator")).ListAsync(default);

        // As before: the shared hub integration's skill, named; a deleted legacy integration's skill loads for everyone.
        Assert.Equal(["legacy-old-skill", "shared-skill"], skills.Select(s => s.Name));
        Assert.True(skills[0].AlwaysLoaded);
        Assert.Equal("shared", skills[1].IntegrationName);
        Assert.False(skills[1].AlwaysLoaded);
    }

    // ── the SQL, on the relational provider ────────────────────────────────

    // No server: the connection is never opened, and every command is recorded and answered with no rows.
    private sealed class Stub : DbConnectionInterceptor
    {
        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result) =>
            InterceptionResult.Suppress();
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) => ValueTask.FromResult(InterceptionResult.Suppress());
        public override InterceptionResult ConnectionClosing(DbConnection connection, ConnectionEventData eventData, InterceptionResult result) =>
            InterceptionResult.Suppress();
        public override ValueTask<InterceptionResult> ConnectionClosingAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result) =>
            ValueTask.FromResult(InterceptionResult.Suppress());
    }

    internal sealed class Commands : DbCommandInterceptor
    {
        public List<string> Text { get; } = [];
        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Text.Add(command.CommandText);
            return InterceptionResult<DbDataReader>.SuppressWithResult(new DataTable().CreateDataReader());
        }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Text.Add(command.CommandText);
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(new DataTable().CreateDataReader()));
        }
    }

    private static AppDbContext Relational(Commands commands) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=stub.invalid;Database=stub").AddInterceptors(new Stub(), commands).Options);

    // The command that reads from this table and selects this column, and whether it also carries the
    // caller's visibility predicate over integrations (their owner and visibility columns).
    private static void ProtectedOnlyUnderVisibility(IReadOnlyList<string> commands, string table, string column)
    {
        var reading = commands.Where(c => c.Contains($"FROM {table} ", StringComparison.Ordinal) || c.Contains($"FROM {table}\n", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(reading);
        foreach (var sql in reading.Where(c => c.Contains($".\"{column}\"", StringComparison.Ordinal)))
        {
            Assert.Contains("integrations", sql);
            Assert.Contains("\"OwnerUserId\"", sql);
            Assert.Contains("\"Visibility\"", sql);
        }
    }

    [Fact]
    public async Task The_spec_list_selects_metadata_only_and_decides_visibility_in_the_same_query()
    {
        var commands = new Commands();
        await using var db = Relational(commands);

        await new ListSpecsHandler(db, Kit.NewUser("operator"), ModuleSelection.Parse(null), new NoOperations())
            .ExecuteAsync(JsonSerializer.SerializeToElement(new { }), default);

        var list = Assert.Single(commands.Text, c => c.Contains("FROM ai_api_specs", StringComparison.Ordinal));
        Assert.DoesNotContain(".\"Content\"", list);
        Assert.DoesNotContain(".\"AuthConfig\"", list);
        Assert.Contains("integrations", list);
        Assert.Contains("\"OwnerUserId\"", list);
        Assert.Contains("\"Visibility\"", list);
    }

    [Fact]
    public async Task The_skill_catalog_selects_skill_content_only_under_the_callers_visibility()
    {
        var commands = new Commands();
        await using var db = Relational(commands);

        await new ScopedSkillCatalog(db, new NoOperations(), Kit.NewUser("operator")).ListAsync(default);

        var content = Assert.Single(commands.Text, c => c.Contains("FROM ai_prompt_skills", StringComparison.Ordinal) && c.Contains(".\"Content\"", StringComparison.Ordinal));
        ProtectedOnlyUnderVisibility([content], "ai_prompt_skills", "Content");
        Assert.Contains("integrations", content);
    }
}
