using System.Text.Json;
using nashira_backend.Services.Security;
using System.Text.Json.Nodes;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Net;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Ai.SelfCorrection;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Trace;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.RestExecutor;

namespace nashira_backend.Services.Ai.Tools;

// Scoped: resolves + executes a tool handler for a tool call. Four gates run
// before a handler is reached:
//   1. Role check (PermissionClassifier.IsAllowed).
//   2. Per-user resource permissions — the grants an administrator configured for
//      this user on this domain and on the specific system the call names.
//   3. Autonomy tier — human_only tools are never executed by the agent. This one
//      runs FIRST, before the arguments are inspected or anything is resolved, so
//      a human_only call (secret authoring: set_secret, create/update_credential)
//      is refused deterministically whatever its arguments or the caller's role.
//   4. Mutation budget — a per-scope counter of non-autonomous calls, so a
//      runaway loop can't burn through many mutations in one turn.
// A ToolDispatcher lives for one chat turn (scoped), so the budget resets per turn.
/// <summary>
/// A handler that can run a catalogued operation by the exact id and source the gate resolved (the hub
/// path); the arguments it gets are only the canonical parts.
/// </summary>
public interface IHubOperationHandler
{
    /// <summary>
    /// Runs the operation the gate checked (<paramref name="gated"/>: the integration it allowed and the operation's
    /// pinned hash). Null when that operation, its spec or its integration is not there for the caller any more: the
    /// dispatcher answers as for a missing one.
    /// </summary>
    Task<JsonElement?> ExecuteOperationAsync(CheckedOperation gated, string operationId, string source, JsonElement parts, CancellationToken ct);
}

/// <summary>
/// A handler that can run an MCP tool on exactly the server the gate resolved and allowed (the hub path),
/// by its id: never another server that has, or has since taken, the same name.
/// </summary>
public interface IHubMcpHandler
{
    /// <summary>Null when the server is not there for the caller any more: the dispatcher answers as for a missing one.</summary>
    Task<JsonElement?> ExecuteGatedOnServerAsync(Guid serverId, JsonElement args, CancellationToken ct);
}

public sealed class ToolDispatcher
{
    public const int DefaultMutationBudget = 20;

    private readonly ToolRegistry _registry;
    private readonly IServiceProvider _sp;
    private readonly ICurrentUser _user;
    private readonly PermissionClassifier _permissions;
    private readonly IToolResourceGuard _resources;
    private readonly IToolAutonomyResolver _autonomy;
    private readonly IAuditLogger _audit;
    private readonly SelfCorrectionEngine _selfCorrection;
    private readonly ILogger<ToolDispatcher> _logger;
    private readonly ITraceLogger _trace;
    private int _mutationsUsed;
    private HashSet<string> _approved = new(StringComparer.OrdinalIgnoreCase);
    // Calls on hub connections go through the gate (per-tool grants, tiers, exact-call approvals);
    // name approvals do not apply to them. The constructor DI uses requires it; it is null only
    // through the internal constructor, for tests where no hub connection exists.
    private readonly IToolCallGate? _gate;
    // Exact-call approvals the client offered for this turn (ids only; each is checked against the call).
    private IReadOnlyCollection<Guid> _approvalIds = [];

    public ToolDispatcher(
        ToolRegistry registry, IServiceProvider sp, ICurrentUser user,
        PermissionClassifier permissions, IToolResourceGuard resources,
        IToolAutonomyResolver autonomy, IAuditLogger audit,
        SelfCorrectionEngine selfCorrection, ILogger<ToolDispatcher> logger,
        ITraceLogger trace, IToolCallGate gate)
        : this(registry, sp, user, permissions, resources, autonomy, audit, selfCorrection, logger, trace)
    {
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
    }

    internal ToolDispatcher(
        ToolRegistry registry, IServiceProvider sp, ICurrentUser user,
        PermissionClassifier permissions, IToolResourceGuard resources,
        IToolAutonomyResolver autonomy, IAuditLogger audit,
        SelfCorrectionEngine selfCorrection, ILogger<ToolDispatcher> logger,
        ITraceLogger trace)
    {
        _trace = trace;
        _registry = registry;
        _sp = sp;
        _user = user;
        _permissions = permissions;
        _resources = resources;
        _autonomy = autonomy;
        _audit = audit;
        _selfCorrection = selfCorrection;
        _logger = logger;
    }

