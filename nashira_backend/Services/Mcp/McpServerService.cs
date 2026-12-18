using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using nashira_backend.Services.Net;
using nashira_backend.Services.Ai.Enforcement;

namespace nashira_backend.Services.Mcp;

public sealed record McpSyncResult(int Discovered, int Created, int Updated, int Disappeared, int Reappeared);

public interface IMcpServerService
{
    Task<McpSyncResult> SyncToolsAsync(Guid serverId, CancellationToken ct);
    Task<IntegrationHealthLike> CheckAsync(Guid serverId, CancellationToken ct);
    Task<McpCallResult> CallAsync(Guid serverId, string toolName, JsonElement arguments, CancellationToken ct);

    /// <summary>
    /// A hub call the gate allowed: it runs only while the server is still that one (same id and name, live, a
    /// hub server the caller may see), decided in the query that loads it. Otherwise null, nothing runs, and the
    /// server's row (credentials included) is not read. McpServerService implements it; the default only serves
    /// implementations with no stored servers of their own (test doubles).
    /// </summary>
    async Task<McpCallResult?> CallGatedAsync(McpCallScope scope, string toolName, JsonElement arguments, CancellationToken ct) =>
        await CallAsync(scope.ServerId, toolName, arguments, ct);
}

/// <summary>
/// The server a gated call may run on: its id, the name the call used, and the caller's visibility filter (from
/// the caller, or from the gate for code that holds no caller), which the query that loads the server carries.
/// </summary>
public sealed record McpCallScope(Guid ServerId, string ExpectedName, Func<IQueryable<McpServer>, IQueryable<McpServer>> Visible)
{
    public McpCallScope(Guid serverId, string expectedName, nashira_backend.Services.Identity.ICurrentUser caller)
        : this(serverId, expectedName, servers => servers.VisibleTo(caller)) { }

    /// <summary>The server this scope allows, as one query: still that id and name, live, a hub server, one the caller may see.</summary>
    internal IQueryable<McpServer> Allowed(IQueryable<McpServer> servers)
    {
        var id = ServerId;
        var name = ExpectedName;
        return servers.Where(s => s.McpServerId == id && s.IsActive && s.Origin == ConnectionOrigin.Hub && s.Name == name)
            .Apply(Visible);
    }

    /// <summary>
    /// The server a credential or token read may go through: the one the scope allows, or with no scope (a
    /// legacy call, an administrator's sync or health check) the server with this id while it is live.
    /// </summary>
    internal static IQueryable<McpServer> Live(IQueryable<McpServer> servers, Guid serverId, McpCallScope? scope) =>
        scope is null ? servers.Where(s => s.McpServerId == serverId && s.IsActive) : scope.Allowed(servers);
}

// Health shape shared with integrations, so the UI renders one status widget.
// ErrorCode is egress_refused or redirect_refused for a refusal by policy, and null otherwise.
public sealed record IntegrationHealthLike(string Status, int ElapsedMs, string? Error, int ToolCount, string? ErrorCode = null);

public sealed class McpServerService : IMcpServerService
{
    private readonly AppDbContext _db;
    private readonly IMcpClient _client;
    private readonly ILogger<McpServerService> _logger;

    public McpServerService(AppDbContext db, IMcpClient client, ILogger<McpServerService> logger)
    {
        _db = db;
        _client = client;
        _logger = logger;
    }

