using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Controllers;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos.Mcp;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Mcp;
using nashira_backend.Services.Security;
using System.Text.Json;

namespace nashira_backend.Tests;

// An MCP server's connection mode (auto | post) and the protocol version it may pin.
// The pin only exists for POST, a value that cannot be honoured is refused rather than
// dropped, and whatever is stored reaches the SDK client unchanged.
public class McpConnectionModeTests
{
    // ── Validation ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null, "auto")]
    [InlineData("", "auto")]
    [InlineData("  ", "auto")]
    [InlineData("auto", "auto")]
    [InlineData(" POST ", "post")]
    public void Mode_is_normalized_and_blank_means_auto(string? raw, string expected) =>
        Assert.Equal(expected, McpServerController.NormalizeConnectionMode(raw));

    [Theory]
    [InlineData("sse")]
    [InlineData("get")]
    public void Unknown_mode_is_refused(string raw) =>
        Assert.Throws<ValidationException>(() => McpServerController.NormalizeConnectionMode(raw));

    [Theory]
    [InlineData("post", null)]
    [InlineData("post", "")]
    [InlineData("auto", null)]
    [InlineData("auto", " ")]
    public void Blank_version_means_no_pin_in_any_mode(string mode, string? raw) =>
        Assert.Null(McpServerController.NormalizeProtocolVersion(mode, raw));

    [Theory]
    [InlineData("2025-03-26")]
    [InlineData("2025-06-18")]
    [InlineData(" 2025-11-25 ")]
    [InlineData("2026-07-28")]
    public void Post_pins_a_supported_version(string raw) =>
        Assert.Equal(raw.Trim(), McpServerController.NormalizeProtocolVersion(McpServer.ModePost, raw));

    [Fact]
    public void The_http_sse_revision_cannot_be_pinned_on_post()
    {
        var ex = Assert.Throws<ValidationException>(
            () => McpServerController.NormalizeProtocolVersion(McpServer.ModePost, "2024-11-05"));
        Assert.Contains("Streamable HTTP", ex.Message);
    }

    [Theory]
    [InlineData("post")]
    [InlineData("auto")]
    public void Unknown_version_is_refused_in_any_mode(string mode) =>
        Assert.Throws<ValidationException>(() => McpServerController.NormalizeProtocolVersion(mode, "bogus"));

    [Fact]
    public void A_version_with_auto_is_refused_not_dropped() =>
        Assert.Throws<ValidationException>(
            () => McpServerController.NormalizeProtocolVersion(McpServer.ModeAuto, "2025-11-25"));

    // ── Update merges the request with what is stored ───────────────────────

    [Fact]
    public async Task Update_with_only_a_version_on_an_auto_server_is_refused()
    {
        var (db, controller, id) = Rig(McpServer.ModeAuto, null);
        using var _ = db;

        await Assert.ThrowsAsync<ValidationException>(() =>
            controller.Update(id, new UpdateMcpServer { ProtocolVersion = "2025-11-25" }, default));
        Assert.Null(db.McpServers.Single().ProtocolVersion);
    }

    [Fact]
    public async Task Switching_to_auto_without_a_version_drops_the_pin()
    {
        var (db, controller, id) = Rig(McpServer.ModePost, "2025-11-25");
        using var _ = db;

        await controller.Update(id, new UpdateMcpServer { ConnectionMode = "auto" }, default);

        var row = db.McpServers.Single();
        Assert.Equal(McpServer.ModeAuto, row.ConnectionMode);
        Assert.Null(row.ProtocolVersion);
    }

    [Fact]
    public async Task Staying_on_post_without_a_version_keeps_the_pin()
    {
        var (db, controller, id) = Rig(McpServer.ModePost, "2025-11-25");
        using var _ = db;

        await controller.Update(id, new UpdateMcpServer { ConnectionMode = "post" }, default);

        Assert.Equal("2025-11-25", db.McpServers.Single().ProtocolVersion);
    }

    [Fact]
    public async Task An_empty_version_clears_the_pin_on_post()
    {
        var (db, controller, id) = Rig(McpServer.ModePost, "2025-11-25");
        using var _ = db;

        await controller.Update(id, new UpdateMcpServer { ProtocolVersion = "" }, default);

        var row = db.McpServers.Single();
        Assert.Equal(McpServer.ModePost, row.ConnectionMode);
        Assert.Null(row.ProtocolVersion);
    }

