using System.Text.Json;

namespace nashira_backend.Services.Mcp;

// A tool as reported by an MCP server's tools/list. Cached into McpTool rows and
// surfaced to the agent.
//
// ReadOnlyHint is the server's own claim about itself. Carried through so it can be
// shown and, on a server an admin has vouched for, spare the user a confirmation —
// never believed on its own.
// DestructiveHint is carried for the same reason, and may only ever raise Nashira's own tier.
public sealed record McpToolDescriptor(
    string Name, string? Title, string? Description, JsonElement InputSchema, bool ReadOnlyHint = false,
    bool DestructiveHint = false);

// Normalized result of a tools/call: text blocks concatenated, the optional
// structured payload, and the server's own error flag.
public sealed record McpCallResult(string Content, JsonElement? Structured, bool IsError);

// Everything needed to open a session to one server. Built by IMcpConnectionFactory,
// which decrypts the auth material and applies the SSRF guard.
// AllowPrivateNetwork travels with the connection so the transport is taken from the pinned client
// for the same network policy UrlGuard checked the endpoint under. ConnectionMode/ProtocolVersion
// carry the server's MCP connection mode (auto negotiation or plain POST with a pinned version).
public sealed record McpConnection(
    Uri Endpoint, Dictionary<string, string> Headers, bool TlsSkipVerify, bool AllowPrivateNetwork = false,
    string ConnectionMode = nashira_backend.Data.Models.McpServer.ModeAuto, string? ProtocolVersion = null);

// Named clients for MCP traffic. The insecure variant accepts any TLS certificate
// (TlsSkipVerify) and mirrors the integration pair.
public static class McpHttpClients
{
    public const string Secure = "mcp";
    public const string Insecure = "mcp-insecure";

    /// <summary>The pinned client for this TLS and network policy (see EgressClients).</summary>
    public static string For(bool tlsSkipVerify, bool allowPrivateNetwork) =>
        Net.EgressClients.Name(tlsSkipVerify ? Insecure : Secure, allowPrivateNetwork);
}
