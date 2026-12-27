using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Net;
using nashira_backend.Services.Security;

namespace nashira_backend.Services.Mcp;

public interface IMcpTokenService
{
    Task<string?> GetValidAccessTokenAsync(McpServer server, CancellationToken ct);

    /// <summary>
    /// The token, with the server's stored configuration re-read only through <paramref name="scope"/> (null: the
    /// server while it is live); <see cref="Ai.Enforcement.ConnectionGoneException"/>, with no refresh or grant,
    /// when it is no longer there for the caller. McpTokenService implements it; the default serves test doubles.
    /// </summary>
    Task<string?> GetValidAccessTokenAsync(McpServer server, McpCallScope? scope, CancellationToken ct) =>
        GetValidAccessTokenAsync(server, ct);
}

/// <summary>
/// An OAuth-configured MCP server has no usable token: the refresh failed or timed out, or only an administrator can
/// authorize it again. The call is not sent at all (never without a bearer). Final, with fixed text: nothing of the
/// token endpoint's answer or of any token is in it.
/// </summary>
public sealed class McpAuthUnavailableException() : nashira_backend.Exceptions.DomainException(FailureCode,
    "the MCP server's authorization is not available; an administrator has to authorize it again", StatusCodes.Status409Conflict)
{
    public const string FailureCode = "mcp_auth_unavailable";
}

// OAuth client-credentials tokens for MCP servers.
//
// Unlike the integration equivalent these are persisted (encrypted, inside
// McpAuthConfig) rather than cached in memory. An MCP session is opened per call
// and the token is part of the connection handshake, so losing it on restart would
// re-grant on the very next tool call; and a provider that also issues a refresh
// token gives us something that genuinely cannot be re-derived.
public sealed class McpTokenService : IMcpTokenService
{
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromSeconds(60);
    // Per-request budget (settable by tests only).
    internal TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(15);

    // One grant in flight per server; a burst of tool calls on an expired token
    // would otherwise fire N identical grants. Per server, not global: one slow token
    // endpoint must not hold every other server's calls until their deadlines pass.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();

    private SemaphoreSlim GateFor(Guid serverId) => _gates.GetOrAdd(serverId, static _ => new SemaphoreSlim(1, 1));

    private readonly IServiceScopeFactory _scopes;
    private readonly ISecretProtector _protector;
    private readonly IUrlGuard _urlGuard;
    private readonly IHttpClientFactory _httpFactory;
    private readonly IMcpOAuthService _oauth;
    private readonly ILogger<McpTokenService> _logger;

    public McpTokenService(
        IServiceScopeFactory scopes, ISecretProtector protector, IUrlGuard urlGuard,
        IHttpClientFactory httpFactory, IMcpOAuthService oauth, ILogger<McpTokenService> logger)
    {
        _scopes = scopes;
        _protector = protector;
        _urlGuard = urlGuard;
        _httpFactory = httpFactory;
        _oauth = oauth;
        _logger = logger;
    }

    public Task<string?> GetValidAccessTokenAsync(McpServer server, CancellationToken ct) =>
        GetValidAccessTokenAsync(server, null, ct);

