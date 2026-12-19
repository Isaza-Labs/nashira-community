using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;

namespace nashira_backend.Services.Ai.Seed;

// Seeds the shipped guides and runbooks (KnowledgeSeed/**/*.md) as knowledge
// articles once, at boot.
//
// The original guides came from netora_agent, where they were three hard-coded tools
// (get_nokia_knowledge / get_ansible_knowledge / get_awx_docs). The .NET port
// replaced those with a generic, data-driven knowledge base — which is a better
// shape, but leaves the content stranded unless it is loaded. This closes that
// gap so `search_knowledge` actually finds the guides.
//
// Idempotent per file: keyed by slug, so a redeploy will not duplicate. Existing
// articles are left untouched — an operator may have edited them on purpose.
public static class KnowledgeSeedService
{
    // Key tags by relative path so unrelated articles can share a filename.
    private static readonly Dictionary<string, string[]> TagsByPath = new(StringComparer.OrdinalIgnoreCase)
    {
        ["nokia_srlinux_guide"] = ["nokia", "sr-linux", "srlinux", "vendor", "cli", "configuration"],
        ["ansible_playbook_guide"] = ["ansible", "playbook", "automation", "yaml", "awx"],
        ["awx_guide"] = ["awx", "ansible-tower", "automation", "jobs", "inventory"],
        // Network runbooks (KnowledgeSeed/runbooks/*.md)
        ["runbooks/bgp-flap"] = ["bgp", "troubleshooting", "runbook", "routing"],
        ["runbooks/interface-errors"] = ["interfaces", "troubleshooting", "runbook", "errors"],
        ["runbooks/config-rollback"] = ["config", "rollback", "runbook", "change"],
        ["runbooks/vlan-change"] = ["vlan", "change", "runbook", "layer2"],
        ["runbooks/acl-change"] = ["acl", "change", "runbook", "security"],
        ["runbooks/firewall-policy-change"] = ["firewall", "policy", "change", "runbook", "security"],
        ["runbooks/device-unreachable"] = ["reachability", "troubleshooting", "runbook"],
        ["runbooks/high-cpu"] = ["cpu", "troubleshooting", "runbook", "performance"],
        ["runbooks/routing-loop"] = ["routing", "loop", "troubleshooting", "runbook"],
        ["runbooks/ha-failover"] = ["ha", "failover", "runbook", "redundancy"],
    };

    public static async Task SeedAsync(IServiceScopeFactory scopes, IWebHostEnvironment env, ILogger logger, CancellationToken ct = default)
    {
        var dir = Path.Combine(env.ContentRootPath, "KnowledgeSeed");
        if (!Directory.Exists(dir)) return;

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var pendingSlugs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(dir, "*.md", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var path = Path.ChangeExtension(Path.GetRelativePath(dir, file), null)
                    .Replace(Path.DirectorySeparatorChar, '/');
                var slug = KnowledgeArticle.Slugify(path);
                if (await db.KnowledgeArticles.AnyAsync(a => a.Slug == slug, ct)) continue;

                var content = await File.ReadAllTextAsync(file, ct);
                var title = FirstHeading(content) ?? Humanize(Path.GetFileName(path));
                // A nested path and a flat filename can normalize to the same slug.
                // The database query above cannot see articles awaiting SaveChanges.
                if (!pendingSlugs.Add(slug))
                {
                    logger.LogWarning("knowledge.seed.duplicate_slug file={File} slug={Slug}", file, slug);
                    continue;
                }

                var now = DateTime.UtcNow;
                db.KnowledgeArticles.Add(new KnowledgeArticle
                {
                    KnowledgeArticleId = Guid.NewGuid(),
                    Title = title,
                    Slug = slug,
                    Content = content,
                    Tags = TagsByPath.TryGetValue(path, out var tags) ? [.. tags] : [],
                    IsActive = true,
                    CreatedAt = now,
                    UpdatedAt = now,
                });
            }
            catch (Exception ex)
            {
                // One unreadable guide must not stop the app from booting.
                logger.LogWarning(ex, "knowledge.seed.file_failed file={File}", file);
            }
        }

        if (pendingSlugs.Count > 0)
        {
            await db.SaveChangesAsync(ct);
            logger.LogInformation("knowledge.seed.done count={Count}", pendingSlugs.Count);
        }
    }

    // First markdown H1, used as the article title.
    private static string? FirstHeading(string content)
    {
        foreach (var line in content.Split('\n').Take(20))
        {
            var t = line.Trim();
            if (t.StartsWith("# ", StringComparison.Ordinal))
            {
                var title = t[2..].Trim();
                if (title.Length > 0) return title;
            }
        }
        return null;
    }

    private static string Humanize(string stem) =>
        string.Join(' ', stem.Replace('_', ' ').Replace('-', ' ')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
}