    public int MutationBudget { get; set; } = DefaultMutationBudget;
    public int MutationsUsed => _mutationsUsed;

    // The conversation this turn belongs to: an exact-call approval is bound to it.
    public Guid? ConversationId { get; set; }

    // Approval ids the client sent back for this turn. Each is only ever consumed for the exact call
    // it was given for; an id never approves anything by itself.
    public void OfferApprovals(IEnumerable<Guid> ids) => _approvalIds = ids.Distinct().Take(ToolCallGate.MaxOfferedApprovals).ToList();

    /// <summary>
    /// What may be shown and recorded of a hub call's arguments (the redacted preview), or null for a
    /// call that does not reach a hub connection (shown as before).
    /// </summary>
    public async Task<JsonElement?> HubDisplayArgsAsync(string toolName, JsonElement args, CancellationToken ct)
    {
        toolName = CanonicalName(toolName);
        if ((await HubTargetAsync(toolName, args, ct)).Visible is not { } call) return null;
        return HubPreview(call.Args);
    }

    // What is shown (tool_start) and recorded (the turn's telemetry, the stored tool record) of a hub call: the
    // informational preview of its arguments, built from the arguments as every record of the turn redacts them
    // (ToolTelemetry: secret-named values, authentication-container material, JSON-in-a-string read as screening reads
    // it), and only then given the preview's own redaction and cut. The cut leaves JSON the records can no longer read
    // as a document, so the material has to be gone before it: a short auth_config value cut loose from its container
    // would read as ordinary text.
    private static JsonElement HubPreview(JsonElement args) =>
        JsonSerializer.SerializeToElement(new { args_preview = ArgsPreview.For(nashira_backend.Services.Ai.Conversation.ToolTelemetry.RedactedArguments(args)) });

    /// <summary>
    /// The hub connection a call reaches: visible (the gate's from here on) or hidden (someone else's
    /// owner-only connection, which to this user does not exist: the call goes the way a call to a
    /// missing connection goes, and only the gate's refusal record tells the two apart).
    /// </summary>
    private async Task<(HubToolCall? Visible, HubToolCall? Hidden)> HubTargetAsync(string toolName, JsonElement args, CancellationToken ct)
    {
        // Arguments that cannot be read are never resolved (resolving re-writes them): to every surface
        // they reach no connection, and dispatch refuses them before anything else.
        if (_gate is null || !ArgumentText.Readable(args) || await _gate.ResolveChatCallAsync(toolName, args, ct) is not { } call)
            return (null, null);
        return await _gate.IsHiddenAsync(call, ct) ? (null, call) : (call, null);
    }

