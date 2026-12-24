using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Net;
using IntegrationEntity = nashira_backend.Data.Models.Integration;

namespace nashira_backend.Services.Integration;

public interface IIntegrationOAuthTokenService
{
    // A token granted from stored secrets (a ${secret:...} reference in the OAuth
    // settings) is secret-derived material: only a caller who may resolve stored secrets
    // (an authenticated admin) gets it, whether it is freshly granted or served from the
    // cache, and every use marks the current execution as holding resolved material so
    // the step's output is withheld. A denied caller gets a ForbiddenException
    // (secret_access_denied) and must stop, not retry. A token granted from literal or
    // credential-linked settings never involved a stored-secret lookup, so it keeps the
    // behavior it always had for every authenticated or background caller.
    Task<string> GetAccessTokenAsync(
        IntegrationEntity integration, IntegrationAuthConfig auth, ICurrentUser caller, CancellationToken ct);

    // Drops the cached token of one integration, so the next call obtains a fresh one.
    // Called after an integration is updated or deleted.
    void Invalidate(Guid integrationId);
}

// Obtains and caches OAuth2 client-credentials access tokens, one entry per integration (per caller audience
// where the grant depends on who resolves it, see CacheKey).
//
// Singleton with an in-memory cache: these tokens are short-lived and re-obtainable
// from credentials the admin already stored, so persisting them would add a second
// place for a bearer token to leak while buying only the first request after a
// restart. Refresh tokens — which cannot be re-derived — are a different problem and
// live encrypted on McpServer.
public sealed class IntegrationOAuthTokenService : IIntegrationOAuthTokenService
{
    // Renew this far before the reported expiry, so a token cannot expire in flight
    // between the check and the upstream receiving it.
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromSeconds(60);
    // Per-request budget (settable by tests only).
    internal TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(15);
    // The clock entries expire by (settable by tests only).
    internal Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;
    // How many entries the cache holds, expired ones not yet swept included (tests only).
    internal int CachedEntries => _cache.Count;

    // Where a cached token came from. Only Literal is served without an admin check;
    // an entry whose origin is not positively known is treated as secret-derived.
    private enum Provenance { Unknown = 0, Literal = 1, SecretDerived = 2 }

    // Fingerprint identifies the settings the token was granted under (see
    // SettingsFingerprint); an entry is only ever served for those same settings.
    private sealed record CacheEntry(string Token, DateTime ExpiresAtUtc, Provenance Provenance, string Fingerprint);

    // Partitioned by the caller's audience when what a grant resolves depends on who resolves it: settings that
    // reference stored secrets (a reference to an owner-only hub integration resolves for its owner only, and for
    // nobody acting for others), and any caller acting for others. Such a token is never served to another audience.
    // Owner is ConnectionAccess.OwnerIdentity(caller): the caller's id, or null when the caller is anonymous or acts
    // for others; ActsForOthers keeps a tainted run's entries apart. Literal settings (a linked credential's arrive
    // merged, read through the integration the caller already reached) grant the same token whoever asks: one shared
    // entry, (integration, null, false).
    private readonly record struct CacheKey(Guid IntegrationId, Guid? Owner, bool ActsForOthers);

    private readonly ConcurrentDictionary<CacheKey, CacheEntry> _cache = new();
    // One grant in flight per integration: a burst of calls on a cold cache would
    // otherwise fire N identical token requests, which some providers rate-limit.
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();

    private readonly IServiceScopeFactory _scopes;
    private readonly IUrlGuard _urlGuard;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<IntegrationOAuthTokenService> _logger;

    public IntegrationOAuthTokenService(
        IServiceScopeFactory scopes, IUrlGuard urlGuard,
        IHttpClientFactory httpFactory, ILogger<IntegrationOAuthTokenService> logger)
    {
        _scopes = scopes;
        _urlGuard = urlGuard;
        _httpFactory = httpFactory;
        _logger = logger;
    }

