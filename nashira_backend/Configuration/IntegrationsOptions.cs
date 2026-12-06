namespace nashira_backend.Configuration;

// Feature flags for the Hybrid integrations work. Section "Integrations".
//
// Hub (default false): the Hybrid integrations hub. In P0 it only changes the default
// visibility of NEW mcp_servers / integrations / ai_api_specs rows to owner_only; nothing
// enforces visibility yet. Off means exactly today's behaviour.
//
// PrivateNetworkMigration (default "report"): what to do about rows that allow private
// networks. "report" logs, at boot, which rows have AllowPrivateNetwork=true and whether
// that was chosen explicitly or inherited from the legacy default, and changes nothing.
// "off" skips the report. Any other value (including "enforce", which a later phase adds)
// refuses to start, so asking for enforcement never silently gets less.
public sealed class IntegrationsOptions
{
    public const string SectionName = "Integrations";

    public const string MigrationReport = "report";
    public const string MigrationOff = "off";

    public bool Hub { get; set; }
    public string PrivateNetworkMigration { get; set; } = MigrationReport;

    public static IntegrationsOptions FromConfiguration(IConfiguration configuration)
        => configuration.GetSection(SectionName).Get<IntegrationsOptions>() ?? new IntegrationsOptions();

    public static void ValidateForBoot(IntegrationsOptions options)
    {
        var mode = (options.PrivateNetworkMigration ?? "").Trim().ToLowerInvariant();
        if (mode is MigrationReport or MigrationOff) return;
        throw new InvalidOperationException(
            $"{SectionName}:PrivateNetworkMigration must be \"{MigrationReport}\" or \"{MigrationOff}\" in this " +
            "release. Enforcement is not implemented yet; refusing to start rather than run without it.");
    }

    public bool ReportEnabled =>
        string.Equals((PrivateNetworkMigration ?? "").Trim(), MigrationReport, StringComparison.OrdinalIgnoreCase);
}
