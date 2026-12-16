using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using nashira_backend.Data.Models;
using nashira_backend.Services.Net;

namespace nashira_backend.Services.Mcp;

// Ported 1:1 from FlowWeaver (Services/Mcp/McpOAuthService.cs). Mechanical
// adaptations only: namespaces, TlsSkipVerify casing, and McpAuthConfig's field
// names (FW's token_endpoint/scopes list are Nashira's token_url/scope string).

// Resolved OAuth 2.1 endpoints for an MCP server's authorization server.
public sealed record McpOAuthMetadata(
    string? AuthorizationEndpoint,
    string TokenEndpoint,
    string? RegistrationEndpoint,
    IReadOnlyList<string>? ScopesSupported);

// Tokens obtained from a grant.
public sealed record McpOAuthTokens(string AccessToken, string? RefreshToken, DateTime? ExpiresAt);

// The OAuth 2.1 client mechanics: metadata discovery, Dynamic Client
// Registration, PKCE, and the token-endpoint grants (client-credentials,
// authorization-code, refresh). Stateless HTTP — persistence of the returned
// tokens is the caller's job (McpTokenService / the callback endpoint).
public interface IMcpOAuthService
{
    Task<McpOAuthMetadata> ResolveMetadataAsync(McpServer server, McpAuthConfig auth, CancellationToken ct = default);
    Task<(string clientId, string? clientSecret)> RegisterClientAsync(
        McpServer server, string registrationEndpoint, string redirectUri, CancellationToken ct = default);
    Task<McpOAuthTokens> ClientCredentialsAsync(
        McpServer server, McpOAuthMetadata meta, McpAuthConfig auth, CancellationToken ct = default);
    Task<McpOAuthTokens> ExchangeCodeAsync(
        McpServer server, McpOAuthMetadata meta, McpAuthConfig auth,
        string code, string codeVerifier, string redirectUri, CancellationToken ct = default);
    Task<McpOAuthTokens> RefreshAsync(
        McpServer server, McpOAuthMetadata meta, McpAuthConfig auth, string refreshToken, CancellationToken ct = default);

    (string verifier, string challenge) GeneratePkce();
    string GenerateNonce();
}

public sealed class McpOAuthService : IMcpOAuthService
{
    // Per-request budget for the OAuth endpoints (settable by tests only).
    internal TimeSpan HttpTimeout { get; init; } = TimeSpan.FromSeconds(20);

    private readonly IHttpClientFactory _httpFactory;
    private readonly IUrlGuard _urlGuard;
    private readonly ILogger<McpOAuthService> _logger;

    public McpOAuthService(IHttpClientFactory httpFactory, IUrlGuard urlGuard, ILogger<McpOAuthService> logger)
    {
        _httpFactory = httpFactory;
        _urlGuard = urlGuard;
        _logger = logger;
    }

    // ── PKCE + state ──────────────────────────────────────────────────────

    public (string verifier, string challenge) GeneratePkce()
    {
        var bytes = new byte[32];
        RandomNumberGenerator.Fill(bytes);
        var verifier = Base64Url(bytes);
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return (verifier, challenge);
    }

    public string GenerateNonce()
    {
        var bytes = new byte[16];
        RandomNumberGenerator.Fill(bytes);
        return Base64Url(bytes);
    }

    // ── metadata discovery ────────────────────────────────────────────────

