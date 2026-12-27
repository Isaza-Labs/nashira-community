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
// verifier, the nonce and the initiating admin (all inside the encrypted auth
// config), and returns the authorization_url. `HandleCallbackAsync`
// (anonymous, CSRF-checked via the signed state + stored nonce) exchanges the
// code for tokens and stores them encrypted. State is a purpose-scoped,
// time-limited DataProtection token, so no server-side session row is needed.
//
// The callback binding:
//   - the route's server id must equal the server id inside the signed state;
//   - the pending authorization (verifier + nonce) is claimed with one conditional
//     update on the encrypted auth config before the outbound token exchange, so
//     exactly one of several concurrent callbacks gets to exchange the code, and no
//     database transaction is held open while the remote call runs;
//   - claiming consumes it: an error callback, a missing code, a refused or failed
//     exchange, all leave nothing to replay, and a new attempt needs a fresh start;
//   - it completes only while the admin who started it still exists, is active and
//     is still an admin. A pending authorization with no initiator recorded (started
//     before this binding existed) is consumed and refused.
// A stale or replayed state (no matching pending authorization) changes nothing, so it
// cannot downgrade a healthy server.
public interface IMcpOAuthFlowService
{
    Task<McpOAuthStartResult> StartAsync(Guid mcpServerId, Guid initiatedBy, string redirectUri, CancellationToken ct = default);
    Task<string> HandleCallbackAsync(Guid routeServerId, string? code, string? state, string? error, string redirectUriFallback, CancellationToken ct = default);
}

public sealed class McpOAuthFlowService : IMcpOAuthFlowService
{
    private const string StatePurpose = "nashira.mcp.oauth-state";
    private static readonly TimeSpan StateTtl = TimeSpan.FromMinutes(10);
    private const string AdminRole = McpAuthConfigWriter.AdminRole;

