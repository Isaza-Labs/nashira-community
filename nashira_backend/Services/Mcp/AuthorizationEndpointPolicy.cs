namespace nashira_backend.Services.Mcp;

/// <summary>
/// The rule for an OAuth authorization endpoint the browser is sent to. Its value comes from the
/// server's configured auth or from discovery metadata, which the MCP server (or its authorization
/// server) chooses, and the admin page assigns the resulting URL to <c>window.location.href</c>. A
/// <c>javascript:</c> or <c>data:</c> value there would run in Nashira's own origin, so only an
/// absolute https URL with a host is accepted:
/// - the text starts with <c>https://</c> (any case), so no other scheme, no scheme-relative or
///   relative value, and no scheme spelled with whitespace or control characters in front;
/// - it contains no whitespace, control character (C0, DEL or C1) or backslash anywhere, which a
///   browser would strip or reinterpret before reading the scheme and host;
/// - it parses as an absolute URI whose scheme is https, with a host, no user information and no
///   fragment (RFC 6749 §3.1).
/// The URL handed to the browser is built from the parsed URI, so what the browser reads is what was
/// checked. A refusal is reported by reason category only, never with the value.
/// </summary>
public static class AuthorizationEndpointPolicy
{
    public const string RefusedCode = "authorization_endpoint_refused";

    public const string RefusedMessage =
        "the OAuth authorization_endpoint is not an absolute https URL without user information; "
        + "the authorization was not started. Fix the server's OAuth settings.";

    /// <summary>Null when <paramref name="raw"/> is acceptable (and <paramref name="endpoint"/> is set); otherwise the reason category.</summary>
    public static string? RefusalReason(string? raw, out Uri? endpoint)
    {
        endpoint = null;
        if (string.IsNullOrEmpty(raw)) return "missing";
        foreach (var c in raw)
        {
            if (c <= ' ' || c == '\u007f' || (c >= '\u0080' && c <= '\u009f') || char.IsWhiteSpace(c)) return "control_or_whitespace";
            if (c == '\\') return "backslash";
        }
        if (!raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return "not_https";
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)) return "not_absolute";
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)) return "not_https";
        if (string.IsNullOrEmpty(uri.Host)) return "no_host";
        if (uri.UserInfo.Length > 0 || HasUserInfo(raw)) return "user_info";
        if (uri.Fragment.Length > 0 || raw.Contains('#')) return "fragment";
        endpoint = uri;
        return null;
    }

    // An '@' before the first '/', '?' or '#' after the scheme belongs to the authority: user information.
    private static bool HasUserInfo(string raw)
    {
        var rest = raw.AsSpan("https://".Length);
        var end = rest.IndexOfAny('/', '?', '#');
        var authority = end < 0 ? rest : rest[..end];
        return authority.IndexOf('@') >= 0;
    }
}
