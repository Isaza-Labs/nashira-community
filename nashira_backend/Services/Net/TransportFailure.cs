using System.Net.Sockets;

namespace nashira_backend.Services.Net;

/// <summary>
/// Fixed text for a failed outbound request. The transport's own exception text names the destination
/// (<c>host:port</c>), and with a private network allowed, "connection refused" against "timed out" is a port scanner's
/// answer; so what is shown, stored or returned to a caller is a category only. Operators find the detail in the logs
/// by the exception type and the reference the caller logs next to it.
/// </summary>
public static class TransportFailure
{
    /// <summary>A fixed sentence for <paramref name="ex"/>, never containing a host, address, port or URL.</summary>
    public static string Describe(Exception ex)
    {
        // Our own exceptions carry fixed text written for the caller.
        if (ex is ResponseTooLargeException) return "the remote response was larger than allowed";
        if (ex is Exceptions.ValidationException or Mcp.McpOAuthFailedException) return ex.Message;

        var http = ex as HttpRequestException ?? ex.InnerException as HttpRequestException;
        if (http is not null)
        {
            return http.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "the remote host name could not be resolved",
                HttpRequestError.ConnectionError => "could not connect to the remote server",
                HttpRequestError.SecureConnectionError => "the TLS connection to the remote server failed",
                HttpRequestError.HttpProtocolError or HttpRequestError.InvalidResponse
                    or HttpRequestError.ResponseEnded => "the remote server sent an invalid or incomplete response",
                HttpRequestError.ConfigurationLimitExceeded => "the remote response exceeded a configured limit",
                _ when http.StatusCode is { } status => $"the remote server answered HTTP {(int)status}",
                _ => "the request to the remote server failed",
            };
        }
        if (ex is TimeoutException or TaskCanceledException) return "the remote server did not answer in time";
        if (ex is SocketException or IOException) return "the connection to the remote server failed";
        return "the request to the remote server failed";
    }
}
