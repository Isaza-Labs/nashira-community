using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Security;
using CredentialEntity = nashira_backend.Data.Models.Credential;
using IntegrationEntity = nashira_backend.Data.Models.Integration;

namespace nashira_backend.Services.Integration;

// Parsed shape of Integration.AuthConfig. Every string field may arrive as a
// ${secret:secret:<name>:value} reference; IntegrationAuthApplier resolves them right
// before the request goes out, so plaintext exists only inside one call.
public sealed class IntegrationAuthConfig
{
    public const string MethodNone = "none";
    public const string MethodToken = "token";
    public const string MethodBearer = "bearer";
    public const string MethodBasic = "basic";
    public const string MethodApiKey = "api_key";
    public const string MethodOAuthClientCredentials = "oauth2_client_credentials";

    public static readonly string[] Methods =
    [
        MethodNone, MethodToken, MethodBearer, MethodBasic, MethodApiKey, MethodOAuthClientCredentials,
    ];

    [JsonPropertyName("method")] public string? Method { get; set; }
    [JsonPropertyName("token")] public string? Token { get; set; }
    [JsonPropertyName("username")] public string? Username { get; set; }
    [JsonPropertyName("password")] public string? Password { get; set; }

    // `token` method only: the Authorization scheme. NetBox wants "Token", most
    // others want "Bearer" — hence a field rather than a hardcoded prefix.
    [JsonPropertyName("prefix")] public string? Prefix { get; set; }

    // `api_key` method only: which header carries the key.
    [JsonPropertyName("header")] public string? Header { get; set; }

    // oauth2_client_credentials.
    [JsonPropertyName("token_url")] public string? TokenUrl { get; set; }
    [JsonPropertyName("client_id")] public string? ClientId { get; set; }
    [JsonPropertyName("client_secret")] public string? ClientSecret { get; set; }
    [JsonPropertyName("scope")] public string? Scope { get; set; }

    public static IntegrationAuthConfig? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<IntegrationAuthConfig>(json);
        }
        catch (JsonException)
        {
            // A malformed config must not read as "no auth" — an anonymous request
            // to an authenticated API returns a confusing upstream 401 instead of
            // naming the real problem.
            throw new Exceptions.ValidationException("integration auth_config is not valid JSON");
        }
    }

    // True when the config carries secret MATERIAL rather than only the shape
    // (method / header / scheme prefix). That distinction is what decides whether a
    // linked credential has any effect: inline material wins, so an integration
    // created with a token baked into auth_config quietly ignores the credential it
    // is pointed at. Surfaced on the response as has_inline_credentials so that is
    // visible instead of being deduced from a 401.
    public bool HasInlineMaterial() =>
        !string.IsNullOrWhiteSpace(Token)
        || !string.IsNullOrWhiteSpace(Password)
        || !string.IsNullOrWhiteSpace(ClientSecret);

    // An empty method is inferred from what is filled in, so a config that only
    // carries a token does not additionally have to declare that it is a token.
    public string ResolvedMethod()
    {
        if (!string.IsNullOrWhiteSpace(Method)) return Method.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(Token)) return MethodToken;
        if (!string.IsNullOrEmpty(Username)) return MethodBasic;
        return MethodNone;
    }
}

// Bridges a stored Credential into the integration auth shape.
//
// The split is deliberate: AuthConfig describes the SHAPE of the authentication
// (which method, which header, which scheme prefix) and the credential supplies the
// MATERIAL. So the same NetBox token is entered once in /admin/credentials and reused
// by every integration pointing at it, while each integration keeps its own knobs —
// which is what makes NetBox's "Token" prefix expressible with a generic token
// credential.
public static class IntegrationCredentialAuth
{
    // Which integration method a credential's auth_method implies. Only consulted when
    // the config does not declare one, so an explicit method always wins.
    public static string MethodFor(string? credentialAuthMethod) =>
        (credentialAuthMethod ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            CredentialEntity.AuthMethodPassword => IntegrationAuthConfig.MethodBasic,
            CredentialEntity.AuthMethodToken => IntegrationAuthConfig.MethodBearer,
            CredentialEntity.AuthMethodApiKey => IntegrationAuthConfig.MethodApiKey,
            CredentialEntity.AuthMethodOAuth2 => IntegrationAuthConfig.MethodOAuthClientCredentials,
            // `key` is an SSH private key. There is no HTTP scheme that carries one,
            // so such a credential authenticates nothing here.
            _ => IntegrationAuthConfig.MethodNone,
        };

