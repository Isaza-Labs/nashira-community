using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Net;
using nashira_backend.Services.Workflow;
using nashira_backend.Services.Ai.Enforcement;

namespace nashira_backend.Services.Worker.Handlers;

// Calls one catalogued operation on an Integration.
//
// The difference from rest_call: that one addresses an operation in the *spec*
// index by operationId. This one addresses an IntegrationAction row, which is the
// curated catalog an admin can rename, recategorise and disable. A workflow
// referencing an action therefore keeps working when the underlying spec is
// re-imported, and stops working when an admin withdraws the action — which is the
// point of having a catalog at all.
//
// RequiresCompensation by default: the action may be a POST or a DELETE and the
// handler cannot tell. An action the sync marked read_only, or a snippet whose
// author declared it idempotent, is treated as a read.
public sealed class IntegrationActionSnippetHandler : ISnippetHandler
{
    private static readonly TimeSpan MaxTimeout = TimeSpan.FromSeconds(120);
    internal const int MaxTextChars = 8000;

    private readonly AppDbContext _db;
    private readonly IIntegrationAuthApplier _auth;
    private readonly ISecretResolver _secrets;
    private readonly IUrlGuard _urlGuard;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<IntegrationActionSnippetHandler> _logger;
    // Hub integrations: grants, tiers and approvals. Null only where no hub connection can exist (tests).
    private readonly IToolCallGate? _gate;

    public IntegrationActionSnippetHandler(
        AppDbContext db, IIntegrationAuthApplier auth, ISecretResolver secrets, IUrlGuard urlGuard,
        IHttpClientFactory httpFactory, ILogger<IntegrationActionSnippetHandler> logger, IToolCallGate gate)
        : this(db, auth, secrets, urlGuard, httpFactory, logger)
    {
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
    }

    // Without a gate: only for tests where no hub connection exists.
    internal IntegrationActionSnippetHandler(
        AppDbContext db, IIntegrationAuthApplier auth, ISecretResolver secrets, IUrlGuard urlGuard,
        IHttpClientFactory httpFactory, ILogger<IntegrationActionSnippetHandler> logger)
    {
        _db = db;
        _auth = auth;
        _secrets = secrets;
        _urlGuard = urlGuard;
        _httpFactory = httpFactory;
        _logger = logger;
    }

    public string Type => Data.Models.Snippet.TypeIntegrationAction;
    public IdempotencyKind DefaultIdempotency => IdempotencyKind.RequiresCompensation;

    // A workflow step: the integration and the action are named in the step's input (slug or name, action name or
    // operation id) and resolved under the caller's visibility.
    public Task<SnippetResult> ExecuteAsync(SnippetRequest request, CancellationToken ct) => ExecuteCoreAsync(request, null, ct);

    /// <summary>
    /// The action test bench: runs exactly the integration and action the admin picked, by id, through every check a
    /// step meets (visibility, the hub gate and its pinned hash, the egress guard, the integration's auth). Only the
    /// selection differs: nothing is looked up by name, so another action whose name equals this one's operation id,
    /// or another visible integration with the same slug, cannot be the one that runs. The ids are parameters of this
    /// method, never read from <see cref="SnippetRequest.Input"/>: a workflow step reaches the handler only through
    /// <see cref="ExecuteAsync"/>, so nothing a step (or a model writing one) supplies can select this path.
    /// </summary>
    internal Task<SnippetResult> ExecuteExactAsync(SnippetRequest request, Guid integrationId, Guid actionId, CancellationToken ct) =>
        ExecuteCoreAsync(request, new ExactTarget(integrationId, actionId), ct);

    private sealed record ExactTarget(Guid IntegrationId, Guid ActionId);

    private async Task<SnippetResult> ExecuteCoreAsync(SnippetRequest request, ExactTarget? exact, CancellationToken ct)
    {
        var hub = new HubMark();
        var result = await RunAsync(request, exact, hub, ct);
        return hub.Set ? ResultScreening.Sanitize(result) : result;
    }