    // Tools the user approved for this turn — checked by the runner before dispatch.
    public void ApproveTools(IEnumerable<string> names) =>
        _approved = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);

    // Returns the confirmation tier if this CALL needs (still-unapproved) confirmation
    // before it may run (governance C: single_confirm / elevated_confirm), else null.
    //
    // Takes the arguments, not just the tool name: `execute_operation` and `mcp_call`
    // each cover reads and writes alike, and gating a GET behind the same approval as a
    // DELETE is what turned every question into a permission dialog.
    public async Task<string?> RequiresConfirmationAsync(
        string toolName, JsonElement args, CancellationToken ct)
    {
        toolName = CanonicalName(toolName);
        // A human_only call is refused by dispatch whatever is approved: asking the user first would only show them
        // a confirmation for a call that can never run.
        if (IsHumanOnly(toolName)) return null;
        // Arguments that cannot be read are refused by dispatch before anything else, whatever the call
        // would reach: nothing about them is looked up here either, and nothing is asked first.
        if (!ArgumentText.Readable(args)) return null;
        // A hub call is approved per exact call by the gate, never by name. A hidden one is asked about
        // exactly as a call to a missing connection is.
        var (visible, hidden) = await HubTargetAsync(toolName, args, ct);
        if (visible is not null) return null;

        var tier = _permissions.GetPermission(toolName).Tier;
        var needs = string.Equals(tier, PermissionClassifier.TierSingleConfirm, StringComparison.OrdinalIgnoreCase)
                 || string.Equals(tier, PermissionClassifier.TierElevatedConfirm, StringComparison.OrdinalIgnoreCase);
        if (!needs || _approved.Contains(toolName)) return null;

        // elevated_confirm is never waived: those are the calls that cannot be undone
        // from here, and no argument inspection makes one of them a read.
        if (string.Equals(tier, PermissionClassifier.TierSingleConfirm, StringComparison.OrdinalIgnoreCase)
            // A missing target is never a known read; a hidden one is not looked at either.
            && hidden is null && await _autonomy.IsReadOnlyCallAsync(toolName, args, ct))
            return null;

        return tier;
    }

    public async Task<ToolCallOutput> DispatchAsync(
        string toolName, JsonElement args, CancellationToken ct, Func<JsonElement, Task>? onHubStart = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var entry = _registry.Get(toolName);
        // The registry finds a tool whatever the case of its name; every later decision (the gate, the
        // name approvals, the permission matrix) uses the registered name.
        if (entry is not null) toolName = entry.Name;
        if (entry is null)
        {
            _logger.LogWarning("ai.tool.dispatch.unknown tool={Tool}", toolName);
            _trace.Event(TraceEvent.CategoryTool, $"tool.{toolName}",
                new { tool = toolName }, error: "unknown tool");
            return ToolCallOutput.Error($"unknown tool: {toolName}");
        }

        // human_only: refused before anything else looks at the arguments (they may carry the very material the
        // tool exists to store) and before any handler is resolved. The trace names the tool, never the arguments.
        if (IsHumanOnly(toolName)) return HumanOnlyRefusal(toolName);

        // A call that reaches a hub connection is the gate's from the first check to the last: role,
        // access, manifest, grants, the legacy deny rows and the arguments, in that order, each outcome
        // audited. It runs with the canonical arguments the gate checked, is never retried with other
        // arguments, and its record is the gate's (which holds the arguments' hash, not their values).
        // Arguments that cannot be read (an unpaired surrogate, nesting past the serializer's limit) are
        // refused the same way whatever the call would reach, before anything is resolved.
        if (!ArgumentText.Readable(args))
        {
            _trace.Event(TraceEvent.CategoryTool, $"tool.{toolName}", new { tool = toolName, gate = "arguments" }, error: "unreadable arguments");
            return ToolCallOutput.RefusedWith(UnreadableArgumentsMessage);
        }
        // Arguments that repeat a property name have no single meaning: the same, for the same reason.
        if (RepeatsAPropertyName(args))
        {
            // On the record as refused when it would have reached a hub connection (not evaluated: the
            // gate could only see a collapsed copy of these arguments); the answer does not depend on it.
            var (repeatedVisible, repeatedHidden) = await HubTargetAsync(toolName, args, ct);
            if ((repeatedVisible ?? repeatedHidden) is { } target)
                await _gate!.RecordRefusalAsync(target, ToolCallSurface.Chat, ToolCallRefusal.ScreenRefused, ct);
            _trace.Event(TraceEvent.CategoryTool, $"tool.{toolName}", new { tool = toolName, gate = "arguments" }, error: "duplicate property");
            return ToolCallOutput.RefusedWith(DuplicatePropertyMessage);
        }

        var (visible, hidden) = await HubTargetAsync(toolName, args, ct);
        if (visible is not null)
        {
            if (await DispatchHubAsync(entry, toolName, visible, sw, onHubStart, ct) is { } done) return done;
            // The connection went away, or was hidden from the caller, while the gate handled the call (the gate
            // found it missing, or its approval or its execution did): from here exactly what a missing one gets.
            hidden = visible;
        }
        // Someone else's owner-only connection: the gate records the refusal; everything else (role,
        // confirmation, budget, the answer, the record of the call) is what a missing one gets.
        else if (hidden is not null) await _gate!.EvaluateAsync(hidden, ToolCallSurface.Chat, ct);

        var role = _user.Roles.FirstOrDefault() ?? "viewer";
        if (!_permissions.IsAllowed(toolName, role, _user))
        {
            _trace.Event(TraceEvent.CategoryTool, $"tool.{toolName}",
                new { tool = toolName, role, gate = "role" },
                error: $"the {role} role may not call this tool");
            return ToolCallOutput.Error($"permission denied: {toolName} requires a higher role (current: {role})");
        }

        // Resource grants are evaluated against the arguments, not just the tool name:
        // "this user may not touch the Splunk MCP server" is a statement about the
        // server, and the tool that reaches it is the same one that reaches every other.
        if (await (hidden is null ? _resources.DenyReasonAsync(toolName, args, ct) : _resources.DenyReasonUnresolvedAsync(toolName, args, ct))
            is { } denial)
        {
            _trace.Event(TraceEvent.CategoryTool, $"tool.{toolName}",
                new { tool = toolName, gate = "resource_grant" }, error: denial);
            return ToolCallOutput.Error(denial);
        }

        // Checked again here (defence in depth): nothing between the first check and this one may run a handler.
        if (IsHumanOnly(toolName)) return HumanOnlyRefusal(toolName);

        var counts = _permissions.CountsAgainstMutationBudget(toolName);
        if (counts && _mutationsUsed >= MutationBudget)
        {
            _trace.Event(TraceEvent.CategoryTool, $"tool.{toolName}",
                new { tool = toolName, gate = "mutation_budget", used = _mutationsUsed, budget = MutationBudget },
                error: "the turn's mutation budget is spent");
            return ToolCallOutput.Error(
                $"mutation budget exceeded ({_mutationsUsed}/{MutationBudget}). Summarize what changed and ask the user to re-authorize before more mutations this turn.");
        }

        var handler = (IToolHandler)_sp.GetRequiredService(entry.HandlerType);
        // Reads are not audited — only mutations are — so for the majority of what the
        // agent does, this row is the only record that the call happened at all.
        using var trace = _trace.Begin(TraceEvent.CategoryTool, $"tool.{toolName}",
            new { tool = toolName, mutating = counts });
        var (result, error, denied) = hidden is null
            ? await RunAsync(handler, args, ct)
            : await RunAsync(toolName, Known(HubNotFound(toolName, hidden, args)), args, ct);
        if (error is null) trace.Complete(new { tool = toolName, mutating = counts });
        else trace.Fail(error, new { tool = toolName, mutating = counts });

        if (counts) _mutationsUsed++;
        _logger.LogInformation(
            "ai.tool.dispatch.end tool={Tool} elapsed_ms={Elapsed} mutations={Used}/{Budget} ok={Ok}",
            toolName, sw.ElapsedMilliseconds, _mutationsUsed, MutationBudget, error is null);

        // Audit the executed artifact — mutating tools only (reads aren't audited).
        if (counts) await AuditAsync(toolName, args, error is null, error, ct);

        // A tool that hands on outside content (a file, an email, a repository, a device, an MCP server, an API) is
        // read by the model as untrusted data, hub or no hub (ToolResultTrust). Its failures too: an error can quote
        // what the outside side sent.
        var outside = ToolResultTrust.CarriesOutsideContent(toolName);
        if (error is null) return new ToolCallOutput { Success = true, Result = result, Untrusted = outside };

        // The tool FAILED. Self-correction may retry (a fresh handler call) or escalate a
        // hint, but the reported Success must reflect the ACTUAL outcome — only a clean run
        // or a successful retry is a success. `result` still carries the error text either
        // way so the model (and the SSE tool_result frame) can react to it.
        // A denied lookup or a refused redirect is final: correcting the arguments cannot change
        // who is asking or where the endpoint lives.
        if (denied || !IsCorrectable(toolName)) return new ToolCallOutput { Success = false, Result = result, Untrusted = outside };

        var correction = await _selfCorrection.SuggestCorrectionAsync(toolName, args, error, ct);
        if (correction is null) return new ToolCallOutput { Success = false, Result = result, Untrusted = outside };

        if (correction.Strategy == SelfCorrectionEngine.StrategyParameterAdjust && correction.CorrectedArgs is { } corrected)
        {
            // A retry never changes what the call reads (parse_file's attachment): the failure goes back to the model.
            if (SelfCorrectionEngine.ChangesFixedArgument(toolName, args, corrected))
                return new ToolCallOutput { Success = false, Result = result, Untrusted = outside };
            // A corrected call is a new call. One that would reach a hub connection is not run here: it
            // goes back to the model, and through the gate if it is proposed again.
            var (correctedVisible, correctedHidden) = await HubTargetAsync(toolName, corrected, ct);
            if (correctedVisible is not null)
                return new ToolCallOutput { Success = false, Result = result, Untrusted = outside };
            // A retry onto a hidden connection gets what a retry onto a missing one gets.
            if (correctedHidden is not null) await _gate!.EvaluateAsync(correctedHidden, ToolCallSurface.Chat, ct);
            _logger.LogInformation("ai.tool.selfcorrect.retry tool={Tool} source={Source}", toolName, correction.Source);
            var (retryResult, retryError, _) = correctedHidden is null
                ? await RunAsync(handler, corrected, ct)
                : await RunAsync(toolName, Known(HubNotFound(toolName, correctedHidden, corrected)), corrected, ct);
            if (counts) await AuditAsync(toolName, corrected, retryError is null, retryError, ct);
            await _selfCorrection.RecordOutcomeAsync(new CorrectionAttempt(toolName, args, error, correction, retryError is null), ct);
            return new ToolCallOutput { Success = retryError is null, Result = retryResult, Untrusted = outside };
        }

        if (correction.Strategy == SelfCorrectionEngine.StrategyEscalate)
            return new ToolCallOutput
            {
                Success = false, Result = EnrichHint(result, correction.Message), Untrusted = outside,
                // A fixed hint of the platform's own, kept apart so the model can read it outside the fence of an untrusted
                // result. A hint from a stored learning is not: a learning can be built from a tool's error text, so it
                // stays in the result, inside the fence.
                CorrectionHint = correction.Source == SelfCorrectionEngine.SourceStaticRules && correction.LearningId is null
                    && !string.IsNullOrEmpty(correction.Message) ? correction.Message : null,
            };

        return new ToolCallOutput { Success = false, Result = result, Untrusted = outside };
    }

    // Null: the connection is not there for the caller any more; the caller answers as for a missing one.
    private async Task<ToolCallOutput?> DispatchHubAsync(
        ToolEntry entry, string toolName, HubToolCall hubCall, System.Diagnostics.Stopwatch sw,
        Func<JsonElement, Task>? onHubStart, CancellationToken ct)
    {
        var gate = await _gate!.EvaluateAsync(hubCall, ToolCallSurface.Chat, ct);
        if (gate.RefusalCode == ToolCallRefusal.NotFound)
        {
            // A connection that went away between resolution and the gate answers as a missing one.
            _trace.Event(TraceEvent.CategoryTool, $"tool.{toolName}", new { tool = toolName, gate = "hub" }, error: "not found");
            return null;
        }

        var mutating = gate.Tier is ToolRiskTier.Write or ToolRiskTier.Destructive;
        if (gate.ApprovalPossible)
        {
            if (_mutationsUsed >= MutationBudget)
                return ToolCallOutput.RefusedWith(
                    $"mutation budget exceeded ({_mutationsUsed}/{MutationBudget}). Summarize what changed and ask the user to re-authorize before more mutations this turn.");
            // Every gate passed and the tier needs this exact call approved: run only on a consumed
            // approval; otherwise the user is asked (a new pending approval) and nothing runs.
            var approval = await _gate.AuthorizeOrRequestAsync(hubCall, gate, _approvalIds, ConversationId, ct);
            if (approval.RefusalCode == ToolCallRefusal.NotFound)
            {
                // Gone, or hidden from the caller, since the gate allowed it: a missing connection.
                _trace.Event(TraceEvent.CategoryTool, $"tool.{toolName}", new { tool = toolName, gate = "hub" }, error: "not found");
                return null;
            }
            if (approval.Ticket is { } ticket) return ToolCallOutput.NeedsApproval(ticket);
            if (!approval.Authorized)
                return ToolCallOutput.Refused(approval.RefusalCode!, ToolCallRefusal.Message(approval.RefusalCode!));
            _approvalIds = _approvalIds.Where(id => id != approval.ApprovalId).ToList();
        }
        else if (!gate.Allowed)
        {
            _trace.Event(TraceEvent.CategoryTool, $"tool.{toolName}",
                new { tool = toolName, gate = "hub", code = gate.RefusalCode }, error: gate.RefusalCode);
            return ToolCallOutput.Refused(gate.RefusalCode!, gate.Message);
        }

        var canonical = gate.CanonicalArgs ?? throw new InvalidOperationException("an allowed hub call has canonical arguments");
        if (onHubStart is not null)
            await onHubStart(HubPreview(canonical));

        var handler = (IToolHandler)_sp.GetRequiredService(entry.HandlerType);
        using var trace = _trace.Begin(TraceEvent.CategoryTool, $"tool.{toolName}", new { tool = toolName, mutating, hub = true });
        // A target that went away, or was hidden from the caller, after the gate (the handler found nothing when it
        // read it) is answered exactly as a missing one, unscreened, as the gate's own not-found is.
        var missing = false;
        JsonElement Missing()
        {
            missing = true;
            return default;
        }
        var (result, error, _) = hubCall.Source is { } source && handler is IHubOperationHandler operations
            ? await RunAsync(toolName, async (parts, token) =>
                    await operations.ExecuteOperationAsync(
                        new CheckedOperation(hubCall.Connection.Id, gate.ToolSha256!), hubCall.ToolName["operation:".Length..], source, parts, token) ?? Missing(),
                canonical, ct)
            : hubCall.Connection.Kind == ConnectionKind.Mcp && handler is IHubMcpHandler servers
                ? await RunAsync(toolName, async (parts, token) => await servers.ExecuteGatedOnServerAsync(hubCall.Connection.Id, parts, token) ?? Missing(),
                    ToolCallGate.ExecutionArgs(hubCall, canonical), ct)
                : await RunAsync(handler, ToolCallGate.ExecutionArgs(hubCall, canonical), ct);
        if (missing)
        {
            trace.Fail("not found", new { tool = toolName, mutating });
            return null;
        }
        if (error is null) trace.Complete(new { tool = toolName, mutating });
        else trace.Fail("the hub tool reported an error", new { tool = toolName, mutating });
        if (mutating) _mutationsUsed++;
        _logger.LogInformation(
            "ai.tool.dispatch.end tool={Tool} hub=true elapsed_ms={Elapsed} mutations={Used}/{Budget} ok={Ok}",
            toolName, sw.ElapsedMilliseconds, _mutationsUsed, MutationBudget, error is null);
        // What the hub returned is screened before anyone sees it, and handed to the model as untrusted data.
        var screened = await _gate.ScreenResultAsync(hubCall, result, ct);
        if (screened.Outcome == ScreenOutcome.Withheld) return new ToolCallOutput { Success = false, Result = screened.Result };
        return new ToolCallOutput
        {
            Success = error is null, Result = screened.Result, Untrusted = true,
            UntrustedWarning = screened.Outcome == ScreenOutcome.DeliveredWithWarning,
        };
    }

    // The registered spelling of a tool's name (the registry finds names whatever their case).
    private string CanonicalName(string toolName) => _registry.Get(toolName)?.Name ?? toolName;

    // What the handler itself answers for a connection that does not exist, word for word: the server
    // name as the handler reports it, the operation id as the caller wrote it.
    private static JsonElement HubNotFound(string toolName, HubToolCall call, JsonElement args) => toolName switch
    {
        "mcp_call" => Handlers.McpCallHandler.UnknownServer(Str(args, "server")?.Trim() ?? call.Connection.Name),
        _ => Handlers.ExecuteOperationHandler.Output(
            RestExecutor.RestOperationExecutor.OperationNotFound(Str(args, "operation_id") ?? call.ToolName["operation:".Length..], null)),
    };

    private static string? Str(JsonElement args, string key) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    internal const string DuplicatePropertyMessage = "the arguments repeat a property name";
    internal const string UnreadableArgumentsMessage = "the arguments contain text that cannot be read, or are nested too deeply";

    // A member name appearing twice in one object, at any depth (names compared as decoded, so escaped
    // spellings count). Its own scan, not the canonical form's: the canonical form stops at its first
    // problem (an oversized key, an unpaired surrogate), which can come before the repeat. Other
    // unreadable arguments are left to the handler and, for a hub call, to the gate.
    private static bool RepeatsAPropertyName(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var p in e.EnumerateObject())
                    if (!names.Add(p.Name) || RepeatsAPropertyName(p.Value)) return true;
                return false;
            case JsonValueKind.Array:
                foreach (var v in e.EnumerateArray())
                    if (RepeatsAPropertyName(v)) return true;
                return false;
            default:
                return false;
        }
    }

    // An answer already known (a hidden connection's "not found"), run like a handler's.
    private static Func<JsonElement, CancellationToken, Task<JsonElement>> Known(JsonElement result) => (_, _) => Task.FromResult(result);

    private Task<(JsonElement Result, string? Error, bool Denied)> RunAsync(
        IToolHandler handler, JsonElement args, CancellationToken ct) =>
        RunAsync(handler.Name, handler.ExecuteAsync, args, ct);

    // Runs one call (a handler's, or an answer already known) and reads its outcome.
    private async Task<(JsonElement Result, string? Error, bool Denied)> RunAsync(
        string name, Func<JsonElement, CancellationToken, Task<JsonElement>> run, JsonElement args, CancellationToken ct)
{
        try
        {
            var r = await run(args, ct);
            return (r, ExtractError(r), IsFinalRefusal(r));
        }
        catch (Exception ex) when (CallerCancellation.Applies(ct))
        {
            // The caller stopped waiting: cancellation, not an error result to retry or store.
            CallerCancellation.Throw(ex, ct);
            throw;
        }
        catch (ForbiddenException ex) when (ex.Code == SecretResolver.AccessDeniedCode)
        {
            // An authorization decision, not a malfunction: no stack trace, a stable code
            // the model and the UI can act on, and the fixed message only.
            _logger.LogWarning("ai.tool.execute.denied tool={Tool} code={Code}", name, ex.Code);
            return (JsonSerializer.SerializeToElement(new { error = ex.Message, code = ex.Code, error_code = ex.Code }), ex.Message, true);
        }
        catch (RedirectRefusedException ex)
        {
            // A handler that lets the refusal escape gets the same answer as one that reports it: the
            // endpoint has to be reconfigured, and running the call again would repeat the request.
            _logger.LogWarning("ai.tool.execute.redirect_refused tool={Tool} status={Status}", name, ex.StatusCode);
            return (JsonSerializer.SerializeToElement(new { error = ex.Message, error_code = RedirectRefusedException.Code }), ex.Message, true);
        }
        catch (Exception ex) when (EgressRefusedException.Find(ex) is { } refused)
        {
            // An egress refusal a handler let escape: final, like a refused redirect.
            _logger.LogWarning("ai.tool.execute.egress_refused tool={Tool} reason={Reason}", name, refused.Reason);
            return (JsonSerializer.SerializeToElement(new { error = refused.PublicMessage, error_code = EgressRefusedException.Code }),
                refused.PublicMessage, true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ai.tool.execute.error tool={Tool}", name);
            return (JsonSerializer.SerializeToElement(new { error = ex.Message }), ex.Message, false);
        }
    }

    // Failures that no change of arguments can fix: the endpoint has to be reconfigured, or the
    // caller is not allowed to use the secret. A handler returns them as `error_code`; the
    // dispatcher must not try to correct and re-run the call, which would repeat the original
    // request or the denied lookup. Which codes are final is decided in one place, ToolFailure.
    private static bool IsFinalRefusal(JsonElement result) =>
        result.ValueKind == JsonValueKind.Object
        && result.TryGetProperty("error_code", out var code) && code.ValueKind == JsonValueKind.String
        && ToolFailure.IsFinalCode(code.GetString());

    private static readonly string[] SkipCorrectionSubstrings = ["csv", "html", "bulk", "export"];

    private static bool IsCorrectable(string toolName)
    {
        var n = toolName.ToLowerInvariant();
        return !SkipCorrectionSubstrings.Any(s => n.Contains(s, StringComparison.Ordinal));
    }

    private static JsonElement EnrichHint(JsonElement result, string? hint)
    {
        if (string.IsNullOrEmpty(hint)) return result;
        try
        {
            if (JsonNode.Parse(result.GetRawText()) is JsonObject obj)
            {
                obj["_correction_hint"] = hint;
                return JsonSerializer.SerializeToElement(obj);
            }
        }
        catch (JsonException) { }
        return result;
    }

    private bool IsHumanOnly(string toolName) =>
        string.Equals(_permissions.GetPermission(toolName).Tier, PermissionClassifier.TierHumanOnly, StringComparison.OrdinalIgnoreCase);

    private ToolCallOutput HumanOnlyRefusal(string toolName)
    {
        _trace.Event(TraceEvent.CategoryTool, $"tool.{toolName}",
            new { tool = toolName, gate = "autonomy" }, error: "human_only — the agent may never run this");
        _logger.LogWarning("ai.tool.dispatch.human_only tool={Tool}", toolName);
        return ToolCallOutput.Error(
            $"{toolName} is human_only — the agent cannot execute it. Tell the user to do it from the UI.");
    }

    private async Task AuditAsync(string toolName, JsonElement args, bool ok, string? error, CancellationToken ct)
    {
        try
        {
            // Redacted, not raw: `set_secret` takes the value and `create_credential`
            // takes a password, so auditing the arguments verbatim wrote plaintext
            // secrets into the one table built to be handed to an auditor.
            await _audit.LogAsync("agent.tool", entityId: null, action: toolName,
                before: null,
                after: new { arguments = Conversation.ToolTelemetry.Redact(args), ok, error }, ct);
        }
        catch (Exception ex)
        {
            // Audit must never break tool dispatch, but a gap is a serious signal.
            _logger.LogError(ex, "audit.tool.write_failed tool={Tool}", toolName);
        }
    }

    private static string? ExtractError(JsonElement result) =>
        result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String
            ? e.GetString() : null;
}

