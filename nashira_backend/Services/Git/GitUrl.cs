using System.Text.RegularExpressions;

namespace nashira_backend.Services.Git;

// One canonical form of a repository URL, used for storage, the URL guard, the remote libgit2 is
// pointed at, the credential scope and the transport callbacks, so all of them judge the same host.
//
// Accepted: https:// only, a host, an optional non-default port, a path and query. Refused: any other
// scheme, user information (a name or password in the URL would bypass the credential store and be
// returned to every viewer), an empty host, '%' or '@' anywhere in the authority (percent-encoded or
// ambiguous authority syntax), backslashes, whitespace and control characters, fragments and IPv6 zone
// ids. The host is the IDN (punycode) form; IP literals come out in the form System.Uri normalizes them
// to (dotted decimal for the shorthand and hex IPv4 spellings, compressed lowercase for IPv6).
public static partial class GitUrl
{
    public const string InvalidCode = "git_url_invalid";
    public const string InvalidMessage =
        "url must be an https:// URL with a host and no user name or password (ssh and git:// are not supported)";
    public const string StoredInvalidMessage =
        "the stored repository URL is not allowed (it must be https:// with a host and no user name or password); "
        + "update the repository URL";

    /// <summary>
    /// The canonical URL and the host the scope and callbacks compare (no brackets for IPv6), or false.
    /// </summary>
    public static bool TryCanonicalize(string? raw, out string canonical, out string host)
    {
        canonical = string.Empty;
        host = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var text = raw.Trim();
        if (text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\')) return false;
        if (!text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return false;

        var rest = text["https://".Length..];
        var end = rest.IndexOfAny(['/', '?', '#']);
        var authority = end < 0 ? rest : rest[..end];
        if (authority.Length == 0 || authority.Contains('@') || authority.Contains('%')) return false;

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment)) return false;
        if (uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6)) return false;

        var idn = uri.IdnHost;
        if (idn.Length == 0) return false;
        host = idn.Trim('[', ']').ToLowerInvariant();
        if (host.Length == 0) return false;
        var hostForUrl = uri.HostNameType == UriHostNameType.IPv6 ? $"[{host}]" : host;
        var port = uri.IsDefaultPort ? string.Empty : ":" + uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        canonical = $"https://{hostForUrl}{port}{uri.PathAndQuery}";
        return true;
    }

    [GeneratedRegex(@"^([a-zA-Z][a-zA-Z0-9+.\-]*://)[^/?#]*@")]
    private static partial Regex UserInfoPrefix();

    /// <summary>
    /// The URL with any user information removed, for responses and exports of rows stored before URLs
    /// were canonicalized. A URL that is already canonical comes back unchanged.
    /// </summary>
    public static string WithoutUserInfo(string? url)
    {
        if (string.IsNullOrEmpty(url)) return string.Empty;
        return UserInfoPrefix().Replace(url, "$1");
    }
}