    // Tests only: called after the pending authorization was read and matched, right before it is claimed,
    // so concurrent callbacks can be lined up at the real claim boundary.
    internal Func<Task>? BeforeClaim { get; set; }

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
        Guid mcpServerId, Guid initiatedBy, string redirectUri, CancellationToken ct = default)
    {
        if (initiatedBy == Guid.Empty)
            return new McpOAuthStartResult(null, "Authorize must be started by a signed-in admin.");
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

        // The config as it was read before discovery and registration: the start is stored only over it.
        var startedFrom = server.AuthConfigEncrypted;
        var (verifier, challenge) = _oauth.GeneratePkce();
        var nonce = _oauth.GenerateNonce();
        auth.CodeVerifier = verifier;
        auth.StateNonce = nonce;
        auth.PendingInitiatedBy = initiatedBy;
        auth.RedirectUri = redirectUri;
        auth.TokenUrl ??= meta.TokenEndpoint;
        auth.AuthorizationEndpoint ??= meta.AuthorizationEndpoint;
        auth.PendingBinding = PendingBinding(server, auth);

        // Bound to the server settings discovery and registration ran against, checked in the same statement: an
        // admin edit of the endpoint, linked credential, network settings or auth type meanwhile leaves the
        // encrypted config as it was, so comparing the ciphertext alone would not notice it.
        if (!await McpAuthConfigWriter.ReplaceAsync(_db, server, startedFrom, McpAuthConfigCodec.Encrypt(auth, _protector),
                new McpAuthConfigWriter.Options
                {
                    Status = McpServer.StatusNeedsAuthorization,
                    RequireBinding = McpAuthConfigWriter.ServerBinding.Of(server),
                    RequireAuthType = server.AuthType,
                }, ct))
            return new McpOAuthStartResult(null, "The server's configuration changed while Authorize was starting; try again.");

        var statePayload = JsonSerializer.Serialize(new { s = mcpServerId, n = nonce });
        var state = _stateProtector.Protect(statePayload, StateTtl);

        // Built from the checked URI, so the browser reads what was checked.
        var url = BuildAuthorizationUrl(authorizationEndpoint!.AbsoluteUri, auth, redirectUri, state, challenge, meta);
        return new McpOAuthStartResult(url, null);
    }

    public async Task<string> HandleCallbackAsync(
        Guid routeServerId, string? code, string? state, string? error, string redirectUriFallback, CancellationToken ct = default)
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

        // A state minted for one server is only good on that server's own callback route.
        if (serverId != routeServerId)
        {
            _logger.LogWarning("mcp.oauth.callback_refused server={Server} reason=route_mismatch", routeServerId);
            return FrontendUrl("error", "invalid_callback");
        }

        var server = await FindAsync(serverId, ct);
        if (server is null) return FrontendUrl("error", "server_not_found");
        var pendingCipher = server.AuthConfigEncrypted;
        var auth = McpAuthConfigCodec.Decrypt(pendingCipher, _protector);

        // Only a callback that matches a LIVE pending authorization (the one-time
        // verifier is still stored and the nonce matches) may mutate the server's
        // status. A stale or replayed (but validly signed, within-TTL) state
        // (e.g. after a successful authorize cleared the verifier) must not be
        // able to downgrade a healthy server to needs_authorization.
        var isPending = !string.IsNullOrEmpty(auth.CodeVerifier)
            && string.Equals(nonce, auth.StateNonce, StringComparison.Ordinal);
        if (!isPending) return FrontendUrl("error", "invalid_callback");

        // Claim it: one conditional update from exactly the config just read to the same config without
        // the verifier, the nonce and the initiator. Only one concurrent callback can win; every other one
        // (and any later replay) finds no pending authorization. From here on, whatever happens, nothing is
        // left to replay: a new attempt needs a fresh oauth/start.
        var verifier = auth.CodeVerifier!;
        var initiatedBy = auth.PendingInitiatedBy;
        var binding = auth.PendingBinding;
        // The server-row settings as this callback loaded them (checked against the binding below; the final write
        // requires them), the claim this callback records, and the generation its grant will carry once stored.
        // The claim does not change the installed grant's generation: a token refresh of that grant running
        // meanwhile still stores its rotated refresh token, even if this callback then fails or is denied.
        var serverBinding = McpAuthConfigWriter.ServerBinding.Of(server);
        var claimId = Guid.NewGuid().ToString("N");
        var generation = Guid.NewGuid().ToString("N");
        string? claimGeneration = null;
        if (BeforeClaim is { } beforeClaim) await beforeClaim();
        // A token refresh may rewrite the config (new tokens, same pending authorization) between the read
        // and the claim; the claim is then retried over the newer bytes as long as they still hold this very
        // pending authorization. Anything else (another callback claimed it, a new start replaced it) refuses.
        byte[]? claimedCipher = null;
        var current = pendingCipher;
        for (var attempt = 0; attempt < 3 && claimedCipher is null; attempt++)
        {
            var claimed = McpAuthConfigCodec.Decrypt(current, _protector);
            claimed.ClearPendingAuthorization();
            claimed.AuthorizationClaim = claimId;
            var candidate = McpAuthConfigCodec.Encrypt(claimed, _protector);
            if (await McpAuthConfigWriter.ReplaceAsync(_db, server, current, candidate, null, ct))
            {
                claimedCipher = candidate;
                claimGeneration = claimed.AuthorizationGeneration;
                auth = claimed;
                break;
            }
            var latest = await CurrentConfigAsync(server.McpServerId, ct);
            var latestAuth = McpAuthConfigCodec.Decrypt(latest, _protector);
            if (latest is null || latestAuth.CodeVerifier != verifier || latestAuth.StateNonce != nonce) break;
            current = latest;
        }
        if (claimedCipher is null)
        {
            _logger.LogWarning("mcp.oauth.callback_refused server={Server} reason=already_claimed", server.McpServerId);
            return FrontendUrl("error", "invalid_callback");
        }

        // Still the configuration it was started for: authorization-code OAuth, and the same endpoint,
        // endpoints, client, redirect and network settings (a change to any of them invalidates it).
        if (!string.Equals(server.AuthType, McpServer.AuthOAuthAuthorizationCode, StringComparison.OrdinalIgnoreCase)
            || binding is null || !string.Equals(binding, PendingBinding(server, auth), StringComparison.Ordinal))
        {
            _logger.LogWarning("mcp.oauth.callback_refused server={Server} reason=configuration_changed", server.McpServerId);
            return FrontendUrl("error", "invalid_callback");
        }

        // The admin who started it must still be an active admin. A pending authorization from before the
        // initiator was recorded has none, and is refused the same way.
        var refusal = await InitiatorRefusalAsync(initiatedBy, ct);
        if (refusal is not null)
        {
            _logger.LogWarning("mcp.oauth.callback_refused server={Server} reason={Reason}", server.McpServerId, refusal);
            return FrontendUrl("error", "invalid_callback");
        }

        if (!string.IsNullOrEmpty(error))
        {
            await MarkNeedsAuthAsync(server, claimedCipher, ct);
            return FrontendUrl("error", error!);
        }
        if (string.IsNullOrEmpty(code))
        {
            await MarkNeedsAuthAsync(server, claimedCipher, ct);
            return FrontendUrl("error", "invalid_callback");
        }

        try
        {
            var meta = await _oauth.ResolveMetadataAsync(server, auth, ct);
            var redirectUri = string.IsNullOrEmpty(auth.RedirectUri) ? redirectUriFallback : auth.RedirectUri!;
            var tokens = await _oauth.ExchangeCodeAsync(server, meta, auth, code!, verifier, redirectUri, ct);

            // Stored over the config this callback claimed. The final write re-checks, in the same statement,
            // that the initiator is still an active admin, the server still uses authorization-code OAuth and
            // still has the endpoint, linked credential and network settings this callback was checked against:
            // authority lost, or the server reconfigured, during the exchange stops it. If the config changed
            // meanwhile, the tokens are merged into the newer config only when that change was a token refresh (no
            // new pending authorization, this callback's claim still recorded, the same authorization generation as
            // at the claim, same configuration binding, initiator still an admin); a newer start, a newer claim, a
            // newer completed authorization or a configuration change stands, and these tokens are dropped.
            // Storing them installs a new generation and removes the claim.
            var target = claimedCipher;
            var stored = false;
            for (var attempt = 0; attempt < 3 && !stored; attempt++)
            {
                var completed = McpAuthConfigCodec.Decrypt(target, _protector);
                completed.AccessToken = tokens.AccessToken;
                completed.RefreshToken = tokens.RefreshToken;
                completed.ExpiresAt = tokens.ExpiresAt;
                completed.AuthorizationGeneration = generation;
                completed.AuthorizationClaim = null;
                stored = await McpAuthConfigWriter.ReplaceAsync(_db, server, target, McpAuthConfigCodec.Encrypt(completed, _protector),
                    new McpAuthConfigWriter.Options
                    {
                        Status = IntegrationEntity.StatusHealthy,
                        ClearLastError = true,
                        RequireActiveAdmin = initiatedBy,
                        RequireAuthType = McpServer.AuthOAuthAuthorizationCode,
                        RequireBinding = serverBinding,
                    }, ct);
                if (stored) break;

                var latestRow = await _db.McpServers.AsNoTracking()
                    .FirstOrDefaultAsync(x => x.McpServerId == server.McpServerId && x.IsActive, ct);
                if (latestRow is null || await InitiatorRefusalAsync(initiatedBy, ct) is not null) break;
                var latestAuth = McpAuthConfigCodec.Decrypt(latestRow.AuthConfigEncrypted, _protector);
                if (latestAuth.HasPendingAuthorization
                    || !string.Equals(latestAuth.AuthorizationClaim, claimId, StringComparison.Ordinal)
                    || !string.Equals(latestAuth.AuthorizationGeneration, claimGeneration, StringComparison.Ordinal)
                    || McpAuthConfigWriter.ServerBinding.Of(latestRow) != serverBinding
                    || !string.Equals(latestRow.AuthType, McpServer.AuthOAuthAuthorizationCode, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(binding, PendingBinding(latestRow, latestAuth), StringComparison.Ordinal))
                    break;
                target = latestRow.AuthConfigEncrypted;
            }
            if (!stored)
            {
                _logger.LogWarning("mcp.oauth.callback_superseded server={Server}", server.McpServerId);
                return FrontendUrl("error", "invalid_callback");
            }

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
            await MarkNeedsAuthAsync(server, claimedCipher, ct);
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

    // Null when the user who started the pending authorization may still complete it; otherwise the reason
    // category for the log (never shown to the anonymous caller).
    private async Task<string?> InitiatorRefusalAsync(Guid? initiatedBy, CancellationToken ct)
    {
        if (initiatedBy is not { } userId || userId == Guid.Empty) return "no_initiator_recorded";
        var user = await _db.Users.AsNoTracking()
            .Where(u => u.UserId == userId)
            .Select(u => new { u.IsActive, u.Role })
            .FirstOrDefaultAsync(ct);
        if (user is null) return "initiator_missing";
        if (!user.IsActive) return "initiator_inactive";
        if (!string.Equals(user.Role, AdminRole, StringComparison.Ordinal)) return "initiator_not_admin";
        return null;
    }

    private async Task<byte[]?> CurrentConfigAsync(Guid serverId, CancellationToken ct) =>
        (await _db.McpServers.AsNoTracking()
            .Where(s => s.McpServerId == serverId && s.IsActive)
            .Select(s => new { s.AuthConfigEncrypted })
            .FirstOrDefaultAsync(ct))?.AuthConfigEncrypted;

    // Marks the server needs_authorization after a failed callback, only while its config is still the one
    // this callback claimed: a newer authorization (or any other change) made meanwhile is not downgraded.
    private async Task MarkNeedsAuthAsync(McpServer server, byte[]? claimedCipher, CancellationToken ct)
    {
        if (!await McpAuthConfigWriter.ReplaceAsync(_db, server, claimedCipher, claimedCipher,
                new McpAuthConfigWriter.Options { Status = McpServer.StatusNeedsAuthorization }, ct))
            _logger.LogInformation("mcp.oauth.callback_status_superseded server={Server}", server.McpServerId);
    }

    // What a pending authorization is bound to: the server, its endpoint, auth type and network settings,
    // the linked credential, and the authorization endpoint, token endpoint, client and redirect the start
    // used. A hash, stored with the pending authorization inside the encrypted config.
    internal static string PendingBinding(McpServer server, McpAuthConfig auth)
    {
        var material = string.Join('\n',
            server.McpServerId.ToString("N"), server.Url ?? string.Empty, (server.AuthType ?? string.Empty).ToLowerInvariant(),
            server.AuthCredentialId?.ToString("N") ?? string.Empty, server.AllowPrivateNetwork ? "1" : "0",
            server.TlsSkipVerify ? "1" : "0", auth.AuthorizationEndpoint ?? string.Empty, auth.TokenUrl ?? string.Empty,
            auth.ClientId ?? string.Empty, auth.RedirectUri ?? string.Empty);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(material)));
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
