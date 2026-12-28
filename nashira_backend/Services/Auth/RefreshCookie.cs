namespace nashira_backend.Services.Auth;

// The browser's refresh token lives in an HttpOnly cookie, never in page script or browser storage.
//
//   nashira_refresh=<token>; Path=/api/auth; HttpOnly; SameSite=Strict; Secure (when the request is HTTPS)
//
// Secure follows Request.IsHttps, which UseForwardedHeaders rewrites from X-Forwarded-Proto only for the
// proxies an operator listed in Network:TrustedProxies (the shipped frontend proxy sets that header). The
// path keeps the cookie off every request but the auth endpoints that need it.
//
// A request opts into the cookie with the X-Nashira-Session: cookie header. Login then sets the cookie and
// leaves the token out of the JSON body; refresh reads it, rotates it in the cookie and leaves the new one
// out of the body; logout revokes it and clears it. Without the header the body contract is unchanged:
// API and CLI clients send refresh_token in the body and get the new one back in the body, and no cookie is
// read or written for them.
//
// CSRF. The cookie authenticates refresh and (with the bearer token) logout, so a cross-site request must
// not be able to use it. Three layers, each enough on its own in a current browser:
//   1. SameSite=Strict: the browser does not attach the cookie to a request started by another site.
//   2. The custom header is required before the cookie is read or written. A cross-site HTML form cannot
//      set a request header, and a cross-site fetch that sets one needs a CORS preflight, which only the
//      origins in Cors:AllowedOrigins pass.
//   3. Sec-Fetch-Site, when the browser sends it, must be same-origin. It is a header page script cannot
//      set, and the frontend proxy forwards it unchanged (it removes Origin and Referer, which is why an
//      Origin check would see nothing here).
public static class RefreshCookie
{
    public const string Name = "nashira_refresh";
    public const string Path = "/api/auth";
    public const string SessionHeader = "X-Nashira-Session";
    public const string SessionHeaderValue = "cookie";
    public const string CrossSiteError = "cross_site_request_refused";

    /// <summary>The request asked for the browser (cookie) session.</summary>
    public static bool Requested(HttpRequest request) =>
        string.Equals(request.Headers[SessionHeader].ToString().Trim(), SessionHeaderValue, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when the browser says the request came from another origin (Sec-Fetch-Site present and not
    /// same-origin). A missing header is not a refusal: older browsers and non-browser clients do not send
    /// it, and layers 1 and 2 still hold for them.
    /// </summary>
    public static bool IsCrossSite(HttpRequest request)
    {
        var site = request.Headers["Sec-Fetch-Site"].ToString().Trim();
        return site.Length > 0 && !string.Equals(site, "same-origin", StringComparison.OrdinalIgnoreCase);
    }

    public static string? Read(HttpRequest request) =>
        request.Cookies.TryGetValue(Name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    public static void Set(HttpResponse response, HttpRequest request, string rawToken, DateTimeOffset expires) =>
        response.Cookies.Append(Name, rawToken, Options(request, expires));

    public static void Clear(HttpResponse response, HttpRequest request) =>
        response.Cookies.Delete(Name, Options(request, DateTimeOffset.UnixEpoch));

    private static CookieOptions Options(HttpRequest request, DateTimeOffset expires) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        Secure = request.IsHttps,
        Path = Path,
        Expires = expires,
        IsEssential = true,
    };
}