    public async Task<McpOAuthMetadata> ResolveMetadataAsync(McpServer server, McpAuthConfig auth, CancellationToken ct = default)
    {
        // Manually-configured endpoints win — no discovery round-trip needed.
        if (!string.IsNullOrWhiteSpace(auth.TokenUrl))
        {
            return new McpOAuthMetadata(auth.AuthorizationEndpoint, auth.TokenUrl!.Trim(), null, SplitScopes(auth.Scope));
        }

        // A client secret the admin configured belongs to one authorization server, which the admin knows and the MCP
        // server's metadata does not get to choose: discovery would let whoever controls that metadata receive the
        // secret (and every code and refresh token after it). So a configured secret needs a configured token_url.
        if (!string.IsNullOrWhiteSpace(auth.ClientSecret))
            throw new McpOAuthFailedException(
                "a client_secret is configured but token_url is not; set token_url (and authorization_endpoint) explicitly.");

        var discovered = await DiscoverAsync(server, ct)
            ?? throw new McpOAuthFailedException(
                "could not discover the OAuth authorization server; set token_url (and authorization_endpoint) manually.");
        return discovered;
    }

    private async Task<McpOAuthMetadata?> DiscoverAsync(McpServer server, CancellationToken ct)
    {
        if (!Uri.TryCreate(server.Url, UriKind.Absolute, out var serverUri)) return null;
        var origin = serverUri.GetLeftPart(UriPartial.Authority);

        // RFC 9728: the protected resource points at its authorization server(s).
        string authServer = origin;
        var prm = await TryGetJsonAsync(server, $"{origin}/.well-known/oauth-protected-resource", ct);
        if (prm is { } p && p.TryGetProperty("authorization_servers", out var arr)
            && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0
            && arr[0].GetString() is { Length: > 0 } first)
        {
            authServer = first.TrimEnd('/');
        }
        // Endpoints named by metadata are chosen by the remote side: each must be https, or on the configured server's
        // own origin (a plain-http lab server may keep its own token endpoint).
        if (!DiscoveredEndpointAllowed(authServer, serverUri))
            throw new McpOAuthFailedException(
                "the server's OAuth metadata names an authorization server that is not https; set token_url manually.");

        // RFC 8414 / OIDC: the AS metadata document.
        var asm = await TryGetJsonAsync(server, $"{authServer}/.well-known/oauth-authorization-server", ct)
                  ?? await TryGetJsonAsync(server, $"{authServer}/.well-known/openid-configuration", ct);
        if (asm is not { } m) return null;

        // RFC 8414 §3.3: the metadata's issuer must be the authorization server it was fetched for; otherwise it is
        // somebody else's document and none of its endpoints is used.
        var issuer = GetStr(m, "issuer")?.TrimEnd('/');
        if (!string.Equals(issuer, authServer, StringComparison.Ordinal))
            throw new McpOAuthFailedException(
                "the authorization server's metadata names a different issuer; set token_url (and authorization_endpoint) manually.");

        var tokenEndpoint = GetStr(m, "token_endpoint");
        if (string.IsNullOrEmpty(tokenEndpoint)) return null;
        var registrationEndpoint = GetStr(m, "registration_endpoint");
        if (!DiscoveredEndpointAllowed(tokenEndpoint, serverUri)
            || (registrationEndpoint is not null && !DiscoveredEndpointAllowed(registrationEndpoint, serverUri)))
            throw new McpOAuthFailedException(
                "the authorization server's metadata names a token or registration endpoint that is not https; set token_url manually.");

        return new McpOAuthMetadata(
            GetStr(m, "authorization_endpoint"),
            tokenEndpoint!,
            registrationEndpoint,
            GetStrArray(m, "scopes_supported"));
    }

