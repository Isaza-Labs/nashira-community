using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Exceptions;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Net;

namespace nashira_backend.Services.Ai.Tools.Handlers;

// Invokes a tool on a registered MCP server.
//
// Classified as an execute/confirm tool rather than autonomous: an MCP server is an
// arbitrary external program, and neither Nashira nor the model can know whether a
// given tool reads or writes. Treating the whole surface as state-changing is the
// only safe default when the blast radius is defined by someone else's server.
public sealed class McpCallHandler : IToolHandler, IHubMcpHandler
{
    private static readonly JsonElement Schema = JsonDocument.Parse("""
        {"type":"object","properties":{
          "server":{"type":"string","description":"Registered MCP server name"},
          "tool":{"type":"string","description":"Tool name as reported by list_mcp_tools"},
          "arguments":{"type":"object","description":"Arguments matching the tool's input schema"}
        },"required":["server","tool"],"additionalProperties":false}
        """).RootElement.Clone();

    private static readonly JsonElement EmptyArgs = JsonDocument.Parse("{}").RootElement.Clone();

    private readonly AppDbContext _db;
    private readonly ICurrentUser _user;
    private readonly IMcpServerService _service;
    private readonly ILogger<McpCallHandler> _logger;

    public McpCallHandler(
        AppDbContext db, ICurrentUser user, IMcpServerService service, ILogger<McpCallHandler> logger)
    {
        _db = db;
        _user = user;
        _service = service;
        _logger = logger;
    }

    public string Name => "mcp_call";
    public string Description =>
        "Calls a tool on a registered MCP server and returns its output. Run list_mcp_tools " +
        "first to get the server name, the tool name and the argument schema.";
    public JsonElement ParametersSchema => Schema;

    public async Task<JsonElement> ExecuteAsync(JsonElement args, CancellationToken ct) => (await RunAsync(args, null, ct))!.Value;

    /// <summary>The hub path by server id; a server that is not there for the caller answers as a missing one.</summary>
    public async Task<JsonElement> ExecuteOnServerAsync(Guid serverId, JsonElement args, CancellationToken ct) =>
        await RunAsync(args, serverId, ct) ?? UnknownServer(Str(args, "server")?.Trim() ?? string.Empty);

    public Task<JsonElement?> ExecuteGatedOnServerAsync(Guid serverId, JsonElement args, CancellationToken ct) => RunAsync(args, serverId, ct);

