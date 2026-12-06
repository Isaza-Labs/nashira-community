using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Configuration.Modules;
using nashira_backend.Controllers;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos.AiApiSpec;
using nashira_backend.Data.DTos.Integration;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Loader;
using nashira_backend.Services.Ai.Skills;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Integration;

namespace nashira_backend.Tests.Security.Integrations;

// Hybrid P0, fix round 1 (brief item 6, Codex should-fix 3, Gemini SF-6.5): the writes that record
// whether a spec's AllowPrivateNetwork was chosen explicitly, through the real controller and the
// real catalog, with the persisted state and the resulting migration-report classification.
// Removing any one of the writes makes one of these fail.
public class PrivateNetworkExplicitRecordingTests
{
    private const string Spec = """
        openapi: 3.1.0
        info: { title: Test, version: "1.0" }
        paths:
          /widgets:
            get:
              operationId: test_listWidgets
              summary: List widgets
        """;

    private static AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"explicit-{Guid.NewGuid()}").Options);

    private static AiApiSpecController Controller(AppDbContext db) => new(
        db, new NoIndex(), new HardeningTestUser(), new TemplateSecurityValidator(), new NoRecorder(), new NoAudit(),
        ModuleSelection.Parse(null));

    private static IntegrationCatalog Catalog(AppDbContext db) => new(
        db, new HardeningTestUser(), new NoIndex(), new NoLoader(),
        new IntegrationActionSync(db, NullLogger<IntegrationActionSync>.Instance),
        new TemplateSecurityValidator(), new NoRecorder(), NullLogger<IntegrationCatalog>.Instance);

    private static async Task<string?> OriginOf(AppDbContext db, string api)
    {
        var rows = await new PrivateNetworkMigrationReport(db).BuildAsync(CancellationToken.None);
        return rows.SingleOrDefault(r => r.Kind == "ai_api_spec" && r.Name == api)?.Origin;
    }

    private static Task<AiApiSpec> Load(AppDbContext db, string api) =>
        db.AiApiSpecs.AsNoTracking().SingleAsync(s => s.Api == api && s.IsActive);

    // ── AiApiSpecController create ─────────────────────────────────────────

    [Theory]
    [InlineData(null, true, false, PrivateNetworkMigrationReport.OriginLegacyDefault)] // omitted: legacy default
    [InlineData(true, true, true, PrivateNetworkMigrationReport.OriginExplicit)]
    [InlineData(false, false, true, null)]                                             // false: not in the report
    public async Task Create_records_whether_the_field_was_sent(bool? sent, bool allowPrivate, bool isExplicit, string? origin)
    {
        await using var db = NewDb();

        var result = await Controller(db).Post(new CreateAiApiSpec
        {
            Api = "widgets", Content = Spec, BaseUrl = "https://api.example.test", AllowPrivateNetwork = sent,
        }, CancellationToken.None);

        Assert.IsType<CreatedAtActionResult>(result.Result);
        var row = await Load(db, "widgets");
        Assert.Equal((allowPrivate, isExplicit), (row.AllowPrivateNetwork, row.AllowPrivateNetworkExplicit));
        Assert.Equal(origin, await OriginOf(db, "widgets"));
    }

    // ── AiApiSpecController update ─────────────────────────────────────────

    [Theory]
    [InlineData(null, true, false, PrivateNetworkMigrationReport.OriginLegacyDefault)] // omitted: nothing recorded
    [InlineData(true, true, true, PrivateNetworkMigrationReport.OriginExplicit)]      // same value, now a choice
    [InlineData(false, false, true, null)]
    public async Task Update_records_an_explicit_choice_only_when_the_field_is_sent(
        bool? sent, bool allowPrivate, bool isExplicit, string? origin)
    {
        await using var db = NewDb();
        await Controller(db).Post(new CreateAiApiSpec { Api = "widgets", Content = Spec, BaseUrl = "https://api.example.test" }, CancellationToken.None);
        var id = (await Load(db, "widgets")).AiApiSpecId;
        db.ChangeTracker.Clear();

        await Controller(db).Update(id, new UpdateAiApiSpec { AllowPrivateNetwork = sent, VerifySsl = true }, CancellationToken.None);

        var row = await Load(db, "widgets");
        Assert.Equal((allowPrivate, isExplicit), (row.AllowPrivateNetwork, row.AllowPrivateNetworkExplicit));
        Assert.Equal(origin, await OriginOf(db, "widgets"));
    }

    // ── IntegrationCatalog adoption and re-upload ──────────────────────────

    [Fact]
    public async Task Adoption_resets_the_explicit_flag_and_the_spec_inherits_the_integration()
    {
        await using var db = NewDb();
        await Controller(db).Post(new CreateAiApiSpec
        {
            Api = "widgets", Content = Spec, BaseUrl = "https://api.example.test", AllowPrivateNetwork = false,
        }, CancellationToken.None);
        var integrationId = await AddIntegration(db);
        db.ChangeTracker.Clear();

        await Catalog(db).AttachSpecAsync(integrationId, new AttachSpecRequest { Api = "widgets", Content = Spec, Adopt = true }, CancellationToken.None);

        var row = await Load(db, "widgets");
        Assert.Equal(integrationId, row.IntegrationId);
        Assert.Null(row.BaseUrl);
        Assert.True(row.AllowPrivateNetwork);           // reset to the default the integration overrides
        Assert.False(row.AllowPrivateNetworkExplicit);  // ...and recorded as not chosen
        Assert.Equal(PrivateNetworkMigrationReport.OriginInheritsIntegration, await OriginOf(db, "widgets"));
    }

    [Fact]
    public async Task A_new_spec_attached_to_an_integration_is_not_explicit()
    {
        await using var db = NewDb();
        var integrationId = await AddIntegration(db);

        await Catalog(db).AttachSpecAsync(integrationId, new AttachSpecRequest { Api = "widgets", Content = Spec }, CancellationToken.None);

        var row = await Load(db, "widgets");
        Assert.False(row.AllowPrivateNetworkExplicit);
        Assert.Equal(PrivateNetworkMigrationReport.OriginInheritsIntegration, await OriginOf(db, "widgets"));
    }

    // A re-upload onto a spec the integration already owns changes no connection setting, so an
    // explicit choice made on that spec (a deliberate override with its own base URL) is preserved.
    [Fact]
    public async Task A_re_upload_without_an_ownership_change_preserves_an_explicit_choice()
    {
        await using var db = NewDb();
        var integrationId = await AddIntegration(db);
        await Catalog(db).AttachSpecAsync(integrationId, new AttachSpecRequest { Api = "widgets", Content = Spec }, CancellationToken.None);
        var id = (await Load(db, "widgets")).AiApiSpecId;
        db.ChangeTracker.Clear();
        await Controller(db).Update(id, new UpdateAiApiSpec { BaseUrl = "https://override.example.test", AllowPrivateNetwork = true }, CancellationToken.None);
        db.ChangeTracker.Clear();

        await Catalog(db).AttachSpecAsync(integrationId, new AttachSpecRequest { Api = "widgets", Content = Spec + "\n" }, CancellationToken.None);

        var row = await Load(db, "widgets");
        Assert.Equal("https://override.example.test", row.BaseUrl);
        Assert.True(row.AllowPrivateNetworkExplicit);
        Assert.Equal(PrivateNetworkMigrationReport.OriginExplicit, await OriginOf(db, "widgets"));
    }

    private static async Task<Guid> AddIntegration(AppDbContext db)
    {
        var id = Guid.NewGuid();
        db.Integrations.Add(new Integration
        {
            IntegrationId = id, Name = "NetBox", Slug = "netbox", Type = "netbox", BaseUrl = "https://netbox.example.test",
            // Private, so a spec that inherits from it reaches private networks and is in the report.
            AllowPrivateNetwork = true, IsActive = true, Enabled = true,
        });
        await db.SaveChangesAsync();
        return id;
    }

    private sealed class NoIndex : IApiSpecIndex
    {
        public Task EnsureLoadedAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ReloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<ApiOperation> All() => [];
        public IReadOnlyList<ApiOperation> Search(string keyword, string? api = null, string? method = null) => [];
        public ApiOperation? GetByOperationId(string operationId) => null;
    }

    private sealed class NoLoader : ISkillPromptLoader
    {
        public Task<string> LoadAsync(string toolList, CancellationToken ct) => Task.FromResult(string.Empty);
        public Task<IReadOnlyList<BuiltinSkill>> ListBuiltinsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<BuiltinSkill>>([]);
        public Task<bool> SaveBuiltinAsync(string name, string content, CancellationToken ct) => Task.FromResult(true);
        public void Invalidate() { }
    }

    private sealed class NoRecorder : IValidationRecorder
    {
        public Task RecordAsync(string kind, string targetName, TemplateValidationResult result, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NoAudit : IAuditLogger
    {
        public Task LogAsync(string entityType, Guid? entityId, string action, object? before = null, object? after = null, CancellationToken ct = default)
            => Task.CompletedTask;
    }
}
