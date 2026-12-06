using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Security;

namespace nashira_backend.Services.Ai.Enforcement;

/// <summary>One tool as it goes into a manifest.</summary>
public sealed record ToolManifestInput(string Name, string? Description, string InputSchemaJson, string? HintsJson, string HeuristicTier);

/// <summary>
/// Pins what Nashira sees of a connection's tools. Each tool has a hash over the RFC 8785 canonical
/// form of its name, description and input schema; a grant names the hash it was given for, so a
/// tool that changes loses its grants. The manifest's own hash covers the sorted tool hashes.
/// In P1 a changed tool set becomes the new active manifest at once (P5 turns this into a pending
/// manifest and a diff). A tool whose schema cannot be put in canonical form cannot be pinned and
/// is quarantined: it can be neither granted nor called.
/// </summary>
public static class ToolManifests
{
    /// <summary>
    /// The tool's hash, or (when <paramref name="canonical"/> is false) a hash of its raw text that
    /// still changes when the tool does but marks it uninspectable.
    /// </summary>
    public static string ToolSha256(string name, string? description, string inputSchemaJson, out bool canonical)
    {
        try
        {
            using var schema = JsonDocument.Parse(inputSchemaJson);
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("name", name);
                if (description is null) writer.WriteNull("description");
                else writer.WriteString("description", description);
                writer.WritePropertyName("input_schema");
                schema.RootElement.WriteTo(writer);
                writer.WriteEndObject();
            }
            var hash = CanonicalJson.Sha256Hex(Encoding.UTF8.GetString(buffer.ToArray()));
            canonical = true;
            return hash;
        }
        catch (Exception ex) when (ex is JsonException or CanonicalJsonException)
        {
            canonical = false;
            return Hex(SHA256.HashData(Encoding.UTF8.GetBytes($"uninspectable\n{name}\n{description}\n{inputSchemaJson}")));
        }
    }

    /// <summary>The manifest's hash: SHA-256 over "name SP tool-hash LF" lines, sorted by name (ordinal).</summary>
    public static string ManifestSha256(IEnumerable<(string Name, string ToolSha256)> tools)
    {
        var text = new StringBuilder();
        foreach (var (name, sha) in tools.OrderBy(t => t.Name, StringComparer.Ordinal))
            text.Append(name).Append(' ').Append(sha).Append('\n');
        return Hex(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>
    /// Stages (adds to <paramref name="db"/> without saving) a new active manifest when the tool set
    /// differs from the active one, and brings each tool's policy up to date: the heuristic tier is
    /// recorded, and becomes the tier in force unless an admin set it. Quarantine is never cleared
    /// here. Returns the manifest that is active after the caller saves.
    /// </summary>
    public static async Task<ToolManifest> StageAsync(
        AppDbContext db, string connectionKind, Guid connectionId, IReadOnlyList<ToolManifestInput> tools,
        DateTime now, CancellationToken ct)
    {
        var entries = new List<ToolManifestEntry>();
        var uninspectable = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in tools.DistinctBy(t => t.Name, StringComparer.Ordinal))
        {
            var sha = ToolSha256(tool.Name, tool.Description, tool.InputSchemaJson, out var canonical);
            if (!canonical) uninspectable.Add(tool.Name);
            entries.Add(new ToolManifestEntry
            {
                ToolName = tool.Name, Description = tool.Description, InputSchemaJson = tool.InputSchemaJson,
                HintsJson = tool.HintsJson, ToolSha256 = sha,
            });
        }
        var manifestSha = ManifestSha256(entries.Select(e => (e.ToolName, e.ToolSha256)));

        var active = await db.ToolManifests
            .Include(m => m.Entries)
            .FirstOrDefaultAsync(m => m.ConnectionKind == connectionKind && m.ConnectionId == connectionId
                                      && m.Status == ToolManifestStatus.Active, ct);

        var manifest = active;
        if (active is null || active.ManifestSha256 != manifestSha)
        {
            var lastSeq = await db.ToolManifests
                .Where(m => m.ConnectionKind == connectionKind && m.ConnectionId == connectionId)
                .Select(m => (int?)m.VersionSeq)
                .MaxAsync(ct) ?? 0;
            if (active is not null) active.Status = ToolManifestStatus.Superseded;
            manifest = new ToolManifest
            {
                ToolManifestId = Guid.NewGuid(), ConnectionKind = connectionKind, ConnectionId = connectionId,
                VersionSeq = lastSeq + 1, ManifestSha256 = manifestSha, Status = ToolManifestStatus.Active,
                CreatedAt = now, Entries = entries,
            };
            foreach (var entry in entries) entry.ToolManifestId = manifest.ToolManifestId;
            db.ToolManifests.Add(manifest);
        }

        var policies = await db.ToolPolicies
            .Where(p => p.ConnectionKind == connectionKind && p.ConnectionId == connectionId)
            .ToDictionaryAsync(p => p.ToolName, StringComparer.Ordinal, ct);
        foreach (var tool in tools.DistinctBy(t => t.Name, StringComparer.Ordinal))
        {
            if (!policies.TryGetValue(tool.Name, out var policy))
            {
                policy = new ToolPolicy
                {
                    ConnectionKind = connectionKind, ConnectionId = connectionId, ToolName = tool.Name,
                    TierSource = ToolTierSource.Heuristic,
                };
                db.ToolPolicies.Add(policy);
            }
            policy.HeuristicTier = tool.HeuristicTier;
            if (policy.TierSource == ToolTierSource.Heuristic) policy.RiskTier = tool.HeuristicTier;
            if (uninspectable.Contains(tool.Name)) policy.Quarantined = true;
            policy.UpdatedAt = now;
        }

        return manifest!;
    }

    /// <summary>The hints a server gave, as stored with the manifest entry (raise-only input to the tier).</summary>
    public static string HintsJson(bool readOnlyHint, bool destructiveHint) =>
        JsonSerializer.Serialize(new { destructiveHint, readOnlyHint });

    private static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);
}