    // Null only on the hub path, for a server that is not there for the caller (gone, renamed, hidden).
    private async Task<JsonElement?> RunAsync(JsonElement args, Guid? gateServerId, CancellationToken ct)
    {
        var serverName = Str(args, "server")?.Trim();
        if (string.IsNullOrWhiteSpace(serverName)) return Err("server is required");

        var toolName = Str(args, "tool")?.Trim();
        if (string.IsNullOrWhiteSpace(toolName)) return Err("tool is required");

        var arguments = args.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object
            ? a
            : EmptyArgs;

        Data.Models.McpServer? server;
        if (gateServerId is { } id)
        {
            // The hub path: exactly the server the gate resolved and allowed, by its id, still live and still
            // one the caller may see, under the name the call used. Gone, renamed or hidden since: a missing
            // server, never another one by name.
            // Its id, name and ownership columns only (the call goes by id): a server that became hidden is
            // never read.
            server = await Enforcement.ConnectionVisibilityFilters.McpServerHeadAsync(_db, id, ct);
            // Renamed since, it is no longer the server the call named.
            if (server is null || server.Origin != Data.Models.ConnectionOrigin.Hub || server.Name != serverName
                || Enforcement.ConnectionVisibilityFilters.HiddenFrom(server, _user))
                return null;
        }
        else
        {
            // Every other call runs a legacy server only. A hub server runs only through the gate (above), so
            // here one is a missing server, whoever may see it: never someone else's owner-only server, and
            // never one that took the name after the dispatcher looked (a visible server deactivated or
            // renamed in between).
            // Two servers the caller may see with the name: refused as ambiguous, never guessed.
            var lookup = await Enforcement.ConnectionVisibilityFilters.LookupMcpServerAsync(_db, _user, serverName, ct);
            if (lookup.Ambiguous)
                return JsonSerializer.SerializeToElement(new
                {
                    error = Enforcement.ConnectionVisibilityFilters.AmbiguousMcpServer(serverName),
                    error_code = Enforcement.ConnectionVisibilityFilters.AmbiguousCode,
                });
            server = lookup.Server;
            if (server is null || server.Origin == Data.Models.ConnectionOrigin.Hub) return UnknownServer(serverName);
        }

        try
        {
            // The hub path: the service loads the server again only while it is still the one allowed above
            // (same id and name, live, one the caller may see); otherwise it is a missing server.
            var result = gateServerId is null
                ? await _service.CallAsync(server.McpServerId, toolName!, arguments, ct)
                : await _service.CallGatedAsync(new Mcp.McpCallScope(server.McpServerId, serverName, _user), toolName!, arguments, ct);
            if (result is null) return gateServerId is null ? UnknownServer(serverName) : null;

            // The server's own error flag is surfaced as a normal result, not an
            // exception: "the tool ran and reported a problem" is information the
            // model should act on, and it is different from "the call never happened".
            return JsonSerializer.SerializeToElement(new
            {
                server = server.Name,
                tool = toolName,
                is_error = result.IsError,
                content = result.Content,
                structured = result.Structured,
            });
        }
        catch (Exception ex) when (CallerCancellation.Applies(ct))
        {
            // The caller stopped waiting: cancellation, not an error result to retry or store.
            CallerCancellation.Throw(ex, ct);
            throw;
        }
        catch (McpAuthUnavailableException ex)
        {
            // Final, fixed text and code: the server has no usable token, and nothing was sent.
            return ToolFailure.From(ex);
        }
        catch (DomainException ex)
        {
            // Catalog-level refusals (unknown/disabled/retired tool) are the caller's
            // problem to fix, so they come back as a message rather than a 500.
            return Err(ex.Message);
        }
        catch (Exception ex) when (EgressRefusedException.FindConclusive(ex) is { } egress)
        {
            // Final: the egress policy refused the server's address; calling again would be refused again.
            _logger.LogWarning(
                "mcp.call.egress_refused server={Server} tool={Tool} reason={Reason}", serverName, toolName, egress.Reason);
            return JsonSerializer.SerializeToElement(new
            {
                error = $"MCP call failed: {egress.PublicMessage}",
                error_code = EgressRefusedException.Code,
            });
        }
        catch (Exception ex)
        {
            var search = RedirectRefusedException.Search(ex);
            if (search.Refusal is { } refused)
            {
                // Configuration fault, not a transient one: the code lets the dispatcher treat it as final
                // instead of offering a correction that would call the server again. Only the fixed text
                // and the status are reported; the Location header is never carried.
                _logger.LogWarning(
                    "mcp.call.redirect_refused server={Server} tool={Tool} status={Status} reason={Reason}",
                    serverName, toolName, refused.StatusCode, refused.Reason);
                return JsonSerializer.SerializeToElement(new
                {
                    error = $"MCP call failed: {refused.Message} (the server answered HTTP {refused.StatusCode})",
                    error_code = RedirectRefusedException.Code,
                });
            }
            if (search.IsIncomplete)
            {
                // The graph could not be inspected in full: no message from it, no exception object in the log
                // (formatting one walks the whole graph), and a final code so nothing runs the call again.
                // The outermost exception's type name is the one thing logged about it: it reads nothing
                // from the graph and carries no upstream text, and without it a final, never-retried
                // failure would leave nothing to diagnose it by.
                _logger.LogWarning(
                    "mcp.call.failed server={Server} tool={Tool} exception={ExceptionType} detail=withheld",
                    serverName, toolName, ex.GetType().Name);
                return JsonSerializer.SerializeToElement(new
                {
                    error = RedirectSearch.IncompleteMessage,
                    error_code = RedirectSearch.IncompleteCode,
                });
            }
            _logger.LogWarning(ex, "mcp.call.failed server={Server} tool={Tool}", serverName, toolName);
            return Err($"MCP call failed: {ex.Message}");
        }
    }

    private static string? Str(JsonElement a, string k) =>
        a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static JsonElement Err(string message) => JsonSerializer.SerializeToElement(new { error = message });

    // The answer for a server name that resolves to nothing (and for one the caller may not see).
    internal static JsonElement UnknownServer(string serverName) => Err($"no MCP server named '{serverName}' is registered");
}
