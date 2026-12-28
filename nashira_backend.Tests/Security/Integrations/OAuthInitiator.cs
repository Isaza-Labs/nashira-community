using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Security;

namespace nashira_backend.Tests.Security.Integrations;

// A pending MCP OAuth authorization is bound to the admin who started it, and the callback completes it
// only while that user is still an active admin. Tests that seed a pending authorization by hand record
// this admin as its initiator and add the user row.
internal static class OAuthInitiator
{
    public static readonly Guid AdminId = Guid.Parse("5e2b9a10-6f4c-4d7e-9a51-0c3d2e1f4b6a");

    // Records the admin as the initiator of the pending authorization already in the server's config, and
    // binds it to the server's current configuration, as oauth/start would have.
    public static void Bind(McpServer server, ISecretProtector protector, Guid? initiator = null)
    {
        var auth = McpAuthConfigCodec.Decrypt(server.AuthConfigEncrypted, protector);
        auth.PendingInitiatedBy = initiator ?? AdminId;
        auth.PendingBinding = McpOAuthFlowService.PendingBinding(server, auth);
        server.AuthConfigEncrypted = McpAuthConfigCodec.Encrypt(auth, protector);
    }

    public static User AddAdmin(AppDbContext db, Guid? id = null, string role = "admin", bool active = true)
    {
        var user = new User
        {
            UserId = id ?? AdminId,
            Username = $"oauth-admin-{Guid.NewGuid():N}",
            Email = "oauth-admin@example.test",
            PasswordHash = "not-a-hash",
            Role = role,
            IsActive = active,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        db.Users.Add(user);
        return user;
    }
}
