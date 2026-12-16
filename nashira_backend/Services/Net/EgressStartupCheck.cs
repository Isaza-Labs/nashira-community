namespace nashira_backend.Services.Net;

// Boot-time checks for egress configuration. Program.cs runs ValidateForBoot right after the JWT
// check, before anything is built.
//
// Security:AllowInternalUrls turns off every SSRF check (UrlGuard and the pinned connector).
// It exists for local development against services on the same machine. In Production it
// would silently make every integration, MCP server and spec able to reach loopback, the
// metadata address and the private network, so the process refuses to start instead in every
// environment except Development (and Testing, the test host's). A literal "Production" check let
// Staging, "Prod" or "production-eu" boot with SSRF protection off.
//
// Ai:SelfBaseUrl is where the backend reaches its own API, and the one endpoint the
// trusted self-call transport may dial. It is validated here, in every environment, instead of
// when the first built-in tool call builds that transport: it must be an absolute http or https
// URL with a host and nothing else (no user info, query or fragment). A bad value refuses to boot.
public static class EgressStartupCheck
{
    public const string AllowInternalUrlsKey = "Security:AllowInternalUrls";
    public const string SelfBaseUrlKey = "Ai:SelfBaseUrl";

    // The only environments Security:AllowInternalUrls may be set in.
    private static readonly string[] DevelopmentOnlyEnvironments = [Environments.Development, "Testing"];

    public static void ValidateForBoot(IConfiguration configuration, string environmentName)
    {
        SelfEndpoint(configuration);

        if (!configuration.GetValue<bool>(AllowInternalUrlsKey)) return;
        if (DevelopmentOnlyEnvironments.Contains(environmentName.Trim(), StringComparer.OrdinalIgnoreCase)) return;

        throw new InvalidOperationException(
            $"{AllowInternalUrlsKey} is true in the {environmentName} environment. It disables all SSRF protection " +
            "and is for local development only. Refusing to start: remove the setting (or set it to false) " +
            "outside Development.");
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