    public async Task<string> GetAccessTokenAsync(
        IntegrationEntity integration, IntegrationAuthConfig auth, ICurrentUser caller, CancellationToken ct)
    {
        var mayResolveStored = SecretAccessPolicy.MayResolveStored(caller);

        // Authorization comes before the cache is looked at and before any lookup: when
        // the settings name stored secrets, a caller who may not resolve them stops here.
        if (!mayResolveStored && UsesStoredSecrets(auth)) throw Denied(integration);

        var (token, provenance) = await GetOrGrantAsync(integration, auth, caller, mayResolveStored, ct);

        // Cache hits resolve nothing, so the resolver never marks them; a secret-derived
        // token is exactly as sensitive as the credentials it was granted from.
        // Settings that now name stored secrets make the token withheld even when it was
        // cached under settings that did not.
        if (provenance != Provenance.Literal || UsesStoredSecrets(auth)) SecretResolutionScope.MarkResolved();
        return token;
    }

    private ForbiddenException Denied(IntegrationEntity integration)
    {
        _logger.LogWarning("integration.oauth.denied integration={Integration}", integration.Name);
        return new ForbiddenException(SecretAccessPolicy.DeniedMessage, SecretResolver.AccessDeniedCode);
    }

    // True when any setting the grant resolves refers to the stored-secret store.
    private static bool UsesStoredSecrets(IntegrationAuthConfig auth) =>
        ReferencesStoredSecret(auth.TokenUrl)
        || ReferencesStoredSecret(auth.ClientId)
        || ReferencesStoredSecret(auth.ClientSecret);

    private static bool ReferencesStoredSecret(string? value) =>
        value is not null && value.Contains("${secret:", StringComparison.OrdinalIgnoreCase);

    private async Task<(string Token, Provenance Provenance)> GetOrGrantAsync(
        IntegrationEntity integration, IntegrationAuthConfig auth, ICurrentUser caller,
        bool mayResolveStored, CancellationToken ct)
    {
        var fingerprint = SettingsFingerprint(integration, auth);
        var key = KeyFor(integration, auth, caller);
        if (TryServeCached(integration, key, fingerprint, mayResolveStored, out var cached)) return cached;

        var gate = _gates.GetOrAdd(integration.IntegrationId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // Re-check: another caller may have obtained one while we waited.
            if (TryServeCached(integration, key, fingerprint, mayResolveStored, out cached)) return cached;

            var (token, lifetime, provenance) = await GrantAsync(integration, auth, caller, ct);

            // Not reachable for a caller the pre-check admitted, but the rule is stated
            // where the entry is created: a grant that touched stored secrets is never
            // cached or returned for a caller who may not resolve them.
            if (provenance != Provenance.Literal && !mayResolveStored) throw Denied(integration);

            var now = UtcNow();
            _cache[key] = new CacheEntry(token, now.Add(lifetime), provenance, fingerprint);
            // Each audience has an entry of its own, so callers that never return would leave theirs behind: every new
            // grant sweeps the expired ones (grants are rare, once per token lifetime per audience, so the sweep is too).
            EvictExpired(now);
            return (token, provenance);
        }
        finally
        {
            gate.Release();
        }
    }

    // Drops a cached token. The integration update and delete paths call this after
    // they save, so a settings change or a deletion takes effect on the next call instead
    // of whenever the old token happens to expire. The settings fingerprint already makes
    // a changed entry a miss; this also covers what the fingerprint does not see, such as
    // verify_ssl, allow_private_network or the integration being deleted.
    // Drops every expired entry, whichever integration and audience. Each removal is conditional on the entry being the
    // one seen, so an entry a concurrent grant has just stored in its place is never dropped.
    private void EvictExpired(DateTime now)
    {
        foreach (var pair in _cache)
            if (pair.Value.ExpiresAtUtc <= now) _cache.TryRemove(pair);
    }

    // Every audience's entry for the integration goes.
    public void Invalidate(Guid integrationId)
    {
        foreach (var key in _cache.Keys)
            if (key.IntegrationId == integrationId) _cache.TryRemove(key, out _);
    }

    // The cache partition a caller's tokens live in (see CacheKey). Reading the caller never throws here: a principal
    // whose identity cannot be read is taken as acting for others with no owner.
    private static CacheKey KeyFor(IntegrationEntity integration, IntegrationAuthConfig auth, ICurrentUser caller)
    {
        bool actsForOthers;
        Guid? owner;
        try
        {
            actsForOthers = caller.ActsForOthers;
            owner = ConnectionAccess.OwnerIdentity(caller);
        }
        catch (InvalidOperationException)
        {
            (actsForOthers, owner) = (true, null);
        }
        return UsesStoredSecrets(auth) || actsForOthers
            ? new CacheKey(integration.IntegrationId, owner, actsForOthers)
            : new CacheKey(integration.IntegrationId, null, false);
    }

