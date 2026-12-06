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
        db.Integrations.Add(new Integration { IntegrationId = integrationId, Name = "netbox", Slug = "netbox", Type = "rest", AllowPrivateNetwork = true, IsActive = true });
        db.Integrations.Add(new Integration { IntegrationId = Guid.NewGuid(), Name = "public-api", Slug = "public-api", Type = "rest", AllowPrivateNetwork = false, IsActive = true });
        db.McpServers.Add(new McpServer { McpServerId = Guid.NewGuid(), Name = "onprem-mcp", Url = "https://mcp.example.test", AllowPrivateNetwork = true, IsActive = true });
        db.McpServers.Add(new McpServer { McpServerId = Guid.NewGuid(), Name = "deleted-mcp", Url = "https://mcp.example.test", AllowPrivateNetwork = true, IsActive = false });
        db.AiApiSpecs.AddRange(
            Spec("legacy", true, "https://${secret:vault:netbox:url}"),
            Spec("chosen", true, "https://api.example.test", explicitChoice: true),
            Spec("linked", true, null, integrationId),
            Spec("builtin", true, null),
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
        Assert.Equal(("integration", PrivateNetworkMigrationReport.OriginExplicit), byName["netbox"]);
        Assert.Equal(("mcp_server", PrivateNetworkMigrationReport.OriginExplicit), byName["onprem-mcp"]);
        Assert.DoesNotContain("closed", byName.Keys);      // AllowPrivateNetwork=false
        Assert.DoesNotContain("public-api", byName.Keys);
        Assert.DoesNotContain("deleted-mcp", byName.Keys); // soft-deleted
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

    // ── ownership defaults ─────────────────────────────────────────────────

    [Theory]
    [InlineData(false, ConnectionVisibility.Shared)]
    [InlineData(true, ConnectionVisibility.OwnerOnly)]
    public async Task New_rows_get_their_owner_and_hub_dependent_visibility(bool hub, string visibility)
    {
        var creator = Guid.NewGuid();
        await using var db = NewDb(new ConnectionOwnershipInterceptor(new IntegrationsOptions { Hub = hub }));
        db.McpServers.Add(new McpServer { McpServerId = Guid.NewGuid(), Name = "m", Url = "https://m.test", CreatedBy = creator, IsActive = true });
        db.Integrations.Add(new Integration { IntegrationId = Guid.NewGuid(), Name = "i", Slug = "i", Type = "rest", CreatedBy = creator, IsActive = true });
        db.AiApiSpecs.Add(new AiApiSpec { AiApiSpecId = Guid.NewGuid(), Api = "s", Content = "x", CreatedBy = null, IsActive = true });
        await db.SaveChangesAsync();

        var m = await db.McpServers.SingleAsync();
        var i = await db.Integrations.SingleAsync();
        var s = await db.AiApiSpecs.SingleAsync();
        Assert.Equal((creator, visibility, ConnectionTrustState.Custom), (m.OwnerUserId!.Value, m.Visibility, m.TrustState));
        Assert.Equal((creator, visibility), (i.OwnerUserId!.Value, i.Visibility));
        Assert.Null(s.OwnerUserId);                    // null CreatedBy stays null
        Assert.Equal(visibility, s.Visibility);
    }

    [Fact]
    public async Task Existing_rows_are_never_changed_by_the_interceptor()
    {
        var id = Guid.NewGuid();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"pn-existing-{id}");
        await using (var db = new AppDbContext(options.Options))
        {
            db.McpServers.Add(new McpServer { McpServerId = id, Name = "m", Url = "https://m.test", IsActive = true });
            await db.SaveChangesAsync();
        }
        options.AddInterceptors(new ConnectionOwnershipInterceptor(new IntegrationsOptions { Hub = true }));
        await using (var db = new AppDbContext(options.Options))
        {
            var row = await db.McpServers.SingleAsync();
            row.Name = "renamed";
            await db.SaveChangesAsync();
            Assert.Equal(ConnectionVisibility.Shared, (await db.McpServers.AsNoTracking().SingleAsync()).Visibility);
        }
    }

    private sealed class ListLogger : ILogger
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }
}
