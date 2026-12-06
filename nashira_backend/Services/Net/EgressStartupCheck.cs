namespace nashira_backend.Services.Net;

// Boot-time checks for egress configuration. Program.cs runs ValidateForBoot right after the JWT
// check, before anything is built.
//
// Security:AllowInternalUrls turns off every SSRF check (UrlGuard and the pinned connector).
// It exists for local development against services on the same machine. In Production it
// would silently make every integration, MCP server and spec able to reach loopback, the
// metadata address and the private network, so the process refuses to start instead.
// (Staging is allowed, as in P0; whether to refuse it everywhere but Development is a decision
// for Hector.)
//
// Ai:SelfBaseUrl (fix round 1) is where the backend reaches its own API, and the one endpoint the
// trusted self-call transport may dial. It is validated here, in every environment, instead of
// when the first built-in tool call builds that transport: it must be an absolute http or https
// URL with a host and nothing else (no user info, query or fragment). A bad value refuses to boot.
public static class EgressStartupCheck
{
    public const string AllowInternalUrlsKey = "Security:AllowInternalUrls";
    public const string SelfBaseUrlKey = "Ai:SelfBaseUrl";

    public static void ValidateForBoot(IConfiguration configuration, string environmentName)
    {
        SelfEndpoint(configuration);

        if (!string.Equals(environmentName, Environments.Production, StringComparison.OrdinalIgnoreCase)) return;
        if (!configuration.GetValue<bool>(AllowInternalUrlsKey)) return;

        throw new InvalidOperationException(
            $"{AllowInternalUrlsKey} is true in the Production environment. It disables all SSRF protection " +
            "and is for local development only. Refusing to start: remove the setting (or set it to false) " +
            "for Production.");
    }

    /// <summary>
    /// The validated self endpoint (scheme, IDN host, port) from Ai:SelfBaseUrl, or the documented
    /// default when unset. Throws InvalidOperationException for anything else. The value itself is not
    /// repeated in the message.
    /// </summary>
    public static (string Scheme, string Host, int Port) SelfEndpoint(IConfiguration configuration)
    {
        var raw = Ai.RestExecutor.RestOperationExecutor.ResolveSelfBaseUrl(configuration);
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrEmpty(uri.IdnHost)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new InvalidOperationException(
                $"{SelfBaseUrlKey} must be an absolute http or https URL with a host and no user info, query " +
                "or fragment. Refusing to start.");
        }
        return (uri.Scheme, uri.IdnHost, uri.Port);
    }
}