    // Identifies the settings a token was granted under: the base URL the bearer is sent
    // to and the raw token_url, client_id, client_secret and scope. A token obtained under
    // other settings must not be served, or a rotated client secret would keep working
    // until the old token expired and a changed base URL would receive a bearer granted
    // for the old host. Each field is length-prefixed (null distinct from empty), so text
    // moving across a field boundary cannot produce the same input. Only the hash is kept,
    // and only in memory.
    //
    // Known limitation: a field that is a ${secret:...} reference is hashed as the
    // reference text, not the value it resolves to, so rotating the value of that stored
    // secret does not change the fingerprint. Such a token is served until it expires or
    // Invalidate is called. Credential-linked settings arrive here already merged, so a
    // rotated linked credential does change the fingerprint.
    internal static string SettingsFingerprint(IntegrationEntity integration, IntegrationAuthConfig auth)
    {
        var input = new StringBuilder();
        foreach (var field in new[] { integration.BaseUrl, auth.TokenUrl, auth.ClientId, auth.ClientSecret, auth.Scope })
        {
            if (field is null) input.Append("-1;");
            else input.Append(field.Length).Append(':').Append(field).Append(';');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input.ToString())));
    }

    // An entry granted under other settings is a miss, whoever the caller is: it is
    // dropped and the call falls through to a fresh grant, which the pre-check in
    // GetAccessTokenAsync and the resolver authorize against the CURRENT settings. That
    // holds for a non-admin too: a stale entry is never served and never decides the
    // outcome, so a stale secret-derived entry does not deny a caller whose current
    // settings are literal.
    //
    // For an entry that does match, the authorization decision is made on the entry
    // itself, before its token is handed out: anything but a positively literal entry
    // needs a caller who may resolve stored secrets, so an entry of unknown origin fails
    // closed. No production path stores an entry of unknown origin; the check is there so
    // a future one cannot be served by accident.
    private bool TryServeCached(
        IntegrationEntity integration, CacheKey key, string fingerprint, bool mayResolveStored,
        out (string Token, Provenance Provenance) served)
    {
        served = default;
        if (!_cache.TryGetValue(key, out var entry)) return false;
        if (entry.ExpiresAtUtc <= UtcNow())
        {
            // Expired: dropped now (only this entry, not one a concurrent grant stored meanwhile), and a miss.
            _cache.TryRemove(KeyValuePair.Create(key, entry));
            return false;
        }
        if (!string.Equals(entry.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            // Removes only this entry: one stored meanwhile by a concurrent grant under
            // the current settings is left alone.
            _cache.TryRemove(KeyValuePair.Create(key, entry));
            return false;
        }
        if (entry.Provenance != Provenance.Literal && !mayResolveStored) throw Denied(integration);
        served = (entry.Token, entry.Provenance);
        return true;
    }

    private async Task<(string Token, TimeSpan Lifetime, Provenance Provenance)> GrantAsync(
        IntegrationEntity integration, IntegrationAuthConfig auth, ICurrentUser caller, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(auth.TokenUrl))
            throw new InvalidOperationException(
                $"integration '{integration.Name}' uses oauth2_client_credentials but auth_config has no token_url");

        using var scope = _scopes.CreateScope();
        // A fresh scope has no HTTP context, so without this a background run would
        // resolve the client credentials as an anonymous caller. Authorization for
        // stored secrets was decided before this point; the resolver still applies its
        // own check to every lookup.
        // An unauthenticated background caller has no identity to carry over; it stays
        // unbound and anonymous, which the resolver denies for any stored-secret lookup.
        // A caller acting for others stays so in the child scope (as SubflowRunner carries it): the resolver there
        // must not reach the bound user's owner-only integrations either.
        if (caller.IsAuthenticated)
        {
            var childUser = scope.ServiceProvider.GetRequiredService<MutableCurrentUser>();
            childUser.Bind(caller.UserId, caller.Username, caller.Roles);
            if (caller.ActsForOthers) childUser.MarkActingForOthers();
        }
        var secrets = scope.ServiceProvider.GetRequiredService<ISecretResolver>();

        // Records whether this grant touched the stored-secret store; nested scopes taint
        // the caller's own scope as well, so the step's output is still withheld.
        using var provenanceProbe = new SecretResolutionScope();

        var tokenUrl = await secrets.SubstituteAsync(auth.TokenUrl!, ct);
        var clientId = await Resolve(secrets, auth.ClientId, ct);
        var clientSecret = await Resolve(secrets, auth.ClientSecret, ct);

        // The token endpoint receives the client secret, so it is exactly as much of
        // an SSRF target as the API itself.
        _urlGuard.EnsureSafe(tokenUrl, allowPrivate: integration.AllowPrivateNetwork);

        var client = _httpFactory.CreateClient(EgressClients.Name(
            integration.VerifySsl ? IntegrationHttpClients.Secure : IntegrationHttpClients.Insecure,
            integration.AllowPrivateNetwork));

        // client_secret_basic first: it keeps the secret out of the body, and every
        // compliant provider must support it. Some providers (e.g. Action1) reject
        // Basic outright, so a 400/401 gets one retry with the credentials in the
        // form body (client_secret_post).
        var (status, body) = await SendTokenRequestAsync(
            client, tokenUrl, auth, clientId, clientSecret, useBasicAuth: true, ct);
        if (status is 400 or 401)
        {
            _logger.LogInformation(
                "integration.oauth.basic_rejected integration={Integration} status={Status}; retrying with client_secret_post",
                integration.Name, status);
            (status, body) = await SendTokenRequestAsync(
                client, tokenUrl, auth, clientId, clientSecret, useBasicAuth: false, ct);
        }

        if (status is < 200 or >= 300)
        {
            _logger.LogWarning("integration.oauth.failed integration={Integration} status={Status}",
                integration.Name, status);
            // The body can echo the client_secret back on some providers, so it is
            // deliberately not included in the message.
            throw new InvalidOperationException(
                $"OAuth token request for '{integration.Name}' failed with HTTP {status}");
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (!root.TryGetProperty("access_token", out var at) || at.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException(
                $"OAuth token response for '{integration.Name}' has no access_token");

        var seconds = root.TryGetProperty("expires_in", out var exp) && exp.TryGetInt32(out var s) ? s : 3600;
        var lifetime = TimeSpan.FromSeconds(Math.Max(30, seconds)) - ExpiryMargin;
        if (lifetime <= TimeSpan.Zero) lifetime = TimeSpan.FromSeconds(30);

        // Literal only when nothing in the settings referred to the store AND the resolver
        // reports no lookup happened; either signal alone makes the token secret-derived.
        var provenance = UsesStoredSecrets(auth) || provenanceProbe.HasResolvedMaterial
            ? Provenance.SecretDerived
            : Provenance.Literal;

        return (at.GetString()!, lifetime, provenance);
    }

    private async Task<(int Status, string Body)> SendTokenRequestAsync(
        HttpClient client, string tokenUrl, IntegrationAuthConfig auth,
        string? clientId, string? clientSecret, bool useBasicAuth, CancellationToken ct)
    {
        var form = new Dictionary<string, string> { ["grant_type"] = "client_credentials" };
        if (!string.IsNullOrEmpty(auth.Scope)) form["scope"] = auth.Scope!;
        if (!useBasicAuth)
        {
            form["client_id"] = clientId ?? string.Empty;
            form["client_secret"] = clientSecret ?? string.Empty;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, tokenUrl)
        {
            Content = new FormUrlEncodedContent(form),
        };
        if (useBasicAuth)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}")));
        }

        using var cts = RequestBudget.Start(ct, RequestTimeout);

        using var response = await client.SendGuardedAsync(request, cts.Token, ct);
        var body = await response.Content.ReadAsStringAsync(cts.Token);
        return ((int)response.StatusCode, body);
    }

    private static async Task<string?> Resolve(ISecretResolver secrets, string? value, CancellationToken ct) =>
        string.IsNullOrEmpty(value) ? value : await secrets.SubstituteAsync(value, ct);
}

// Named clients for outbound integration traffic. The insecure variant accepts any
// TLS certificate (VerifySsl=false), which self-hosted appliances with private CAs
// need; it is opt-in per integration and never the default.
public static class IntegrationHttpClients
{
    public const string Secure = "integration";
    public const string Insecure = "integration-insecure";
}
