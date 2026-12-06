namespace nashira_backend.Services.Net;

// Security:AllowInternalUrls turns off every SSRF check (UrlGuard and the pinned connector).
// It exists for local development against services on the same machine. In Production it
// would silently make every integration, MCP server and spec able to reach loopback, the
// metadata address and the private network, so the process refuses to start instead.
public static class EgressStartupCheck
{
    public const string AllowInternalUrlsKey = "Security:AllowInternalUrls";

    public static void ValidateForBoot(IConfiguration configuration, string environmentName)
    {
        if (!string.Equals(environmentName, Environments.Production, StringComparison.OrdinalIgnoreCase)) return;
        if (!configuration.GetValue<bool>(AllowInternalUrlsKey)) return;

        throw new InvalidOperationException(
            $"{AllowInternalUrlsKey} is true in the Production environment. It disables all SSRF protection " +
            "and is for local development only. Refusing to start: remove the setting (or set it to false) " +
            "for Production.");
    }
}
