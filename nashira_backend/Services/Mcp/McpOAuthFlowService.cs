using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Security;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using nashira_backend.Services.Net;

namespace nashira_backend.Services.Mcp;

// Ported 1:1 from FlowWeaver (Services/Mcp/McpOAuthFlowService.cs). Mechanical
// adaptations only: the repository becomes AppDbContext, the credential crypto
// becomes ISecretProtector, statuses map onto Nashira's vocabulary ("ok" →
// healthy) and the frontend redirect lands on /admin/mcp.

public sealed record McpOAuthStartResult(string? AuthorizationUrl, string? Error, string? ErrorCode = null);

// The authorization-code + PKCE redirect flow for MCP servers. `StartAsync`
// (admin) resolves metadata / DCR, mints PKCE + a signed state, persists the
// verifier, and returns the authorization_url. `HandleCallbackAsync`
// (anonymous, CSRF-checked via the signed state + stored nonce) exchanges the
// code for tokens and stores them encrypted. State is a purpose-scoped,
// time-limited DataProtection token, so no server-side session row is needed.
public interface IMcpOAuthFlowService
{
    Task<McpOAuthStartResult> StartAsync(Guid mcpServerId, string redirectUri, CancellationToken ct = default);
    Task<string> HandleCallbackAsync(string? code, string? state, string? error, string redirectUriFallback, CancellationToken ct = default);
}

public sealed class McpOAuthFlowService : IMcpOAuthFlowService
{
    private const string StatePurpose = "nashira.mcp.oauth-state";
    private static readonly TimeSpan StateTtl = TimeSpan.FromMinutes(10);

    private readonly AppDbContext _db;
    private readonly IMcpOAuthService _oauth;
    private readonly ISecretProtector _protector;
    private readonly ITimeLimitedDataProtector _stateProtector;
    private readonly IConfiguration _config;
    private readonly ILogger<McpOAuthFlowService> _logger;

    public McpOAuthFlowService(
        AppDbContext db,
        IMcpOAuthService oauth,
        ISecretProtector protector,
        IDataProtectionProvider dataProtection,
        IConfiguration config,
        ILogger<McpOAuthFlowService> logger)
    {
        _db = db;
        _oauth = oauth;
        _protector = protector;
        _stateProtector = dataProtection.CreateProtector(StatePurpose).ToTimeLimitedDataProtector();
        _config = config;
        _logger = logger;
    }

