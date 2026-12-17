using System.Text;
using System.Text.Json;
using nashira_backend.Data.Models;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SdkClient = ModelContextProtocol.Client.McpClient;

using nashira_backend.Services.Net;
using nashira_backend.Services.Ai.Enforcement;

namespace nashira_backend.Services.Mcp;

public interface IMcpClient
{
    Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(McpServer server, CancellationToken ct);
    Task<McpCallResult> CallToolAsync(McpServer server, string toolName, JsonElement arguments, CancellationToken ct);

    /// <summary>
    /// A call whose server's credentials and tokens are read only through <paramref name="scope"/> (null: the
    /// server while it is live): if it is no longer there for the caller, <see cref="Ai.Enforcement.ConnectionGoneException"/>
    /// before anything is read or sent. McpClient implements it; the default serves test doubles, which hold no
    /// stored credentials.
    /// </summary>
    Task<McpCallResult> CallToolAsync(McpServer server, string toolName, JsonElement arguments, McpCallScope? scope, CancellationToken ct) =>
        CallToolAsync(server, toolName, arguments, ct);
}

// Talks to a remote MCP server over Streamable HTTP using the official SDK.
//
// A session is opened per operation rather than pooled. MCP sessions are stateful
// and a pooled one would have to be invalidated on every credential rotation,
// server restart and network blip; at the call rate an agent produces, the
// handshake is not the bottleneck.
public sealed class McpClient : IMcpClient
{
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(60);

    // The end-to-end ceiling for one MCP call: building the connection (including any OAuth
    // token fetch or refresh), the SDK handshake, the operation itself and reading its result.
    // ConnectionTimeout and OperationTimeout only bound the handshake and the operation; the
    // connection step before them ran on the caller's token alone, which on a background path
    // can be "never". The named HttpClient's own timeout is a further backstop above this
    // (GuardedHttpClients.McpHttpTimeout).
    internal static readonly TimeSpan DefaultCallDeadline = TimeSpan.FromSeconds(120);

    // The agent path caps tool output centrally for the LLM budget; this is the
    // floor that keeps a runaway server from materialising an unbounded string.
    private const int MaxContentChars = 100_000;

    // The one place client options are built, so a pinned connection can never drift
    // from an unpinned one: anything added here (capabilities, handlers, timeouts)
    // applies to both. Null leaves the version to the SDK's negotiation.
    internal static McpClientOptions BuildClientOptions(string? pinnedProtocolVersion) => new()
    {
        ClientInfo = new Implementation { Name = "nashira", Version = "1.0" },
        ProtocolVersion = string.IsNullOrWhiteSpace(pinnedProtocolVersion) ? null : pinnedProtocolVersion,
    };

    private readonly IMcpConnectionFactory _factory;
    private readonly IHttpClientFactory _httpFactory;
    private readonly TimeSpan _callDeadline;

    // The SDK gets no logger. Its error lines carry the transport exception, whose text names the
    // server's host:port (a destination the egress policy refused included), which would put it in
    // the logs whatever the caller does with the failure. Each caller logs the failure itself, by
    // server id and reason category. The constructors still take a logger factory so that DI and the
    // existing call sites are unchanged; it is not handed to the SDK.
    private static readonly ILoggerFactory SdkLogging = Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance;

    public McpClient(
        IMcpConnectionFactory factory, IHttpClientFactory httpFactory, ILoggerFactory loggerFactory)
        : this(factory, httpFactory, loggerFactory, DefaultCallDeadline)
    {
    }

    internal McpClient(
        IMcpConnectionFactory factory, IHttpClientFactory httpFactory, ILoggerFactory loggerFactory,
        TimeSpan callDeadline)
    {
        _factory = factory;
        _httpFactory = httpFactory;
        _callDeadline = callDeadline;
    }

    internal TimeSpan CallDeadline => _callDeadline;

    public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(McpServer server, CancellationToken ct)
        => WithClientAsync(server, null, async (client, opCt) =>
        {
            var tools = await client.ListToolsAsync((RequestOptions?)null, opCt);
            // Clone: the schema has to outlive the SDK's session document.
            IReadOnlyList<McpToolDescriptor> result = tools
                .Select(t => new McpToolDescriptor(
                    t.Name, t.Title, t.Description, t.JsonSchema.Clone(),
                    // An absent annotation is not a claim of harmlessness.
                    t.ProtocolTool.Annotations?.ReadOnlyHint ?? false,
                    // Only an explicit claim counts; it can raise Nashira's tier, never lower it.
                    t.ProtocolTool.Annotations?.DestructiveHint == true))
                .ToList();
            return result;
        }, ct);