    private async Task<SnippetResult> RunAsync(SnippetRequest request, ExactTarget? exact, HubMark hub, CancellationToken ct)
    {
        // A selector that cannot be read is bad input, before anything is looked up (for every integration).
        if (!ArgumentText.FieldsReadable(request.Input, "integration", "action", "operation_id"))
            return SnippetResult.Fail(RestCallSnippetHandler.UnreadableInput, "bad_input");
        var integrationRef = Str(request.Input, "integration")?.Trim();
        var actionRef = Str(request.Input, "action") ?? Str(request.Input, "operation_id");
        if (string.IsNullOrWhiteSpace(integrationRef))
            return SnippetResult.Fail("integration_action needs an `integration` slug", "bad_input");
        if (string.IsNullOrWhiteSpace(actionRef))
            return SnippetResult.Fail("integration_action needs an `action` (name or operation id)", "bad_input");

        // workflow.v1 snippets/SPEC.md: `integration` is the integration SLUG, with
        // the display name accepted on resolution. The slug is what a bundle carries
        // because it is the stable identifier — a name is free text an admin renames
        // — so it is tried first; matching the name only afterwards means a rename
        // that happens to collide with another integration's slug cannot silently
        // redirect a workflow to the wrong system.
        // Input that cannot be read is refused before any integration is looked up: the same answer
        // whatever the reference reaches (a hub integration, hidden or not, a legacy one, or none).
        if (_gate is not null && !ArgumentText.Readable(request.Input))
            return SnippetResult.Fail(RestCallSnippetHandler.UnreadableInput, "bad_input");

        var (integration, ambiguous) = exact is not null
            ? (await ResolveExactIntegrationAsync(exact.IntegrationId, ct), false)
            : await ResolveIntegrationAsync(integrationRef!, ct);
        if (ambiguous)
            return SnippetResult.Fail(ConnectionVisibilityFilters.AmbiguousIntegration(integrationRef!), ConnectionVisibilityFilters.AmbiguousCode);
        if (integration is null)
            return SnippetResult.Fail($"no integration with the slug or name '{integrationRef}'", "not_found");

        // Someone else's owner-only integration: the gate records the refusal and the step answers as for a
        // missing one, before anything about its actions is read.
        if (_gate is not null && integration.Origin == Data.Models.ConnectionOrigin.Hub && await HiddenAsync(integration, ct))
        {
            if (await _gate.ResolveActionAsync(integration, actionRef!, null, ActionArgs(request.Input), ct) is { } hiddenCall)
                await _gate.EvaluateAsync(hiddenCall, ToolCallSurface.Workflow, ct);
            return SnippetResult.Fail($"no integration with the slug or name '{integrationRef}'", "not_found");
        }

        // Hub integrations: every gate, in order, before anything else about the integration or its
        // actions is looked at or said, and before any secret is resolved.
        // The action is looked up once (its name first, then its operation id; the test bench: its id, on this
        // integration) and that row is the one the gate checks and the step runs.
        var action = exact is not null
            ? await _db.IntegrationActions.AsNoTracking()
                .FirstOrDefaultAsync(a => a.IntegrationActionId == exact.ActionId && a.IntegrationId == integration.IntegrationId && a.IsActive, ct)
            : await _db.IntegrationActions.AsNoTracking()
                         .Where(a => a.IntegrationId == integration.IntegrationId && a.IsActive && a.Name == actionRef)
                         .OrderBy(a => a.IntegrationActionId).FirstOrDefaultAsync(ct)
                     ?? await _db.IntegrationActions.AsNoTracking()
                         .Where(a => a.IntegrationId == integration.IntegrationId && a.IsActive && a.OperationId == actionRef)
                         .OrderBy(a => a.Name).ThenBy(a => a.IntegrationActionId).FirstOrDefaultAsync(ct);
        JsonElement? canonicalArgs = null;
        if (_gate is not null)
        {
            if (await _gate.ResolveActionAsync(integration, action?.Name ?? actionRef!, action?.OperationId, ActionArgs(request.Input), ct) is { } hubCall)
            {
                var gate = await _gate.EvaluateAsync(hubCall, ToolCallSurface.Workflow, ct);
                // Someone else's owner-only integration answers exactly as one that does not exist, whatever
                // the gate refused first (a viewer's role, say).
                if (gate.RefusalCode == ToolCallRefusal.NotFound || await _gate.IsHiddenAsync(hubCall, ct))
                    return SnippetResult.Fail($"no integration with the slug or name '{integrationRef}'", "not_found");
                hub.Set = true;
                if (!gate.Allowed) return SnippetResult.Fail(gate.Message, gate.RefusalCode, retryable: false);
                // The action this step runs is the row it loaded above, before the gate read its own. It must be the
                // definition the gate checked (the same pinned hash, on the same integration): one edited in between
                // (another method, path or description under the same name) is not what the grant and any approval
                // were issued for. Refused, final, before any secret or credential is read and before anything is sent.
                if (action is null || action.IntegrationId != hubCall.Connection.Id || gate.ToolSha256 is null
                    || ToolCallGate.ActionToolSha256(action) != gate.ToolSha256)
                {
                    _logger.LogWarning("integration.action.changed integration={Integration}", integration.IntegrationId);
                    return SnippetResult.Fail(ToolCallRefusal.Message(ToolCallRefusal.ManifestMismatch), ToolCallRefusal.ManifestMismatch, retryable: false);
                }
                canonicalArgs = gate.CanonicalArgs;
            }
        }

        if (!integration.Enabled)
            return SnippetResult.Fail($"integration '{integration.Name}' is disabled", "disabled");

        if (action is null)
            return SnippetResult.Fail(
                $"'{integration.Name}' has no active action '{actionRef}' — sync its catalog first", "not_found");
        if (!action.Enabled)
            return SnippetResult.Fail($"action '{action.Name}' is disabled on '{integration.Name}'", "disabled");

        // Build the URL from the catalogued path.
        var baseUrl = (await _secrets.SubstituteAsync(integration.BaseUrl ?? string.Empty, ct)).TrimEnd('/');
        if (baseUrl.Length == 0)
            return SnippetResult.Fail($"integration '{integration.Name}' has no base_url", "not_configured");

        // `params` / `query` are the contract's keys (workflow.v1 snippets/SPEC.md);
        // `path_params` / `query_params` are Nashira's, kept as aliases. Canonical
        // wins when both are present.
        // A hub call runs exactly the canonical arguments the gate checked.
        var input = canonicalArgs is { } c ? c : request.Input;
        var pathParams = canonicalArgs is not null ? Obj(input, "path_params")
            : Obj(request.Input, "params") is { ValueKind: JsonValueKind.Object } p ? p : Obj(request.Input, "path_params");
        var queryParams = canonicalArgs is not null ? Obj(input, "query_params")
            : Obj(request.Input, "query") is { ValueKind: JsonValueKind.Object } q ? q : Obj(request.Input, "query_params");

        var (path, unresolved) = Substitute(action.Path, pathParams);
        if (unresolved.Count > 0)
            return SnippetResult.Fail(
                $"action '{action.Name}' needs params for {string.Join(", ", unresolved)}", "bad_input");

        var url = baseUrl + (path.StartsWith('/') ? path : "/" + path) + Query(queryParams);

        try
        {
            _urlGuard.EnsureSafe(url, allowPrivate: integration.AllowPrivateNetwork);
        }
        catch (InvalidOperationException ex)
        {
            // Final (not retryable), fixed text; the reason category is logged with the integration id.
            var refused = EgressRefusedException.FromGuardDenial(ex);
            _logger.LogWarning("integration.action.url_refused integration={Integration} reason={Reason}", integration.IntegrationId, refused.Reason);
            return SnippetResult.Fail(refused.PublicMessage, EgressRefusedException.Code);
        }

        using var message = new HttpRequestMessage(new HttpMethod(action.Method), url);
        message.Headers.TryAddWithoutValidation("Accept", "application/json");

        if (input.TryGetProperty("body", out var body)
            && body.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
        {
            // Resolve refs in the body too: a payload may legitimately carry a
            // ${secret:...} for a field the API expects.
            var text = await _secrets.SubstituteAsync(body.GetRawText(), ct);
            message.Content = new StringContent(text, Encoding.UTF8, "application/json");
        }

        try
        {
            await _auth.ApplyAsync(message, integration, ct);
        }
        catch (Exception ex) when (CallerCancellation.Applies(ct))
        {
            // The caller stopped waiting: cancellation, not an error result to retry or store.
            CallerCancellation.Throw(ex, ct);
            throw;
        }
        catch (ConnectionGoneException)
        {
            // Gone, or hidden from the caller, before its credential was read: nothing was read or sent, and
            // the step answers as for an integration that does not exist.
            return SnippetResult.Fail($"no integration with the slug or name '{integrationRef}'", "not_found");
        }
        catch (ForbiddenException)
        {
            // A denied secret lookup is an authorization decision, not a broken grant:
            // it must reach the executor as secret_access_denied, which does not retry.
            throw;
        }
        catch (RedirectRefusedException ex)
        {
            // The token endpoint redirected. Repeating the grant cannot change that, and the API
            // has not been called.
            return SnippetResult.Fail(
                $"authentication did not complete: the OAuth token endpoint answered HTTP {ex.StatusCode} " +
                "with a redirect; configure the final token URL", RedirectRefusedException.Code);
        }
        catch (Exception ex) when (EgressRefusedException.Find(ex) is { } authRefused)
        {
            // The token endpoint's address was refused by the egress policy: final, the API was not called.
            return SnippetResult.Fail(
                $"authentication did not complete: {authRefused.PublicMessage}", EgressRefusedException.Code);
        }
        catch (Exception ex)
        {
            // A broken grant is a credentials problem, and saying so beats letting
            // the upstream answer 401 to an anonymous request.
            // Fixed text: the exception can carry the token endpoint's host or its answer.
            return SnippetResult.Fail($"authentication failed: {Net.TransportFailure.Describe(ex)}", "auth_failed", retryable: true);
        }

        using var cts = RequestBudget.Start(ct, TimeSpan.FromSeconds(Math.Clamp(request.TimeoutSeconds, 1, (int)MaxTimeout.TotalSeconds)));

        var client = _httpFactory.CreateClient(EgressClients.Name(
            integration.VerifySsl ? IntegrationHttpClients.Secure : IntegrationHttpClients.Insecure,
            integration.AllowPrivateNetwork));

        try
        {
            // The body is read only up to the result cap (one byte more, to know it was cut), as the REST executor reads
            // it: never buffered whole. A cut body is never parsed: what of it may be shown is decided by the shared
            // cut-back (TruncatedText), and the rest is withheld; it is then screened as every result is.
            using var response = await client.SendGuardedAsync(message, HttpCompletionOption.ResponseHeadersRead, cts.Token, ct);
            var (raw, truncated) = await Ai.RestExecutor.RestOperationExecutor.ReadBoundedAsync(response.Content, ResultScreening.MaxResultChars, cts.Token);
            var kept = truncated && TruncatedText.Textual(response.Content.Headers.ContentType?.MediaType) ? TruncatedText.SafePrefix(raw) : null;
            var code = (int)response.StatusCode;
            var ok = code is >= 200 and < 400;

            _logger.LogInformation(
                "workflow.integration_action integration={Integration} action={Action} status={Status}",
                integration.Name, action.Name, code);

            return new SnippetResult
            {
                Success = ok,
                Output = JsonSerializer.SerializeToElement(new
                {
                    integration = integration.Name,
                    action = action.Name,
                    method = action.Method,
                    status_code = code,
                    success = ok,
                    body = truncated
                        ? JsonSerializer.SerializeToElement(new { raw = (kept ?? string.Empty) + Ai.RestExecutor.RestOperationExecutor.TruncatedMarker })
                        : TryParse(raw),
                    headers = ResponseHeaders(response),
                }),
                Error = ok ? string.Empty : $"HTTP {code}",
                ErrorCode = ok ? null : "http_" + code,
                Retryable = code >= 500 || code == 429,
                // A catalogued read never counts as a change, whatever the tier says — that
                // is what read_only is for. Beyond that the ACTION's verb decides, and it is
                // right here on the row: this used to fall through to null, which the executor
                // then resolved from the idempotency tier, so a catalogued GET that nobody had
                // marked read_only was recorded as having changed something.
                Change = ok && !action.ReadOnly && HttpVerbs.Mutating(action.Method)
                    ? StepChange.Changed
                    : StepChange.Unchanged,
            };
        }
        catch (Exception ex) when (CallerCancellation.Applies(ct))
        {
            // The caller stopped waiting: cancellation, whatever shape the failure took (the body is read as it arrives,
            // so a broken read can surface as an I/O error after the caller cancelled), never a retryable result.
            CallerCancellation.Throw(ex, ct);
            throw;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return SnippetResult.Fail($"timed out after {request.TimeoutSeconds}s", "timeout", retryable: true);
        }
        catch (RedirectRefusedException ex)
        {
            return SnippetResult.Fail(
                $"{ex.Message} (the server answered HTTP {ex.StatusCode})", RedirectRefusedException.Code);
        }
        catch (HttpRequestException ex) when (EgressRefusedException.Find(ex) is { } refused)
        {
            // The pinned transport refused the destination. The same request would be refused again: final.
            return SnippetResult.Fail(refused.PublicMessage, EgressRefusedException.Code);
        }
        catch (HttpRequestException ex)
        {
            return SnippetResult.Fail($"http error: {Net.TransportFailure.Describe(ex)}", "http_error", retryable: true);
        }
        catch (IOException)
        {
            // The connection broke while the body was read (it is read as it arrives): fixed text, retryable as above.
            return SnippetResult.Fail("http error: the response body could not be read", "http_error", retryable: true);
        }
    }

    // Replaces {placeholders} in the catalogued path, reporting the ones with no
    // value rather than sending a literal "{id}" upstream.
    private static (string Path, List<string> Unresolved) Substitute(string path, JsonElement pathParams)
    {
        var unresolved = new List<string>();
        var sb = new StringBuilder();
        var i = 0;

        while (i < path.Length)
        {
            if (path[i] != '{') { sb.Append(path[i++]); continue; }

            var close = path.IndexOf('}', i);
            if (close < 0) { sb.Append(path[i..]); break; }

            var name = path[(i + 1)..close];
            if (pathParams.ValueKind == JsonValueKind.Object
                && pathParams.TryGetProperty(name, out var v))
            {
                sb.Append(Uri.EscapeDataString(
                    v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : v.ToString()));
            }
            else
            {
                unresolved.Add($"'{name}'");
            }
            i = close + 1;
        }

        return (sb.ToString(), unresolved);
    }

    // Slug first, then exact name — both case-insensitively, because neither is
    // case-significant to an author writing `"integration": "NetBox"`.
    // Slug first, then name. Only integrations the caller may see count: two at the same step are
    // ambiguous, never guessed; one is the answer. With none, someone else's owner-only integration (lowest
    // id) is returned so the gate records its refusal and the step answers as for a missing one; it never
    // makes a reference ambiguous.
    private async Task<(Data.Models.Integration? Integration, bool Ambiguous)> ResolveIntegrationAsync(string reference, CancellationToken ct)
    {
        // Decided from the ownership columns: no integration's configuration or credentials are read until
        // one is the answer, and a hidden integration's never are.
        // One invariant comparison, in memory, over the live integrations' ids, names and slugs.
        var heads = await ConnectionVisibilityFilters.IntegrationHeads(_db.Integrations.Where(i => i.IsActive)).ToListAsync(ct);
        var bySlug = heads.Where(i => string.Equals(i.Slug, reference, StringComparison.OrdinalIgnoreCase)).ToList();
        var byName = heads.Where(i => string.Equals(i.Name, reference, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var matches in new[] { bySlug, byName })
        {
            var visible = new List<ConnectionVisibilityFilters.IntegrationHead>();
            foreach (var row in matches)
                if (!await HiddenAsync(row.ToIntegration(), ct)) visible.Add(row);
            if (visible.Count > 1) return (null, true);
            if (visible.Count == 1)
            {
                // Loaded only if it is live and the caller may see it at the moment it is read: the query that loads
                // it carries the caller's visibility filter (the gate's, for the caller the gate judges), not a
                // comparison with the head, which the gate's own fresh read may already have disagreed with. A row
                // deactivated, deleted or hidden from the caller by then is not loaded, and the reference is answered
                // as an unknown one. (No gate: tests where no hub connection exists, as before.)
                var id = visible[0].IntegrationId;
                var query = _db.Integrations.AsNoTracking().Where(i => i.IntegrationId == id && i.IsActive);
                if (_gate is not null) query = _gate.VisibleIntegrations(query);
                return (await query.FirstOrDefaultAsync(ct), false);
            }
        }
        // Hidden only: the row the gate refuses, built from its ownership columns alone.
        return (bySlug.Concat(byName).OrderBy(i => i.IntegrationId).Select(h => h.ToIntegration()).FirstOrDefault(), false);
    }

    // The test bench's integration, by id, decided exactly as a resolution by slug decides a single match: from the
    // ownership columns first; someone else's owner-only integration is returned as its head alone, so the gate refuses
    // it (in the log only: no trail row names a connection hidden from the caller) and the bench answers as for a
    // missing one; a visible one is loaded through the caller's visibility filter at the moment it is read. A deleted
    // (inactive) one is no answer.
    private async Task<Data.Models.Integration?> ResolveExactIntegrationAsync(Guid integrationId, CancellationToken ct)
    {
        var head = await ConnectionVisibilityFilters.IntegrationHeads(_db.Integrations.Where(i => i.IntegrationId == integrationId && i.IsActive))
            .FirstOrDefaultAsync(ct);
        if (head is null) return null;
        if (await HiddenAsync(head.ToIntegration(), ct)) return head.ToIntegration();
        var query = _db.Integrations.AsNoTracking().Where(i => i.IntegrationId == integrationId && i.IsActive);
        if (_gate is not null) query = _gate.VisibleIntegrations(query);
        return await query.FirstOrDefaultAsync(ct);
    }

    // Asked of the gate, which knows the caller (no gate: tests where no hub connection exists).
    private async Task<bool> HiddenAsync(Data.Models.Integration i, CancellationToken ct) =>
        _gate is not null && i.Origin == Data.Models.ConnectionOrigin.Hub
        && await _gate.IsHiddenAsync(new HubToolCall(new ConnectionRef(Data.Models.ConnectionKind.Api, i.IntegrationId, i.Name, i.OwnerUserId,
            i.Visibility, i.TrustState, i.Origin, i.Enabled), string.Empty, default, string.Empty, default), ct);

    private static string Query(JsonElement queryParams)
    {
        if (queryParams.ValueKind != JsonValueKind.Object) return string.Empty;
        var parts = new List<string>();
        foreach (var p in queryParams.EnumerateObject())
        {
            if (p.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
            var value = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.ToString();
            parts.Add($"{Uri.EscapeDataString(p.Name)}={Uri.EscapeDataString(value ?? string.Empty)}");
        }
        return parts.Count == 0 ? string.Empty : "?" + string.Join("&", parts);
    }

    // The contract's portable output carries the response headers beside the body.
    private static Dictionary<string, string> ResponseHeaders(HttpResponseMessage response)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in response.Headers) headers[h.Key] = string.Join(", ", h.Value);
        foreach (var h in response.Content.Headers) headers[h.Key] = string.Join(", ", h.Value);
        return headers;
    }

    private static JsonElement TryParse(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return JsonSerializer.SerializeToElement(new { });
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            // Not JSON (an HTML error page, a plain-text body). Keep it addressable
            // instead of discarding the only diagnostic the upstream gave. Capped through the shared cut-back, never a
            // raw slice: a cut through a secret leaves nothing of it for the screening that follows to miss.
            var (text, cut) = TruncatedText.Capped(raw, MaxTextChars);
            return JsonSerializer.SerializeToElement(new { text = cut ? text + Ai.RestExecutor.RestOperationExecutor.TruncatedMarker : text });
        }
    }

    private static string? Str(JsonElement e, string k) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    // The step's own arguments as the gate hashes them: the canonical keys, whichever spelling the
    // step used (the same precedence as the request below).
    private static JsonElement ActionArgs(JsonElement input)
    {
        var parts = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var pathParams = Obj(input, "params") is { ValueKind: JsonValueKind.Object } p ? p : Obj(input, "path_params");
        var queryParams = Obj(input, "query") is { ValueKind: JsonValueKind.Object } q ? q : Obj(input, "query_params");
        if (pathParams.ValueKind == JsonValueKind.Object) parts["path_params"] = pathParams;
        if (queryParams.ValueKind == JsonValueKind.Object) parts["query_params"] = queryParams;
        if (input.ValueKind == JsonValueKind.Object && input.TryGetProperty("body", out var body)) parts["body"] = body;
        return JsonSerializer.SerializeToElement(parts);
    }

    private static JsonElement Obj(JsonElement e, string k) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Object
            ? v : default;
}
