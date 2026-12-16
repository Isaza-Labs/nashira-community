using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Net;
using nashira_backend.Services.Identity;

namespace nashira_backend.Services.Ai.RestExecutor;

public sealed class RestExecutionResult
{
    public required int StatusCode { get; init; }
    public JsonElement Body { get; init; }
    public Dictionary<string, string>? Headers { get; init; }
    public string? Error { get; init; }

    /// <summary>
    /// Set when the failure has a stable code a caller can act on (today only `redirect_refused`).
    /// Null for the general errors, which callers still treat as transient.
    /// </summary>
    public string? ErrorCode { get; init; }

    /// <summary>
    /// The HTTP verb the operation used. Carried so a caller can tell a read from a write
    /// without re-opening the spec — `rest_call` needs it to report whether the step changed
    /// anything, and the executor is the only party that already knows.
    /// </summary>
    public string? Method { get; init; }

    // A diagnosis attached to a refusal the caller would otherwise have to guess at.
    // Surfaced to the agent as well as the log: it is the agent that decides what to
    // try next, and "403" alone sent it reading the spec instead of the one field that
    // was wrong.
    public string? Diagnosis { get; init; }

    /// <summary>The body was longer than the result cap: only its first part was read, and the body says so.</summary>
    public bool Truncated { get; init; }

    public bool Success => Error is null && StatusCode is >= 200 and < 400;

    /// <summary>
    /// The operation, its spec or its integration is not there for this caller (never was, or went away, or was
    /// hidden from them, after resolution): answered exactly as an operation that does not exist.
    /// </summary>
    internal bool TargetMissing { get; init; }
}

public interface IRestOperationExecutor
{
    /// <param name="source">
    /// The spec or integration slug the operation belongs to. Scopes the lookup, so an id
    /// defined by two catalogued specs cannot resolve to the wrong upstream — with that
    /// upstream's credentials — while the step reports a well-formed success. Null keeps the
    /// unscoped behaviour, so a caller that names no source runs exactly as it did.
    /// </param>
    Task<RestExecutionResult> ExecuteAsync(
        string operationId, JsonElement pathParams, JsonElement queryParams, JsonElement body,
        CancellationToken ct, string? source = null);

    /// <summary>
    /// The hub path: runs the operation only on the integration the gate allowed (<paramref name="gated"/>), still
    /// live and still one the caller may see when its spec and configuration are read, otherwise it is an operation
    /// that does not exist; and only while it is still the operation the gate checked (same pinned name, summary,
    /// method and path), otherwise it is refused before anything is read or sent. The default (test doubles) runs it
    /// as <see cref="ExecuteAsync"/>; the executor itself implements it.
    /// </summary>
    Task<RestExecutionResult> ExecuteGatedAsync(
        CheckedOperation gated, string operationId, JsonElement pathParams, JsonElement queryParams, JsonElement body,
        string? source, CancellationToken ct) =>
        ExecuteAsync(operationId, pathParams, queryParams, body, ct, source);
}

/// <summary>
/// A catalogued operation as the gate checked it: the integration it allowed and the operation's pinned tool hash
/// (<see cref="ToolCallGate.OperationToolSha256"/>: its name, summary, method and path), which the caller's grant
/// and any approval were issued for.
/// </summary>
public sealed record CheckedOperation(Guid ConnectionId, string ToolSha256);

// Executes one operation against the live API. The target base URL + auth come
// from the AiApiSpec row (self-contained, admin-configured). ${secret:...} refs
// in the base URL, auth, and body are resolved right before the wire.
//
// One spec family has no host an admin could sensibly type: the built-in na_*
// documents describe *this* backend. Those rows are left with no base URL and fall
// back to Ai:SelfBaseUrl, which is also the only destination allowed to receive the
// caller's own session bearer.
public sealed class RestOperationExecutor : IRestOperationExecutor
{
    // Per-request budget (settable by tests only).
    internal TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(15);

    internal const string SelfBaseUrlKey = "Ai:SelfBaseUrl";

    // The container's own Kestrel (ASPNETCORE_URLS is http://+:8080 in deploy/docker-compose.yml).
    // A default rather than an empty string is the whole fix: unset, the shipped specs were
    // discoverable but every execute_operation against them died on "has no base_url configured",
    // which reads as a broken catalog rather than as missing configuration.
    internal const string DefaultSelfBaseUrl = "http://localhost:8080";

