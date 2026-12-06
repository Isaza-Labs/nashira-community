using Microsoft.EntityFrameworkCore;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Models;
using nashira_backend.Services.Mcp;

namespace nashira_backend.Tests.Security.Integrations;

// Hybrid P0: an MCP call has one end-to-end deadline that covers building the connection
// (including OAuth token work), the SDK handshake and the operation. Before, a connection step
// that never finished held the call for as long as the caller's token allowed, which on a
// background path is forever.
//
// Fix round 1 (Codex should-fix 4): every test runs the call under an independent watchdog, so a
// regressed deadline FAILS with a distinct "WATCHDOG" message instead of hanging the run; and the
// handshake and operation stages are covered, not only the connection stage.
public class McpCallDeadlineTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromMilliseconds(300);

    // The handshake and operation stages need the SDK's discovery probe and initialize to finish
    // inside the budget first; 300 ms was too tight on a loaded runner (fix round 2). Still far
    // below the watchdog, and far below the SDK's own 20 s / 60 s timeouts, so only the call
    // deadline can be what ends the call.
    private static readonly TimeSpan StageDeadline = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(15);
    private static readonly McpServer Server = new() { McpServerId = Guid.NewGuid(), Name = "srv", Url = "https://mcp.example.test/mcp" };

    private static async Task<Exception?> UnderWatchdog(Func<Task> call, string stage)
    {
        var clock = Stopwatch.StartNew();
        // On the thread pool: a regression that blocks synchronously before the call returns its Task
        // (a synchronous DNS lookup, fix round 2) must still meet the watchdog instead of hanging.
        var task = Task.Run(call);
        var winner = await Task.WhenAny(task, Task.Delay(Watchdog));
        if (winner != task)
            Assert.Fail($"WATCHDOG: the MCP call deadline did not end a call stuck at the {stage} stage within {Watchdog.TotalSeconds} s");
        var error = await Record.ExceptionAsync(() => task);
        Assert.True(clock.Elapsed < Watchdog, $"took {clock.Elapsed}");
        return error;
    }

    [Fact]
    public async Task A_connection_step_that_never_finishes_is_cut_off_by_the_call_deadline()
    {
        var client = new McpClient(new HangingConnections(), new NoHttp(), NullLoggerFactory.Instance, Deadline);

        var error = await UnderWatchdog(
            () => client.CallToolAsync(Server, "tool", JsonSerializer.SerializeToElement(new { }), CancellationToken.None),
            "connection");

        Assert.IsAssignableFrom<OperationCanceledException>(error);
    }

    [Fact]
    public async Task A_handshake_that_never_answers_is_cut_off_by_the_call_deadline()
    {
        var server = new FakeMcpServer(hangOn: "initialize"); // discovery is answered "method not found", initialize hangs
        var client = new McpClient(new ImmediateConnection(), new FixedHttp(server), NullLoggerFactory.Instance, StageDeadline);

        var error = await UnderWatchdog(
            () => client.CallToolAsync(Server, "tool", JsonSerializer.SerializeToElement(new { }), CancellationToken.None),
            "handshake");

        Assert.NotNull(error);
        Assert.True(server.HangWasCancelled, "the stuck handshake request was never cancelled");
    }

    [Fact]
    public async Task An_operation_that_never_answers_is_cut_off_by_the_call_deadline()
    {
        var server = new FakeMcpServer(hangOn: "tools/call");
        var client = new McpClient(new ImmediateConnection(), new FixedHttp(server), NullLoggerFactory.Instance, StageDeadline);

        var error = await UnderWatchdog(
            () => client.CallToolAsync(Server, "tool", JsonSerializer.SerializeToElement(new { }), CancellationToken.None),
            "operation");

        Assert.NotNull(error);
        Assert.Contains("initialize", server.Methods);  // the handshake did complete,
        Assert.Contains("tools/call", server.Methods);  // and the operation itself was what hung
        Assert.True(server.HangWasCancelled, "the stuck operation request was never cancelled");
    }

    // Fix round 2 (Codex #4): the REAL connection factory validates the MCP server's URL, and that
    // check's host lookup is synchronous and cannot be cancelled. A lookup that never returns must
    // not hold the call past its deadline.
    [Fact]
    public async Task A_hanging_dns_lookup_in_the_real_connection_factory_is_cut_off_by_the_call_deadline()
    {
        using var release = new ManualResetEventSlim(false);
        try
        {
            var guard = new Services.Net.UrlGuard(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
                NullLogger<Services.Net.UrlGuard>.Instance,
                _ => { release.Wait(); return [EgressTestKit.PublicTestAddress]; });
            await using var db = new Data.Db.AppDbContext(new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Data.Db.AppDbContext>()
                .UseInMemoryDatabase($"deadline-{Guid.NewGuid()}").Options);
            var connections = new McpConnectionFactory(new PlainProtector(), guard, new NoTokens(), db, NullLogger<McpConnectionFactory>.Instance);
            var client = new McpClient(connections, new NoHttp(), NullLoggerFactory.Instance, Deadline);

            var error = await UnderWatchdog(
                () => client.CallToolAsync(Server, "tool", JsonSerializer.SerializeToElement(new { }), CancellationToken.None),
                "connection (DNS validation)");

            Assert.IsAssignableFrom<OperationCanceledException>(error);
        }
        finally
        {
            release.Set(); // let the abandoned lookup finish
        }
    }

    private sealed class NoTokens : IMcpTokenService
    {
        public Task<string?> GetValidAccessTokenAsync(McpServer server, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class PlainProtector : Services.Security.ISecretProtector
    {
        public byte[]? Encrypt(string? plaintext) => plaintext is null ? null : Encoding.UTF8.GetBytes(plaintext);
        public string? Decrypt(byte[]? ciphertext) => ciphertext is null ? null : Encoding.UTF8.GetString(ciphertext);
    }

    [Fact]
    public void The_default_deadline_bounds_the_whole_call_and_the_http_backstop_sits_above_it()
    {
        Assert.Equal(TimeSpan.FromSeconds(120), McpClient.DefaultCallDeadline);
        Assert.True(Services.Net.GuardedHttpClients.McpHttpTimeout > McpClient.DefaultCallDeadline);
        Assert.NotEqual(Timeout.InfiniteTimeSpan, Services.Net.GuardedHttpClients.McpHttpTimeout);
    }

    private sealed class HangingConnections : IMcpConnectionFactory
    {
        public async Task<McpConnection> CreateAsync(McpServer server, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
    }

    private sealed class ImmediateConnection : IMcpConnectionFactory
    {
        public Task<McpConnection> CreateAsync(McpServer server, CancellationToken ct) =>
            Task.FromResult(new McpConnection(new Uri("https://mcp.example.test/mcp"), [], false));
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("no request expected");
    }

    private sealed class FixedHttp(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    // A minimal Streamable-HTTP MCP server: answers initialize, accepts notifications, answers any
    // other method (such as the SDK's server/discover probe) with JSON-RPC "method not found", and
    // hangs (until cancelled) on the one method it is told to hang on.
    private sealed class FakeMcpServer(string hangOn) : HttpMessageHandler
    {
        private int _hangCancelled;
        public List<string> Methods { get; } = [];
        public bool HangWasCancelled => Volatile.Read(ref _hangCancelled) == 1;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Post)
                return new HttpResponseMessage(request.Method == HttpMethod.Delete ? HttpStatusCode.OK : HttpStatusCode.MethodNotAllowed);

            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            var method = body["method"]?.GetValue<string>() ?? "";
            lock (Methods) Methods.Add(method);

            if (method == hangOn)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Exchange(ref _hangCancelled, 1);
                    throw;
                }
            }

            if (method.StartsWith("notifications/", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.Accepted);

            var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = body["id"]?.DeepClone() };
            if (method == "initialize")
                reply["result"] = new JsonObject
                {
                    ["protocolVersion"] = body["params"]?["protocolVersion"]?.GetValue<string>(),
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "fake", ["version"] = "1" },
                };
            else if (method == "tools/call")
                reply["result"] = new JsonObject { ["content"] = new JsonArray() };
            else
                reply["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(reply.ToJsonString(), Encoding.UTF8, "application/json"),
            };
        }
    }
}
