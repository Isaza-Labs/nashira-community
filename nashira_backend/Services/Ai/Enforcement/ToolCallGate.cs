using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Security;
using IntegrationEntity = nashira_backend.Data.Models.Integration;

namespace nashira_backend.Services.Ai.Enforcement;

/// <summary>Where a call comes from. Recorded in the audit row.</summary>
public static class ToolCallSurface
{
    public const string Chat = "chat";
    public const string Workflow = "workflow";
    public const string Manual = "manual";
}

/// <summary>
/// One call that reaches a hub connection: the connection, the connector's own tool name (an MCP
/// tool, <c>operation:&lt;id&gt;</c> for a catalogued spec operation, <c>action:&lt;name&gt;</c> for an
/// integration action), the tool's own arguments (what is hashed), and the dispatcher-level tool and
/// arguments the role gate and the legacy deny rows look at. The connection is resolved once, here,
/// and every later step (the handler included) uses this resolution.
/// </summary>
public sealed record HubToolCall(ConnectionRef Connection, string ToolName, JsonElement Args, string GateTool, JsonElement GateArgs,
    string? Source = null);

/// <summary>The gate's answer for one call.</summary>
public sealed record GateResult(bool Allowed, string? RefusalCode, string? Tier, string? ToolSha256, string? ArgsSha256)
{
    public string Message => RefusalCode is null ? string.Empty : ToolCallRefusal.Message(RefusalCode);
    public bool NeedsApproval => Allowed && Tier is ToolRiskTier.Write or ToolRiskTier.Destructive;

    /// <summary>Every gate passed and the tier needs an exact-call approval, which this surface can ask for (chat).</summary>
    public bool ApprovalPossible { get; init; }

    /// <summary>The server's hints for this tool, as recorded with the manifest (shown next to Nashira's tier).</summary>
    public string? HintsJson { get; init; }

    /// <summary>
    /// The tool's arguments in their RFC 8785 canonical form: exactly what was hashed (and, for a write,
    /// approved). The call is executed with these, never with the text the caller sent.
    /// </summary>
    public JsonElement? CanonicalArgs { get; init; }
}

/// <summary>What became of a call that needs an exact-call approval.</summary>
public sealed record ApprovalOutcome(bool Authorized, Guid? ApprovalId, ApprovalTicket? Ticket, string? RefusalCode)
{
    public static ApprovalOutcome Consumed(Guid id) => new(true, id, null, null);
    public static ApprovalOutcome Requested(ApprovalTicket ticket) => new(false, null, ticket, ToolCallRefusal.ApprovalRequired);
    public static ApprovalOutcome Refused(string code) => new(false, null, null, code);
}

public interface IToolCallGate
{
    /// <summary>The hub call behind a chat tool call, or null when it does not reach a hub connection.</summary>
    Task<HubToolCall?> ResolveChatCallAsync(string dispatcherTool, JsonElement args, CancellationToken ct);

    /// <summary>The hub call for an MCP tool on a server, or null when the server is not a hub connection.</summary>
    Task<HubToolCall?> ResolveMcpAsync(McpServer server, string tool, JsonElement arguments, CancellationToken ct);

    /// <summary>The live MCP server a name reaches for this caller (<see cref="ConnectionVisibilityFilters.McpServerByNameAsync"/>).</summary>
    Task<McpServer?> FindMcpServerAsync(string name, CancellationToken ct);

    /// <summary>The same lookup, saying when the name is ambiguous for this caller.</summary>
    Task<ConnectionVisibilityFilters.McpLookup> LookupMcpServerAsync(string name, CancellationToken ct);

    /// <summary>
    /// The hub call for an integration action, or null when the integration is not a hub connection.
    /// <paramref name="actionName"/> is the action the caller named, found or not.
    /// </summary>
    Task<HubToolCall?> ResolveActionAsync(IntegrationEntity integration, string actionName, string? operationId, JsonElement arguments, CancellationToken ct);

    /// <summary>
    /// The hub call for a catalogued operation (the same lookup the REST executor makes), or null when
    /// it does not reach a hub connection.
    /// </summary>
    Task<HubToolCall?> ResolveOperationAsync(string operationId, string? source, JsonElement args, CancellationToken ct);

    /// <summary>Runs every gate, in order, for the current user and audits the outcome (required write).</summary>
    Task<GateResult> EvaluateAsync(HubToolCall call, string surface, CancellationToken ct);

    /// <summary>
    /// True when the current user may not see the call's connection: to them it does not exist, and
    /// nothing they can observe may differ from a connection that really does not.
    /// </summary>
    Task<bool> IsHiddenAsync(HubToolCall call, CancellationToken ct);

    /// <summary>
    /// Narrows a query to the integrations the current user may see (legacy ones as before): the filter a full-row
    /// read carries, so it loads a row only if the caller may see it when it is read. Reads nothing itself.
    /// </summary>
    IQueryable<IntegrationEntity> VisibleIntegrations(IQueryable<IntegrationEntity> integrations);

    /// <summary>The same for MCP servers: the filter a full-row read of a server carries. Reads nothing itself.</summary>
    IQueryable<McpServer> VisibleServers(IQueryable<McpServer> servers);

    /// <summary>
    /// Screens what a hub call returned (deterministic: stripped, redacted, Location and Set-Cookie dropped)
    /// and decides whether it is delivered. Without a classifier (P1) it always is; when one cannot answer
    /// (D10), the result is withheld unless the connection is Verified · Pinned.
    /// </summary>
    Task<ScreenedResult> ScreenResultAsync(HubToolCall call, JsonElement result, CancellationToken ct);

    /// <summary>Records a refusal decided before evaluation (arguments that cannot be read): outcome refused, with the code.</summary>
    Task RecordRefusalAsync(HubToolCall call, string surface, string code, CancellationToken ct);

    /// <summary>
    /// For a call that passed every gate and needs an approval: consume an offered approval that
    /// matches this exact call, or mint a new pending one for it. Nothing else authorizes it.
    /// </summary>
    Task<ApprovalOutcome> AuthorizeOrRequestAsync(
        HubToolCall call, GateResult evaluated, IReadOnlyCollection<Guid> offered, Guid? conversationId, CancellationToken ct);
}