    public static bool IsHttpUsable(string? credentialAuthMethod) =>
        MethodFor(credentialAuthMethod) != IntegrationAuthConfig.MethodNone;

    // Copies the credential's material into the fields the config left empty. Values
    // already present in the config win, so an integration can override anything
    // non-secret without detaching from the credential.
    public static IntegrationAuthConfig Merge(
        IntegrationAuthConfig? shape, CredentialEntity credential, ISecretProtector protector) =>
        Merge(shape, credential, protector, out _);

    /// <summary>
    /// <see cref="Merge(IntegrationAuthConfig?, CredentialEntity, ISecretProtector)"/>, decrypting a secret field of the
    /// credential (its password, token or client secret) only when that field is what the effective method sends and the
    /// config leaves it empty. <paramref name="suppliedMaterial"/> says whether one was: false when inline auth_config
    /// material overrides the credential's, or the effective method does not use it (a token credential linked to a
    /// basic-auth config, an SSH key) — the link then contributes no stored material to the request.
    /// </summary>
    public static IntegrationAuthConfig Merge(
        IntegrationAuthConfig? shape, CredentialEntity credential, ISecretProtector protector, out bool suppliedMaterial)
    {
        var cfg = new IntegrationAuthConfig
        {
            Method = shape?.Method,
            Token = shape?.Token,
            Username = shape?.Username,
            Password = shape?.Password,
            Prefix = shape?.Prefix,
            Header = shape?.Header,
            TokenUrl = shape?.TokenUrl,
            ClientId = shape?.ClientId,
            ClientSecret = shape?.ClientSecret,
            Scope = shape?.Scope,
        };

        if (string.IsNullOrWhiteSpace(cfg.Method))
            cfg.Method = MethodFor(credential.AuthMethod);
        var method = cfg.ResolvedMethod();

        var supplied = false;
        // A secret field: decrypted only where the config leaves it empty and the effective method sends it. Basic sends
        // the password only with a username (IntegrationAuthApplier.ApplyAsync sends no header without one), so with no
        // username from the config or the credential the linked password is not sent, not decrypted and taints nothing.
        // The credential's username is merged before its password, so cfg.Username is the effective one here.
        string? Material(string? preferred, string field, byte[]? encrypted)
        {
            if (!string.IsNullOrWhiteSpace(preferred) || !Sends(method, field)) return preferred;
            if (method == IntegrationAuthConfig.MethodBasic && string.IsNullOrEmpty(cfg.Username)) return preferred;
            var value = protector.Decrypt(encrypted);
            if (!string.IsNullOrEmpty(value)) supplied = true;
            return value;
        }

        switch ((credential.AuthMethod ?? string.Empty).Trim().ToLowerInvariant())
        {
            case CredentialEntity.AuthMethodPassword:
                cfg.Username = Fallback(cfg.Username, credential.Username);
                cfg.Password = Material(cfg.Password, nameof(IntegrationAuthConfig.Password), credential.EncryptedPassword);
                break;

            case CredentialEntity.AuthMethodToken:
                cfg.Token = Material(cfg.Token, nameof(IntegrationAuthConfig.Token), credential.EncryptedToken);
                cfg.Username = Fallback(cfg.Username, credential.Username);
                break;

            case CredentialEntity.AuthMethodApiKey:
                cfg.Token = Material(cfg.Token, nameof(IntegrationAuthConfig.Token), credential.EncryptedToken);
                cfg.Header = Fallback(cfg.Header, credential.ApiKeyHeader);
                break;

            case CredentialEntity.AuthMethodOAuth2:
                cfg.ClientId = Fallback(cfg.ClientId, credential.ClientId);
                cfg.ClientSecret = Material(cfg.ClientSecret, nameof(IntegrationAuthConfig.ClientSecret), credential.EncryptedClientSecret);
                cfg.TokenUrl = Fallback(cfg.TokenUrl, credential.TokenUrl);
                cfg.Scope = Fallback(cfg.Scope, credential.Scopes);
                break;

            // `key`: nothing to contribute to an HTTP request.
        }

        suppliedMaterial = supplied;
        return cfg;
    }