    // Reconciles the cached McpTool rows with the server's live tools/list.
    //
    // A tool that stops being advertised is marked DisappearedAt rather than
    // deleted: a workflow may still reference it, and "the server no longer offers
    // this tool" is a diagnosable failure where a dangling id is not. A tool that
    // comes back clears the mark and keeps its admin Enabled flag.
    public async Task<McpSyncResult> SyncToolsAsync(Guid serverId, CancellationToken ct)
    {
        var server = await FindAsync(serverId, ct);

        IReadOnlyList<McpToolDescriptor> discovered;
        try
        {
            discovered = await _client.ListToolsAsync(server, ct);
        }
        catch (Exception ex) when (CallerCancellation.Applies(ct))
        {
            // The caller stopped waiting: cancellation, not an error result to retry or store.
            CallerCancellation.Throw(ex, ct);
            throw;
        }
        catch (Exception ex) when (EgressRefusedException.FindIncludingRedirectSearch(ex) is { } refused)
        {
            // The egress policy refused the server's (or its token endpoint's) address: final, stored
            // and returned as fixed text with the egress code. The transport exception around the
            // refusal names host:port, so its message is not kept. A failure whose exception graph could
            // not be searched in full is treated the same way (inspection_incomplete).
            _logger.LogWarning("mcp.sync.egress_refused server={Server} reason={Reason}", server.McpServerId, refused.Reason);
            await MarkAsync(server, IntegrationEntity.StatusUnreachable, refused.PublicMessage, ct);
            throw new ValidationException($"could not list tools on '{server.Name}': {refused.PublicMessage}", EgressRefusedException.Code);
        }
        catch (Exception ex) when (RedirectRefusedException.Search(ex).Refusal is { } redirect)
        {
            // A refused redirect (including one whose target check ran out of time) is final and
            // stored as the refusal's fixed text with its code.
            _logger.LogWarning("mcp.sync.redirect_refused server={Server} status={Status} reason={Reason}",
                server.McpServerId, redirect.StatusCode, redirect.Reason);
            var text = RedirectText(redirect);
            await MarkAsync(server, IntegrationEntity.StatusUnreachable, text, ct);
            throw new ValidationException($"could not list tools on '{server.Name}': {text}", RedirectRefusedException.Code);
        }
        catch (Exception ex)
        {
            // Fixed text: a transport exception's message names host:port (an internal port oracle when private
            // networks are allowed), and this text is stored and shown.
            _logger.LogWarning("mcp.sync.failed server={Server} error={Error}", server.McpServerId, ex.GetType().Name);
            var text = Services.Net.TransportFailure.Describe(ex);
            await MarkAsync(server, IntegrationEntity.StatusUnreachable, text, ct);
            throw new ValidationException($"could not list tools on '{server.Name}': {text}");
        }

        // A hub server that lists one tool name twice cannot be pinned: which of the two would the
        // tool rows, the manifest and the grants describe? The sync is refused before anything is
        // changed, so the tool rows and the pinned manifest stay as they were.
        if (server.Origin == ConnectionOrigin.Hub
            && ToolManifests.DuplicateNames(discovered.Where(t => !string.IsNullOrWhiteSpace(t.Name)).Select(t => t.Name)) is { Count: > 0 })
        {
            _logger.LogWarning("mcp.tools.duplicate_names server={Server}", server.McpServerId);
            throw new ValidationException(
                $"could not sync '{server.Name}': it lists the same tool name more than once; nothing was changed",
                DuplicateToolNamesException.Code);
        }

        var existing = await _db.McpTools.Where(t => t.McpServerId == serverId).ToListAsync(ct);
        var byName = existing.ToDictionary(t => t.Name, StringComparer.Ordinal);

        var now = DateTime.UtcNow;
        int created = 0, updated = 0, reappeared = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var tool in discovered)
        {
            if (string.IsNullOrWhiteSpace(tool.Name)) continue;
            seen.Add(tool.Name);
            var schema = tool.InputSchema.ValueKind == JsonValueKind.Undefined
                ? "{}"
                : tool.InputSchema.GetRawText();

            if (byName.TryGetValue(tool.Name, out var row))
            {
                var changed = row.Title != tool.Title || row.Description != tool.Description
                              || row.InputSchemaJson != schema || row.ReadOnlyHint != tool.ReadOnlyHint
                              || !row.IsActive;
                if (row.DisappearedAt is not null) reappeared++;

                row.Title = tool.Title;
                row.Description = tool.Description;
                row.InputSchemaJson = schema;
                // Re-read every sync: a tool that stops calling itself read-only has
                // changed in a way that matters more than its description changing.
                row.ReadOnlyHint = tool.ReadOnlyHint;
                row.DisappearedAt = null;
                row.IsActive = true;
                row.UpdatedAt = now;
                if (changed) updated++;
            }
            else
            {
                _db.McpTools.Add(new McpTool
                {
                    McpToolId = Guid.NewGuid(),
                    McpServerId = serverId,
                    Name = tool.Name,
                    Title = tool.Title,
                    Description = tool.Description,
                    InputSchemaJson = schema,
                    ReadOnlyHint = tool.ReadOnlyHint,
                    Enabled = true,
                    IsActive = true,
                    CreatedAt = now,
                    UpdatedAt = now,
                });
                created++;
            }
        }

        var disappeared = 0;
        foreach (var row in existing)
        {
            if (seen.Contains(row.Name) || row.DisappearedAt is not null) continue;
            row.DisappearedAt = now;
            row.UpdatedAt = now;
            disappeared++;
        }

        server.ToolCount = seen.Count;
        server.ToolsSyncedAt = now;
        server.Status = IntegrationEntity.StatusHealthy;
        server.LastCheckError = null;
        server.LastCheckedAt = now;
        server.UpdatedAt = now;