public sealed class ToolCallOutput
{
    public bool Success { get; init; }
    public JsonElement Result { get; init; }
    public string? ErrorMessage { get; init; }

    // Serialize the error via the serializer so quotes/backslashes in the
    // message can't break downstream JSON parsing.
    // A refusal by the per-tool enforcement: fixed text and a code the model and the client can read.
    // An exact-call approval is needed before this call can run. Nothing ran; the client gets the
    // approval to decide, never the arguments themselves.
    public ApprovalTicket? Approval { get; init; }

    /// <summary>The gate refused this hub call: nothing about its target is acted on afterwards.</summary>
    public bool GateRefused { get; init; }

    /// <summary>
    /// Untrusted data: a hub call's screened result, or a built-in tool's result that carries outside content
    /// (ToolResultTrust). The model reads it fenced, and the replayed history does not repeat its text.
    /// </summary>
    public bool Untrusted { get; init; }

    /// <summary>The platform's fixed self-correction hint for a failed result, if any (never a tool's text or a stored learning's).</summary>
    public string? CorrectionHint { get; init; }

    /// <summary>Delivered although its screening was incomplete (D10, Verified · Pinned): fenced with a warning.</summary>
    public bool UntrustedWarning { get; init; }

    public static ToolCallOutput NeedsApproval(ApprovalTicket ticket) => new()
    {
        Success = false,
        ErrorMessage = ToolCallRefusal.Message(ToolCallRefusal.ApprovalRequired),
        Result = JsonSerializer.SerializeToElement(new
        {
            error = ToolCallRefusal.Message(ToolCallRefusal.ApprovalRequired),
            error_code = ToolCallRefusal.ApprovalRequired,
            approval_id = ticket.ApprovalId,
        }),
        Approval = ticket,
    };

    /// <summary>A refusal in the shape of an ordinary error, marked as a refusal (nothing about the target is acted on).</summary>
    public static ToolCallOutput RefusedWith(string message) => new()
    {
        Success = false,
        GateRefused = true,
        ErrorMessage = message,
        Result = JsonSerializer.SerializeToElement(new { error = message }),
    };

    public static ToolCallOutput Refused(string code, string message) => new()
    {
        Success = false,
        GateRefused = true,
        ErrorMessage = message,
        Result = JsonSerializer.SerializeToElement(new { error = message, error_code = code }),
    };

    public static ToolCallOutput Error(string message) => new()
    {
        Success = false,
        ErrorMessage = message,
        Result = JsonSerializer.SerializeToElement(new { error = message }),
    };
}
