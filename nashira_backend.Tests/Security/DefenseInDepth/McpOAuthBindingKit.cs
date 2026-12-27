using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Security;

namespace nashira_backend.Tests.Security.DefenseInDepth;

// Shared by the in-memory and the Postgres tests of the MCP OAuth callback binding.
internal static class McpOAuthBindingKit
{
    public const string Callback = "https://app.example.test/api/mcp/servers/cb";

    public static readonly ISecretProtector Protector = new PlainProtector();

    public static McpServer Server(Guid? id = null, string status = Integration.StatusUnknown) => new()
    {
        McpServerId = id ?? Guid.NewGuid(), Name = "srv-" + Guid.NewGuid().ToString("N")[..6], Url = "https://mcp.example.test/mcp",
        AuthType = McpServer.AuthOAuthAuthorizationCode, Enabled = true, IsActive = true, Status = status,
        AuthConfigEncrypted = McpAuthConfigCodec.Encrypt(new McpAuthConfig
        {
            ClientId = "cid",
            TokenUrl = "https://as.example.test/token",
            AuthorizationEndpoint = "https://as.example.test/authorize",
        }, Protector),
        CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
    };

    public static User Admin(Guid? id = null, string role = "admin", bool active = true) => new()
    {
        UserId = id ?? Guid.NewGuid(), Username = "admin-" + Guid.NewGuid().ToString("N")[..8], Email = "admin@example.test",
        PasswordHash = "not-a-hash", Role = role, IsActive = active, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
    };

    public static McpOAuthFlowService Flow(AppDbContext db, IMcpOAuthService oauth, IDataProtectionProvider dp) =>
        new(db, oauth, Protector, dp, new ConfigurationBuilder().Build(), NullLogger<McpOAuthFlowService>.Instance);

    public static string State(string authorizationUrl) =>
        Uri.UnescapeDataString(Regex.Match(authorizationUrl, "[?&]state=([^&]+)").Groups[1].Value);

    public static McpAuthConfig Stored(AppDbContext db, Guid id) =>
        McpAuthConfigCodec.Decrypt(db.McpServers.AsNoTracking().Single(s => s.McpServerId == id).AuthConfigEncrypted, Protector);

    // Each start mints a fresh verifier and nonce, as the real service does.
    public sealed class GatedOAuth : IMcpOAuthService
    {
        private int _exchanges;
        private int _starts;
        public int Exchanges => Volatile.Read(ref _exchanges);
        public TaskCompletionSource? Gate { get; set; }
        public TaskCompletionSource FirstExchangeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Exception? ThrowOnExchange { get; set; }
        public Func<Task>? DuringExchange { get; set; }
        // Per exchange (1-based): work to do while it is in progress, and a failure to answer it with.
        public Func<int, Task>? OnExchange { get; set; }
        public Func<int, Exception?>? FailExchange { get; set; }
        // Per exchange (1-based): the tokens it answers with (default ACCESS / REFRESH).
        public Func<int, McpOAuthTokens>? TokensFor { get; set; }
        public List<string> Verifiers { get; } = [];
        // The token service's refresh grant: gated, counted, answered with these tokens.
        public TaskCompletionSource? RefreshGate { get; set; }
        public TaskCompletionSource RefreshStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public McpOAuthTokens RefreshTokens { get; set; } = new("REFRESHED", "RT-REFRESHED", DateTime.UtcNow.AddHours(1));

        // Work to do while metadata discovery runs (an authorize start, a renewal).
        public Func<Task>? OnResolveMetadata { get; set; }

        public async Task<McpOAuthMetadata> ResolveMetadataAsync(McpServer server, McpAuthConfig auth, CancellationToken ct = default)
        {
            if (OnResolveMetadata is { } during) await during();
            return new McpOAuthMetadata("https://as.example.test/authorize", "https://as.example.test/token", null, null);
        }

        public Task<(string clientId, string? clientSecret)> RegisterClientAsync(
            McpServer server, string registrationEndpoint, string redirectUri, CancellationToken ct = default) =>
            Task.FromResult<(string, string?)>(("cid", null));

        public Task<McpOAuthTokens> ClientCredentialsAsync(McpServer server, McpOAuthMetadata meta, McpAuthConfig auth, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public async Task<McpOAuthTokens> ExchangeCodeAsync(McpServer server, McpOAuthMetadata meta, McpAuthConfig auth,
            string code, string codeVerifier, string redirectUri, CancellationToken ct = default)
        {
            var n = Interlocked.Increment(ref _exchanges);
            lock (Verifiers) Verifiers.Add(codeVerifier);
            FirstExchangeStarted.TrySetResult();
            if (Gate is { } gate) await gate.Task.WaitAsync(ct);
            if (DuringExchange is { } during) await during();
            if (OnExchange is { } on) await on(n);
            if (FailExchange?.Invoke(n) is { } failure) throw failure;
            if (ThrowOnExchange is { } ex) throw ex;
            return TokensFor?.Invoke(n) ?? new McpOAuthTokens("ACCESS", "REFRESH", DateTime.UtcNow.AddHours(1));
        }

        public async Task<McpOAuthTokens> RefreshAsync(McpServer server, McpOAuthMetadata meta, McpAuthConfig auth, string refreshToken, CancellationToken ct = default)
        {
            RefreshStarted.TrySetResult();
            if (RefreshGate is { } gate) await gate.Task.WaitAsync(ct);
            return RefreshTokens;
        }

        public (string verifier, string challenge) GeneratePkce()
        {
            var n = Interlocked.Increment(ref _starts);
            return ($"VERIFIER-{n:D4}-0000000000000000000000000000000000", $"CHALLENGE-{n}");
        }

        public string GenerateNonce() => $"NONCE-{Guid.NewGuid():N}";
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public byte[]? Encrypt(string? value) => value is null ? null : Encoding.UTF8.GetBytes(value);
        public string? Decrypt(byte[]? value) => value is null ? null : Encoding.UTF8.GetString(value);
    }
}

// An interface double whose every method does nothing: completed tasks, default results.
public class NullProxy : System.Reflection.DispatchProxy
{
    protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
    {
        var type = targetMethod?.ReturnType;
        if (type is null || type == typeof(void)) return null;
        if (type == typeof(Task)) return Task.CompletedTask;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var inner = type.GetGenericArguments()[0];
            var value = inner.IsValueType ? Activator.CreateInstance(inner) : null;
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner).Invoke(null, [value]);
        }
        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }

    public static T For<T>() where T : class => Create<T, NullProxy>();
}
