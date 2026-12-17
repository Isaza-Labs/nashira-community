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

/// <summary>A tool list that names one tool twice: it cannot be pinned, and nothing is staged.</summary>
public sealed class DuplicateToolNamesException(IReadOnlyList<string> names)
    : InvalidOperationException("the tool list names the same tool more than once")
{
    public const string Code = "duplicate_tool_names";
    public IReadOnlyList<string> Names { get; } = names;
}

/// <summary>
/// Pins what Nashira sees of a connection's tools. Each tool has a hash over the RFC 8785 canonical
/// form of its name, description and input schema; a grant names the hash it was given for, so a
/// tool that changes loses its grants. The manifest's own hash covers the tools' names and hashes
/// with unambiguous framing. In P1 a changed tool set becomes the new active manifest at once (P5
/// turns this into a pending manifest and a diff). A tool that cannot be pinned (a schema with no
/// canonical form or not an object, a name or description that is not well-formed text, a name with
/// control characters, anything over the size limits) is quarantined: it can be neither granted nor
/// called.
///
/// Tiers only ever go up on a sync: the server's words and hints are remote-controlled, so they
/// decide a new tool's first tier and can raise it later, never lower it. Lowering is an admin's
/// override, and when the heuristic later rises above what it said when the admin lowered the tool,
/// the override no longer covers it and the tier is raised.
/// </summary>
public static class ToolManifests
{
    public const int MaxNameChars = 256;
    public const int MaxDescriptionChars = 64 * 1024;

    /// <summary>
    /// The tool's hash, or (when <paramref name="canonical"/> is false) a hash of its raw text that
    /// still changes when the tool does but marks it uninspectable.
    /// </summary>
    public static string ToolSha256(string name, string? description, string inputSchemaJson, out bool canonical)
    {
        canonical = Inspectable(name, description, inputSchemaJson);
        if (canonical)
        {
            try
            {
                using var schema = JsonDocument.Parse(inputSchemaJson);
                if (schema.RootElement.ValueKind == JsonValueKind.Object)
                {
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
                    return CanonicalJson.Sha256Hex(Encoding.UTF8.GetString(buffer.ToArray()));
                }
            }
            catch (Exception ex) when (ex is JsonException or CanonicalJsonException)
            {
            }
            canonical = false;
        }
        return Framed("uninspectable", name, description is null ? "absent" : "present", description ?? string.Empty, inputSchemaJson);
    }

