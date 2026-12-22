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
// are resolved right before the wire ONLY in what an admin configured: the base URL
// and the spec's declared auth slots (or the linked integration's credential). The
// model-authored parts — path_params, query_params, body — are never expanded: a
// reference there is refused by screening (ArgScreening.CheckOperation for every
// ungated origin, the gate's own screening for hub calls; for an ungated origin its
// destination-independent part runs before the base URL's references are resolved,
// so a refused call decrypts nothing), and the auth material
// attached to the request is masked out of whatever comes back (SecretRedactor), so
// an upstream that echoes the request cannot hand a resolved secret to the model.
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

        // The arguments are screened for what does not depend on the destination (secret-named and write-only fields,
        // credential-shaped values, stored-secret references) BEFORE anything stored for the destination is read: a
        // secret reference in the base URL is decrypted, and its secret.access recorded, only for a call these
        // arguments allow. What is known of the destination before resolution is whether the URL, as written, is this
        // process (a reference in its host leaves it unknown: not a self-call, the stricter reading). When the origin
        // is written out literally (references only in the path or query), the destination is already known, so the
        // destination checks (an argument URL on a foreign host) run here too and such a refusal decrypts nothing
        // either; a templated origin is checked for destination only once resolved. The whole check, destination
        // included, runs again below on the resolved URL in every case.
        var writeOnly = WriteOnlyFields.For(op.Method, op.Path);
        if (gated is null)
        {
            var origin = usedSelfBaseUrl ? rawBaseUrl : LiteralOrigin(rawBaseUrl);
            var provisionalSelf = usedSelfBaseUrl || origin is not null && IsSameOrigin(origin, _selfBaseUrl);
            // The write-only fields are this backend's (WriteOnlyFields describes Nashira's own routes): they apply to a
            // call that lands here, not to a third-party API whose route happens to look like one of ours. An origin
            // written out literally is known now; a templated one (a reference in its host) may still turn out to be
            // this backend, so it is held to them until it is resolved (the stricter reading), and checked again below.
            var earlyWriteOnly = provisionalSelf || origin is null ? writeOnly : null;
            var early = origin is not null && Uri.TryCreate(origin, UriKind.Absolute, out var originUri)
                ? ArgScreening.CheckOperation(pathParams, queryParams, body, op.Method, originUri.IdnHost, provisionalSelf,
                    BodyShape(op), earlyWriteOnly)
                : ArgScreening.CheckOperationArguments(pathParams, queryParams, body, provisionalSelf, BodyShape(op), earlyWriteOnly);
            if (early.Refuse) return ScreenRefused(operationId, early);
        }

        // Each secret reference an administrator put in the base URL (an API key in its query, a tenant token in its
        // path) is resolved once, and the value that went into the URL is recorded from that same resolution: masked
        // out of the response like any other auth material, whatever part of the URL it sits in.
        var baseUrlSecrets = new List<string>();
        var baseUrl = usedSelfBaseUrl
            ? rawBaseUrl
            : await SecretResolver.SubstituteUrlRecordingAsync(_secrets, rawBaseUrl, allowSessionRefs: false, baseUrlSecrets, cts.Token);

        // Whether this request lands on Nashira itself. Two ways to get there: the
        // fallback above, or an admin who typed our own address into the spec — both
        // are legitimately self-calls, so the test is on the resolved origin.
        var isSelfCall = usedSelfBaseUrl || IsSameOrigin(baseUrl, _selfBaseUrl);
        // Normalized exactly once on each path: the configured fallback already was (ResolveSelfBaseUrl), so only a base
        // URL a spec or integration supplied is. A second pass would drop another trailing /api from a proxy prefix
        // (https://host/proxy/api/api would lose /proxy/api, not just its last /api).
        if (isSelfCall && !usedSelfBaseUrl) baseUrl = StripTrailingApiSegment(baseUrl);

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

        // On a self-call the write-only fields are those of the path the request actually reaches, not only of the
        // spec's template: a copied spec whose base URL carries part of the path, a {param} standing in for a static
        // segment, a doubled slash, a dot segment or a percent-encoded letter all reach the same controller. The
        // template's fields (checked early, above) stay in the set.
        if (isSelfCall)
        {
            var reached = WriteOnlyFields.ForResolvedUrl(op.Method, fullUrl);
            if (reached.Count > 0 && !reached.IsSubsetOf(writeOnly))
                writeOnly = new HashSet<string>(writeOnly.Union(reached), StringComparer.Ordinal);
        }

        // A hub-gated call was screened by the gate (credential shapes, secret references, foreign URLs, secret-named
        // fields). Checked again here as on every other origin: a secret-named field carrying a value, and — when the
        // call lands on this backend — a value in a write-only field of the path it reaches.
        if (gated is not null
            && (ArgScreening.SecretNamedFieldsCarryValue(pathParams, queryParams, body)
                || isSelfCall && ArgScreening.WriteOnlyFieldsCarryValue(pathParams, queryParams, body, writeOnly)))
            return ScreenRefused(operationId, ArgVerdict.Refused("credential", "secret_field"));

        // Every origin is screened (NOCA Phase 0). A hub call was screened by the gate, on exactly these canonical
        // parts, before it got here; everything else (a legacy integration, a spec with no integration, the na_*
        // self-API; from chat or a workflow step) is screened here, before any credential is read or anything sent.
        if (gated is null)
        {
            // On the resolved URL: this backend's write-only fields only when the call lands here, as for a gated call.
            var verdict = ArgScreening.CheckOperation(pathParams, queryParams, body, op.Method,
                Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) ? baseUri.IdnHost : null, isSelfCall,
                BodyShape(op), isSelfCall ? writeOnly : null);
            if (verdict.Refuse) return ScreenRefused(operationId, verdict);
            if (verdict.Flagged)
                _logger.LogInformation("rest.executor.screen_flagged operation_id={OperationId} check={Check} category={Category}",
                    operationId, verdict.Label, verdict.Category);
        }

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
        foreach (var value in baseUrlSecrets) Services.Integration.AppliedAuthMaterial.RecordUrlValue(msg, value);
        if (body.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
        {
            // Sent as written: a model-authored body is never a template. (It used to be passed through the secret
            // resolver, which let a body like {"note":"${secret:credential:x:password}"} have a stored secret sent —
            // and echoed back by any endpoint that returns what it stores.)
            msg.Content = new StringContent(body.GetRawText(), Encoding.UTF8, "application/json");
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

        // What was attached to authenticate the request, masked out of the response before anyone reads it: every
        // resolved value recorded where it was applied (spec auth, the integration's credential under any header
        // name, an OAuth token, base-URL references), plus static integration headers whose names carry credentials.
        var appliedSecrets = AppliedSecretMaterial(msg);
        // ... in every form an upstream can echo it back in: as sent, JSON-escaped (with "/" escaped as "\/" or not),
        // percent-encoded (either hex case, or as a form value). The body, the headers and a cut body alike.
        var echoForms = SecretRedactor.EchoForms(appliedSecrets);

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
            // (not text, not decodable, not lexable) is withheld entirely. The request's own authentication material
            // is masked on the whole cut text BEFORE that (every complete echo, in any encoding), and an ending that is
            // the start of one of those values is dropped: a cut through an echoed password of ordinary words leaves
            // a part the exact-value masking below can no longer recognise, and nothing else knows it is material.
            var kept = truncated && TruncatedText.Textual(resp.Content.Headers.ContentType?.MediaType)
                ? CutBack(SecretRedactor.RedactCut(raw, appliedSecrets), appliedSecrets)
                : null;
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

            var responseBody = truncated ? CutBody(kept) : TryParseJson(raw);
            return new RestExecutionResult
            {
                Method = op.Method,
                StatusCode = (int)resp.StatusCode,
                // A cut body is never parsed (its prefix could still read as different JSON): it is text, marked.
                Body = RedactedBody(responseBody, echoForms),
                Truncated = truncated,
                Headers = headers.ToDictionary(h => h.Key, h => SecretRedactor.Redact(h.Value, echoForms) ?? string.Empty,
                    StringComparer.OrdinalIgnoreCase),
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
        // Each field resolved once; every value a secret reference resolved to is recorded on the request as it is
        // applied (whatever header carries it), from that same resolution. `resolved` says whether a field carried
        // any: a literal username is configuration, a resolved one is material.
        async Task<(string? Value, bool Resolved)> Resolve(string key)
        {
            if (!cfg.TryGetValue(key, out var raw)) return (null, false);
            var pieces = new List<string>();
            var value = await SecretResolver.SubstituteRecordingAsync(_secrets, raw, isSelfCall, pieces, ct);
            Services.Integration.AppliedAuthMaterial.RecordAll(msg, pieces);
            return (value, pieces.Count > 0);
        }

        switch (type)
        {
            case "bearer":
                if ((await Resolve("value")).Value is { Length: > 0 } bearer)
                {
                    msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                    Services.Integration.AppliedAuthMaterial.RecordScheme(msg, "Bearer", bearer);
                    return true;
                }
                break;
            case "token":
                if ((await Resolve("value")).Value is { Length: > 0 } token)
                {
                    var tokenValue = cfg.GetValueOrDefault("prefix", "Token ") + token;
                    msg.Headers.TryAddWithoutValidation(cfg.GetValueOrDefault("header", "Authorization"), tokenValue);
                    Services.Integration.AppliedAuthMaterial.Record(msg, token);
                    Services.Integration.AppliedAuthMaterial.Record(msg, tokenValue);
                    return true;
                }
                break;
            case "basic":
                var (user, userResolved) = await Resolve("username");
                var (pass, _) = await Resolve("password");
                if (!string.IsNullOrEmpty(user) || !string.IsNullOrEmpty(pass))
                {
                    var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{pass}"));
                    msg.Headers.Authorization = new AuthenticationHeaderValue("Basic", encoded);
                    Services.Integration.AppliedAuthMaterial.RecordBasic(msg, user, pass, encoded, userResolved);
                    return true;
                }
                break;
            case "header":
                if ((await Resolve("value")).Value is { Length: > 0 } headerVal)
                {
                    msg.Headers.TryAddWithoutValidation(cfg.GetValueOrDefault("header", "X-API-Key"), headerVal);
                    Services.Integration.AppliedAuthMaterial.Record(msg, headerVal);
                    return true;
                }
                break;
        }
        return false;
    }

    private RestExecutionResult ScreenRefused(string operationId, ArgVerdict verdict)
    {
        // The category only: never the argument text.
        _logger.LogWarning("rest.executor.screen_refused operation_id={OperationId} check={Check} category={Category}",
            operationId, verdict.Label, verdict.Category);
        return Fail(ToolCallRefusal.Message(ToolCallRefusal.ScreenRefused) + $" ({verdict.Category})",
            ToolCallRefusal.ScreenRefused);
    }

    // The built-in workflow API's definition writes (na_workflows: POST /api/workflows, PUT /api/workflows/{id}): their
    // body is a workflow definition, whose nodes name credentials by NAME (NodeReferences). Matched on the operation's
    // method and path in the built-in spec, not on its id, so a renamed operationId cannot widen or drop the rule.
    // Screening honours the shape on a self-call only.
    private const string WorkflowsApi = "na_workflows";

    internal static ArgScreening.OperationBody BodyShape(Specs.ApiOperation op)
    {
        if (!string.Equals(op.Api, WorkflowsApi, StringComparison.OrdinalIgnoreCase)) return ArgScreening.OperationBody.Opaque;
        var path = op.Path.TrimEnd('/');
        var create = op.Method.Equals("POST", StringComparison.OrdinalIgnoreCase)
            && path.Equals("/api/workflows", StringComparison.OrdinalIgnoreCase);
        var update = op.Method.Equals("PUT", StringComparison.OrdinalIgnoreCase)
            && path.StartsWith("/api/workflows/{", StringComparison.OrdinalIgnoreCase)
            && path.IndexOf('/', "/api/workflows/".Length) < 0;
        return create || update ? ArgScreening.OperationBody.WorkflowDefinition : ArgScreening.OperationBody.Opaque;
    }

    // Header names that carry credentials: Authorization itself, and any name that says it holds a key, token,
    // secret, session, cookie, password, signature or credential (X-API-Key, PRIVATE-TOKEN, X-Vault-Token, …). Only a
    // supplement now, for an integration's static headers (literal values, never resolved): every resolved value is
    // recorded where it is applied (Services.Integration.AppliedAuthMaterial), whatever its header is called.
    internal static bool CarriesCredential(string headerName) => SecretRedaction.CredentialHeaderName(headerName);

    /// <summary>
    /// Every piece of authentication material the request carries: each resolved value recorded where it was applied
    /// (<see cref="Services.Integration.AppliedAuthMaterial"/>: the spec's auth, the integration's credential under any header
    /// name, an OAuth token, base-URL references and their encoded forms), and every value in a credential-named
    /// header (an integration's static headers), with the forms an upstream could echo it in: the whole header value,
    /// the credential after its scheme, and a Basic credential decoded (user:password and the password alone).
    /// Ordinary headers (Accept, Content-Type) are not secret material and are not collected.
    /// </summary>
    internal static IReadOnlyCollection<string> AppliedSecretMaterial(HttpRequestMessage msg)
    {
        var values = new HashSet<string>(Services.Integration.AppliedAuthMaterial.Of(msg), StringComparer.Ordinal);
        foreach (var header in msg.Headers)
        {
            if (!CarriesCredential(header.Key)) continue;
            foreach (var value in header.Value)
            {
                if (string.IsNullOrEmpty(value)) continue;
                values.Add(value);
                var space = value.IndexOf(' ');
                if (space <= 0 || space >= value.Length - 1) continue;
                var parameter = value[(space + 1)..].Trim();
                if (parameter.Length > 0) values.Add(parameter);
                if (!value[..space].Equals("Basic", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(parameter));
                    values.Add(decoded);
                    var colon = decoded.IndexOf(':');
                    if (colon >= 0 && colon < decoded.Length - 1) values.Add(decoded[(colon + 1)..]);
                }
                catch (FormatException) { /* not base64: the raw forms above still cover it */ }
            }
        }
        return values;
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

    /// <summary>The operation's path with its path parameters filled in, as the request is built (no query).</summary>
    internal static string FilledPath(string template, JsonElement pathParams) => BuildPathAndQuery(template, pathParams, default).path;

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
    // Only the path is normalized: a query (or fragment) is set aside and put back unchanged, so "https://host/api?x=1"
    // is "https://host?x=1" (CombineUrl then puts the operation path ahead of that query).
    // Only the path after the authority is looked at: a host that is named "api" (https://api?x=1, https://api/api) is
    // the authority, never a segment to drop, so normalizing is idempotent and never reaches into the host.
    internal static string StripTrailingApiSegment(string url)
    {
        var split = url.IndexOfAny(['?', '#']);
        var (head, rest) = split >= 0 ? (url[..split], url[split..]) : (url, string.Empty);
        var scheme = head.IndexOf("://", StringComparison.Ordinal);
        var pathAt = scheme >= 0 ? head.IndexOf('/', scheme + 3) : 0;
        if (pathAt < 0) return url; // scheme and authority only: no path to normalize
        var path = head[pathAt..].TrimEnd('/');
        if (path.EndsWith("/api", StringComparison.OrdinalIgnoreCase)) path = path[..^4].TrimEnd('/');
        return head[..pathAt] + path + rest;
    }

    // Scheme + host + port. Path is deliberately not compared: a proxy-prefixed self URL
    // and a bare one are the same destination for the purpose of "may this request carry
    // the caller's own token".
    /// <summary>
    /// The scheme and authority of a configured base URL when they are written out literally (any secret reference is
    /// in the path or query only), else null: a reference anywhere before the path (host, port, user information)
    /// means the destination is known only once it is resolved.
    /// </summary>
    internal static string? LiteralOrigin(string url)
    {
        var t = url.Trim();
        var scheme = t.IndexOf("://", StringComparison.Ordinal);
        if (scheme <= 0) return null;
        var end = t.IndexOfAny(['/', '\\', '?', '#'], scheme + 3);
        var origin = end < 0 ? t : t[..end];
        if (origin.Contains('$') || origin.Contains('{') || origin.Contains('}')) return null;
        return Uri.TryCreate(origin, UriKind.Absolute, out var u) && u.Host.Length > 0 ? origin : null;
    }

    internal static bool IsSameOrigin(string a, string b) =>
        Uri.TryCreate(a, UriKind.Absolute, out var ua)
        && Uri.TryCreate(b, UriKind.Absolute, out var ub)
        && string.Equals(ua.Scheme, ub.Scheme, StringComparison.OrdinalIgnoreCase)
        // IdnHost, as the self-call transport compares: a Unicode and a punycode
        // spelling of one host are one origin, and a homoglyph is not.
        // A fully qualified name's trailing root dot ("host." and "host") names the same host.
        && string.Equals(ua.IdnHost.TrimEnd('.'), ub.IdnHost.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)
        && ua.Port == ub.Port;

    // The base URL's path, then the operation's path; then the base URL's own query (a key an administrator put there),
    // the operation path's query, and the call's query parameters, in that order, joined by "&". A base URL with a
    // query keeps it on the request instead of having the operation path appended inside it
    // ("/v1?api_key=…" + "/status" is "/v1/status?api_key=…", not "/v1?api_key=…/status"). A base URL's fragment is
    // never sent, and no path is put after it.
    internal static string CombineUrl(string baseUrl, string path, List<KeyValuePair<string, string>> query)
    {
        var (basePath, baseQuery) = SplitQuery(StripFragment(baseUrl));
        var (opPath, opQuery) = SplitQuery(path);
        var joined = basePath.TrimEnd('/') + (opPath.StartsWith('/') ? opPath : "/" + opPath);
        var parts = new List<string>(3);
        if (baseQuery.Trim('&').Length > 0) parts.Add(baseQuery.Trim('&'));
        if (opQuery.Trim('&').Length > 0) parts.Add(opQuery.Trim('&'));
        if (query.Count > 0)
            parts.Add(string.Join("&", query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}")));
        return parts.Count == 0 ? joined : joined + "?" + string.Join("&", parts);

        static string StripFragment(string url) => url.IndexOf('#') is var hash and >= 0 ? url[..hash] : url;

        static (string Path, string Query) SplitQuery(string url) =>
            url.IndexOf('?') is var q and >= 0 ? (url[..q], url[(q + 1)..]) : (url, string.Empty);
    }

    internal const string TruncatedMarker = "…[truncated]";

    // TruncatedText.SafePrefix of an already masked cut body, with any ending that is the start of the request's
    // material dropped again after each pass (SafePrefix reads escapes decoded and strips invisible characters, which
    // can bring such an ending to the end). Null when the body has to be withheld.
    // Each pass masks the safe prefix again in every echo form (RedactCut), not only trims its ending: SafePrefix decodes
    // escapes (\uXXXX, \/) and strips invisible characters, which can turn an encoded echo the first masking did not
    // match into the plain value, anywhere in the text. A pass that changes nothing is the result.
    internal static string? CutBack(string masked, IReadOnlyCollection<string> secrets)
    {
        var text = masked;
        for (var round = 0; round < 4; round++)
        {
            if (TruncatedText.SafePrefix(text) is not { } safe) return null;
            var again = SecretRedactor.RedactCut(safe, secrets);
            if (string.Equals(again, safe, StringComparison.Ordinal)) return safe;
            text = again;
        }
        return null;
    }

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

    /// <summary>
    /// The response body with the request's auth material masked, schema intact. JSON is redacted value by value:
    /// property names are the upstream's schema, read by name by downstream <c>rest_call</c> expressions, so a secret
    /// that merely collides with one (a token "status") renames nothing and cannot merge two properties into
    /// duplicates. A non-JSON (or cut) body is text in the <c>{ raw }</c> wrapper, masked as text. A name that holds
    /// credential-length material (<see cref="SecretRedactor.EchoedNameMinLength"/>) is not a collision but the
    /// secret echoed: that body is withheld whole rather than renamed or passed on.
    /// </summary>
    /// <remarks>
    /// A body holding a name or string that does not decode (an escaped unpaired surrogate such as <c>\ud800</c>, which
    /// the parser accepts and reading the text then refuses) cannot be masked, so it is withheld whole
    /// (<see cref="UndecodableBody"/>): checked before the masking reads it, and any decoding failure the masking still
    /// meets is answered the same way. Never an exception: the response's status and outcome stand as received.
    /// </remarks>
    internal static JsonElement RedactedBody(JsonElement body, IReadOnlyCollection<string> secrets)
    {
        try
        {
            if (!ArgScreening.Decodes(body)) return UndecodableBody();
            if (SecretRedactor.NameEchoesSecret(body, secrets))
                return JsonSerializer.SerializeToElement(new
                {
                    withheld = "the response carried the request's credential in a property name; it is not returned",
                });
            return SecretRedactor.RedactValues(body, secrets);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return UndecodableBody();
        }
    }

    /// <summary>
    /// A cut body as text in the <c>{ raw }</c> wrapper, marked as cut; withheld (<see cref="UndecodableBody"/>) when its
    /// text cannot be written as JSON (an unpaired surrogate), never an exception.
    /// </summary>
    internal static JsonElement CutBody(string? kept)
    {
        try
        {
            return JsonSerializer.SerializeToElement(new { raw = (kept ?? string.Empty) + TruncatedMarker });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return UndecodableBody();
        }
    }

    internal const string UndecodableWithheld =
        "the response held text that cannot be decoded (an unpaired surrogate escape); it is not returned";

    internal static JsonElement UndecodableBody() =>
        JsonSerializer.SerializeToElement(new { withheld = UndecodableWithheld });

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