/// <summary>
/// The one policy enforcement point for calls on hub connections. Legacy connections never get
/// here (the resolvers return null), so they behave as before. Nothing here reads a secret, and
/// nothing it writes or logs carries an argument value: the audit row holds the arguments' hash.
/// </summary>
public sealed class ToolCallGate : IToolCallGate
{
    /// <summary>The most approval ids one turn may offer; any more are ignored.</summary>
    public const int MaxOfferedApprovals = 32;

    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    private readonly AppDbContext _db;
    private readonly ICurrentUser _user;
    private readonly PermissionClassifier _permissions;
    private readonly IToolResourceGuard _resources;
    private readonly IAuditLogger _audit;
    private readonly IApiSpecIndex _specs;
    private readonly ILogger<ToolCallGate> _logger;
    // Null only through the internal constructor (tests that issue no approvals): a call that needs
    // one is then refused.
    private readonly CallApprovalService? _approvals;

    // This backend's own origin (Ai:SelfBaseUrl, as the executor resolves it): a hub API connection whose base URL is
    // this origin reaches the self-API. Null through the internal constructor: every hub operation is then read as a
    // possible self-call (the stricter reading).
    private readonly string? _selfBaseUrl;

    /// <summary>The model stage of result screening (P6). None in P1.</summary>
    internal IResultClassifier? Classifier { get; init; }

    public ToolCallGate(
        AppDbContext db, ICurrentUser user, PermissionClassifier permissions, IToolResourceGuard resources,
        IAuditLogger audit, IApiSpecIndex specs, ILogger<ToolCallGate> logger, CallApprovalService approvals,
        IConfiguration? configuration = null)
        : this(db, user, permissions, resources, audit, specs, logger)
    {
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        _selfBaseUrl = configuration is null ? null : RestExecutor.RestOperationExecutor.ResolveSelfBaseUrl(configuration);
    }

    internal ToolCallGate(
        AppDbContext db, ICurrentUser user, PermissionClassifier permissions, IToolResourceGuard resources,
        IAuditLogger audit, IApiSpecIndex specs, ILogger<ToolCallGate> logger)
    {
        _db = db;
        _user = user;
        _permissions = permissions;
        _resources = resources;
        _audit = audit;
        _specs = specs;
        _logger = logger;
    }

    // ── resolution ─────────────────────────────────────────────────────────

    /// <summary>The one normalization of an MCP server name: what every lookup by name uses.</summary>
    public static string? CanonicalServerName(string? raw) => raw?.Trim();

    public async Task<HubToolCall?> ResolveChatCallAsync(string dispatcherTool, JsonElement args, CancellationToken ct)
    {
        switch (dispatcherTool.ToLowerInvariant())
        {
            case "mcp_call":
            {
                var serverName = CanonicalServerName(Str(args, "server"));
                var tool = Str(args, "tool")?.Trim();
                if (string.IsNullOrEmpty(serverName) || string.IsNullOrEmpty(tool)) return null;
                var server = await FindMcpServerAsync(serverName, ct);
                if (server is null) return null;
                var arguments = args.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object ? a : EmptyObject;
                return await ResolveMcpAsync(server, tool, arguments, ct);
            }
            case "execute_operation":
            {
                if (Str(args, "operation_id") is not { Length: > 0 } operationId) return null;
                return await ResolveOperationAsync(operationId, null, args, ct);
            }
            default:
                return null;
        }
    }

    public Task<HubToolCall?> ResolveMcpAsync(McpServer server, string tool, JsonElement arguments, CancellationToken ct)
    {
        if (server.Origin != ConnectionOrigin.Hub) return Task.FromResult<HubToolCall?>(null);
        var connection = new ConnectionRef(ConnectionKind.Mcp, server.McpServerId, server.Name, server.OwnerUserId,
            server.Visibility, server.TrustState, server.Origin, server.Enabled);
        var args = Object(arguments);
        // The deny rows see the resolved server's exact name.
        var gateArgs = JsonSerializer.SerializeToElement(new { server = server.Name, tool, arguments = args });
        return Task.FromResult<HubToolCall?>(new HubToolCall(connection, tool, args, "mcp_call", gateArgs));
    }

    public Task<ConnectionVisibilityFilters.McpLookup> LookupMcpServerAsync(string name, CancellationToken ct) =>
        ConnectionVisibilityFilters.LookupMcpServerAsync(_db, _user, name, ct);

    public Task<McpServer?> FindMcpServerAsync(string name, CancellationToken ct) =>
        ConnectionVisibilityFilters.McpServerByNameAsync(_db, _user, name, ct);

    public async Task<HubToolCall?> ResolveOperationAsync(string operationId, string? source, JsonElement args, CancellationToken ct)
    {
        // The index's own normalization: a padded id of a hub operation is that operation, gated, and
        // runs under its exact id and source.
        operationId = Specs.YamlSpecIndex.NormalizeOperationId(operationId);
        // The shared resolution: a spec the caller can see wins; a hidden one is the answer only when
        // nothing visible defines the id (then classified hidden: recorded, answered as missing).
        var op = await Specs.OperationResolution.ResolveAsync(_db, _specs, _user, operationId, source, includeHidden: true, ct);
        // Not the exact id, but one of the index's ids once folded: the call is that connection's, under a
        // name its manifest does not hold, so the gate refuses it (a legacy connection's stays legacy).
        var exact = op is not null;
        op ??= await Specs.OperationResolution.ResolveFoldedAsync(_db, _specs, _user, operationId, source, includeHidden: true, ct);
        if (op is null) return null;
        var integrationId = await _db.AiApiSpecs.AsNoTracking()
            .Where(s => s.Api == op.Api && s.IsActive)
            .Select(s => s.IntegrationId)
            .FirstOrDefaultAsync(ct);
        if (integrationId is not { } id) return null;
        // Its id, name, slug and ownership columns only: the gate needs nothing else, and a hidden
        // integration's configuration and credentials are never read here.
        var head = await ConnectionVisibilityFilters.IntegrationHeads(_db.Integrations.Where(i => i.IntegrationId == id && i.IsActive)).FirstOrDefaultAsync(ct);
        if (head is null || head.Origin != ConnectionOrigin.Hub) return null;
        var integration = head.ToIntegration();
        // The deny rows see the resolved operation: its id, its API and its integration.
        var gateArgs = JsonSerializer.SerializeToElement(new { operation_id = op.OperationId, source = op.Api, integration = integration.Slug });
        return new HubToolCall(ToRef(integration), OperationTool(exact ? op.OperationId : operationId), OperationArgs(args), "execute_operation",
            gateArgs, op.Api);
    }

