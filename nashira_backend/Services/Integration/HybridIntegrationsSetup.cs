using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using nashira_backend.Configuration;
using nashira_backend.Data.Db;

namespace nashira_backend.Services.Integration;

// The Hybrid integrations wiring Program.cs runs, in one place so tests exercise exactly what
// production runs. Inline in Program.cs, the registration and the boot report were reached by no
// test.
public static class HybridIntegrationsSetup
{
    /// <summary>
    /// Reads and validates the Integrations section (refusing to boot on a bad value), and registers
    /// the options, the ownership interceptor and the private-network report.
    /// </summary>
    public static IntegrationsOptions AddHybridIntegrations(this IServiceCollection services, IConfiguration configuration)
    {
        var options = IntegrationsOptions.FromConfiguration(configuration);
        IntegrationsOptions.ValidateForBoot(options);
        services.AddSingleton(options);
        services.AddSingleton<ConnectionOwnershipInterceptor>();
        services.AddScoped<IPrivateNetworkMigrationReport, PrivateNetworkMigrationReport>();
        // The policy enforcement point for calls on hub connections (P1). Registered here, with the
        // rest of the hub wiring, so the tests that call this method see exactly what production runs.
        services.AddScoped<nashira_backend.Services.Ai.Enforcement.IToolCallGate, nashira_backend.Services.Ai.Enforcement.ToolCallGate>();
        // Exact-call approvals (mint, decide, consume) and the clock their expiry is read from.
        services.AddScoped<nashira_backend.Services.Ai.Enforcement.CallApprovalService>();
        services.TryAddSingleton(TimeProvider.System);
        return options;
    }

    /// <summary>The application DbContext on PostgreSQL, with the ownership interceptor attached.</summary>
    public static IServiceCollection AddAppDbContextWithOwnership(this IServiceCollection services, string? connectionString)
        => services.AddDbContext<AppDbContext>((sp, options) => options
            .UseNpgsql(connectionString)
            .AddInterceptors(sp.GetRequiredService<ConnectionOwnershipInterceptor>()));

    /// <summary>
    /// Integrations:PrivateNetworkMigration=report, run after migrations: lists the rows that reach
    /// private networks and where that came from. Read-only. With "off" it does nothing. A failure to
    /// report logs a warning (the exception type only) and never stops startup.
    /// </summary>
    public static async Task RunPrivateNetworkReportAsync(
        IServiceProvider services, IntegrationsOptions options, ILogger logger, CancellationToken ct = default)
    {
        if (!options.ReportEnabled) return;
        try
        {
            using var scope = services.CreateScope();
            var rows = await scope.ServiceProvider.GetRequiredService<IPrivateNetworkMigrationReport>().BuildAsync(ct);
            PrivateNetworkMigrationReport.Log(logger, rows);
        }
        catch (Exception ex)
        {
            logger.LogWarning("integrations.private_network_report.failed error={Error}", ex.GetType().Name);
        }
    }
}