    public Task<McpCallResult> CallToolAsync(
        McpServer server, string toolName, JsonElement arguments, CancellationToken ct)
        => CallToolAsync(server, toolName, arguments, null, ct);

    public Task<McpCallResult> CallToolAsync(
        McpServer server, string toolName, JsonElement arguments, McpCallScope? scope, CancellationToken ct)
        => WithClientAsync(server, scope, async (client, opCt) =>
        {
            var callParams = new CallToolRequestParams { Name = toolName, Arguments = ToArguments(arguments) };
            var result = await client.CallToolAsync(callParams, opCt);
            return Normalize(result);
        }, ct);

    // The call deadline and the operation timeout are budgets shorter than the caller's: a redirect
    // whose target check they cut off is a final refusal (GuardedSend), not a timeout.
    private Task<T> WithClientAsync<T>(
        McpServer server, McpCallScope? scope, Func<SdkClient, CancellationToken, Task<T>> op, CancellationToken ct) =>
        GuardedSend.FinalOnInterruptedRedirectAsync(() => WithClientCoreAsync(server, scope, op, ct), ct);

    private async Task<T> WithClientCoreAsync<T>(
        McpServer server, McpCallScope? scope, Func<SdkClient, CancellationToken, Task<T>> op, CancellationToken ct)
    {
        // One deadline over the whole call, started before the connection is built.
        using var deadline = RequestBudget.Start(ct, _callDeadline);

        var conn = await _factory.CreateAsync(server, scope, deadline.Token);

        using var cts = RequestBudget.Start(deadline.Token, OperationTimeout);

        var httpClient = _httpFactory.CreateClient(McpHttpClients.For(conn.TlsSkipVerify, conn.AllowPrivateNetwork));

        var transportOptions = new HttpClientTransportOptions
        {
            Endpoint = conn.Endpoint,
            TransportMode = conn.ConnectionMode == McpServer.ModePost
                ? HttpTransportMode.StreamableHttp
                : HttpTransportMode.AutoDetect,
            ConnectionTimeout = ConnectionTimeout,
            Name = server.Name,
        };
        if (conn.Headers.Count > 0) transportOptions.AdditionalHeaders = conn.Headers;

        var transport = new HttpClientTransport(transportOptions, httpClient, SdkLogging, ownsHttpClient: false);

        // Pinned only for POST servers that demand a specific revision (the factory
        // drops the pin for auto); otherwise the SDK negotiates.
        var clientOptions = BuildClientOptions(conn.ProtocolVersion);

        SdkClient client;
        try
        {
            client = await SdkClient.CreateAsync(transport, clientOptions, SdkLogging, cts.Token);
        }
        catch
        {
            // CreateAsync failed before the client took ownership of the transport,
            // so nothing else will dispose it.
            await transport.DisposeAsync();
            throw;
        }

        await using (client)
        {
            return await op(client, cts.Token);
        }
    }

    internal static McpCallResult Normalize(CallToolResult result)
    {
        var sb = new StringBuilder();
        foreach (var block in result.Content)
        {
            if (block is not TextContentBlock text) continue;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(text.Text);
        }

        // Both parts are held to the cap before anything screens them, through the shared cut-back (TruncatedText), never
        // a raw slice: a cut through a secret keeps nothing of it that screening would no longer recognize, and what
        // cannot be cut back safely is withheld.
        var (content, cut) = TruncatedText.Capped(sb.ToString(), MaxContentChars);
        if (cut) content += CutMarker;

        JsonElement? structured = result.StructuredContent is { } s ? Structured(s) : null;
        return new McpCallResult(content, structured, result.IsError ?? false);
    }

    private const string CutMarker = "\n…(truncated)";

    // Structured content within the cap, as it came; beyond it, the kept JSON text as a string (a cut document is never
    // parsed again), marked.
    private static JsonElement Structured(JsonElement s)
    {
        var raw = s.GetRawText();
        if (raw.Length <= MaxContentChars) return s.Clone();
        var (kept, _) = TruncatedText.Capped(raw, MaxContentChars);
        return JsonSerializer.SerializeToElement(new { raw = kept + CutMarker });
    }

    internal static Dictionary<string, JsonElement>? ToArguments(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object) return null;
        var dict = new Dictionary<string, JsonElement>();
        foreach (var p in arguments.EnumerateObject()) dict[p.Name] = p.Value;
        return dict;
    }
}