    public async Task<McpOAuthStartResult> StartAsync(
        Guid mcpServerId, string redirectUri, CancellationToken ct = default)
    {
        var server = await FindAsync(mcpServerId, ct);
        if (server is null) return new McpOAuthStartResult(null, "MCP server not found.");
        if (!string.Equals(server.AuthType, McpServer.AuthOAuthAuthorizationCode, StringComparison.OrdinalIgnoreCase))
            return new McpOAuthStartResult(null, "Authorize is only available for authorization-code OAuth servers.");

        var auth = McpAuthConfigCodec.Decrypt(server.AuthConfigEncrypted, _protector);

        McpOAuthMetadata meta;
        try { meta = await _oauth.ResolveMetadataAsync(server, auth, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (EgressRefusedException.Find(ex) is { } refused) { return Refused(server, refused, "discovery"); }
        catch (Exception ex) when (RedirectRefusedException.Search(ex).Refusal is { } redirect) { return Redirected(server, redirect, "discovery"); }
        catch (McpOAuthFailedException ex) { return new McpOAuthStartResult(null, ex.Message); }
        catch (Exception ex) { return Unexpected(server, ex, "discovery"); }

        if (string.IsNullOrEmpty(meta.AuthorizationEndpoint))
            return new McpOAuthStartResult(null, "no authorization_endpoint found; set it manually.");

        // The browser is sent to this endpoint (AuthorizationEndpointPolicy). Both places it can come
        // from are checked before anything else happens: the one used now (configured, or discovered
        // from metadata the server chooses) and a configured one, which the merge below keeps.
        var endpointRefusal = AuthorizationEndpointPolicy.RefusalReason(meta.AuthorizationEndpoint, out var authorizationEndpoint);
        if (endpointRefusal is null && !string.IsNullOrEmpty(auth.AuthorizationEndpoint))
            endpointRefusal = AuthorizationEndpointPolicy.RefusalReason(auth.AuthorizationEndpoint, out _);
        if (endpointRefusal is not null)
        {
            _logger.LogWarning("mcp.oauth.start_authorization_endpoint_refused server={Server} reason={Reason}",
                server.McpServerId, endpointRefusal);
            return new McpOAuthStartResult(null, AuthorizationEndpointPolicy.RefusedMessage, AuthorizationEndpointPolicy.RefusedCode);
        }

        // Resolve client_id — Dynamic Client Registration if we have none and the AS offers it.
        if (string.IsNullOrEmpty(auth.ClientId))
        {
            if (string.IsNullOrEmpty(meta.RegistrationEndpoint))
                return new McpOAuthStartResult(null, "client_id is required (the AS has no registration endpoint).");
            try
            {
                var (cid, csec) = await _oauth.RegisterClientAsync(server, meta.RegistrationEndpoint!, redirectUri, ct);
                auth.ClientId = cid;
                if (!string.IsNullOrEmpty(csec)) auth.ClientSecret = csec;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (EgressRefusedException.Find(ex) is { } refused) { return Refused(server, refused, "registration"); }
            catch (Exception ex) when (RedirectRefusedException.Search(ex).Refusal is { } redirect) { return Redirected(server, redirect, "registration"); }
            catch (McpOAuthFailedException ex) { return new McpOAuthStartResult(null, RegistrationFailure(ex.Message)); }
            catch (Exception ex) { return Unexpected(server, ex, "registration"); }
        }

        var (verifier, challenge) = _oauth.GeneratePkce();
        var nonce = _oauth.GenerateNonce();
        auth.CodeVerifier = verifier;
        auth.StateNonce = nonce;
        auth.RedirectUri = redirectUri;
        auth.TokenUrl ??= meta.TokenEndpoint;
        auth.AuthorizationEndpoint ??= meta.AuthorizationEndpoint;

        server.AuthConfigEncrypted = McpAuthConfigCodec.Encrypt(auth, _protector);
        server.Status = McpServer.StatusNeedsAuthorization;
        server.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        var statePayload = JsonSerializer.Serialize(new { s = mcpServerId, n = nonce });
        var state = _stateProtector.Protect(statePayload, StateTtl);

        // Built from the checked URI, so the browser reads what was checked.
        var url = BuildAuthorizationUrl(authorizationEndpoint!.AbsoluteUri, auth, redirectUri, state, challenge, meta);
        return new McpOAuthStartResult(url, null);
    }

    public async Task<string> HandleCallbackAsync(
        string? code, string? state, string? error, string redirectUriFallback, CancellationToken ct = default)
    {
        Guid serverId;
        string nonce;
        try
        {
            using var doc = JsonDocument.Parse(_stateProtector.Unprotect(state ?? string.Empty));
            var r = doc.RootElement;
            serverId = Guid.Parse(r.GetProperty("s").GetString()!);
            nonce = r.GetProperty("n").GetString()!;
        }
        catch
        {
            return FrontendUrl("error", "invalid_state");
        }

        var server = await FindAsync(serverId, ct);
        if (server is null) return FrontendUrl("error", "server_not_found");
        var auth = McpAuthConfigCodec.Decrypt(server.AuthConfigEncrypted, _protector);

        // Only a callback that matches a LIVE pending authorization (the one-time
        // verifier is still stored and the nonce matches) may mutate the server's
        // status. A stale or replayed — but validly signed, within-TTL — state
        // (e.g. after a successful authorize cleared the verifier) must not be
        // able to downgrade a healthy server to needs_authorization.
        var isPending = !string.IsNullOrEmpty(auth.CodeVerifier)
            && string.Equals(nonce, auth.StateNonce, StringComparison.Ordinal);
        if (!isPending) return FrontendUrl("error", "invalid_callback");

        if (!string.IsNullOrEmpty(error))
        {
            await MarkNeedsAuthAsync(server, ct);
            return FrontendUrl("error", error!);
        }
        if (string.IsNullOrEmpty(code))
        {
            await MarkNeedsAuthAsync(server, ct);
            return FrontendUrl("error", "invalid_callback");
        }

        try
        {
            var meta = await _oauth.ResolveMetadataAsync(server, auth, ct);
            var redirectUri = string.IsNullOrEmpty(auth.RedirectUri) ? redirectUriFallback : auth.RedirectUri!;
            var tokens = await _oauth.ExchangeCodeAsync(server, meta, auth, code!, auth.CodeVerifier!, redirectUri, ct);

            auth.AccessToken = tokens.AccessToken;
            auth.RefreshToken = tokens.RefreshToken;
            auth.ExpiresAt = tokens.ExpiresAt;
            auth.CodeVerifier = null;
            auth.StateNonce = null;

            server.AuthConfigEncrypted = McpAuthConfigCodec.Encrypt(auth, _protector);
            server.Status = IntegrationEntity.StatusHealthy;
            server.LastCheckError = null;
            server.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);

            return FrontendUrl("authorized", server.McpServerId.ToString());
        }
        catch (Exception ex) when (CallerCancellation.Applies(ct))
        {
            // The caller stopped waiting: cancellation, not an error result to retry or store.
            CallerCancellation.Throw(ex, ct);
            throw;
        }
        catch (Exception ex) when (EgressRefusedException.FindIncludingRedirectSearch(ex) is { } refused)
        {
            // The egress policy refused the metadata or token endpoint. Re-authorizing cannot fix
            // that, so the server is not marked needs_authorization; the outcome is its own code. An
            // exchange failure that could not be inspected in full is final the same way.
            _logger.LogWarning("mcp.oauth.callback_egress_refused server={Server} reason={Reason}", server.McpServerId, refused.Reason);
            return FrontendUrl("error", EgressRefusedException.Code);
        }
        catch (Exception ex) when (RedirectRefusedException.Search(ex).Refusal is { } redirect)
        {
            // The metadata or token endpoint answered with a redirect. As with an egress refusal,
            // authorizing again would meet the same redirect: the status is left alone, and the
            // outcome is the refusal's own code.
            _logger.LogWarning("mcp.oauth.callback_redirect_refused server={Server} status={Status} reason={Reason}",
                server.McpServerId, redirect.StatusCode, redirect.Reason);
            return FrontendUrl("error", RedirectRefusedException.Code);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("mcp.oauth.callback_exchange_failed server={Server} error={Error}",
                server.McpServerId, ex.GetType().Name);
            await MarkNeedsAuthAsync(server, ct);
            return FrontendUrl("error", "exchange_failed");
        }
    }

    // A refusal by the egress policy during the authorize start: final, fixed text, the egress code.
    private McpOAuthStartResult Refused(McpServer server, EgressRefusedException refused, string stage)
    {
        _logger.LogWarning("mcp.oauth.start_egress_refused server={Server} stage={Stage} reason={Reason}", server.McpServerId, stage, refused.Reason);
        return new McpOAuthStartResult(null, refused.PublicMessage, EgressRefusedException.Code);
    }

    // A refused redirect during the authorize start: final, fixed text, the redirect code.
    private McpOAuthStartResult Redirected(McpServer server, RedirectRefusedException redirect, string stage)
    {
        _logger.LogWarning("mcp.oauth.start_redirect_refused server={Server} stage={Stage} status={Status} reason={Reason}",
            server.McpServerId, stage, redirect.StatusCode, redirect.Reason);
        return new McpOAuthStartResult(null,
            $"OAuth {stage}: {redirect.Message} (the server answered HTTP {redirect.StatusCode})", RedirectRefusedException.Code);
    }

    // A registration failure the OAuth service reported. Its text already starts with the stage when
    // it built the message itself, so the prefix is added only when it is missing.
    internal static string RegistrationFailure(string message)
    {
        const string Prefix = "dynamic client registration failed";
        return message.StartsWith(Prefix, StringComparison.Ordinal) ? message : $"{Prefix}: {message}";
    }

    // Any other failure: its text can carry a URL or remote content, so the admin gets fixed text and
    // a reference that matches the log line, which has the server id and the exception type only.
    private McpOAuthStartResult Unexpected(McpServer server, Exception ex, string stage)
    {
        var reference = Guid.NewGuid().ToString("N")[..12];
        _logger.LogWarning("mcp.oauth.start_failed server={Server} stage={Stage} error={Error} reference={Reference}",
            server.McpServerId, stage, ex.GetType().Name, reference);
        return new McpOAuthStartResult(null, $"OAuth {stage} failed (reference {reference}); see the server log");
    }

    private Task<McpServer?> FindAsync(Guid id, CancellationToken ct) =>
        _db.McpServers.FirstOrDefaultAsync(s => s.McpServerId == id && s.IsActive, ct);

    private async Task MarkNeedsAuthAsync(McpServer server, CancellationToken ct)
    {
        server.Status = McpServer.StatusNeedsAuthorization;
        server.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    private static string BuildAuthorizationUrl(
        string authEndpoint, McpAuthConfig auth, string redirectUri, string state, string challenge, McpOAuthMetadata meta)
    {
        var scopes = McpOAuthService.SplitScopes(auth.Scope) is { Count: > 0 } own ? own : meta.ScopesSupported;
        var q = new List<string>
        {
            "response_type=code",
            "client_id=" + Uri.EscapeDataString(auth.ClientId ?? string.Empty),
            "redirect_uri=" + Uri.EscapeDataString(redirectUri),
            "state=" + Uri.EscapeDataString(state),
            "code_challenge=" + Uri.EscapeDataString(challenge),
            "code_challenge_method=S256",
        };
        if (scopes is { Count: > 0 }) q.Add("scope=" + Uri.EscapeDataString(string.Join(' ', scopes)));

        var sep = authEndpoint.Contains('?') ? "&" : "?";
        return authEndpoint + sep + string.Join('&', q);
    }

    private string FrontendUrl(string key, string value)
    {
        var origins = _config.GetSection("Cors:AllowedOrigins").Get<string[]>();
        var baseUrl = (origins is { Length: > 0 } ? origins[0] : "http://localhost:5173").TrimEnd('/');
        return $"{baseUrl}/admin/mcp?mcp_{key}={Uri.EscapeDataString(value)}";
    }
}