    // The index's operation whose id equals this one after folding case, compatibility forms and
    // invisible characters, within the source when one is named.
    internal static string Fold(string text) => Specs.YamlSpecIndex.FoldOperationId(text);

    public Task<HubToolCall?> ResolveActionAsync(
        IntegrationEntity integration, string actionName, string? operationId, JsonElement arguments, CancellationToken ct)
    {
        if (integration.Origin != ConnectionOrigin.Hub) return Task.FromResult<HubToolCall?>(null);
        // The deny rows for the integration (and, through the operation id, its API) apply here too.
        var gateArgs = JsonSerializer.SerializeToElement(new { operation_id = operationId, integration = integration.Slug });
        return Task.FromResult<HubToolCall?>(
            new HubToolCall(ToRef(integration), ActionTool(actionName), Object(arguments), "execute_operation", gateArgs));
    }

    public static string OperationTool(string operationId) => "operation:" + operationId;
    public static string ActionTool(string actionName) => "action:" + actionName;
    public static string ActionTool(IntegrationAction action) => ActionTool(action.Name);

    /// <summary>
    /// The dispatcher-level arguments to run a chat hub call with: the resolved server's exact name and
    /// the canonical tool arguments, or the operation id and the canonical parts.
    /// </summary>
    public static JsonElement ExecutionArgs(HubToolCall call, JsonElement canonical)
    {
        if (call.GateTool == "mcp_call")
            return JsonSerializer.SerializeToElement(new { server = call.Connection.Name, tool = call.ToolName, arguments = canonical });
        var parts = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["operation_id"] = JsonSerializer.SerializeToElement(call.ToolName["operation:".Length..]),
        };
        foreach (var p in canonical.EnumerateObject()) parts[p.Name] = p.Value;
        return JsonSerializer.SerializeToElement(parts);
    }

    // ── evaluation ─────────────────────────────────────────────────────────

    public async Task RecordRefusalAsync(HubToolCall call, string surface, string code, CancellationToken ct) =>
        await RefuseAsync(call, surface, code, null, null, null, ct);

    public async Task<ScreenedResult> ScreenResultAsync(HubToolCall call, JsonElement result, CancellationToken ct)
    {
        var screened = ResultScreening.Sanitize(result);
        if (Classifier is null) return new ScreenedResult(ScreenOutcome.Delivered, screened);

        ResultClassification classification;
        try
        {
            classification = await Classifier.ClassifyAsync(call, screened.GetRawText(), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            classification = ResultClassification.Unavailable;
        }
        if (classification != ResultClassification.Unavailable) return new ScreenedResult(ScreenOutcome.Delivered, screened);

        // D10: no answer from the classifier. Delivered (fenced, with a warning) only from a connection an
        // admin verified and pinned; withheld from every other.
        var fresh = await ConnectionAccess.FindAsync(_db, call.Connection.Id, ct);
        if (fresh?.TrustState == ConnectionTrustState.VerifiedPinned) return new ScreenedResult(ScreenOutcome.DeliveredWithWarning, screened);
        try
        {
            await _audit.LogRequiredAsync(HybridAuditEvents.Screen.EntityType, call.Connection.Id, HybridAuditEvents.Screen.Verdict, new
            {
                stage = "result", connection_kind = call.Connection.Kind, connection_id = call.Connection.Id, tool = call.ToolName,
                outcome = "withheld", label = "classifier", category = "unavailable",
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Withheld either way.
            _logger.LogWarning("tool.gate.audit_failed connection={Connection} tool={Tool}", call.Connection.Id, call.ToolName);
        }
        return new ScreenedResult(ScreenOutcome.Withheld, ResultScreening.WithheldResult);
    }

    // The connection's own host: arguments may name it, and only it, in a URL.
    private async Task<string?> ConnectionHostAsync(ConnectionRef c, CancellationToken ct)
    {
        var url = c.Kind == ConnectionKind.Mcp
            ? await _db.McpServers.AsNoTracking().Where(s => s.McpServerId == c.Id).Select(s => s.Url).FirstOrDefaultAsync(ct)
            : await _db.Integrations.AsNoTracking().Where(i => i.IntegrationId == c.Id).Select(i => i.BaseUrl).FirstOrDefaultAsync(ct);
        return Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.IdnHost : null;
    }

    // The write-only fields of the self-API operation a hub API call reaches, when it may reach this backend: those of
    // the spec's template and those of the path it resolves to (its base URL's path, path parameters filled in), as the
    // executor reads them (WriteOnlyFields.ForResolvedUrl). A call whose base URL names another origin literally is not
    // a self-call and is not screened for them; an operation that does not resolve runs nowhere.
    private async Task<bool> SelfWriteOnlyFieldsCarryValueAsync(HubToolCall call, JsonElement canonical, CancellationToken ct)
    {
        if (!call.ToolName.StartsWith("operation:", StringComparison.Ordinal)) return false;
        var op = await Specs.OperationResolution.ResolveAsync(_db, _specs, _user, call.ToolName["operation:".Length..], call.Source,
            includeHidden: true, ct);
        if (op is null) return false;
        var connectionId = call.Connection.Id;
        var specBase = await _db.AiApiSpecs.AsNoTracking()
            .Where(s => s.Api == op.Api && s.IsActive && s.IntegrationId == connectionId)
            .Select(s => s.BaseUrl).FirstOrDefaultAsync(ct);
        var rawBase = string.IsNullOrWhiteSpace(specBase)
            ? await _db.Integrations.AsNoTracking().Where(i => i.IntegrationId == connectionId).Select(i => i.BaseUrl).FirstOrDefaultAsync(ct)
            : specBase;
        var origin = string.IsNullOrWhiteSpace(rawBase) ? null : RestExecutor.RestOperationExecutor.LiteralOrigin(rawBase);
        var maybeSelf = _selfBaseUrl is null || origin is null || RestExecutor.RestOperationExecutor.IsSameOrigin(origin, _selfBaseUrl);
        if (!maybeSelf) return false;

        JsonElement Part(string name) =>
            canonical.ValueKind == JsonValueKind.Object && canonical.TryGetProperty(name, out var v) ? v : default;
        var pathParams = Part("path_params");
        var fields = new HashSet<string>(WriteOnlyFields.For(op.Method, op.Path), StringComparer.Ordinal);
        var path = RestExecutor.RestOperationExecutor.FilledPath(op.Path, pathParams);
        var basePath = string.IsNullOrWhiteSpace(rawBase) ? string.Empty
            : Uri.TryCreate(rawBase.Trim(), UriKind.Absolute, out var b) ? b.AbsolutePath : rawBase.Trim();
        fields.UnionWith(WriteOnlyFields.ForResolvedUrl(op.Method, basePath.TrimEnd('/') + "/" + path.TrimStart('/')));
        return ArgScreening.WriteOnlyFieldsCarryValue(pathParams, Part("query_params"), Part("body"), fields);
    }

    public IQueryable<IntegrationEntity> VisibleIntegrations(IQueryable<IntegrationEntity> integrations) =>
        integrations.VisibleTo(_user);

    public IQueryable<McpServer> VisibleServers(IQueryable<McpServer> servers) => servers.VisibleTo(_user);

    public async Task<bool> IsHiddenAsync(HubToolCall call, CancellationToken ct)
    {
        var fresh = await ConnectionAccess.FindAsync(_db, call.Connection.Id, ct);
        return fresh is null || !ConnectionAccess.CanSee(fresh, _user);
    }

    public async Task<GateResult> EvaluateAsync(HubToolCall call, string surface, CancellationToken ct)
    {
        var c = call.Connection;
        var role = _user.IsAuthenticated ? (_user.Roles.FirstOrDefault() ?? "viewer") : null;
        var roleAllowed = role is not null && _permissions.IsAllowed(call.GateTool, role, _user);
        // Who may use the connection is read from the database, not from the caller's copy.
        var fresh = await ConnectionAccess.FindAsync(_db, c.Id, ct);
        var canUse = fresh is not null && fresh.IsHub && fresh.Kind == c.Kind && ConnectionAccess.CanUse(fresh, _user);
        var enabled = fresh?.Enabled ?? false;

        // A connection the caller cannot use (someone else's owner-only one, one gone, or not this kind of hub
        // connection): refused from the facts already in hand, in the gates' usual order (a role the tool is
        // denied to, then not found), before its manifest, policies, actions or grants are read.
        if (!canUse)
            return await RefuseAsync(call, surface, GrantEvaluation.Evaluate(new GateFacts(
                RoleAllowed: roleAllowed, CanUseConnection: false, ConnectionEnabled: enabled, InActiveManifest: false, ToolEnabled: false,
                Quarantined: false, Tier: null, GrantExists: false, GrantHashMatches: false, ResourceDenied: false)).RefusalCode!,
                null, null, null, ct);

        // An API connection's tools are pinned here, on use, but only once the role, access and enabled
        // gates have passed: nobody else's call writes anything or learns more than "not found". A tool
        // list that cannot be pinned (a duplicate name) counts as "not in the manifest", even when an
        // older active manifest exists, and the gates below refuse in their usual order.
        var pinnable = true;
        if (c.Kind == ConnectionKind.Api && roleAllowed && canUse && enabled)
            pinnable = await EnsureApiManifestAsync(c.Id, ct);

        var entry = !pinnable ? null : await _db.ToolManifests.AsNoTracking()
            .Where(m => m.ConnectionKind == c.Kind && m.ConnectionId == c.Id && m.Status == ToolManifestStatus.Active)
            .SelectMany(m => m.Entries)
            .FirstOrDefaultAsync(e => e.ToolName == call.ToolName, ct);
        var policy = entry is null ? null : await _db.ToolPolicies.AsNoTracking()
            .FirstOrDefaultAsync(p => p.ConnectionKind == c.Kind && p.ConnectionId == c.Id && p.ToolName == call.ToolName, ct);
        var toolEnabled = entry is not null && await ToolEnabledAsync(c, call.ToolName, ct);

        var userId = _user.IsAuthenticated ? _user.UserId : (Guid?)null;
        // Personal grants count only for a caller acting as themselves: a run that executes content another
        // user wrote (ICurrentUser.ActsForOthers) gets the connection's shared grants and nothing personal.
        var personalId = ConnectionAccess.OwnerIdentity(_user);
        var grants = entry is null || userId is null ? [] : await _db.ToolGrants.AsNoTracking()
            .Where(g => g.ConnectionKind == c.Kind && g.ConnectionId == c.Id && g.ToolName == call.ToolName && g.RevokedAt == null
                        && (g.PrincipalUserId == userId || g.PrincipalUserId == null))
            .ToListAsync(ct);
        var sharedOk = fresh?.Visibility == ConnectionVisibility.Shared;
        var usable = grants.Where(g => (personalId is not null && g.PrincipalUserId == personalId)
                                       || (g.PrincipalUserId is null && sharedOk)).ToList();

        var resourceDenied = roleAllowed && canUse && await _resources.DenyReasonAsync(call.GateTool, call.GateArgs, ct) is not null;

        var decision = GrantEvaluation.Evaluate(new GateFacts(
            RoleAllowed: roleAllowed,
            CanUseConnection: canUse,
            ConnectionEnabled: enabled,
            InActiveManifest: entry is not null,
            ToolEnabled: toolEnabled,
            Quarantined: policy?.Quarantined ?? false,
            Tier: policy?.RiskTier,
            GrantExists: usable.Count > 0,
            GrantHashMatches: entry is not null && usable.Any(g => g.GrantedToolSha256 == entry.ToolSha256),
            ResourceDenied: resourceDenied));

        if (!decision.Allowed)
            return await RefuseAsync(call, surface, decision.RefusalCode!, policy?.RiskTier, entry?.ToolSha256, null, ct);

        // Gate 9, only once every other gate passed: arguments with no canonical form cannot be bound
        // to anything and are refused.
        string argsSha;
        JsonElement canonical;
        try
        {
            var text = CanonicalJson.Canonicalize(call.Args);
            argsSha = CanonicalJson.Sha256Hex(text);
            using var doc = JsonDocument.Parse(text);
            canonical = doc.RootElement.Clone();
        }
        catch (CanonicalJsonException)
        {
            return await RefuseAsync(call, surface, ToolCallRefusal.ScreenRefused, decision.Tier, entry!.ToolSha256, null, ct);
        }

        // Gate 9, continued: credential-shaped values, the pinned schema (MCP tools; an API operation's
        // manifest pins its method and path, not a schema) and URLs off the connection's own host. A
        // verdict is recorded by check and category only; a refusal means no approval can be minted.
        var verdict = ArgScreening.Check(canonical, c.Kind == ConnectionKind.Mcp ? entry!.InputSchemaJson : null, decision.Tier!,
            await ConnectionHostAsync(c, ct));
        // An API operation's parts are screened for secret authoring as every other execute_operation origin is
        // (ArgScreening.CheckOperationArguments): a secret-named field, or an auth container's material, carrying a value
        // is refused before an approval can be minted. The executor checks it again, with the write-only fields of the
        // path a self-call reaches.
        if (!verdict.Refuse && c.Kind == ConnectionKind.Api && ArgScreening.SecretNamedFieldsCarryValue(canonical))
            verdict = ArgVerdict.Refused("credential", "secret_field");
        // A hub operation that may land on this backend (its base URL is the self origin, or is known only once a secret
        // reference in its origin is resolved) is screened for the write-only fields of the self-API path it reaches
        // (a secret's "value", a channel's webhook_url, …) here, before any approval can be minted for it: the executor
        // refuses such a call regardless, so an approval for it would only show the approver a secret.
        if (!verdict.Refuse && c.Kind == ConnectionKind.Api && await SelfWriteOnlyFieldsCarryValueAsync(call, canonical, ct))
            verdict = ArgVerdict.Refused("credential", "secret_field");
        if (verdict.Label is not null)
        {
            try
            {
                await _audit.LogRequiredAsync(HybridAuditEvents.Screen.EntityType, c.Id, HybridAuditEvents.Screen.Verdict, new
                {
                    stage = "args", surface, connection_kind = c.Kind, connection_id = c.Id, tool = call.ToolName,
                    outcome = verdict.Refuse ? "refused" : "flagged", label = verdict.Label, category = verdict.Category, args_sha256 = argsSha,
                }, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("tool.gate.audit_failed connection={Connection} tool={Tool}", c.Id, call.ToolName);
                return await RefuseAsync(call, surface, ToolCallRefusal.AuditFailed, decision.Tier, entry!.ToolSha256, argsSha, ct);
            }
            if (verdict.Refuse)
                return await RefuseAsync(call, surface, ToolCallRefusal.ScreenRefused, decision.Tier, entry!.ToolSha256, argsSha, ct);
        }

        // Chat can ask for an exact-call approval; the caller does that next (AuthorizeOrRequestAsync).
        if (decision.NeedsApproval && surface == ToolCallSurface.Chat)
            return new GateResult(false, ToolCallRefusal.ApprovalRequired, decision.Tier, entry!.ToolSha256, argsSha)
            {
                ApprovalPossible = true,
                HintsJson = entry.HintsJson,
                CanonicalArgs = canonical,
            };

        if (decision.NeedsApproval)
            return await RefuseAsync(call, surface,
                surface == ToolCallSurface.Manual ? ToolCallRefusal.ManualWriteRefused : ToolCallRefusal.ApprovalRequired,
                decision.Tier, entry!.ToolSha256, argsSha, ct);

        try
        {
            await _audit.LogRequiredAsync(HybridAuditEvents.Tool.EntityType, c.Id, HybridAuditEvents.Tool.Call,
                AuditBody(call, surface, "allowed", null, decision.Tier, entry!.ToolSha256, argsSha, null), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // No record, no call.
            _logger.LogWarning("tool.gate.audit_failed connection={Connection} tool={Tool}", c.Id, call.ToolName);
            return new GateResult(false, ToolCallRefusal.AuditFailed, decision.Tier, entry!.ToolSha256, argsSha);
        }
        return new GateResult(true, null, decision.Tier, entry.ToolSha256, argsSha) { CanonicalArgs = canonical };
    }

    private async Task<GateResult> RefuseAsync(
        HubToolCall call, string surface, string code, string? tier, string? toolSha, string? argsSha, CancellationToken ct)
    {
        _logger.LogInformation("tool.gate.refused surface={Surface} connection={Connection} tool={Tool} code={Code}",
            surface, call.Connection.Id, call.ToolName, code);
        // A connection that is missing for the caller (someone else's owner-only one, or one gone) leaves no trail row,
        // whatever the refusal (not found, a role the tool is denied to, arguments that cannot be read): the caller can read
        // the trail filtered by their own id, and a row naming the connection would tell them it exists, which a name
        // that names nothing never does. The log line above keeps it for operators.
        if (code == ToolCallRefusal.NotFound || await IsHiddenAsync(call, ct))
            return new GateResult(false, code, tier, toolSha, argsSha);
        try
        {
            await _audit.LogRequiredAsync(HybridAuditEvents.Tool.EntityType, call.Connection.Id, HybridAuditEvents.Tool.Call,
                AuditBody(call, surface, "refused", code, tier, toolSha, argsSha, null), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Refused either way; the missing row is in the log at warning level.
            _logger.LogWarning("tool.gate.audit_failed connection={Connection} tool={Tool}", call.Connection.Id, call.ToolName);
        }
        return new GateResult(false, code, tier, toolSha, argsSha);
    }

    private static object AuditBody(HubToolCall call, string surface, string outcome, string? code, string? tier, string? toolSha,
        string? argsSha, Guid? approvalId) => new
    {
        approval_id = approvalId,
        surface,
        connection_kind = call.Connection.Kind,
        connection_id = call.Connection.Id,
        tool = call.ToolName,
        tier,
        outcome,
        code,
        tool_sha256 = toolSha,
        args_sha256 = argsSha,
    };

    // ── approvals ──────────────────────────────────────────────────────────

    public async Task<ApprovalOutcome> AuthorizeOrRequestAsync(
        HubToolCall call, GateResult evaluated, IReadOnlyCollection<Guid> offered, Guid? conversationId, CancellationToken ct)
    {
        var c = call.Connection;
        if (!evaluated.ApprovalPossible || _approvals is null || !_user.IsAuthenticated
            || evaluated.Tier is null || evaluated.ToolSha256 is null || evaluated.ArgsSha256 is null
            || evaluated.CanonicalArgs is not { } canonical)
        {
            // No approval can be issued here: refused, and audited as such.
            var refused = await RefuseAsync(call, ToolCallSurface.Chat, ToolCallRefusal.ApprovalRequired,
                evaluated.Tier, evaluated.ToolSha256, evaluated.ArgsSha256, ct);
            return ApprovalOutcome.Refused(refused.RefusalCode!);
        }

        // Who may approve a destructive call is decided again now, on the connection as it is now: on
        // anything but an owner-only connection only an administrator's own call can run.
        // Gone, or hidden from the caller, since the gate allowed the call: a missing connection, before any
        // approval policy is applied (no refusal is recorded for it, and nothing is minted or consumed).
        var fresh = await ConnectionAccess.FindAsync(_db, c.Id, ct);
        if (fresh is null || (fresh.Origin == ConnectionOrigin.Hub && !ConnectionAccess.CanSee(fresh, _user)))
            return ApprovalOutcome.Refused(ToolCallRefusal.NotFound);
        if (evaluated.Tier == ToolRiskTier.Destructive
            && fresh.Visibility != ConnectionVisibility.OwnerOnly && !ConnectionAccess.IsAdmin(_user))
        {
            var refused = await RefuseAsync(call, ToolCallSurface.Chat, ToolCallRefusal.ApprovalRequiresAdmin,
                evaluated.Tier, evaluated.ToolSha256, evaluated.ArgsSha256, ct);
            return ApprovalOutcome.Refused(refused.RefusalCode!);
        }

        // The connection's credential sources are read only while it is live and the caller may see it; gone, or
        // hidden from the caller, since the gate allowed the call: a missing connection (nothing minted, consumed
        // or recorded for it).
        if (await CredentialBindingAsync(call, ct) is not { } credentials)
            return ApprovalOutcome.Refused(ToolCallRefusal.NotFound);
        var binding = new ApprovalBinding(_user.UserId, conversationId, null, null, c.Kind, c.Id,
            credentials, call.ToolName, evaluated.ToolSha256, evaluated.ArgsSha256, evaluated.Tier);

        var ids = offered.Distinct().Take(MaxOfferedApprovals).ToList();
        var rows = ids.Count == 0 ? [] : await _db.CallApprovals.AsNoTracking().Where(a => ids.Contains(a.ApprovalId)).ToListAsync(ct);

        // An offered id that is this user's and binds this exact call is consumed; ids for other calls
        // of this turn are left alone.
        var tried = new HashSet<Guid>();
        foreach (var row in rows.Where(r => r.RequesterUserId == binding.RequesterUserId && r.ConnectionKind == c.Kind
                                            && r.ConnectionId == c.Id && r.ToolName == call.ToolName && r.ArgsSha256 == binding.ArgsSha256))
        {
            // A consume that fails records why itself.
            tried.Add(row.ApprovalId);
            bool consumed;
            try
            {
                consumed = await _approvals.ConsumeAsync(row.ApprovalId, binding, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("tool.gate.audit_failed connection={Connection} tool={Tool}", c.Id, call.ToolName);
                return ApprovalOutcome.Refused(ToolCallRefusal.AuditFailed);
            }
            if (!consumed) continue;
            try
            {
                await _audit.LogRequiredAsync(HybridAuditEvents.Tool.EntityType, c.Id, HybridAuditEvents.Tool.Call,
                    AuditBody(call, ToolCallSurface.Chat, "allowed", null, evaluated.Tier, evaluated.ToolSha256, evaluated.ArgsSha256, row.ApprovalId), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The approval is spent; the call does not run without its record.
                _logger.LogWarning("tool.gate.audit_failed connection={Connection} tool={Tool}", c.Id, call.ToolName);
                return ApprovalOutcome.Refused(ToolCallRefusal.AuditFailed);
            }
            return ApprovalOutcome.Consumed(row.ApprovalId);
        }

        // Nothing authorized this call, and the turn pauses on it: every offered id is recorded once
        // as a mismatch (unknown, another user's, or this user's for another tool, connection or
        // arguments); the ids a failed consume already recorded are not recorded again.
        var known = rows.ToDictionary(r => r.ApprovalId);
        foreach (var id in ids)
        {
            if (tried.Contains(id)) continue;
            if (!known.TryGetValue(id, out var row))
                await _approvals.AuditMismatchAsync(id, "unknown", binding, ct);
            else if (row.RequesterUserId != binding.RequesterUserId)
                await _approvals.AuditMismatchAsync(id, "other_requester", binding, ct);
            else
                await _approvals.AuditMismatchAsync(id, CallApprovalService.WhyNot(row, binding, _approvals.Now), binding, ct);
        }

        // The approver must see the whole call: arguments too large to show in full are refused, never cut.
        if (!ArgsPreview.TryForApproval(canonical, out var preview))
        {
            var refused = await RefuseAsync(call, ToolCallSurface.Chat, ToolCallRefusal.ApprovalPreviewTooLarge,
                evaluated.Tier, evaluated.ToolSha256, evaluated.ArgsSha256, ct);
            return ApprovalOutcome.Refused(refused.RefusalCode!);
        }

        try
        {
            var ticket = await _approvals.MintAsync(binding, c.Name, HintTier(evaluated.HintsJson), preview, ApprovalTtl.Chat, ct);
            return ApprovalOutcome.Requested(ticket);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("tool.gate.audit_failed connection={Connection} tool={Tool}", c.Id, call.ToolName);
            return ApprovalOutcome.Refused(ToolCallRefusal.AuditFailed);
        }
    }

    // What the server claims about the tool, for the card's "tier vs hint" line. Never used to decide.
    private static string? HintTier(string? hintsJson)
    {
        if (string.IsNullOrEmpty(hintsJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(hintsJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("destructiveHint", out var d) && d.ValueKind == JsonValueKind.True) return ToolRiskTier.Destructive;
            if (root.TryGetProperty("readOnlyHint", out var r) && r.ValueKind == JsonValueKind.True) return ToolRiskTier.Read;
        }
        catch (JsonException)
        {
        }
        return null;
    }

    /// <summary>
    /// A stable reference to every credential source the call would use (never the material itself):
    /// the connection's auth type, a hash of its stored auth material, the linked credential's id,
    /// state, last change and a hash of its encrypted fields, and for a catalogued operation the linked
    /// spec's own auth type and material. It also covers where the call goes and how: the connection's URL or base
    /// URL, its transport, its static headers (hashed), its TLS and private-network settings, and the spec's own base
    /// URL. Rotating, replacing or removing any of them, or pointing the connection somewhere else, changes it, which
    /// voids an approval given under the old one. Null when the connection is not live or not one the caller
    /// may see (decided in the queries that read the material).
    /// </summary>
    internal async Task<string?> CredentialBindingAsync(HubToolCall call, CancellationToken ct)
    {
        var c = call.Connection;
        var parts = new List<string?> { c.Kind };
        Guid? credentialId;
        if (c.Kind == ConnectionKind.Mcp)
        {
            var s = await _db.McpServers.AsNoTracking().Where(x => x.McpServerId == c.Id && x.IsActive).VisibleTo(_user)
                .Select(x => new { x.AuthType, x.AuthCredentialId, x.AuthConfigEncrypted, x.Url, x.Transport, x.HeadersJson, x.TlsSkipVerify, x.AllowPrivateNetwork })
                .FirstOrDefaultAsync(ct);
            if (s is null) return null;
            parts.Add(s.AuthType);
            parts.Add(Hash(s.AuthConfigEncrypted));
            // The destination: an approval given for one server never runs against another.
            parts.AddRange(["dest", Hash(s.Url), s.Transport, Hash(s.HeadersJson), s.TlsSkipVerify ? "tls-skip" : "tls-verify",
                s.AllowPrivateNetwork ? "private-ok" : "public-only"]);
            credentialId = s.AuthCredentialId;
        }
        else
        {
            var i = await _db.Integrations.AsNoTracking().Where(x => x.IntegrationId == c.Id && x.IsActive).VisibleTo(_user)
                .Select(x => new { x.AuthCredentialId, x.AuthConfig, x.BaseUrl, x.HeadersJson, x.VerifySsl, x.AllowPrivateNetwork })
                .FirstOrDefaultAsync(ct);
            if (i is null) return null;
            parts.Add(Hash(i.AuthConfig));
            // The destination: an approval given for one base URL never runs against another.
            parts.AddRange(["dest", Hash(i.BaseUrl), Hash(i.HeadersJson), i.VerifySsl ? "tls-verify" : "tls-skip",
                i.AllowPrivateNetwork ? "private-ok" : "public-only"]);
            credentialId = i.AuthCredentialId;
            if (call.ToolName.StartsWith("operation:", StringComparison.Ordinal))
            {
                // The operation the call resolved to (its source, exactly), through the shared resolution:
                // never a hidden or stale spec, whatever the index still holds.
                // An operation or spec that no longer resolves, or a spec no longer bound to this integration, is
                // a missing target: no binding, so no approval is requested or consumed for it.
                var op = await Specs.OperationResolution.ResolveAsync(_db, _specs, _user, call.ToolName["operation:".Length..], call.Source,
                    includeHidden: false, ct);
                if (op is null) return null;
                var connectionId = c.Id;
                var spec = await _db.AiApiSpecs.AsNoTracking().Where(x => x.Api == op.Api && x.IsActive && x.IntegrationId == connectionId)
                    .VisibleTo(_db.Integrations, _user)
                    .Select(x => new { x.AuthType, x.AuthConfig, x.BaseUrl, x.VerifySsl, x.AllowPrivateNetwork }).FirstOrDefaultAsync(ct);
                if (spec is null) return null;
                parts.Add(spec.AuthType);
                parts.Add(Hash(spec.AuthConfig));
                parts.AddRange(["spec-dest", Hash(spec.BaseUrl), spec.VerifySsl ? "tls-verify" : "tls-skip",
                    spec.AllowPrivateNetwork ? "private-ok" : "public-only"]);
            }
        }
        parts.Add(credentialId?.ToString("N"));
        if (credentialId is { } id)
        {
            // The credential's fields only through its connection as it is now: live, one the caller may see, and
            // still linked to this credential, decided in the query that reads them. Otherwise the connection is
            // gone for the caller (a missing target); a credential that was deleted is bound as missing, as before.
            var connectionId = c.Id;
            var through = c.Kind == ConnectionKind.Mcp
                ? _db.McpServers.AsNoTracking().Where(x => x.McpServerId == connectionId && x.IsActive && x.AuthCredentialId == id)
                    .VisibleTo(_user).Select(x => x.AuthCredentialId)
                : _db.Integrations.AsNoTracking().Where(x => x.IntegrationId == connectionId && x.IsActive && x.AuthCredentialId == id)
                    .VisibleTo(_user).Select(x => x.AuthCredentialId);
            var cr = await _db.Credentials.AsNoTracking().Where(x => x.CredentialId == id && through.Any(l => l == x.CredentialId))
                .Select(x => new
                {
                    x.IsActive, x.UpdatedAt, x.AuthMethod, x.Username, x.EncryptedPassword, x.EncryptedPrivateKey,
                    x.EncryptedKeyPassphrase, x.EncryptedToken, x.ClientId, x.EncryptedClientSecret, x.TokenUrl, x.ApiKeyHeader,
                    x.Scopes,
                })
                .FirstOrDefaultAsync(ct);
            if (cr is null && !await through.AnyAsync(ct)) return null;
            if (cr is null) parts.Add("credential-missing");
            else
            {
                parts.Add(cr.IsActive ? "active" : "inactive");
                parts.Add(cr.UpdatedAt.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
                parts.AddRange([cr.AuthMethod, cr.Username, Hash(cr.EncryptedPassword), Hash(cr.EncryptedPrivateKey),
                    Hash(cr.EncryptedKeyPassphrase), Hash(cr.EncryptedToken), cr.ClientId, Hash(cr.EncryptedClientSecret),
                    cr.TokenUrl, cr.ApiKeyHeader, cr.Scopes]);
            }
        }
        return "binding:" + Framed(parts);
    }

    private static string? Hash(byte[]? data) =>
        data is null ? null : Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data));

    private static string? Hash(string? text) => text is null ? null : Hash(System.Text.Encoding.UTF8.GetBytes(text));

    // Each part as a presence flag, its length and its UTF-16 code units: no two part lists collide.
    private static string Framed(IEnumerable<string?> parts)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[5];
        foreach (var part in parts)
        {
            length[0] = part is null ? (byte)0 : (byte)1;
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(length[1..], part?.Length ?? 0);
            hash.AppendData(length);
            if (part is not null) hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(part.AsSpan()));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private async Task<bool> ToolEnabledAsync(ConnectionRef c, string tool, CancellationToken ct)
    {
        if (c.Kind == ConnectionKind.Mcp)
            return await _db.McpTools.AsNoTracking().AnyAsync(
                t => t.McpServerId == c.Id && t.Name == tool && t.IsActive && t.Enabled && t.DisappearedAt == null, ct);
        if (tool.StartsWith("action:", StringComparison.Ordinal))
        {
            var name = tool["action:".Length..];
            return await _db.IntegrationActions.AsNoTracking().AnyAsync(
                a => a.IntegrationId == c.Id && a.Name == name && a.IsActive && a.Enabled, ct);
        }
        return true;
    }

    /// <summary>
    /// An API connection's tools are known locally (its catalogued actions and the spec operations
    /// linked to it), so its manifest is brought up to date here rather than at a sync. Staged and
    /// saved in a separate context, so nothing else the request has tracked is saved with it; when a
    /// concurrent first use pinned the same tools first, that manifest is used.
    /// </summary>
    private async Task<bool> EnsureApiManifestAsync(Guid integrationId, CancellationToken ct)
    {
        var inputs = new List<ToolManifestInput>();
        var actions = await _db.IntegrationActions.AsNoTracking()
            .Where(a => a.IntegrationId == integrationId && a.IsActive)
            .ToListAsync(ct);
        foreach (var a in actions)
            inputs.Add(ActionInput(a));

        var apis = await _db.AiApiSpecs.AsNoTracking()
            .Where(s => s.IntegrationId == integrationId && s.IsActive)
            .Select(s => s.Api)
            .ToListAsync(ct);
        if (apis.Count > 0)
        {
            await _specs.EnsureLoadedAsync(ct);
            foreach (var op in _specs.All().Where(o => apis.Contains(o.Api)))
                inputs.Add(OperationInput(op));
        }

        if (ToolManifests.DuplicateNames(inputs.Select(i => i.Name)).Count > 0)
        {
            // Two catalogued actions (or operations) with one name: nothing can be pinned, so nothing runs.
            _logger.LogWarning("tool.gate.duplicate_tool_names connection={Connection}", integrationId);
            return false;
        }

        var expected = ToolManifests.ManifestSha256(inputs.Select(i =>
            (i.Name, ToolManifests.ToolSha256(i.Name, i.Description, i.InputSchemaJson, out _))));
        var current = await _db.ToolManifests.AsNoTracking()
            .Where(m => m.ConnectionKind == ConnectionKind.Api && m.ConnectionId == integrationId && m.Status == ToolManifestStatus.Active)
            .Select(m => m.ManifestSha256)
            .FirstOrDefaultAsync(ct);
        if (current == expected) return true;

        await using var isolated = new AppDbContext((DbContextOptions<AppDbContext>)_db.GetService<IDbContextOptions>());
        try
        {
            await ToolManifests.StageAsync(isolated, ConnectionKind.Api, integrationId, inputs, DateTime.UtcNow, ct);
            await isolated.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            // Another first use pinned it at the same moment: use what is active now, if it is this.
            var now = await _db.ToolManifests.AsNoTracking()
                .Where(m => m.ConnectionKind == ConnectionKind.Api && m.ConnectionId == integrationId && m.Status == ToolManifestStatus.Active)
                .Select(m => m.ManifestSha256)
                .FirstOrDefaultAsync(ct);
            return now == expected;
        }
    }

    // A catalogued operation as its connection's manifest pins it: its name, summary, method and path.
    private static ToolManifestInput OperationInput(Specs.ApiOperation op) =>
        new(OperationTool(op.OperationId), string.IsNullOrEmpty(op.Summary) ? op.Description : op.Summary, Target(op.Method, op.Path),
            null, TierHeuristic.ForApiOperation(op.Method, op.OperationId));

    /// <summary>
    /// The pinned hash of a catalogued operation (its name, summary, method and path), as the gate checks it against
    /// the active manifest and the caller's grant. The executor compares the operation it is about to run with it.
    /// </summary>
    public static string OperationToolSha256(Specs.ApiOperation op)
    {
        var input = OperationInput(op);
        return ToolManifests.ToolSha256(input.Name, input.Description, input.InputSchemaJson, out _);
    }

    // A catalogued action as its connection's manifest pins it: its name, description, method and path.
    private static ToolManifestInput ActionInput(IntegrationAction a) =>
        new(ActionTool(a), a.Description, Target(a.Method, a.Path), null, TierHeuristic.ForApiOperation(a.Method, a.OperationId ?? a.Name));

    /// <summary>
    /// The pinned hash of a catalogued action (its name, description, method and path), as the gate checks it against
    /// the active manifest and the caller's grant. The integration_action step compares the action it is about to run
    /// with it.
    /// </summary>
    public static string ActionToolSha256(IntegrationAction action)
    {
        var input = ActionInput(action);
        return ToolManifests.ToolSha256(input.Name, input.Description, input.InputSchemaJson, out _);
    }

    private static string Target(string method, string path) =>
        JsonSerializer.Serialize(new { method = method.ToUpperInvariant(), path });

    private static JsonElement OperationArgs(JsonElement args)
    {
        var parts = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var key in new[] { "path_params", "query_params", "body" })
            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var v)) parts[key] = v;
        return JsonSerializer.SerializeToElement(parts);
    }

    private static JsonElement Object(JsonElement e) => e.ValueKind == JsonValueKind.Object ? e : EmptyObject;

    private static ConnectionRef ToRef(IntegrationEntity i) =>
        new(ConnectionKind.Api, i.IntegrationId, i.Name, i.OwnerUserId, i.Visibility, i.TrustState, i.Origin, i.Enabled);

    private static string? Str(JsonElement args, string key) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}
