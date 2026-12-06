using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using nashira_backend.Data.Db;
using nashira_backend.Services.Ai.RestExecutor;

namespace nashira_backend.Services.Integration;

// Integrations:PrivateNetworkMigration = "report" (the default).
//
// Lists the live rows that may reach private networks under the policy that applies to them
// (for an API spec, the one RestOperationExecutor would apply) and says where that came from. It only reads: no row, flag or behaviour changes. The point is to let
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
    private readonly string _selfBaseUrl;

    // The self URL is resolved the way RestOperationExecutor resolves it, so a spec whose own URL is
    // this process's origin is reported as the self call it is.
    public PrivateNetworkMigrationReport(AppDbContext db, IConfiguration? config = null)
    {
        _db = db;
        _selfBaseUrl = RestOperationExecutor.ResolveSelfBaseUrl(config ?? new ConfigurationBuilder().Build());
    }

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

        // Every active spec, judged by the policy RestOperationExecutor would apply to it (not by the
        // spec's own flag alone):
        // - no URL of its own and no active integration: the executor calls this process (self_call),
        //   and so does an own URL with this process's origin; the flag plays no part, so it is listed;
        // - no URL of its own and an active integration: the integration's URL and flag apply
        //   (inherits_integration), listed when the integration allows private networks; when the
        //   integration's URL has this process's origin, the executor makes a self call (self_call);
        // - its own URL: its own flag applies, listed when it allows private networks.
        // A link to a soft-deleted integration is no link (the executor finds no active integration).
        var specs = await _db.AiApiSpecs.AsNoTracking()
            .Where(s => s.IsActive)
            .Select(s => new { s.AiApiSpecId, s.Api, s.BaseUrl, s.IntegrationId, s.AllowPrivateNetwork, s.AllowPrivateNetworkExplicit })
            .ToListAsync(ct);
        var activeIntegrations = await _db.Integrations.AsNoTracking()
            .Where(i => i.IsActive)
            .ToDictionaryAsync(i => i.IntegrationId, i => new { i.AllowPrivateNetwork, i.BaseUrl }, ct);
        foreach (var s in specs)
        {
            var ownUrl = !string.IsNullOrWhiteSpace(s.BaseUrl);
            var linked = s.IntegrationId is { } id && activeIntegrations.ContainsKey(id);
            var inherited = linked ? activeIntegrations[s.IntegrationId!.Value] : null;
            // The URL the executor would call: the spec's own, else the integration's. (The report
            // reads the stored value; a ${secret:...} placeholder is not resolved here.)
            var effectiveUrl = ownUrl ? s.BaseUrl : inherited?.BaseUrl;
            string? origin;
            if ((!ownUrl && !linked)
                || (!string.IsNullOrWhiteSpace(effectiveUrl) && RestOperationExecutor.IsSameOrigin(effectiveUrl!, _selfBaseUrl)))
                origin = OriginSelfCall;
            else if (!ownUrl)
                origin = inherited!.AllowPrivateNetwork ? OriginInheritsIntegration : null;
            else if (s.AllowPrivateNetwork)
                origin = s.AllowPrivateNetworkExplicit ? OriginExplicit : OriginLegacyDefault;
            else
                origin = null;
            if (origin is not null)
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