    /// <summary>
    /// Whether a URL taken from discovery metadata may be used: an absolute https URL without user information, or a
    /// URL on the configured MCP server's own origin (scheme, host and port).
    /// </summary>
    internal static bool DiscoveredEndpointAllowed(string? url, Uri serverUri)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.UserInfo.Length > 0) return false;
        if (u.Scheme == Uri.UriSchemeHttps) return true;
        return string.Equals(u.GetLeftPart(UriPartial.Authority), serverUri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);
    }

    // ── Dynamic Client Registration (RFC 7591) ────────────────────────────

    public async Task<(string clientId, string? clientSecret)> RegisterClientAsync(
        McpServer server, string registrationEndpoint, string redirectUri, CancellationToken ct = default)
    {
        await _urlGuard.EnsureAllowedAsync(registrationEndpoint, server.AllowPrivateNetwork, ct);

        var payload = JsonSerializer.Serialize(new
        {
            client_name = "nashira",
            redirect_uris = new[] { redirectUri },
            grant_types = new[] { "authorization_code", "refresh_token" },
            response_types = new[] { "code" },
            token_endpoint_auth_method = "none", // public client + PKCE
        });

        var http = ClientFor(server);
        using var cts = Budget(ct);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var req = new HttpRequestMessage(HttpMethod.Post, registrationEndpoint) { Content = content };
        using var resp = await http.SendGuardedAsync(req, cts.Token, ct);
        var body = await resp.Content.ReadAsStringAsync(cts.Token);
        if (!resp.IsSuccessStatusCode)
            throw new McpOAuthFailedException($"dynamic client registration failed (HTTP {(int)resp.StatusCode}{OAuthErrorSuffix(body)})");

        using var doc = JsonDocument.Parse(body);
        var clientId = GetStr(doc.RootElement, "client_id");
        if (string.IsNullOrEmpty(clientId))
            throw new McpOAuthFailedException("registration response had no client_id.");
        return (clientId!, GetStr(doc.RootElement, "client_secret"));
    }

    // ── grants ────────────────────────────────────────────────────────────

    public Task<McpOAuthTokens> ClientCredentialsAsync(
        McpServer server, McpOAuthMetadata meta, McpAuthConfig auth, CancellationToken ct = default)
    {
        var form = new Dictionary<string, string> { ["grant_type"] = "client_credentials" };
        AddClientAuth(form, auth);
        AddScope(form, auth, meta);
        return PostTokenAsync(server, meta.TokenEndpoint, form, ct);
    }

    public Task<McpOAuthTokens> ExchangeCodeAsync(
        McpServer server, McpOAuthMetadata meta, McpAuthConfig auth,
        string code, string codeVerifier, string redirectUri, CancellationToken ct = default)
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["code_verifier"] = codeVerifier,
        };
        AddClientAuth(form, auth);
        return PostTokenAsync(server, meta.TokenEndpoint, form, ct);
    }

    public Task<McpOAuthTokens> RefreshAsync(
        McpServer server, McpOAuthMetadata meta, McpAuthConfig auth, string refreshToken, CancellationToken ct = default)
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
        };
        AddClientAuth(form, auth);
        return PostTokenAsync(server, meta.TokenEndpoint, form, ct);
    }

    private async Task<McpOAuthTokens> PostTokenAsync(
        McpServer server, string tokenEndpoint, Dictionary<string, string> form, CancellationToken ct)
    {
        await _urlGuard.EnsureAllowedAsync(tokenEndpoint, server.AllowPrivateNetwork, ct);

        var http = ClientFor(server);
        using var cts = Budget(ct);
        using var content = new FormUrlEncodedContent(form);
        using var req = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint) { Content = content };
        using var resp = await http.SendGuardedAsync(req, cts.Token, ct);
        var body = await resp.Content.ReadAsStringAsync(cts.Token);
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogWarning("mcp.oauth.token_failed server={Server} status={Status}", server.McpServerId, (int)resp.StatusCode);
            throw new McpOAuthFailedException($"token endpoint returned HTTP {(int)resp.StatusCode}{OAuthErrorSuffix(body)}");
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var accessToken = GetStr(root, "access_token");
        if (string.IsNullOrEmpty(accessToken))
            throw new McpOAuthFailedException("token endpoint response had no access_token.");

        DateTime? expiresAt = root.TryGetProperty("expires_in", out var ei) && ei.TryGetInt32(out var secs)
            ? DateTime.UtcNow.AddSeconds(secs)
            : null;
        return new McpOAuthTokens(accessToken!, GetStr(root, "refresh_token"), expiresAt);
    }

    // ── helpers ───────────────────────────────────────────────────────────

    private HttpClient ClientFor(McpServer server)
        => _httpFactory.CreateClient(McpHttpClients.For(server.TlsSkipVerify, server.AllowPrivateNetwork));

    private RequestBudget Budget(CancellationToken ct) => RequestBudget.Start(ct, HttpTimeout);

    private async Task<JsonElement?> TryGetJsonAsync(McpServer server, string url, CancellationToken ct)
    {
        try
        {
            await _urlGuard.EnsureAllowedAsync(url, server.AllowPrivateNetwork, ct);
            var http = ClientFor(server);
            using var cts = Budget(ct);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await http.SendGuardedAsync(req, cts.Token, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var body = await resp.Content.ReadAsStringAsync(cts.Token);
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.Clone();
        }
        catch (RedirectRefusedException)
        {
            // A probe that is redirected is not "no metadata here": the endpoint has to be configured at
            // its final address (or token_url set by hand), so the refusal reaches the caller.
            throw;
        }
        catch (Exception ex) when (EgressRefusedException.Find(ex) is { } refused)
        {
            // The egress policy refused the probe's address. That is not "no metadata here"
            // either: the same refusal would meet every other probe and every retry. It reaches the
            // caller after this one probe, as the refusal itself (fixed text, no host), so the token
            // service treats it as final instead of marking the server needs_authorization and the
            // MCP request going out without a bearer.
            _logger.LogWarning("mcp.oauth.discovery_egress_refused server={Server} reason={Reason}", server.McpServerId, refused.Reason);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(refused).Throw();
            throw; // unreachable
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The probe URL can come from the remote's own metadata, and the exception text can carry
            // its host: only the server id and the failure type are logged.
            _logger.LogDebug("mcp.oauth.discovery_probe_failed server={Server} error={Error}", server.McpServerId, ex.GetType().Name);
            return null;
        }
    }

    // A failed registration or token response is remote-chosen text. Only the standard OAuth error
    // code (RFC 6749 section 5.2: lowercase letters and underscores) is kept, and only when the body
    // carries one in that shape; nothing else from the body is repeated.
    internal static string OAuthErrorSuffix(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String
                && e.GetString() is { Length: > 0 and <= 64 } code
                && code.All(c => c is (>= 'a' and <= 'z') or '_'))
                return $", error={code}";
        }
        catch (JsonException) { }
        return string.Empty;
    }

    private static void AddClientAuth(Dictionary<string, string> form, McpAuthConfig auth)
    {
        if (!string.IsNullOrEmpty(auth.ClientId)) form["client_id"] = auth.ClientId!;
        if (!string.IsNullOrEmpty(auth.ClientSecret)) form["client_secret"] = auth.ClientSecret!;
    }

    private static void AddScope(Dictionary<string, string> form, McpAuthConfig auth, McpOAuthMetadata meta)
    {
        var scopes = SplitScopes(auth.Scope) is { Count: > 0 } own ? own : meta.ScopesSupported;
        if (scopes is { Count: > 0 }) form["scope"] = string.Join(' ', scopes);
    }

    internal static IReadOnlyList<string>? SplitScopes(string? scope)
        => string.IsNullOrWhiteSpace(scope)
            ? null
            : scope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string? GetStr(JsonElement el, string key)
        => el.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static IReadOnlyList<string>? GetStrArray(JsonElement el, string key)
    {
        if (!el.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.Array) return null;
        var list = new List<string>();
        foreach (var item in v.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s) list.Add(s);
        return list.Count > 0 ? list : null;
    }
}

/// <summary>
/// An OAuth step failed for a reason this service states in its own words: an HTTP status, a
/// standard OAuth error code, a missing field, or that discovery found nothing. The message never
/// carries a URL or remote text, so it may be shown to the admin as it is. Every other failure
/// (transport, parsing) is reported by its caller with fixed text.
/// </summary>
public sealed class McpOAuthFailedException(string message) : InvalidOperationException(message);