        // A hub connection pins what this sync saw (tool hashes, Nashira's tiers) in the same save,
        // so the enforcement never sees tool rows and a manifest from different syncs. Legacy
        // connections are not touched.
        if (server.Origin == ConnectionOrigin.Hub)
        {
            var inputs = discovered
                .Where(t => !string.IsNullOrWhiteSpace(t.Name))
                .Select(t => new ToolManifestInput(
                    t.Name, t.Description,
                    t.InputSchema.ValueKind == JsonValueKind.Undefined ? "{}" : t.InputSchema.GetRawText(),
                    ToolManifests.HintsJson(t.ReadOnlyHint, t.DestructiveHint),
                    TierHeuristic.ForMcpTool(t.Name, t.Description, t.DestructiveHint)))
                .ToList();
            await ToolManifests.StageAsync(_db, ConnectionKind.Mcp, server.McpServerId, inputs, now, ct);
        }

        await _db.SaveChangesAsync(ct);
        _logger.LogInformation(
            "mcp.tools.synced server={Server} discovered={Discovered} created={Created} updated={Updated} gone={Gone}",
            server.Name, seen.Count, created, updated, disappeared);

        return new McpSyncResult(seen.Count, created, updated, disappeared, reappeared);
    }

    // Connectivity probe. A successful tools/list is the only honest check for an
    // MCP server: the protocol has no ping, and a bare TCP connect would go green
    // against anything listening on the port.
    public async Task<IntegrationHealthLike> CheckAsync(Guid serverId, CancellationToken ct)
    {
        var server = await FindAsync(serverId, ct);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var tools = await _client.ListToolsAsync(server, ct);
            sw.Stop();
            await MarkAsync(server, IntegrationEntity.StatusHealthy, null, ct);
            return new IntegrationHealthLike(
                IntegrationEntity.StatusHealthy, (int)sw.ElapsedMilliseconds, null, tools.Count);
        }
        catch (Exception ex) when (CallerCancellation.Applies(ct))
        {
            // The caller stopped waiting: cancellation, not an error result to retry or store.
            CallerCancellation.Throw(ex, ct);
            throw;
        }
        catch (Exception ex) when (EgressRefusedException.FindIncludingRedirectSearch(ex) is { } refused)
        {
            // As in SyncToolsAsync: fixed text, never the wrapper's host:port.
            sw.Stop();
            _logger.LogWarning("mcp.check.egress_refused server={Server} reason={Reason}", server.McpServerId, refused.Reason);
            await MarkAsync(server, IntegrationEntity.StatusUnreachable, refused.PublicMessage, ct);
            return new IntegrationHealthLike(
                IntegrationEntity.StatusUnreachable, (int)sw.ElapsedMilliseconds, refused.PublicMessage, 0,
                EgressRefusedException.Code);
        }
        catch (Exception ex) when (RedirectRefusedException.Search(ex).Refusal is { } redirect)
        {
            sw.Stop();
            _logger.LogWarning("mcp.check.redirect_refused server={Server} status={Status} reason={Reason}",
                server.McpServerId, redirect.StatusCode, redirect.Reason);
            var text = RedirectText(redirect);
            await MarkAsync(server, IntegrationEntity.StatusUnreachable, text, ct);
            return new IntegrationHealthLike(
                IntegrationEntity.StatusUnreachable, (int)sw.ElapsedMilliseconds, text, 0, RedirectRefusedException.Code);
        }

        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogWarning("mcp.check.failed server={Server} error={Error}", server.McpServerId, ex.GetType().Name);
            var text = Services.Net.TransportFailure.Describe(ex);
            await MarkAsync(server, IntegrationEntity.StatusUnreachable, text, ct);
            return new IntegrationHealthLike(
                IntegrationEntity.StatusUnreachable, (int)sw.ElapsedMilliseconds, text, 0);
        }
    }

    internal static string RedirectText(RedirectRefusedException redirect) =>
        $"{redirect.Message} (the server answered HTTP {redirect.StatusCode})";

    public async Task<McpCallResult> CallAsync(
        Guid serverId, string toolName, JsonElement arguments, CancellationToken ct)
    {
        var server = await FindAsync(serverId, ct);
        // The ungated path is for legacy servers only. A hub server reaches here only if it changed origin between the
        // caller's check and this load (or a caller forgot the gate): it is refused as missing, never run ungated, as
        // the REST executor refuses an ungated hub operation.
        if (server.Origin == ConnectionOrigin.Hub)
            throw new NotFoundException("mcp server not found");
        return await CallLoadedAsync(server, toolName, arguments, null, ct)
               ?? throw new NotFoundException("mcp server not found");
    }

    public async Task<McpCallResult?> CallGatedAsync(McpCallScope scope, string toolName, JsonElement arguments, CancellationToken ct)
    {
        // One query decides and loads: a server deleted, renamed, or hidden from the caller since the gate
        // allowed it is not read at all, and the caller is answered as for a missing one.
        var server = await scope.Allowed(_db.McpServers).FirstOrDefaultAsync(ct);
        return server is null ? null : await CallLoadedAsync(server, toolName, arguments, scope, ct);
    }

    // Null when the server went away (or out of the caller's sight) before its credentials or tokens were read:
    // nothing was sent, and the caller answers as for a missing server.
    private async Task<McpCallResult?> CallLoadedAsync(McpServer server, string toolName, JsonElement arguments, McpCallScope? scope, CancellationToken ct)
    {
        var serverId = server.McpServerId;
        if (!server.Enabled)
            throw new ValidationException($"MCP server '{server.Name}' is disabled");

        // The cached row is the authority on whether a tool may be called: it is
        // where an admin's Enabled=false lives, and a server would happily run a
        // tool the operator has withdrawn.
        var tool = await _db.McpTools.AsNoTracking().FirstOrDefaultAsync(
            t => t.McpServerId == serverId && t.Name == toolName && t.IsActive, ct);
        if (tool is null)
            throw new NotFoundException($"tool '{toolName}' is not in the catalog for '{server.Name}' — sync it first");
        if (!tool.Enabled)
            throw new ValidationException($"tool '{toolName}' is disabled on '{server.Name}'");
        if (tool.DisappearedAt is not null)
            throw new ValidationException(
                $"tool '{toolName}' is no longer offered by '{server.Name}' (last seen {tool.DisappearedAt:u})");

        McpCallResult result;
        try
        {
            // The scope goes down to the credential and token reads, which carry it in their own queries.
            result = await _client.CallToolAsync(server, toolName, arguments, scope, ct);
        }
        catch (ConnectionGoneException)
        {
            return null;
        }

        // tools/list is the health probe, and on a server that authenticates upstream
        // once at startup it keeps answering long after every actual call has started
        // failing — the badge says healthy while nothing works. A call that comes back
        // reporting an expired session is the only evidence of that, so it is recorded
        // as the server's state rather than being left as one tool's bad day.
        if (result.IsError && LooksLikeSessionFailure(result))
        {
            // The server's own text is untrusted: stripped of control and format characters and redacted of
            // credential shapes (the result screening's own rules) before the log or the stored health text
            // sees any of it, and bounded only after that, so a credential cannot survive cut in half.
            var detail = Bound(DescribeScreened(result));
            _logger.LogWarning(
                "mcp.call.session_expired server={Server} tool={Tool} detail={Detail}",
                server.Name, toolName, detail);
            await MarkAsync(server, IntegrationEntity.StatusDegraded,
                $"a tool call failed to authenticate upstream: {detail}", ct);
        }

        return result;
    }

    // Deliberately narrow. An MCP server reports its tool's own failures through the
    // same channel, and a bad argument must not degrade the whole server — only the
    // shapes that mean "this server's own upstream session is gone" count.
    private static readonly string[] SessionFailureMarkers =
    [
        "session is not logged in", "session expired", "session has expired", "not authenticated",
        "authentication failed", "unauthorized", "401",
    ];

    private static bool LooksLikeSessionFailure(McpCallResult result)
    {
        var text = Describe(result);
        return SessionFailureMarkers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    private static string Describe(McpCallResult result) => Bound(DescribeAll(result));

    private static string DescribeAll(McpCallResult result)
    {
        var text = result.Content ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text) && result.Structured is { } s
            && s.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            text = s.GetRawText();
        return text;
    }

    // The text, or with none the structured result screened value by value: its strings (and property names)
    // are decoded before the screening reads them, so a JSON escape cannot hide a credential or a control
    // character from it; then the whole is screened once more as text.
    private static string DescribeScreened(McpCallResult result)
    {
        var text = result.Content ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text) && result.Structured is { } s
            && s.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            text = ResultScreening.Sanitize(s).GetRawText();
        return ResultScreening.SanitizeText(text);
    }

    private static string Bound(string text) => text.Length > 300 ? text[..300] : text;

    private async Task<McpServer> FindAsync(Guid id, CancellationToken ct)
    {
        var row = await _db.McpServers.FirstOrDefaultAsync(s => s.McpServerId == id && s.IsActive, ct);
        if (row is null) throw new NotFoundException("mcp server not found");
        return row;
    }

    private async Task MarkAsync(McpServer server, string status, string? error, CancellationToken ct)
    {
        server.Status = status;
        // Bound the stored message: some transports surface a whole HTML error page.
        server.LastCheckError = error is { Length: > 500 } ? error[..500] : error;
        server.LastCheckedAt = DateTime.UtcNow;
        server.UpdatedAt = server.LastCheckedAt.Value;
        await _db.SaveChangesAsync(ct);
    }
}

internal static class QueryableScope
{
    // Lets a filter handed in as a function sit in a query chain.
    public static IQueryable<T> Apply<T>(this IQueryable<T> q, Func<IQueryable<T>, IQueryable<T>> filter) => filter(q);
}