    public async Task<string?> GetValidAccessTokenAsync(McpServer server, McpCallScope? scope, CancellationToken ct)
    {
        var auth = McpAuthConfigCodec.Decrypt(server.AuthConfigEncrypted, _protector);
        if (IsUsable(auth, server.AuthType)) return auth.AccessToken;

        var gate = GateFor(server.McpServerId);
        await gate.WaitAsync(ct);
        try
        {
            // Re-read: another caller may have refreshed and persisted while we waited. Only while the server
            // is still there for the caller (live, and the one the scope allows), decided in the query that
            // reads it: gone since it was loaded, or while this call waited its turn, it is a missing server, and
            // nothing of it is decrypted, refreshed or granted.
            using var services = _scopes.CreateScope();
            var db = services.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await McpCallScope.Live(db.McpServers, server.McpServerId, scope).FirstOrDefaultAsync(ct);
            if (row is null) throw new Ai.Enforcement.ConnectionGoneException();

            // The stored config is never copied onto the caller's instance. That instance may be tracked by the
            // caller's own context (a health check, a sync), and a later SaveChanges there would write this copy
            // back unconditionally, over whatever a callback or another refresh stored meanwhile. Only the token is
            // returned; a later call on the same instance re-reads the row here instead.
            auth = McpAuthConfigCodec.Decrypt(row.AuthConfigEncrypted, _protector);
            if (IsUsable(auth, server.AuthType)) return auth.AccessToken;

            if (string.Equals(server.AuthType, McpServer.AuthOAuthAuthorizationCode,
                    StringComparison.OrdinalIgnoreCase))
                return await RefreshAuthorizationCodeAsync(server, row, auth, db, ct);

            var startedFrom = row.AuthConfigEncrypted;
            var (token, expiresAt) = await GrantAsync(server, auth, ct);
            await StoreTokensAsync(db, server, row, startedFrom, token, null, expiresAt, null, ct, discoveredTokenUrl: auth.TokenUrl);
            return token;
        }
        finally
        {
            gate.Release();
        }
    }

    // FlowWeaver's refresh path (McpTokenService.cs there), on Nashira's storage:
    // a valid cached token was already preferred above; here either a refresh
    // token renews the grant, or the admin has to re-run Authorize — which is
    // what flipping Status → needs_authorization surfaces in /admin/mcp.
    private async Task<string?> RefreshAuthorizationCodeAsync(
        McpServer server, McpServer row, McpAuthConfig auth, AppDbContext db, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(auth.RefreshToken))
        {
            await MarkNeedsAuthorizationAsync(server, row, db, ct);
            throw new McpAuthUnavailableException();
        }

