using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Identity;

namespace nashira_backend.Tests.Security.Integrations;

// Shared setup for the per-tool enforcement tests: users with a fixed id and role, hub and legacy
// connections, a pinned manifest with Nashira's tiers, and audit loggers (the real one, and one that
// fails every required write).
internal static class EnforcementTestKit
{
    public sealed class User(Guid id, string role = "operator") : ICurrentUser
    {
        public Guid UserId { get; } = id;
        public string? Username => $"user-{UserId:N}"[..13];
        public IReadOnlyList<string> Roles => [role];
        public bool IsAuthenticated => true;
    }

    public static User NewUser(string role = "operator") => new(Guid.NewGuid(), role);

    public static AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"enforcement-{Guid.NewGuid()}").Options);

    public static IAuditLogger Audit(AppDbContext db, ICurrentUser user) =>
        new AuditLogger(db, user, new HttpContextAccessor(), NullLogger<AuditLogger>.Instance);

    /// <summary>Fails every required write, as a broken audit store would.</summary>
    public sealed class FailingAudit : IAuditLogger
    {
        public int RequiredCalls;
        public Task LogRequiredAsync(string entityType, Guid? entityId, string action, object? after = null, CancellationToken ct = default)
        {
            RequiredCalls++;
            throw new InvalidOperationException("audit store unavailable");
        }
        public Task LogAsync(string entityType, Guid? entityId, string action, object? before = null, object? after = null,
            CancellationToken ct = default) => Task.CompletedTask;
    }

    public static async Task<McpServer> McpServerAsync(AppDbContext db, Guid? owner, string visibility = ConnectionVisibility.Shared,
        string origin = ConnectionOrigin.Hub, bool enabled = true, string name = "srv")
    {
        var server = new McpServer
        {
            McpServerId = Guid.NewGuid(), Name = name, Url = "https://mcp.example/mcp", IsActive = true, Enabled = enabled,
            Origin = origin, OwnerUserId = owner, Visibility = visibility, Status = Integration.StatusHealthy,
        };
        db.McpServers.Add(server);
        await db.SaveChangesAsync();
        return server;
    }

    /// <summary>Pins tools for a connection (as a sync would) and returns the manifest.</summary>
    public static async Task<ToolManifest> PinAsync(AppDbContext db, string kind, Guid connectionId,
        params (string Name, string? Description, string Tier)[] tools)
    {
        var manifest = await ToolManifests.StageAsync(db, kind, connectionId,
            tools.Select(t => new ToolManifestInput(t.Name, t.Description, """{"type":"object"}""", null, t.Tier)).ToList(),
            DateTime.UtcNow, CancellationToken.None);
        await db.SaveChangesAsync();
        return manifest;
    }

    public static async Task<string> ToolHashAsync(AppDbContext db, Guid connectionId, string tool) =>
        (await db.ToolManifests.AsNoTracking().Where(m => m.ConnectionId == connectionId && m.Status == ToolManifestStatus.Active)
            .SelectMany(m => m.Entries).SingleAsync(e => e.ToolName == tool)).ToolSha256;
}
