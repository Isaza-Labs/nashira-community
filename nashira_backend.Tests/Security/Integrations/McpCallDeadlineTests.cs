using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Models;
using nashira_backend.Services.Mcp;

namespace nashira_backend.Tests.Security.Integrations;

// Hybrid P0: an MCP call has one end-to-end deadline that covers building the connection
// (including OAuth token work), not only the SDK handshake and the operation. Before, a connection
// step that never finished held the call for as long as the caller's token allowed, which on a
// background path is forever.
public class McpCallDeadlineTests
{
    [Fact]
    public async Task A_connection_step_that_never_finishes_is_cut_off_by_the_call_deadline()
    {
        var client = new McpClient(new HangingConnections(), new NoHttp(), NullLoggerFactory.Instance, TimeSpan.FromMilliseconds(300));
        var server = new McpServer { McpServerId = Guid.NewGuid(), Name = "srv", Url = "https://mcp.example.test/mcp" };
        var clock = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.CallToolAsync(server, "tool", JsonSerializer.SerializeToElement(new { }), CancellationToken.None));

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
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

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("no request expected");
    }
}