    [Fact]
    public async Task An_update_that_omits_both_fields_leaves_them_alone()
    {
        var (db, controller, id) = Rig(McpServer.ModePost, "2025-11-25");
        using var _ = db;

        await controller.Update(id, new UpdateMcpServer { Description = "changed" }, default);

        var row = db.McpServers.Single();
        Assert.Equal(McpServer.ModePost, row.ConnectionMode);
        Assert.Equal("2025-11-25", row.ProtocolVersion);
    }

    // ── What reaches the SDK ────────────────────────────────────────────────

    [Fact]
    public void Client_options_pin_only_when_asked_and_otherwise_match()
    {
        var unpinned = McpClient.BuildClientOptions(null);
        var blank = McpClient.BuildClientOptions("");
        var pinned = McpClient.BuildClientOptions("2025-11-25");

        Assert.Null(unpinned.ProtocolVersion);
        Assert.Null(blank.ProtocolVersion);
        Assert.Equal("2025-11-25", pinned.ProtocolVersion);
        // Everything else is identical, so a pinned server never loses configuration.
        Assert.Equal(unpinned.ClientInfo?.Name, pinned.ClientInfo?.Name);
        Assert.Equal(unpinned.ClientInfo?.Version, pinned.ClientInfo?.Version);
        Assert.Equal(unpinned.InitializationTimeout, pinned.InitializationTimeout);
        Assert.Equal(unpinned.Capabilities is null, pinned.Capabilities is null);
    }

    [Theory]
    [InlineData("post", "2025-11-25", "post", "2025-11-25")]
    [InlineData("POST", "2025-11-25", "post", "2025-11-25")]
    [InlineData("post", null, "post", null)]
    // A pin left on an auto row (written outside the API) never reaches the client.
    [InlineData("auto", "2025-11-25", "auto", null)]
    public async Task Connection_carries_the_mode_and_only_a_post_pin(
        string mode, string? version, string expectedMode, string? expectedVersion)
    {
        using var db = RedirectRefusalMappingTests.NewDb();
        var factory = new McpConnectionFactory(
            new PlainProtector(), new RedirectRefusalMappingTests.AllowAllGuard(), new NoTokens(), db,
            NullLogger<McpConnectionFactory>.Instance);

        var conn = await factory.CreateAsync(new McpServer
        {
            McpServerId = Guid.NewGuid(), Name = "example-mcp", Url = "https://203.0.113.30/mcp",
            ConnectionMode = mode, ProtocolVersion = version,
        }, default);

        Assert.Equal(expectedMode, conn.ConnectionMode);
        Assert.Equal(expectedVersion, conn.ProtocolVersion);
    }

    // ── Rig ─────────────────────────────────────────────────────────────────

    private static (AppDbContext Db, McpServerController Controller, Guid Id) Rig(string mode, string? version)
    {
        var db = RedirectRefusalMappingTests.NewDb();
        var id = Guid.NewGuid();
        db.McpServers.Add(new McpServer
        {
            McpServerId = id, Name = "example-mcp", Url = "https://203.0.113.30/mcp",
            IsActive = true, Enabled = true, ConnectionMode = mode, ProtocolVersion = version,
        });
        db.SaveChanges();

        var controller = new McpServerController(
            db, new HardeningTestUser(), new PlainProtector(), new NoService(), new NoAudit());
        return (db, controller, id);
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public byte[]? Encrypt(string? plaintext) =>
            string.IsNullOrEmpty(plaintext) ? null : System.Text.Encoding.UTF8.GetBytes(plaintext);

        public string? Decrypt(byte[]? ciphertext) =>
            ciphertext is null || ciphertext.Length == 0 ? null : System.Text.Encoding.UTF8.GetString(ciphertext);
    }

    private sealed class NoTokens : IMcpTokenService
    {
        public Task<string?> GetValidAccessTokenAsync(McpServer server, CancellationToken ct) =>
            Task.FromResult<string?>(null);
    }

    private sealed class NoAudit : IAuditLogger
    {
        public Task LogAsync(string entityType, Guid? entityId, string action,
            object? before = null, object? after = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class NoService : IMcpServerService
    {
        public Task<McpSyncResult> SyncToolsAsync(Guid serverId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IntegrationHealthLike> CheckAsync(Guid serverId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<McpCallResult> CallAsync(Guid serverId, string toolName, JsonElement arguments, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
