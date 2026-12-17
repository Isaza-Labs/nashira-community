using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using nashira_backend.Configuration;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Integration;

namespace nashira_backend.Tests.Security.Integrations;

// Hybrid P0: the private-network migration report (Integrations:PrivateNetworkMigration=report)
// classifies, and changes nothing; the flags default to today's behaviour; ownership columns are
// filled for new rows only, with owner_only only when Integrations:Hub is on.
public class PrivateNetworkMigrationReportTests
{
    private static AppDbContext NewDb(ConnectionOwnershipInterceptor? interceptor = null)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"pn-report-{Guid.NewGuid()}");
        if (interceptor is not null) options.AddInterceptors(interceptor);
        return new AppDbContext(options.Options);
    }

    private static AiApiSpec Spec(string api, bool allowPrivate, string? baseUrl, Guid? integrationId = null, bool explicitChoice = false) => new()
    {
        AiApiSpecId = Guid.NewGuid(), Api = api, Content = "openapi: 3.0.0", BaseUrl = baseUrl, IntegrationId = integrationId,
        AllowPrivateNetwork = allowPrivate, AllowPrivateNetworkExplicit = explicitChoice, IsActive = true,
    };

    private static async Task<(AppDbContext Db, Guid IntegrationId)> SeedAsync()
    {
        var db = NewDb();
        var integrationId = Guid.NewGuid();
        var deletedIntegrationId = Guid.NewGuid();
        db.Integrations.Add(new Integration { IntegrationId = deletedIntegrationId, Name = "old", Slug = "old", Type = "rest", AllowPrivateNetwork = false, IsActive = false });
        db.Integrations.Add(new Integration { IntegrationId = integrationId, Name = "netbox", Slug = "netbox", Type = "rest", AllowPrivateNetwork = true, IsActive = true });
        db.Integrations.Add(new Integration { IntegrationId = Guid.NewGuid(), Name = "public-api", Slug = "public-api", Type = "rest", AllowPrivateNetwork = false, IsActive = true });
        db.McpServers.Add(new McpServer { McpServerId = Guid.NewGuid(), Name = "onprem-mcp", Url = "https://mcp.example.test", AllowPrivateNetwork = true, IsActive = true });
        db.McpServers.Add(new McpServer { McpServerId = Guid.NewGuid(), Name = "deleted-mcp", Url = "https://mcp.example.test", AllowPrivateNetwork = true, IsActive = false });
        db.AiApiSpecs.AddRange(
            Spec("legacy", true, "https://${secret:vault:netbox:url}"),
            Spec("chosen", true, "https://api.example.test", explicitChoice: true),
            Spec("linked", true, null, integrationId),
            Spec("builtin", true, null),
            Spec("orphaned", true, null, Guid.NewGuid()),  // linked to an integration that no longer exists
            Spec("unlinked-by-delete", true, null, deletedIntegrationId),  // linked to a soft-deleted integration
            Spec("closed", false, "https://api.example.test", explicitChoice: true));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (db, integrationId);
    }

    [Fact]
    public async Task The_report_classifies_every_row_that_allows_private_networks()
    {
        var (db, _) = await SeedAsync();
        await using var _db = db;

        var rows = await new PrivateNetworkMigrationReport(db).BuildAsync(CancellationToken.None);

        var byName = rows.ToDictionary(r => r.Name, r => (r.Kind, r.Origin));
        Assert.Equal(("ai_api_spec", PrivateNetworkMigrationReport.OriginLegacyDefault), byName["legacy"]);
        Assert.Equal(("ai_api_spec", PrivateNetworkMigrationReport.OriginExplicit), byName["chosen"]);
        Assert.Equal(("ai_api_spec", PrivateNetworkMigrationReport.OriginInheritsIntegration), byName["linked"]);
        Assert.Equal(("ai_api_spec", PrivateNetworkMigrationReport.OriginSelfCall), byName["builtin"]);
        Assert.Equal(("ai_api_spec", PrivateNetworkMigrationReport.OriginSelfCall), byName["orphaned"]);
        Assert.Equal(("ai_api_spec", PrivateNetworkMigrationReport.OriginSelfCall), byName["unlinked-by-delete"]); // a soft-deleted link is no link
        Assert.Equal(("integration", PrivateNetworkMigrationReport.OriginExplicit), byName["netbox"]);
        Assert.Equal(("mcp_server", PrivateNetworkMigrationReport.OriginExplicit), byName["onprem-mcp"]);
        Assert.DoesNotContain("closed", byName.Keys);      // AllowPrivateNetwork=false
        Assert.DoesNotContain("public-api", byName.Keys);
        Assert.DoesNotContain("deleted-mcp", byName.Keys); // soft-deleted
    }

    // A spec is judged by the policy the executor applies to it, not by its own flag alone: an
    // inheriting spec follows its integration's flag, and a spec that calls this process is a self
    // call whatever its flag says (including one whose own URL has this process's origin).
    [Fact]
    public async Task Specs_are_reported_by_the_policy_the_executor_applies()
    {
        await using var db = NewDb();
        var privateIntegration = Guid.NewGuid();
        var publicIntegration = Guid.NewGuid();
        var selfIntegration = Guid.NewGuid();
        db.Integrations.Add(new Integration { IntegrationId = privateIntegration, Name = "onprem", Slug = "onprem", Type = "rest", AllowPrivateNetwork = true, IsActive = true });
        db.Integrations.Add(new Integration { IntegrationId = publicIntegration, Name = "saas", Slug = "saas", Type = "rest", AllowPrivateNetwork = false, IsActive = true });
        db.AiApiSpecs.AddRange(
            Spec("closed-flag-inherits-private", false, null, privateIntegration),
            Spec("open-flag-inherits-public", true, null, publicIntegration),
            Spec("closed-flag-builtin", false, null),
            Spec("closed-flag-own-self-origin", false, "http://NASHIRA.internal:8080/api"),
            Spec("open-flag-own-self-origin", true, "http://nashira.internal:8080"),
            Spec("closed-flag-own-url", false, "https://api.example.test"),
            Spec("inherits-self-origin", false, null, selfIntegration),
            Spec("inherits-self-origin-open-flag", true, null, selfIntegration));
        db.Integrations.Add(new Integration
        {
            IntegrationId = selfIntegration, Name = "self", Slug = "self", Type = "rest", AllowPrivateNetwork = false, IsActive = true,
            BaseUrl = "http://nashira.internal:8080/api",
        });
        await db.SaveChangesAsync();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection([new("Ai:SelfBaseUrl", "http://nashira.internal:8080")]).Build();

        var rows = await new PrivateNetworkMigrationReport(db, config).BuildAsync(CancellationToken.None);

        var byName = rows.ToDictionary(r => r.Name, r => r.Origin);
        Assert.Equal(PrivateNetworkMigrationReport.OriginInheritsIntegration, byName["closed-flag-inherits-private"]);
        Assert.DoesNotContain("open-flag-inherits-public", byName.Keys);
        Assert.Equal(PrivateNetworkMigrationReport.OriginSelfCall, byName["closed-flag-builtin"]);
        Assert.Equal(PrivateNetworkMigrationReport.OriginSelfCall, byName["closed-flag-own-self-origin"]);
        Assert.Equal(PrivateNetworkMigrationReport.OriginSelfCall, byName["open-flag-own-self-origin"]);
        Assert.DoesNotContain("closed-flag-own-url", byName.Keys);
        // Inherits an integration whose URL is this process's origin: the executor calls itself,
        // whatever the spec's or the integration's flag says.
        Assert.Equal(PrivateNetworkMigrationReport.OriginSelfCall, byName["inherits-self-origin"]);
        Assert.Equal(PrivateNetworkMigrationReport.OriginSelfCall, byName["inherits-self-origin-open-flag"]);
    }

    [Fact]
    public async Task The_report_changes_no_row_and_logs_no_url()
    {
        var (db, _) = await SeedAsync();
        await using var _db = db;
        var before = Snapshot(db);

        var rows = await new PrivateNetworkMigrationReport(db).BuildAsync(CancellationToken.None);
        var log = new ListLogger();
        PrivateNetworkMigrationReport.Log(log, rows);

        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Equal(before, Snapshot(db));
        Assert.Contains(log.Lines, l => l.Contains("mode=report") && l.Contains("no behaviour changed"));
        Assert.DoesNotContain(log.Lines, l => l.Contains("secret:") || l.Contains("https://"));
    }

    private static string Snapshot(AppDbContext db) => string.Join("|",
        db.AiApiSpecs.AsNoTracking().OrderBy(s => s.Api).Select(s => $"{s.Api}:{s.AllowPrivateNetwork}:{s.AllowPrivateNetworkExplicit}:{s.IsActive}").ToList()
            .Concat(db.Integrations.AsNoTracking().OrderBy(i => i.Name).Select(i => $"{i.Name}:{i.AllowPrivateNetwork}:{i.IsActive}").ToList())
            .Concat(db.McpServers.AsNoTracking().OrderBy(m => m.Name).Select(m => $"{m.Name}:{m.AllowPrivateNetwork}:{m.IsActive}").ToList()));

    // ── flags ──────────────────────────────────────────────────────────────

    [Fact]
    public void The_flags_default_to_todays_behaviour()
    {
        var options = IntegrationsOptions.FromConfiguration(new ConfigurationBuilder().Build());
        Assert.False(options.Hub);
        Assert.Equal("report", options.PrivateNetworkMigration);
        Assert.True(options.ReportEnabled);
        IntegrationsOptions.ValidateForBoot(options);
    }

    [Theory]
    [InlineData("report", true)]
    [InlineData("REPORT", true)]
    [InlineData("off", false)]
    public void Report_and_off_are_accepted(string mode, bool reports)
    {
        var options = new IntegrationsOptions { PrivateNetworkMigration = mode };
        IntegrationsOptions.ValidateForBoot(options);
        Assert.Equal(reports, options.ReportEnabled);
    }

    [Theory]
    [InlineData("enforce")]
    [InlineData("")]
    [InlineData("yes")]
    public void Any_other_migration_mode_refuses_to_boot(string mode)
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => IntegrationsOptions.ValidateForBoot(new IntegrationsOptions { PrivateNetworkMigration = mode }));
        Assert.Contains("Integrations:PrivateNetworkMigration", error.Message);
    }

    // Ownership defaults: see ConnectionOwnershipInterceptorTests.

    private sealed class ListLogger : ILogger
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }
}
