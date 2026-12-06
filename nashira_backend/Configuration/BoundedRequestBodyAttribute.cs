using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace nashira_backend.Configuration;

// Body size limits for the Hybrid integrations endpoints (mcp.json paste, OpenAPI import,
// grants, approvals). Nothing in the backend set a request size limit before, so the server
// default (about 30 MB) applied to every endpoint; the new endpoints take untrusted documents
// and get a small explicit cap instead. Existing endpoints are not changed.
public static class RequestBodyLimits
{
    /// <summary>Small JSON commands: grants, tier overrides, approval decisions.</summary>
    public const long HubCommand = 16 * 1024;

    /// <summary>A pasted mcp.json (PLAN §3.3).</summary>
    public const long McpJsonPaste = 64 * 1024;

    /// <summary>An uploaded OpenAPI document (PLAN §3.4).</summary>
    public const long OpenApiSpec = 2 * 1024 * 1024;
}

/// <summary>
/// Caps a controller's or action's request body at <c>maxBytes</c> and answers 413 when it is larger.
/// A declared Content-Length over the limit is refused before anything reads the body. A body without
/// a length (chunked) is capped through the server's per-request limit, and a read that runs past it
/// is refused while it is read, before model binding sees it: the filter reads at most the limit plus
/// one byte and passes model binding an in-memory copy. A server-level read limit that trips anyway
/// is turned into the same 413 instead of a 500.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class BoundedRequestBodyAttribute(long maxBytes) : Attribute, IAsyncResourceFilter, IOrderedFilter
{
    public const string Code = "payload_too_large";

    public long MaxBytes { get; } = maxBytes > 0
        ? maxBytes
        : throw new ArgumentOutOfRangeException(nameof(maxBytes), "the limit must be positive");

    // Run before other resource filters, and therefore before model binding reads the body.
    public int Order => int.MinValue + 100;

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var http = context.HttpContext;
        var request = http.Request;

        if (request.ContentLength is long length && length > MaxBytes)
        {
            context.Result = TooLarge(http);
            return;
        }

        var feature = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false }
            && (feature.MaxRequestBodySize is null || feature.MaxRequestBodySize > MaxBytes))
        {
            // Lower only: a stricter limit already in place stays.
            feature.MaxRequestBodySize = MaxBytes;
        }

        // Read the body here, at most MaxBytes + 1 bytes, and hand model binding an in-memory copy.
        // This decides "too large" in one place whatever the body's framing (Content-Length or
        // chunked) and however a formatter would report a failed read. The limits are small.
        if (HasBody(request))
        {
            var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            try
            {
                int read;
                while ((read = await request.Body.ReadAsync(chunk, http.RequestAborted)) > 0)
                {
                    if (buffer.Length + read > MaxBytes)
                    {
                        context.Result = TooLarge(http);
                        return;
                    }
                    buffer.Write(chunk, 0, read);
                }
            }
            catch (Exception ex) when (IsTooLarge(ex))
            {
                context.Result = TooLarge(http);
                return;
            }
            buffer.Position = 0;
            request.Body = buffer;
            http.Response.RegisterForDispose(buffer);
        }

        var executed = await next();
        if (executed.Exception is { } error && !executed.ExceptionHandled && IsTooLarge(error))
        {
            executed.Result = TooLarge(http);
            executed.ExceptionHandled = true;
        }
    }

    private static bool HasBody(HttpRequest request) =>
        request.Headers.TransferEncoding.Count > 0 || request.ContentLength is > 0;

    internal static bool IsTooLarge(Exception error)
    {
        for (var e = error; e is not null; e = e.InnerException)
            if (e is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge })
                return true;
        return false;
    }

    private static ObjectResult TooLarge(HttpContext http) => new(new
    {
        type = "https://httpstatuses.io/413",
        title = Code,
        status = StatusCodes.Status413PayloadTooLarge,
        detail = "the request body is larger than this endpoint accepts",
        error = "the request body is larger than this endpoint accepts",
        code = Code,
        trace_id = http.TraceIdentifier,
    })
    {
        StatusCode = StatusCodes.Status413PayloadTooLarge,
        ContentTypes = { "application/problem+json" },
    };
}
