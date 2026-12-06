using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace nashira_backend.Configuration;

// Body size limits for the Hybrid integrations endpoints (mcp.json paste, OpenAPI import,
// grants, approvals). Most endpoints run with the server default (about 30 MB); the webhook
// ingress has its own 256 KiB cap (WorkflowWebhookController). The new endpoints take untrusted
// documents and get a small explicit cap instead. Existing endpoints are not changed.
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
/// Caps a controller's or action's request body at <c>maxBytes</c> and answers 413
/// (problem+json, <c>payload_too_large</c>) when it is larger, before model binding.
/// <list type="bullet">
/// <item>A declared Content-Length over the limit is refused before anything reads the body.</item>
/// <item>Otherwise, unless the request cannot have a body, the filter itself reads at most
/// <c>maxBytes + 1</c> bytes in total and passes model binding an in-memory copy. Whether a body
/// may be present is asked of the server (IHttpRequestBodyDetectionFeature), not inferred from
/// HTTP/1.1 framing headers, so HTTP/2 and HTTP/3 bodies with neither Content-Length nor
/// Transfer-Encoding are read and capped the same way. When the server cannot say, the body is
/// read (an absent body reads as zero bytes): fail closed.</item>
/// <item>The server's per-request limit is lowered too when it can be; a server-level 413 that
/// trips anyway becomes the same 413 instead of a 500.</item>
/// <item>It runs after the global ModuleAvailabilityFilter (order 0), so a disabled module still
/// answers 503 without the body being read.</item>
/// <item>On a controller and an action at once, only the most specific one (the action's) acts,
/// as with ASP.NET Core's [RequestSizeLimit]: one read, one possible 413, and an action can set a
/// larger limit than its controller's default.</item>
/// </list>
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class BoundedRequestBodyAttribute(long maxBytes) : Attribute, IAsyncResourceFilter, IOrderedFilter
{
    public const string Code = "payload_too_large";

    /// <summary>After the global filters at order 0 (ModuleAvailabilityFilter); still a resource filter, so before model binding.</summary>
    public const int FilterOrder = 10;

    private const int ChunkSize = 16 * 1024;

    public long MaxBytes { get; } = maxBytes > 0
        ? maxBytes
        : throw new ArgumentOutOfRangeException(nameof(maxBytes), "the limit must be positive");

    public int Order => FilterOrder;

    // limit + 1, saturating at long.MaxValue (a limit of long.MaxValue must not wrap to a negative cap).
    private long ReadCap => MaxBytes == long.MaxValue ? long.MaxValue : MaxBytes + 1;

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        // Controller + action: only the last (most specific) instance in the pipeline acts.
        if (!ReferenceEquals(context.Filters.OfType<BoundedRequestBodyAttribute>().LastOrDefault(), this))
        {
            await next();
            return;
        }

        var http = context.HttpContext;
        var request = http.Request;

        if (request.ContentLength is long length && length > MaxBytes)
        {
            context.Result = TooLarge(http);
            return;
        }

        // The filter's own count decides; the server's ceiling is defence in depth only, and only
        // where the server counts exactly what the filter counts: a body with a declared length. It
        // goes to limit + 1, lower only (a stricter ceiling stays). Fix round 2: lowering it for a
        // chunked or unframed body refused a body of exactly the limit, because Kestrel's chunked
        // limit check trips before the filter's limit + 1 read (observed with limit and with
        // limit + 1). Those bodies are bounded by the filter's read, which never asks for more than
        // limit + 1 bytes and runs before anything else reads the body.
        var feature = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (request.ContentLength is not null
            && feature is { IsReadOnly: false }
            && (feature.MaxRequestBodySize is null || feature.MaxRequestBodySize > ReadCap))
        {
            feature.MaxRequestBodySize = ReadCap;
        }

        if (MayHaveBody(http))
        {
            var buffer = new MemoryStream();
            var keep = false;
            try
            {
                var chunk = new byte[ChunkSize];
                while (true)
                {
                    // Never ask for more than one byte past the limit in total (overflow-safe).
                    var allowance = (int)Math.Min(chunk.Length, ReadCap - buffer.Length);
                    var read = await request.Body.ReadAsync(chunk.AsMemory(0, allowance), http.RequestAborted);
                    if (read == 0) break;
                    buffer.Write(chunk, 0, read);
                    if (buffer.Length > MaxBytes)
                    {
                        context.Result = TooLarge(http);
                        return;
                    }
                }
                keep = true;
            }
            catch (Exception ex) when (IsTooLarge(ex))
            {
                context.Result = TooLarge(http);
                return;
            }
            finally
            {
                if (!keep) buffer.Dispose();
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

    // A declared zero length is the only framing that proves there is no body. Otherwise the
    // server's own body detection decides (HTTP/1.1, HTTP/2 and HTTP/3 alike); without it, read.
    internal static bool MayHaveBody(HttpContext http)
    {
        // Content-Length: 0 together with Transfer-Encoding is contradictory framing; read it (fail closed).
        if (http.Request.ContentLength == 0 && http.Request.Headers.TransferEncoding.Count == 0) return false;
        return http.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody ?? true;
    }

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
