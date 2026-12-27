namespace nashira_backend.Services.Security;

// HTTP security headers on every backend response.
//
// The backend serves JSON, SSE streams, file downloads and (in Development only) the Scalar API docs at
// /scalar. None of the API responses is a document a browser should render, run script from or frame, so
// they get the tightest policy (default-src 'none'). The docs page is an HTML app that loads its own
// script and runs an inline configuration script, so /scalar gets a policy scoped to what it needs: its
// own origin plus inline script and style, never 'unsafe-eval'.
//
// Strict-Transport-Security is sent only when the request is HTTPS: directly, or through a proxy listed in
// Network:TrustedProxies whose X-Forwarded-Proto said https (UseForwardedHeaders rewrites Request.Scheme
// only for those, and runs first). Over plain HTTP it would be ignored by browsers anyway, and on a
// deployment that is reached over HTTP it must not be promised.
//
// The headers are set when the response starts (OnStarting), so they also cover responses written by the
// exception handler, which clears headers set earlier. A header a handler already set is left alone.
// Responses that pass through the frontend proxy keep these headers; the proxy fills in only the ones that
// are missing, so nothing is sent twice.
public static class SecurityHeaders
{
    public const string ApiContentSecurityPolicy =
        "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";

    public const string DocsContentSecurityPolicy =
        "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; "
        + "img-src 'self' data: blob:; font-src 'self' data:; connect-src 'self'; object-src 'none'; "
        + "frame-ancestors 'none'; base-uri 'self'; form-action 'self'";

    public const string PermissionsPolicy = "camera=(), microphone=(), geolocation=()";
    public const string ReferrerPolicy = "no-referrer";
    public const string HstsMaxAgeKey = "Security:HstsMaxAgeSeconds";
    public const int DefaultHstsMaxAgeSeconds = 31536000;

    public static IApplicationBuilder UseNashiraSecurityHeaders(this IApplicationBuilder app, IConfiguration configuration)
    {
        var hstsMaxAge = HstsMaxAge(configuration);
        return app.Use((context, next) =>
        {
            context.Response.OnStarting(static state =>
            {
                var (ctx, maxAge) = ((HttpContext, int))state;
                Apply(ctx, maxAge);
                return Task.CompletedTask;
            }, (context, hstsMaxAge));
            return next(context);
        });
    }

    // Security:HstsMaxAgeSeconds, read the way the frontend reads HSTS_MAX_AGE_SECONDS (security-headers.js), so
    // the one compose variable means the same on both: unset or empty is the default (one year), 0 turns HSTS
    // off. After trimming spaces, tabs and line breaks the value must be plain ASCII decimal digits no larger
    // than Int32.MaxValue; anything else (a sign, a decimal point, hex, an exponent, other digits or spaces, an
    // out-of-range number) falls back to the default instead of failing startup or turning HSTS off on one side
    // only.
    internal static int HstsMaxAge(IConfiguration configuration) => ParseHstsMaxAge(configuration[HstsMaxAgeKey]);

    internal static int ParseHstsMaxAge(string? value)
    {
        var raw = value?.Trim(' ', '\t', '\r', '\n');
        if (string.IsNullOrEmpty(raw)) return DefaultHstsMaxAgeSeconds;
        foreach (var c in raw)
            if (c is < '0' or > '9') return DefaultHstsMaxAgeSeconds;
        return int.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            ? seconds
            : DefaultHstsMaxAgeSeconds;
    }

    // Exposed for tests: the decision for one request, written onto its response.
    internal static void Apply(HttpContext context, int hstsMaxAgeSeconds = DefaultHstsMaxAgeSeconds)
    {
        var headers = context.Response.Headers;
        SetIfMissing(headers, "X-Content-Type-Options", "nosniff");
        SetIfMissing(headers, "X-Frame-Options", "DENY");
        SetIfMissing(headers, "Referrer-Policy", ReferrerPolicy);
        SetIfMissing(headers, "Permissions-Policy", PermissionsPolicy);
        SetIfMissing(headers, "Content-Security-Policy",
            IsDocsPath(context.Request.Path) ? DocsContentSecurityPolicy : ApiContentSecurityPolicy);
        if (context.Request.IsHttps && hstsMaxAgeSeconds > 0)
            SetIfMissing(headers, "Strict-Transport-Security", $"max-age={hstsMaxAgeSeconds}");
    }

    internal static bool IsDocsPath(PathString path) =>
        path.StartsWithSegments("/scalar", StringComparison.OrdinalIgnoreCase);

    private static void SetIfMissing(IHeaderDictionary headers, string name, string value)
    {
        if (!headers.ContainsKey(name)) headers[name] = value;
    }
}