    // Whether the method (IntegrationAuthApplier.ApplyAsync) sends the secret field: token, bearer and api_key send the
    // token; basic the password; an OAuth grant the client secret; none nothing.
    private static bool Sends(string method, string field) => method switch
    {
        IntegrationAuthConfig.MethodToken or IntegrationAuthConfig.MethodBearer or IntegrationAuthConfig.MethodApiKey =>
            field == nameof(IntegrationAuthConfig.Token),
        IntegrationAuthConfig.MethodBasic => field == nameof(IntegrationAuthConfig.Password),
        IntegrationAuthConfig.MethodOAuthClientCredentials => field == nameof(IntegrationAuthConfig.ClientSecret),
        _ => false,
    };

    private static string? Fallback(string? preferred, string? candidate) =>
        string.IsNullOrWhiteSpace(preferred) ? candidate : preferred;
}

/// <summary>
/// The resolved authentication material attached to an outgoing request, recorded by whoever attaches it — the spec's
/// auth, an integration's credential (under whatever header name an administrator configured), a token from an OAuth
/// grant, a secret reference resolved into the base URL — so a response that echoes the request can be masked
/// without guessing which header names or URL parts carry a credential.
/// </summary>
public static class AppliedAuthMaterial
{
    private static readonly HttpRequestOptionsKey<HashSet<string>> Key = new("nashira.applied_auth_material");

    /// <summary>Everything recorded on <paramref name="request"/> so far.</summary>
    public static IReadOnlyCollection<string> Of(HttpRequestMessage request) =>
        request.Options.TryGetValue(Key, out var values) ? values : [];

    /// <summary>A value sent as it is (a header value, an API key).</summary>
    public static void Record(HttpRequestMessage request, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        if (!request.Options.TryGetValue(Key, out var values))
        {
            values = new HashSet<string>(StringComparer.Ordinal);
            request.Options.Set(Key, values);
        }
        values.Add(value);
    }

    /// <summary>A credential sent after an authentication scheme: the credential, and the header value as sent.</summary>
    public static void RecordScheme(HttpRequestMessage request, string scheme, string credential)
    {
        Record(request, credential);
        Record(request, $"{scheme} {credential}");
    }

    /// <summary>Each of <paramref name="values"/> as it is (the values secret references resolved to).</summary>
    public static void RecordAll(HttpRequestMessage request, IEnumerable<string> values)
    {
        foreach (var value in values) Record(request, value);
    }

    /// <summary>
    /// A Basic credential: its encoded form as sent, and the decoded <c>user:password</c> and password; and the
    /// username alone when <paramref name="userResolved"/> (it came from a secret reference, so it is material). A
    /// literal username is configuration: masking it would garble every response that names the account.
    /// </summary>
    public static void RecordBasic(HttpRequestMessage request, string? user, string? password, string encoded, bool userResolved)
    {
        RecordScheme(request, "Basic", encoded);
        Record(request, $"{user}:{password}");
        Record(request, password);
        if (userResolved) Record(request, user);
    }

    /// <summary>
    /// A value placed in the request's URL: as resolved, percent-encoded (as a data value, as a form value), and as
    /// <see cref="Uri"/> writes it inside a URL (escaped, and as display text) — the forms a server may echo the
    /// request line in.
    /// </summary>
    public static void RecordUrlValue(HttpRequestMessage request, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        Record(request, value);
        Record(request, Uri.EscapeDataString(value));
        Record(request, WebUtility.UrlEncode(value));
        if (!Uri.TryCreate("http://host.invalid/" + value, UriKind.Absolute, out var inUrl)) return;
        // The request line as sent (AbsoluteUri), and as text (ToString: escapes only what is unsafe to show).
        foreach (var format in new[] { UriFormat.UriEscaped, UriFormat.SafeUnescaped })
            Record(request, inUrl.GetComponents(UriComponents.PathAndQuery | UriComponents.Fragment, format)[1..]);
    }
}