    private readonly AppDbContext _db;
    private readonly IApiSpecIndex _index;
    private readonly ISecretResolver _secrets;
    private readonly IUrlGuard _urlGuard;
    private readonly ICurrentUser _user;
    private readonly IHttpClientFactory _httpFactory;
    private readonly Services.Integration.IIntegrationAuthApplier _integrationAuth;
    private readonly string _selfBaseUrl;
    private readonly ILogger<RestOperationExecutor> _logger;

    public RestOperationExecutor(
        AppDbContext db, IApiSpecIndex index, ISecretResolver secrets, IUrlGuard urlGuard,
        ICurrentUser user, IHttpClientFactory httpFactory,
        Services.Integration.IIntegrationAuthApplier integrationAuth,
        IConfiguration config,
        ILogger<RestOperationExecutor> logger)
    {
        _selfBaseUrl = ResolveSelfBaseUrl(config);
        _db = db;
        _index = index;
        _secrets = secrets;
        _urlGuard = urlGuard;
        _user = user;
        _httpFactory = httpFactory;
        _integrationAuth = integrationAuth;
        _logger = logger;
    }

    public Task<RestExecutionResult> ExecuteAsync(
        string operationId, JsonElement pathParams, JsonElement queryParams, JsonElement body,
        CancellationToken ct, string? source = null) =>
        RunAsync(null, operationId, pathParams, queryParams, body, ct, source);

    public Task<RestExecutionResult> ExecuteGatedAsync(
        CheckedOperation gated, string operationId, JsonElement pathParams, JsonElement queryParams, JsonElement body,
        string? source, CancellationToken ct) =>
        RunAsync(gated, operationId, pathParams, queryParams, body, ct, source);