    // Checked before anything parses or copies the text: sizes, well-formed UTF-16, and a name with no
    // control or format characters (a newline in a name could otherwise pass for two names in any listing).
    private static bool Inspectable(string name, string? description, string inputSchemaJson)
    {
        if (name.Length is 0 or > MaxNameChars || (description?.Length ?? 0) > MaxDescriptionChars) return false;
        // Format characters too (bidi overrides, zero-width): a name shown on an approval card must read as what it is,
        // and a destructive tool's confirmation text (its name) must be typeable.
        if (name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format)) return false;
        if (!WellFormed(name) || (description is not null && !WellFormed(description)) || !WellFormed(inputSchemaJson)) return false;
        return Encoding.UTF8.GetByteCount(inputSchemaJson) <= CanonicalJson.DefaultMaxBytes;
    }

    private static bool WellFormed(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]))
            {
                if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) return false;
                i++;
            }
            else if (char.IsLowSurrogate(s[i])) return false;
        }
        return true;
    }

    /// <summary>The manifest's hash: tool names and hashes in ordinal name order, each length-prefixed.</summary>
    public static string ManifestSha256(IEnumerable<(string Name, string ToolSha256)> tools)
    {
        var parts = new List<string> { "manifest" };
        foreach (var (name, sha) in tools.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            parts.Add(name);
            parts.Add(sha);
        }
        return Framed(parts.ToArray());
    }

    // SHA-256 over each part as its UTF-16 length then its UTF-16 code units: no two different part
    // lists frame the same way, whatever the parts contain (separators, lone surrogates included).
    private static string Framed(params string[] parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[4];
        foreach (var part in parts)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(length, part.Length);
            hash.AppendData(length);
            hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(part.AsSpan()));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>The names that occur more than once (ordinal), in first-seen order.</summary>
    public static IReadOnlyList<string> DuplicateNames(IEnumerable<string> names) =>
        names.GroupBy(n => n, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToList();

    /// <summary>
    /// Stages (adds to <paramref name="db"/> without saving) a new active manifest when the tool set
    /// differs from the active one, or brings the active one's hints up to date when only those
    /// changed; and brings each tool's policy up to date (tiers raise-only, see the class comment).
    /// Quarantine is never cleared here. A tool list with a duplicate name stages nothing and throws
    /// <see cref="DuplicateToolNamesException"/>. Returns the manifest that is active after the caller saves.
    /// </summary>
    public static async Task<ToolManifest> StageAsync(
        AppDbContext db, string connectionKind, Guid connectionId, IReadOnlyList<ToolManifestInput> tools,
        DateTime now, CancellationToken ct)
    {
        if (DuplicateNames(tools.Select(t => t.Name)) is { Count: > 0 } duplicates)
            throw new DuplicateToolNamesException(duplicates);

        var entries = new List<ToolManifestEntry>();
        var uninspectable = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in tools)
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
        else
        {
            // Same tools, perhaps different hints: the hints are recorded (they feed the spoofed-hint
            // check), without a new version and without touching any tool hash.
            var hints = entries.ToDictionary(e => e.ToolName, e => e.HintsJson, StringComparer.Ordinal);
            foreach (var entry in active.Entries)
                if (hints.TryGetValue(entry.ToolName, out var h) && entry.HintsJson != h) entry.HintsJson = h;
        }

        var policies = await db.ToolPolicies
            .Where(p => p.ConnectionKind == connectionKind && p.ConnectionId == connectionId)
            .ToDictionaryAsync(p => p.ToolName, StringComparer.Ordinal, ct);
        foreach (var tool in tools)
        {
            if (!policies.TryGetValue(tool.Name, out var policy))
            {
                policy = new ToolPolicy
                {
                    ConnectionKind = connectionKind, ConnectionId = connectionId, ToolName = tool.Name,
                    RiskTier = tool.HeuristicTier, HeuristicTier = tool.HeuristicTier, TierSource = ToolTierSource.Heuristic,
                };
                db.ToolPolicies.Add(policy);
            }
            else
            {
                var previousHeuristic = policy.HeuristicTier;
                // An admin override set before the baseline was recorded takes the heuristic it last
                // saw as its baseline, once, so later syncs compare with a fixed point.
                if (policy.TierSource == ToolTierSource.Admin && policy.AdminBaselineTier is null)
                    policy.AdminBaselineTier = previousHeuristic;
                policy.HeuristicTier = tool.HeuristicTier;
                var raises = ToolRiskTier.Rank(tool.HeuristicTier) > ToolRiskTier.Rank(policy.RiskTier);
                // An admin override covers every heuristic up to the one in force when the admin set
                // it, not just up to whatever the last sync stored: a milder sync in between must not
                // turn the admin's own starting point into a lift.
                var coveredByOverride = policy.TierSource == ToolTierSource.Admin
                                        && ToolRiskTier.Rank(tool.HeuristicTier)
                                           <= ToolRiskTier.Rank(policy.AdminBaselineTier ?? previousHeuristic);
                if (raises && !coveredByOverride)
                {
                    policy.RiskTier = tool.HeuristicTier;
                    policy.TierSource = ToolTierSource.Heuristic;
                    policy.AdminBaselineTier = null;
                }
            }
            if (uninspectable.Contains(tool.Name)) policy.Quarantined = true;
            policy.UpdatedAt = now;
        }

        return manifest!;
    }

    /// <summary>The hints a server gave, as stored with the manifest entry (raise-only input to the tier).</summary>
    public static string HintsJson(bool readOnlyHint, bool destructiveHint) =>
        JsonSerializer.Serialize(new { destructiveHint, readOnlyHint });
}