public interface IIntegrationAuthApplier
{
    // Applies the integration's static headers and credentials to the request.
    // Throws when an OAuth grant fails, so the caller reports "credentials broken"
    // rather than silently sending an anonymous request.
    Task ApplyAsync(HttpRequestMessage request, IntegrationEntity integration, CancellationToken ct);
}

public sealed class IntegrationAuthApplier : IIntegrationAuthApplier
{
    private readonly ISecretResolver _secrets;
    private readonly IIntegrationOAuthTokenService _oauth;
    private readonly AppDbContext _db;
    private readonly ISecretProtector _protector;
    private readonly ICurrentUser _user;
    private readonly ILogger<IntegrationAuthApplier> _logger;

    public IntegrationAuthApplier(
        ISecretResolver secrets, IIntegrationOAuthTokenService oauth, AppDbContext db,
        ISecretProtector protector, ICurrentUser user, ILogger<IntegrationAuthApplier> logger)
    {
        _user = user;
        _secrets = secrets;
        _oauth = oauth;
        _db = db;
        _protector = protector;
        _logger = logger;
    }

    public async Task ApplyAsync(HttpRequestMessage request, IntegrationEntity integration, CancellationToken ct)
    {
        ApplyStaticHeaders(request, integration.HeadersJson);

        var auth = IntegrationAuthConfig.TryParse(integration.AuthConfig);

        if (integration.AuthCredentialId is { } credentialId)
        {
            // The linked credential is read only through its integration as it is now: live, one the caller may
            // see, and still linked to this credential, decided in the query that reads it. An integration gone
            // since it was loaded is a missing one: nothing about the credential is read, nothing is sent.
            var integrationId = integration.IntegrationId;
            var through = _db.Integrations.AsNoTracking()
                .Where(i => i.IntegrationId == integrationId && i.IsActive && i.AuthCredentialId == credentialId)
                .VisibleTo(_user)
                .Select(i => i.AuthCredentialId);
            var credential = await _db.Credentials.AsNoTracking()
                .FirstOrDefaultAsync(c => c.CredentialId == credentialId && c.IsActive && through.Any(id => id == c.CredentialId), ct);
            // No credential: either it was deleted (as before, below), or the integration is gone for the caller.
            if (credential is null && !await through.AnyAsync(ct)) throw new ConnectionGoneException();

            if (credential is null)
            {
                // Degrade to whatever the config alone provides rather than throwing, so a
                // deleted credential surfaces as an upstream 401 in the health check
                // instead of taking the integration down with an exception. Same call as
                // GitService, but loud in the log.
                _logger.LogWarning(
                    "integration.auth.credential_missing integration={Integration} credential={Credential}",
                    integration.Name, credentialId);
            }
            else
            {
                // Config material wins over the credential's (see Merge). That is
                // deliberate, but it silently turns the link into a no-op, so say so
                // once per request rather than leaving the operator to infer it from
                // an upstream 401 that names the wrong problem.
                if (auth?.HasInlineMaterial() == true)
                    _logger.LogWarning(
                        "integration.auth.inline_overrides_credential integration={Integration} credential={Credential} " +
                        "— auth_config carries its own secret material, so the linked credential is not used; " +
                        "clear those fields from auth_config to fall back to the credential",
                        integration.Name, credentialId);

                auth = IntegrationCredentialAuth.Merge(auth, credential, _protector, out var suppliedMaterial);
                // When the linked credential's material was decrypted from the credential store for this request (its
                // password, token or API key, or the client secret an OAuth grant is made with, where the effective
                // method sends it and auth_config does not override it): stored material, which taints the execution
                // as a resolved secret reference does, so a step that sends it has its output withheld like any other
                // step that used a stored secret. A link that supplies nothing (overridden inline) taints nothing.
                if (suppliedMaterial) SecretResolutionScope.MarkResolved();
            }
        }

        if (auth is null) return;

        var method = auth.ResolvedMethod();
        // The method is safe to log; nothing else on this object is.
        _logger.LogDebug("integration.auth.apply integration={Integration} method={Method}",
            integration.Name, method);

        switch (method)
        {
            case IntegrationAuthConfig.MethodToken:
            {
                var (token, _) = await Resolve(request, auth.Token, ct);
                if (!string.IsNullOrEmpty(token))
                {
                    var prefix = string.IsNullOrWhiteSpace(auth.Prefix) ? "Token" : auth.Prefix!;
                    request.Headers.Authorization = new AuthenticationHeaderValue(prefix, token);
                    AppliedAuthMaterial.RecordScheme(request, prefix, token);
                }
                break;
            }

            case IntegrationAuthConfig.MethodBearer:
            {
                var (token, _) = await Resolve(request, auth.Token, ct);
                if (!string.IsNullOrEmpty(token))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    AppliedAuthMaterial.RecordScheme(request, "Bearer", token);
                }
                break;
            }

            case IntegrationAuthConfig.MethodBasic:
            {
                var (user, userResolved) = await Resolve(request, auth.Username, ct);
                var (pass, _) = await Resolve(request, auth.Password, ct);
                if (!string.IsNullOrEmpty(user))
                {
                    var raw = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{pass}"));
                    request.Headers.Authorization = new AuthenticationHeaderValue("Basic", raw);
                    AppliedAuthMaterial.RecordBasic(request, user, pass, raw, userResolved);
                }
                break;
            }

            case IntegrationAuthConfig.MethodApiKey:
            {
                var (token, _) = await Resolve(request, auth.Token, ct);
                if (!string.IsNullOrEmpty(token))
                {
                    var header = string.IsNullOrWhiteSpace(auth.Header) ? "X-API-Key" : auth.Header!;
                    request.Headers.TryAddWithoutValidation(header, token);
                    AppliedAuthMaterial.Record(request, token);
                }
                break;
            }

            case IntegrationAuthConfig.MethodOAuthClientCredentials:
            {
                var token = await _oauth.GetAccessTokenAsync(integration, auth, _user, ct);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                AppliedAuthMaterial.RecordScheme(request, "Bearer", token);
                break;
            }

            // MethodNone and anything unrecognised send no credentials. The upstream
            // then decides, and its 401 shows up plainly in the health check.
        }
    }

    // The value with each secret reference resolved once, every value a reference resolved to recorded on the request
    // from that same resolution, and whether there was any: a username a reference resolved is material, a literal
    // one (typed into auth_config, or a credential's username) is configuration.
    private async Task<(string? Value, bool Resolved)> Resolve(HttpRequestMessage request, string? value, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(value)) return (value, false);
        var pieces = new List<string>();
        var resolved = await SecretResolver.SubstituteRecordingAsync(_secrets, value, allowSessionRefs: false, pieces, ct);
        AppliedAuthMaterial.RecordAll(request, pieces);
        return (resolved, pieces.Count > 0);
    }

    private static void ApplyStaticHeaders(HttpRequestMessage request, string? headersJson)
    {
        if (string.IsNullOrWhiteSpace(headersJson)) return;

        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(headersJson);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return; // headers are cosmetic; a broken blob must not fail the request
        }
        if (root.ValueKind != JsonValueKind.Object) return;

        foreach (var p in root.EnumerateObject())
        {
            if (p.Value.ValueKind != JsonValueKind.String) continue;
            var value = p.Value.GetString();
            if (string.IsNullOrEmpty(value)) continue;
            // Authorization belongs to auth_config alone; a static header must not be
            // able to quietly override the configured credentials.
            if (p.Name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) continue;
            request.Headers.TryAddWithoutValidation(p.Name, value);
        }
    }
}