    private async Task<RestExecutionResult> RunAsync(
        CheckedOperation? gated, string operationId, JsonElement pathParams, JsonElement queryParams, JsonElement body,
        CancellationToken ct, string? source)
    {
        using var cts = RequestBudget.Start(ct, RequestTimeout);

        // The shared resolution, visible specs only: a hidden spec is never run from here.
        var op = await Specs.OperationResolution.ResolveAsync(_db, _index, _user, operationId, source, includeHidden: false, cts.Token);
        if (op is null)
            // Naming both is the point: with a source given, "not found" means this source
            // does not define it, and falling back to another one would be the silent
            // mis-resolution the scope exists to prevent.
            return OperationNotFound(operationId, source);

        // The spec, its configuration and its credentials are read only if the caller may see it now (unbound, or
        // bound to a live integration the caller may see), decided in the query that reads it; on the hub path,
        // only the spec of the integration the gate allowed. Otherwise the operation does not exist for them.
        var spec = await _db.AiApiSpecs.AsNoTracking()
            .Where(s => s.Api == op.Api && s.IsActive)
            .VisibleTo(_db.Integrations, _user)
            .FirstOrDefaultAsync(cts.Token);
        if (spec is null || (gated is not null && spec.IntegrationId != gated.ConnectionId)) return OperationNotFound(operationId, source);

        // A spec linked to an integration inherits that integration's base URL and
        // credentials, so NetBox is configured once instead of once per spec. The
        // spec's own values still win when it has them: a spec that was self-contained
        // before the link existed keeps behaving exactly as it did.
        Data.Models.Integration? integration = null;
        if (spec.IntegrationId is { } integrationId)
        {
            integration = await _db.Integrations.AsNoTracking()
                .Where(i => i.IntegrationId == integrationId && i.IsActive)
                .VisibleTo(_user)
                .FirstOrDefaultAsync(cts.Token);
            // Gone, or hidden from the caller, since the operation was resolved: the spec goes with it. Never
            // another base URL or the self base URL in its place.
            if (integration is null) return OperationNotFound(operationId, source);
            // A hub integration's operations run only through the gate: one that became hub-bound after an ungated
            // caller resolved it is not there for that caller (a retry resolves it again, through the gate).
            if (gated is null && integration.Origin == ConnectionOrigin.Hub)
            {
                _logger.LogWarning("rest.executor.hub_operation_ungated operation_id={OperationId}", operationId);
                return OperationNotFound(operationId, source);
            }
            // The spec changed since the gate checked the operation (another method, path or summary under the same
            // id): what the grant and any approval were issued for is not what would be sent. Refused, final, before
            // any credential is read or anything is sent.
            if (gated is not null && ToolCallGate.OperationToolSha256(op) != gated.ToolSha256)
            {
                _logger.LogWarning("rest.executor.operation_changed operation_id={OperationId}", operationId);
                return Fail(ToolCallRefusal.Message(ToolCallRefusal.ManifestMismatch), ToolCallRefusal.ManifestMismatch);
            }
            if (integration is { Enabled: false })
                return Fail($"integration '{integration.Name}' is disabled");
        }

        var rawBaseUrl = string.IsNullOrWhiteSpace(spec.BaseUrl) ? integration?.BaseUrl : spec.BaseUrl;

        // A spec with nothing to inherit from is the built-in case: it describes this
        // process, so the host is a deployment fact rather than something to store on
        // the row. Resolving it here instead of stamping it at seed time also means a
        // change to Ai:SelfBaseUrl takes effect without re-seeding rows that already exist.
        var usedSelfBaseUrl = false;
        if (string.IsNullOrWhiteSpace(rawBaseUrl) && integration is null)
        {
            rawBaseUrl = _selfBaseUrl;
            usedSelfBaseUrl = true;
        }

        if (string.IsNullOrWhiteSpace(rawBaseUrl))
            return Fail($"neither spec '{op.Api}' nor integration '{integration!.Name}' has a base_url configured");

        var baseUrl = usedSelfBaseUrl
            ? rawBaseUrl
            : await _secrets.SubstituteAsync(rawBaseUrl, cts.Token);

        // Whether this request lands on Nashira itself. Two ways to get there: the
        // fallback above, or an admin who typed our own address into the spec — both
        // are legitimately self-calls, so the test is on the resolved origin.
        var isSelfCall = usedSelfBaseUrl || IsSameOrigin(baseUrl, _selfBaseUrl);
        if (isSelfCall) baseUrl = StripTrailingApiSegment(baseUrl);

        // Whichever row supplied the URL supplies its TLS policy too — pairing a
        // spec's verify_ssl with an integration's host would be arbitrary. The self
        // fallback is the spec's own row for this purpose; there is no integration to
        // ask, and dereferencing one would be a null reference.
        var fromIntegration = !usedSelfBaseUrl && string.IsNullOrWhiteSpace(spec.BaseUrl);
        var verifySsl = fromIntegration ? integration!.VerifySsl : spec.VerifySsl;

        var (path, query) = BuildPathAndQuery(op.Path, pathParams, queryParams);
        var unresolved = FindUnresolvedPathPlaceholders(path);
        if (unresolved.Count > 0)
            return Fail(
                $"operation '{operationId}' requires path_params for " +
                $"{string.Join(", ", unresolved.Select(p => "'" + p + "'"))}. Pass them via the `path_params` argument.");

        var fullUrl = CombineUrl(baseUrl, path, query);

        // Whichever row supplied the base URL supplies its SSRF policy, same
        // pairing rule as verify_ssl. The hardcoded `allowPrivate: true` this
        // replaces was a standing weakness: every spec could reach RFC-1918
        // regardless of configuration.
        var allowPrivate = fromIntegration ? integration!.AllowPrivateNetwork : spec.AllowPrivateNetwork;

        // The guard exists to stop a spec from being pointed at somewhere it should not
        // reach. Our own address is the one destination that is never a surprise: it is
        // this process, named by the operator's own configuration, and it is loopback in
        // every default deployment — which UrlGuard rejects outright, allowPrivate or not.
        // Skipping it here is narrower than relaxing the policy, which would have opened
        // loopback and RFC-1918 to every spec in the catalog.
        if (!isSelfCall)
        {
            try { _urlGuard.EnsureSafe(fullUrl, allowPrivate); }
            catch (InvalidOperationException ex)
            {
                // Final and coded (no self-correction or retry), fixed text without host or address.
                var refused = EgressRefusedException.FromGuardDenial(ex);
                _logger.LogWarning("rest.executor.url_refused operation_id={OperationId} reason={Reason}", operationId, refused.Reason);
                return Fail(refused.PublicMessage, EgressRefusedException.Code);
            }
        }

        using var msg = new HttpRequestMessage(new HttpMethod(op.Method), fullUrl);
        if (body.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
        {
            var bodyText = await _secrets.SubstituteAsync(body.GetRawText(), isSelfCall, cts.Token);
            msg.Content = new StringContent(bodyText, Encoding.UTF8, "application/json");
        }
        // The spec's own auth wins when it declares one AND actually carries the
        // material for it. Declaring `auth_type: token` with an empty auth_config used
        // to win the contest and then send nothing: the request went out anonymous
        // while the linked integration sat there holding working credentials, and the
        // upstream answered "authentication credentials were not provided" — a message
        // that describes the request rather than the misconfiguration behind it.
        var specDeclaresAuth = !string.Equals(
            (spec.AuthType ?? "none").Trim(), "none", StringComparison.OrdinalIgnoreCase);
        var applied = specDeclaresAuth && await ApplyAuthAsync(msg, spec, isSelfCall, cts.Token);

        if (!applied && integration is not null)
        {
            if (specDeclaresAuth)
                _logger.LogWarning(
                    "rest.executor.spec_auth_empty api={Api} auth_type={AuthType} integration={Integration} " +
                    "— the spec declares an auth type but carries no material; falling back to the integration",
                    op.Api, spec.AuthType, integration.Name);
            try
            {
                await _integrationAuth.ApplyAsync(msg, integration, cts.Token);
            }
            catch (Exception ex) when (CallerCancellation.Applies(ct))
            {
                // The caller stopped waiting: cancellation, not a refusal or a timeout result.
                CallerCancellation.Throw(ex, ct);
                throw;
            }
            catch (ConnectionGoneException)
            {
                // The integration went away, or out of the caller's sight, before its credential was read:
                // nothing was read or sent, and the operation does not exist for this caller.
                return OperationNotFound(operationId, source);
            }
            catch (Exception ex) when (EgressRefusedException.Find(ex) is { } authRefused)
            {
                _logger.LogWarning("rest.executor.auth_egress_refused operation_id={OperationId} reason={Reason}",
                    operationId, authRefused.Reason);
                return Fail($"authentication did not complete: {authRefused.PublicMessage}", EgressRefusedException.Code);
            }
            catch (RedirectRefusedException ex)
            {
                // The token endpoint redirected, before the API was called at all. Same final
                // refusal as for the API itself, worded for the setting that has to change.
                _logger.LogWarning(
                    "rest.executor.auth_redirect_refused operation_id={OperationId} status={Status} reason={Reason}",
                    operationId, ex.StatusCode, ex.Reason);
                return Fail(
                    $"authentication did not complete: the OAuth token endpoint answered HTTP {ex.StatusCode} " +
                    "with a redirect; configure the final token URL", RedirectRefusedException.Code);
            }
            catch (OperationCanceledException) when (!CallerCancellation.Applies(ct))
            {
                // A budget (this request's, or the token request's own) ran out while authenticating,
                // with no redirect in hand: the same retryable timeout as for the API call itself. A
                // cut-off redirect check never reaches here: the token request reports it as a refusal.
                return Fail($"request timed out after {RequestTimeout.TotalSeconds:n0}s");
            }
        }
        else if (!applied && specDeclaresAuth)
        {
            // Nothing to fall back to. Still worth a line: the alternative is diagnosing
            // it from the upstream's 401 alone.
            _logger.LogWarning(
                "rest.executor.spec_auth_empty api={Api} auth_type={AuthType} — the spec declares an auth type " +
                "but carries no material and is not linked to an integration; the request goes out anonymous",
                op.Api, spec.AuthType);
        }

        // Self-calls use the trusted self-call transport, which may reach loopback but only the
        // Ai:SelfBaseUrl endpoint; everything else uses the pinned client for the spec's policy.
        var client = _httpFactory.CreateClient(isSelfCall
            ? (verifySsl ? EgressClients.RestSelf : EgressClients.RestSelfInsecure)
            : EgressClients.Name(verifySsl ? "rest_call" : "rest_call_insecure", allowPrivate));

        // The executor's log lines carry the operation id and fixed fields, not the request's host:
        // a host logged here would also stand next to a connect-time refusal of that host.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _logger.LogInformation(
            "rest.executor.begin operation_id={OperationId} method={Method} self_call={SelfCall}",
            operationId, op.Method, isSelfCall);

        try
        {
            // Headers first, then at most the result cap of the body: a large (or endless) answer is never buffered
            // whole. What is past the cap is not read at all; disposing the response drops the rest.
            using var resp = await client.SendGuardedAsync(msg, HttpCompletionOption.ResponseHeadersRead, cts.Token, ct);
            var (raw, truncated) = await ReadBoundedAsync(resp.Content, ResultScreening.MaxResultChars, cts.Token);
            // A cut body keeps only what can be screened whole: the cut can leave the start of a secret that no longer
            // looks like one, so what is unfinished at the cut is dropped, and a body that cannot be cut back safely
            // (not text, not decodable, not lexable) is withheld entirely.
            var kept = truncated && TruncatedText.Textual(resp.Content.Headers.ContentType?.MediaType) ? TruncatedText.SafePrefix(raw) : null;
            if (truncated)
                _logger.LogInformation("rest.executor.truncated operation_id={OperationId} withheld={Withheld}", operationId, kept is null);

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in resp.Headers) headers[h.Key] = string.Join(", ", h.Value);
            foreach (var h in resp.Content.Headers) headers[h.Key] = string.Join(", ", h.Value);

            _logger.LogInformation(
                "rest.executor.end operation_id={OperationId} status={Status} elapsed_ms={Elapsed} bytes={Bytes}",
                operationId, (int)resp.StatusCode, sw.ElapsedMilliseconds, raw.Length);

            // A refusal that says "credentials were not provided" AFTER we attached an
            // Authorization header is not a missing credential — it is a scheme the
            // upstream does not recognise, which it cannot distinguish from anonymous.
            string? diagnosis = null;
            if (Services.Integration.IntegrationTypeProfile.LooksLikeUnrecognisedScheme(
                    (int)resp.StatusCode, msg.Headers.Authorization is not null, raw))
            {
                diagnosis =
                    $"The request carried an Authorization header using the '{msg.Headers.Authorization!.Scheme}' "
                    + "scheme and the upstream answered as though no credential was sent. That is what an "
                    + "unrecognised scheme looks like, not a bad secret — check the integration's auth method "
                    + "rather than the token. NetBox and other Django REST Framework APIs require 'Token'.";
                _logger.LogWarning(
                    "rest.executor.auth_scheme_suspect operation_id={OperationId} status={Status} scheme={Scheme}",
                    operationId, (int)resp.StatusCode, msg.Headers.Authorization!.Scheme);
            }

            return new RestExecutionResult
            {
                Method = op.Method,
                StatusCode = (int)resp.StatusCode,
                // A cut body is never parsed (its prefix could still read as different JSON): it is text, marked.
                Body = truncated ? JsonSerializer.SerializeToElement(new { raw = (kept ?? string.Empty) + TruncatedMarker }) : TryParseJson(raw),
                Truncated = truncated,
                Headers = headers,
                Diagnosis = diagnosis,
            };
        }
        catch (Exception ex) when (CallerCancellation.Applies(ct))
        {
            // The caller stopped waiting: cancellation, not a refusal or a timeout result.
            CallerCancellation.Throw(ex, ct);
            throw;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !CallerCancellation.Applies(ct))
        {
            // This request's budget ran out, whatever budget the caller's own token belongs to: a
            // timeout, as when authentication runs out of time above.
            return Fail($"request timed out after {RequestTimeout.TotalSeconds:n0}s");
        }
        catch (RedirectRefusedException ex)
        {
            // A redirect will not go away on a retry; say what to change instead. Logged with the
            // operation id and the refusal's fields only.
            _logger.LogWarning(
                "rest.executor.redirect_refused operation_id={OperationId} status={Status} reason={Reason}",
                operationId, ex.StatusCode, ex.Reason);
            return Fail($"{ex.Message} (the server answered HTTP {ex.StatusCode})", RedirectRefusedException.Code);
        }
        catch (HttpRequestException ex) when (EgressRefusedException.Find(ex) is { } refused)
        {
            _logger.LogWarning(
                "rest.executor.egress_refused operation_id={OperationId} reason={Reason}",
                operationId, refused.Reason);
            return Fail(refused.PublicMessage, EgressRefusedException.Code);
        }
        catch (HttpRequestException ex)
        {
            // The exception's message names host:port, so only its type is logged.
            _logger.LogError("rest.executor.http_error operation_id={OperationId} error={Error}", operationId, ex.GetType().Name);
            return Fail($"http error: {Net.TransportFailure.Describe(ex)}");
        }
    }

    // True when a credential was actually attached to the request. The caller needs the
    // distinction: "the spec authenticates this call" and "the spec means to, but has
    // nothing to send" are the same code path here and completely different faults.
    private async Task<bool> ApplyAuthAsync(
        HttpRequestMessage msg, AiApiSpec spec, bool isSelfCall, CancellationToken ct)
    {
        var type = (spec.AuthType ?? "none").Trim().ToLowerInvariant();
        if (type == "none") return false;

        var cfg = ParseAuthConfig(spec.AuthConfig);
        async Task<string?> Resolve(string key) =>
            cfg.TryGetValue(key, out var v) ? await _secrets.SubstituteAsync(v, isSelfCall, ct) : null;

        switch (type)
        {
            case "bearer":
                if (await Resolve("value") is { Length: > 0 } bearer)
                {
                    msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                    return true;
                }
                break;
            case "token":
                if (await Resolve("value") is { Length: > 0 } token)
                {
                    msg.Headers.TryAddWithoutValidation(
                        cfg.GetValueOrDefault("header", "Authorization"),
                        cfg.GetValueOrDefault("prefix", "Token ") + token);
                    return true;
                }
                break;
            case "basic":
                var user = await Resolve("username");
                var pass = await Resolve("password");
                if (!string.IsNullOrEmpty(user) || !string.IsNullOrEmpty(pass))
                {
                    msg.Headers.Authorization = new AuthenticationHeaderValue(
                        "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{pass}")));
                    return true;
                }
                break;
            case "header":
                if (await Resolve("value") is { Length: > 0 } headerVal)
                {
                    msg.Headers.TryAddWithoutValidation(cfg.GetValueOrDefault("header", "X-API-Key"), headerVal);
                    return true;
                }
                break;
        }
        return false;
    }

    private static Dictionary<string, string> ParseAuthConfig(string? json)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                foreach (var p in doc.RootElement.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.String)
                        result[p.Name] = p.Value.GetString() ?? string.Empty;
        }
        catch { /* malformed auth_config -> anonymous */ }
        return result;
    }

    private static (string path, List<KeyValuePair<string, string>> query) BuildPathAndQuery(
        string template, JsonElement pathParams, JsonElement queryParams)
    {
        var path = template;
        if (pathParams.ValueKind == JsonValueKind.Object)
            foreach (var prop in pathParams.EnumerateObject())
            {
                var encoded = Uri.EscapeDataString(prop.Value.ValueKind == JsonValueKind.String
                    ? prop.Value.GetString() ?? string.Empty
                    : prop.Value.GetRawText());
                path = path.Replace("{" + prop.Name + "}", encoded, StringComparison.Ordinal);
            }

        var query = new List<KeyValuePair<string, string>>();
        if (queryParams.ValueKind == JsonValueKind.Object)
            foreach (var prop in queryParams.EnumerateObject())
            {
                if (prop.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
                var value = prop.Value.ValueKind == JsonValueKind.String
                    ? prop.Value.GetString() ?? string.Empty
                    : prop.Value.GetRawText();
                query.Add(new KeyValuePair<string, string>(prop.Name, value));
            }
        return (path, query);
    }

    private static List<string> FindUnresolvedPathPlaceholders(string path)
    {
        var names = new List<string>();
        for (var i = 0; i < path.Length; i++)
        {
            if (path[i] != '{') continue;
            var end = path.IndexOf('}', i + 1);
            if (end < 0) break;
            var inner = path.Substring(i + 1, end - i - 1);
            if (inner.Length > 0 && inner.All(c => char.IsLetterOrDigit(c) || c is '_' or '-'))
                names.Add(inner);
            i = end;
        }
        return names;
    }

    // Reads Ai:SelfBaseUrl once. Empty means "wherever this container answers itself",
    // which is the default and the right answer for every stock deployment; the setting
    // exists for installs where the backend is only reachable through a proxy.
    internal static string ResolveSelfBaseUrl(IConfiguration config)
    {
        // Only an UNSET value takes the default. A configured value that strips to nothing ("/api",
        // "/") is returned as it is, so the boot check (EgressStartupCheck) refuses it instead of the
        // backend silently calling the default address.
        var configured = config[SelfBaseUrlKey]?.Trim();
        return string.IsNullOrWhiteSpace(configured)
            ? StripTrailingApiSegment(DefaultSelfBaseUrl)
            : StripTrailingApiSegment(configured);
    }

    // The shipped na_* documents carry absolute paths that already begin with /api —
    // unlike flow-weaver's, which lean on a relative `servers: - url: /api`. Anyone
    // reading "base URL of the API" naturally writes https://host/api, and the result
    // would be https://host/api/api/workflows and a 404 that names nothing useful.
    internal static string StripTrailingApiSegment(string url)
    {
        var value = url.TrimEnd('/');
        return value.EndsWith("/api", StringComparison.OrdinalIgnoreCase)
            ? value[..^4].TrimEnd('/')
            : value;
    }

    // Scheme + host + port. Path is deliberately not compared: a proxy-prefixed self URL
    // and a bare one are the same destination for the purpose of "may this request carry
    // the caller's own token".
    internal static bool IsSameOrigin(string a, string b) =>
        Uri.TryCreate(a, UriKind.Absolute, out var ua)
        && Uri.TryCreate(b, UriKind.Absolute, out var ub)
        && string.Equals(ua.Scheme, ub.Scheme, StringComparison.OrdinalIgnoreCase)
        // IdnHost, as the self-call transport compares: a Unicode and a punycode
        // spelling of one host are one origin, and a homoglyph is not.
        && string.Equals(ua.IdnHost, ub.IdnHost, StringComparison.OrdinalIgnoreCase)
        && ua.Port == ub.Port;

    private static string CombineUrl(string baseUrl, string path, List<KeyValuePair<string, string>> query)
    {
        var joined = baseUrl.TrimEnd('/') + (path.StartsWith('/') ? path : "/" + path);
        if (query.Count == 0) return joined;
        var qs = string.Join("&", query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        return joined.Contains('?', StringComparison.Ordinal) ? joined + "&" + qs : joined + "?" + qs;
    }

    internal const string TruncatedMarker = "…[truncated]";

    /// <summary>
    /// The body as text, reading at most <paramref name="maxBytes"/> bytes of it (plus one, to know there is more):
    /// truncated when the body is longer. Decoded with the declared charset (UTF-8 otherwise); a character cut at the
    /// end is dropped.
    /// </summary>
    internal static async Task<(string Text, bool Truncated)> ReadBoundedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var kept = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var truncated = false;
        while (true)
        {
            var room = maxBytes + 1 - (int)kept.Length;
            var n = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, room)), ct);
            if (n == 0) break;
            kept.Write(buffer, 0, n);
            if (kept.Length > maxBytes)
            {
                truncated = true;
                kept.SetLength(maxBytes);
                break;
            }
        }
        Encoding encoding;
        try
        {
            encoding = content.Headers.ContentType?.CharSet is { Length: > 0 } charset
                ? Encoding.GetEncoding(charset.Trim('"'))
                : Encoding.UTF8;
        }
        catch (ArgumentException)
        {
            encoding = Encoding.UTF8;
        }
        kept.Position = 0;
        using var reader = new StreamReader(kept, encoding, detectEncodingFromByteOrderMarks: true);
        var text = await reader.ReadToEndAsync(ct);
        return (truncated ? text.TrimEnd('�') : text, truncated);
    }

    private static JsonElement TryParseJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return JsonDocument.Parse("null").RootElement.Clone();
        try { return JsonDocument.Parse(raw).RootElement.Clone(); }
        catch { return JsonSerializer.SerializeToElement(new { raw }); }
    }

    // An operation id that names nothing (in this source, when one is given).
    internal static RestExecutionResult OperationNotFound(string operationId, string? source) => new()
    {
        StatusCode = 0,
        Body = JsonDocument.Parse("null").RootElement.Clone(),
        Error = string.IsNullOrWhiteSpace(source)
            ? $"operation '{operationId}' not found"
            : $"operation '{operationId}' not found in source '{source}'",
        TargetMissing = true,
    };

    private static RestExecutionResult Fail(string error, string? code = null) => new()
    {
        StatusCode = 0,
        Body = JsonDocument.Parse("null").RootElement.Clone(),
        Error = error,
        ErrorCode = code,
    };
}