        var startedFrom = row.AuthConfigEncrypted;
        try
        {
            var meta = await _oauth.ResolveMetadataAsync(server, auth, ct);
            var tokens = await _oauth.RefreshAsync(server, meta, auth, auth.RefreshToken!, ct);

            // Keep the existing refresh token when the AS didn't rotate it.
            await StoreTokensAsync(db, server, row, startedFrom, tokens.AccessToken,
                string.IsNullOrEmpty(tokens.RefreshToken) ? null : tokens.RefreshToken, tokens.ExpiresAt,
                Data.Models.Integration.StatusHealthy, ct);

            server.Status = row.Status;
            return tokens.AccessToken;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            // Transient timeout — don't downgrade the server's status; the next
            // call retries. This one is not sent: without a token it would go out with no bearer.
            _logger.LogWarning("mcp.oauth.token_refresh_timeout server={Server}", server.McpServerId);
            throw new McpAuthUnavailableException();
        }
        catch (RedirectRefusedException ex)
        {
            // The token or metadata endpoint answered with a redirect. That is a fault in how the
            // endpoint is configured, not an expired grant: re-running Authorize would meet the same
            // redirect, so the status is left alone. Returning null here would send the MCP request
            // without a bearer, so the refusal goes to the caller, which reports it as final. Only the
            // fixed fields are logged; the redirect's target is not carried by the exception.
            _logger.LogWarning(
                "mcp.oauth.token_redirect_refused server={Server} status={Status} reason={Reason}",
                server.McpServerId, ex.StatusCode, ex.Reason);
            throw;
        }
        catch (Exception ex) when (EgressRefusedException.Find(ex) is { } refused)
        {
            // The token or metadata endpoint's address was refused by the egress policy. Like a refused
            // redirect this is configuration, not an expired grant: the status is left alone, and the
            // refusal goes to the caller (returning null would send the MCP request without a bearer).
            _logger.LogWarning(
                "mcp.oauth.token_egress_refused server={Server} reason={Reason}", server.McpServerId, refused.Reason);
            // The refusal itself goes up (fixed text): the transport exception around it names the host.
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(refused).Throw();
            throw; // unreachable
        }
        catch (Exception ex)
        {
            // The exception's type only: its text (or an inner one's) may carry the endpoint's answer.
            _logger.LogWarning("mcp.oauth.token_resolve_failed server={Server} error={Error}", server.McpServerId, ex.GetType().Name);
            await MarkNeedsAuthorizationAsync(server, row, db, ct);
            // Not null: the factory would build the connection without a bearer. The call fails, final.
            throw new McpAuthUnavailableException();
        }
    }

    /// <summary>
    /// Stores freshly obtained tokens without writing back a stale copy of the config. The tokens are set on
    /// the config as it is NOW (not the copy read before the grant) and swapped in only over exactly those
    /// bytes (McpAuthConfigWriter). If another writer stored different tokens meanwhile (an OAuth callback
    /// that just completed), those stand and these are not stored; the caller still uses the access token it
    /// obtained for its own call. A pending authorization in the current config is kept as it is, never
    /// restored from the old copy.
    ///
    /// The write is also bound to the server settings the grant was made with (<paramref name="grantedWith"/>:
    /// endpoint, linked credential, network settings, auth type), checked in the same statement: tokens or a
    /// discovered token endpoint from the old configuration are never stored on a reconfigured server. When the
    /// config changed meanwhile, the tokens are merged into the newer config only while it still describes the
    /// same grant: same tokens and generation, and the same client, secret, token endpoint and scope. A config
    /// replaced with another client (an admin edit) stands, and these tokens are dropped.
    /// </summary>
    private async Task StoreTokensAsync(AppDbContext db, McpServer grantedWith, McpServer row, byte[]? startedFrom,
        string accessToken, string? rotatedRefreshToken, DateTime? expiresAt, string? status, CancellationToken ct,
        string? discoveredTokenUrl = null)
    {
        var binding = McpAuthConfigWriter.ServerBinding.Of(grantedWith);
        var authType = grantedWith.AuthType;
        var started = McpAuthConfigCodec.Decrypt(startedFrom, _protector);
        var current = startedFrom;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var latest = McpAuthConfigCodec.Decrypt(current, _protector);
            // Another writer stored other tokens, a newer authorization replaced the grant, or the config now
            // describes another grant: those stand.
            if (attempt > 0 && !SameGrant(started, latest))
            {
                _logger.LogInformation("mcp.oauth.token_store_superseded server={Server}", row.McpServerId);
                return;
            }
            latest.AccessToken = accessToken;
            if (rotatedRefreshToken is not null) latest.RefreshToken = rotatedRefreshToken;
            latest.ExpiresAt = expiresAt;
            // A token endpoint found by discovery is kept, as before, unless one is configured by then.
            if (string.IsNullOrWhiteSpace(latest.TokenUrl) && !string.IsNullOrWhiteSpace(discoveredTokenUrl))
                latest.TokenUrl = discoveredTokenUrl;
            if (await McpAuthConfigWriter.ReplaceAsync(db, row, current, McpAuthConfigCodec.Encrypt(latest, _protector),
                    new McpAuthConfigWriter.Options { Status = status, RequireBinding = binding, RequireAuthType = authType }, ct))
                return;
            var fresh = await db.McpServers.AsNoTracking()
                .Where(s => s.McpServerId == row.McpServerId && s.IsActive)
                .Select(s => new { s.AuthConfigEncrypted, s.AuthType, s.Url, s.AuthCredentialId, s.AllowPrivateNetwork, s.TlsSkipVerify })
                .FirstOrDefaultAsync(ct);
            if (fresh is null) return;
            // Reconfigured since the grant: nothing of it is stored.
            if (fresh.AuthType != authType
                || new McpAuthConfigWriter.ServerBinding(fresh.Url, fresh.AuthCredentialId, fresh.AllowPrivateNetwork, fresh.TlsSkipVerify) != binding)
            {
                _logger.LogInformation("mcp.oauth.token_store_reconfigured server={Server}", row.McpServerId);
                return;
            }
            current = fresh.AuthConfigEncrypted;
        }
        _logger.LogWarning("mcp.oauth.token_store_contended server={Server}", row.McpServerId);
    }

    // Whether two configs describe the same grant: the same stored tokens and authorization generation, and the
    // same client identity it was obtained with. A pending authorization or its claim may differ.
    internal static bool SameGrant(McpAuthConfig a, McpAuthConfig b) =>
        a.AccessToken == b.AccessToken && a.RefreshToken == b.RefreshToken
        && a.AuthorizationGeneration == b.AuthorizationGeneration
        && a.ClientId == b.ClientId && a.ClientSecret == b.ClientSecret
        && a.TokenUrl == b.TokenUrl && a.Scope == b.Scope;

    private static async Task MarkNeedsAuthorizationAsync(
        McpServer server, McpServer row, AppDbContext db, CancellationToken ct)
    {
        row.Status = McpServer.StatusNeedsAuthorization;
        row.LastCheckedAt = DateTime.UtcNow;
        row.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        server.Status = row.Status;
    }

    // Client-credentials trusts a cached token only while known-unexpired (an AS
    // that omitted expires_in means "re-grant" — cheap and stateless). For the
    // authorization-code type an unknown expiry is trusted: the grant is NOT
    // re-derivable without the admin at a browser. Same split FlowWeaver makes.
    private static bool IsUsable(McpAuthConfig auth, string? authType)
    {
        if (string.IsNullOrEmpty(auth.AccessToken)) return false;
        var isAuthCode = string.Equals(
            authType, McpServer.AuthOAuthAuthorizationCode, StringComparison.OrdinalIgnoreCase);
        return isAuthCode
            ? auth.ExpiresAt is null || auth.ExpiresAt > DateTime.UtcNow
            : auth.ExpiresAt is { } exp && exp > DateTime.UtcNow;
    }

    private async Task<(string Token, DateTime ExpiresAt)> GrantAsync(
        McpServer server, McpAuthConfig auth, CancellationToken ct)
    {
        // FlowWeaver capability, ported: with no token_url typed, discover the
        // authorization server's metadata (RFC 9728 / RFC 8414) instead of failing.
        if (string.IsNullOrWhiteSpace(auth.TokenUrl))
        {
            var meta = await _oauth.ResolveMetadataAsync(server, auth, ct);
            auth.TokenUrl = meta.TokenEndpoint;
        }
        if (string.IsNullOrWhiteSpace(auth.TokenUrl))
            throw new InvalidOperationException(
                $"MCP server '{server.Name}' uses oauth_client_credentials but has no token_url");

        await _urlGuard.EnsureAllowedAsync(auth.TokenUrl!, server.AllowPrivateNetwork, ct);

        var form = new Dictionary<string, string> { ["grant_type"] = "client_credentials" };
        if (!string.IsNullOrEmpty(auth.Scope)) form["scope"] = auth.Scope!;

        using var request = new HttpRequestMessage(HttpMethod.Post, auth.TokenUrl)
        {
            Content = new FormUrlEncodedContent(form),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{auth.ClientId}:{auth.ClientSecret}")));

        using var cts = RequestBudget.Start(ct, RequestTimeout);

        var client = _httpFactory.CreateClient(McpHttpClients.For(server.TlsSkipVerify, server.AllowPrivateNetwork));

        using var response = await client.SendGuardedAsync(request, cts.Token, ct);
        var body = await response.Content.ReadAsStringAsync(cts.Token);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("mcp.oauth.failed server={Server} status={Status}",
                server.Name, (int)response.StatusCode);
            // The body can echo the client secret back; it stays out of the message.
            throw new InvalidOperationException(
                $"OAuth token request for MCP server '{server.Name}' failed with HTTP {(int)response.StatusCode}");
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (!root.TryGetProperty("access_token", out var at) || at.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException(
                $"OAuth token response for MCP server '{server.Name}' has no access_token");

        var seconds = root.TryGetProperty("expires_in", out var exp) && exp.TryGetInt32(out var s) ? s : 3600;
        return (at.GetString()!, DateTime.UtcNow.AddSeconds(Math.Max(30, seconds)) - ExpiryMargin);
    }
}
