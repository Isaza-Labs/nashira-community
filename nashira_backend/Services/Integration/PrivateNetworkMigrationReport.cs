using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;

namespace nashira_backend.Services.Integration;

// Integrations:PrivateNetworkMigration = "report" (the default).
//
// Lists the live rows that may reach private networks (AllowPrivateNetwork = true) and says
// where that came from. It only reads: no row, flag or behaviour changes. The point is to let
// an operator review what a later "enforce" step would affect before any such step exists.
//
// Origins:
//   explicit           - someone chose true: any mcp_server or integration (their default is
//                        false), or a spec whose AllowPrivateNetworkExplicit is set.
//   legacy_default     - a spec that took the historical default of true and was never set
//                        explicitly since that is recorded (rows that predate the recording
//                        land here even if an admin chose true back then).
//   inherits_integration - a spec with no base URL of its own, linked to an integration: the
//                        executor uses the integration's policy, the spec's flag is unused.
//   self_call          - a built-in spec (no base URL, no live integration; a link to a
//                        soft-deleted integration counts as none, as in the executor): it calls
//                        this backend through the self-call transport, so the flag is unused.
//
// Nothing secret is reported: no URLs (a base URL may carry a ${secret:...} reference),
// no auth configuration, only kind, id, name and origin.
public sealed record PrivateNetworkReportRow(string Kind, Guid Id, string Name, string Origin);

public interface IPrivateNetworkMigrationReport
{
    Task<IReadOnlyList<PrivateNetworkReportRow>> BuildAsync(CancellationToken ct);
}

public sealed class PrivateNetworkMigrationReport : IPrivateNetworkMigrationReport
{
    public const string OriginExplicit = "explicit";
    public const string OriginLegacyDefault = "legacy_default";
    public const string OriginInheritsIntegration = "inherits_integration";
    public const string OriginSelfCall = "self_call";

    private readonly AppDbContext _db;

    public PrivateNetworkMigrationReport(AppDbContext db) => _db = db;

    public async Task<IReadOnlyList<PrivateNetworkReportRow>> BuildAsync(CancellationToken ct)
    {
        var rows = new List<PrivateNetworkReportRow>();

        var servers = await _db.McpServers.AsNoTracking()
            .Where(s => s.IsActive && s.AllowPrivateNetwork)
            .Select(s => new { s.McpServerId, s.Name })
            .ToListAsync(ct);
        rows.AddRange(servers.Select(s => new PrivateNetworkReportRow("mcp_server", s.McpServerId, s.Name, OriginExplicit)));

        var integrations = await _db.Integrations.AsNoTracking()
            .Where(i => i.IsActive && i.AllowPrivateNetwork)
            .Select(i => new { i.IntegrationId, i.Name })
            .ToListAsync(ct);
        rows.AddRange(integrations.Select(i =>
            new PrivateNetworkReportRow("integration", i.IntegrationId, i.Name, OriginExplicit)));

        var specs = await _db.AiApiSpecs.AsNoTracking()
            .Where(s => s.IsActive && s.AllowPrivateNetwork)
            .Select(s => new { s.AiApiSpecId, s.Api, s.BaseUrl, s.IntegrationId, s.AllowPrivateNetworkExplicit })
            .ToListAsync(ct);
        // As RestOperationExecutor resolves it: a link to an integration that is soft-deleted is no
        // link (the executor finds no active integration and falls back to the self URL).
        var activeIntegrations = (await _db.Integrations.AsNoTracking()
            .Where(i => i.IsActive).Select(i => i.IntegrationId).ToListAsync(ct)).ToHashSet();
        foreach (var s in specs)
        {
            var ownUrl = !string.IsNullOrWhiteSpace(s.BaseUrl);
            var linked = s.IntegrationId is { } id && activeIntegrations.Contains(id);
            var origin = !ownUrl && !linked ? OriginSelfCall
                : !ownUrl ? OriginInheritsIntegration
                : s.AllowPrivateNetworkExplicit ? OriginExplicit
                : OriginLegacyDefault;
            rows.Add(new PrivateNetworkReportRow("ai_api_spec", s.AiApiSpecId, s.Api, origin));
        }

        return rows
            .OrderBy(r => r.Kind, StringComparer.Ordinal)
            .ThenBy(r => r.Name, StringComparer.Ordinal)
            .ToList();
    }

    // The boot log line(s). One summary line, then one line per row, all at Information.
    public static void Log(ILogger logger, IReadOnlyList<PrivateNetworkReportRow> rows)
    {
        logger.LogInformation(
            "integrations.private_network_report mode=report total={Total} explicit={Explicit} " +
            "legacy_default={Legacy} inherits_integration={Inherits} self_call={Self} (no behaviour changed)",
            rows.Count,
            rows.Count(r => r.Origin == OriginExplicit),
            rows.Count(r => r.Origin == OriginLegacyDefault),
            rows.Count(r => r.Origin == OriginInheritsIntegration),
            rows.Count(r => r.Origin == OriginSelfCall));
        foreach (var r in rows)
            logger.LogInformation(
                "integrations.private_network_report.row kind={Kind} id={Id} name={Name} origin={Origin}",
                r.Kind, r.Id, r.Name, r.Origin);
    }
}
