using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using nashira_backend.Configuration;
using nashira_backend.Configuration.Modules;
using nashira_backend.Services.Modules;

namespace nashira_backend.Tests.Security.Integrations;

// Hybrid P0 (+ fix round 1): [BoundedRequestBody] caps a request body and answers 413 before model
// binding, whatever the body's framing; runs after the module gate; and acts once when stacked.
public class BoundedRequestBodyTests : IAsyncLifetime
{
    private WebApplication? _app;
    private HttpClient? _http;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddControllers(options =>
                // The real global module gate, registered as Program.cs does (order 0). Automation is off.
                options.Filters.Add(new ModuleAvailabilityFilter(ModuleSelection.Parse("chat,ai-studio,integrations"))))
            .AddApplicationPart(typeof(BoundedBodyProbeController).Assembly);
        _app = builder.Build();
        _app.MapControllers();
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
    }

    public async Task DisposeAsync()
    {
        _http?.Dispose();
        if (_app is not null) await _app.DisposeAsync();
    }

    private static string Json(int padding) => JsonSerializer.Serialize(new { pad = new string('a', padding) });

    // Every request carries its own id; the probe records ids, so no test sees another's hits.
    private async Task<(HttpResponseMessage Response, string Id)> PostAsync(string path, HttpContent content)
    {
        var id = Guid.NewGuid().ToString("N");
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        request.Headers.Add(ProbeControllerBase.IdHeader, id);
        return (await _http!.SendAsync(request), id);
    }

    private static async Task AssertTooLarge(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(BoundedRequestBodyAttribute.Code, problem.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_body_within_the_limit_reaches_the_action()
    {
        var (response, id) = await PostAsync("/p0-probe/bounded", new StringContent(Json(100), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"pad_length\":100", await response.Content.ReadAsStringAsync());
        Assert.True(ProbeControllerBase.Ran(id));
    }

    [Fact]
    public async Task A_declared_length_over_the_limit_is_413_and_the_action_never_runs()
    {
        var (response, id) = await PostAsync("/p0-probe/bounded", new StringContent(Json(2000), Encoding.UTF8, "application/json"));
        await AssertTooLarge(response);
        Assert.False(ProbeControllerBase.Ran(id));
    }

    [Fact]
    public async Task A_chunked_body_over_the_limit_is_413_and_the_action_never_runs()
    {
        var (response, id) = await PostAsync("/p0-probe/bounded", new ChunkedContent(Encoding.UTF8.GetBytes(Json(5000))));
        await AssertTooLarge(response);
        Assert.False(ProbeControllerBase.Ran(id));
    }

    [Fact]
    public async Task A_chunked_body_within_the_limit_reaches_the_action()
    {
        var (response, id) = await PostAsync("/p0-probe/bounded", new ChunkedContent(Encoding.UTF8.GetBytes(Json(50))));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(ProbeControllerBase.Ran(id));
    }

    [Fact]
    public async Task An_unbounded_action_is_unchanged()
    {
        var (response, id) = await PostAsync("/p0-probe/unbounded", new StringContent(Json(5000), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(ProbeControllerBase.Ran(id));
    }

    // Fix round 1 (Gemini MF-2): a disabled module answers 503 before the size filter reads anything.
    [Fact]
    public async Task A_disabled_module_answers_503_not_413_even_for_an_oversize_body()
    {
        var (response, id) = await PostAsync("/p0-probe/module-off", new ChunkedContent(Encoding.UTF8.GetBytes(Json(5000))));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains(ModuleAvailabilityFilter.ModuleDisabledCode, await response.Content.ReadAsStringAsync());
        Assert.False(ProbeControllerBase.Ran(id));
    }

    [Fact]
    public void The_size_filter_is_ordered_after_the_global_module_gate()
        => Assert.True(BoundedRequestBodyAttribute.FilterOrder > 0); // filters added with Filters.Add are order 0

    // Fix round 1 (Gemini MF-2): controller 64 bytes, action 1024 bytes. The action's limit applies.
    [Fact]
    public async Task On_controller_and_action_the_action_limit_wins()
    {
        var (ok, okId) = await PostAsync("/p0-stacked/larger", new StringContent(Json(500), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.True(ProbeControllerBase.Ran(okId));

        var (tooLarge, tooLargeId) = await PostAsync("/p0-stacked/larger", new ChunkedContent(Encoding.UTF8.GetBytes(Json(2000))));
        await AssertTooLarge(tooLarge);
        Assert.False(ProbeControllerBase.Ran(tooLargeId));

        // An action without its own attribute gets the controller's limit.
        var (inherited, inheritedId) = await PostAsync("/p0-stacked/inherited", new StringContent(Json(500), Encoding.UTF8, "application/json"));
        await AssertTooLarge(inherited);
        Assert.False(ProbeControllerBase.Ran(inheritedId));
    }

    [Fact]
    public void The_limit_must_be_positive_and_the_hub_limits_are_the_plan_values()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedRequestBodyAttribute(0));
        Assert.Equal(64 * 1024, RequestBodyLimits.McpJsonPaste);
        Assert.Equal(2 * 1024 * 1024, RequestBodyLimits.OpenApiSpec);
    }

    // ── filter-level tests: framings Kestrel's HTTP/1.1 client cannot produce ──────────────

    private sealed class FilterRun
    {
        public bool NextRan;
        public IActionResult? Result;
        public string? BodySeenByNext;
    }

    private static async Task<FilterRun> RunFilters(HttpContext http, params BoundedRequestBodyAttribute[] filters)
    {
        var actionContext = new ActionContext(http, new RouteData(), new ControllerActionDescriptor());
        var filterList = new List<IFilterMetadata>(filters);
        var run = new FilterRun();

        // Run the filters as MVC would: each one's next() invokes the following one, then the action.
        async Task<ResourceExecutedContext> Invoke(int i)
        {
            if (i == filters.Length)
            {
                run.NextRan = true;
                // Bounded, so a regressed filter that lets an endless body through fails here
                // instead of running the test host out of memory.
                var seen = new char[1024 * 1024];
                var n = await new StreamReader(http.Request.Body).ReadBlockAsync(seen, 0, seen.Length);
                run.BodySeenByNext = new string(seen, 0, n);
                return new ResourceExecutedContext(actionContext, filterList);
            }
            var context = new ResourceExecutingContext(actionContext, filterList, new List<IValueProviderFactory>());
            ResourceExecutedContext? executed = null;
            await filters[i].OnResourceExecutionAsync(context, async () => executed = await Invoke(i + 1));
            run.Result ??= context.Result;
            return executed ?? new ResourceExecutedContext(actionContext, filterList) { Result = context.Result };
        }

        await Invoke(0);
        return run;
    }

    // An HTTP/2 or HTTP/3 request: neither Content-Length nor Transfer-Encoding.
    private static DefaultHttpContext NoFramingRequest(string protocol, Stream body, bool? canHaveBody, IHttpMaxRequestBodySizeFeature? limit)
    {
        var http = new DefaultHttpContext();
        http.Request.Protocol = protocol;
        http.Request.Method = "POST";
        http.Request.Body = body;
        if (canHaveBody is { } can) http.Features.Set<IHttpRequestBodyDetectionFeature>(new BodyDetection(can));
        http.Features.Set(limit);
        Assert.Null(http.Request.ContentLength);
        Assert.Equal(0, http.Request.Headers.TransferEncoding.Count);
        return http;
    }

    public static TheoryData<string, bool?, string> UnframedOversize => new()
    {
        // protocol, CanHaveBody (null = feature absent), server limit feature
        { "HTTP/2", true, "absent" },
        { "HTTP/2", true, "read-only" },
        { "HTTP/2", true, "writable" },
        { "HTTP/3", true, "absent" },
        { "HTTP/3", true, "read-only" },
        { "HTTP/2", null, "absent" },   // no detection feature at all: read anyway (fail closed)
    };

    [Theory]
    [MemberData(nameof(UnframedOversize))]
    public async Task An_unframed_oversize_body_is_413_and_the_action_never_runs(string protocol, bool? canHaveBody, string limitFeature)
    {
        IHttpMaxRequestBodySizeFeature? limit = limitFeature switch
        {
            "read-only" => new BodyLimit(isReadOnly: true),
            "writable" => new BodyLimit(isReadOnly: false),
            _ => null,
        };
        var http = NoFramingRequest(protocol, new CountingStream(Encoding.UTF8.GetBytes(Json(5000))), canHaveBody, limit);

        var run = await RunFilters(http, new BoundedRequestBodyAttribute(1024));

        Assert.False(run.NextRan);
        var result = Assert.IsType<ObjectResult>(run.Result);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, result.StatusCode);
        Assert.Contains("application/problem+json", result.ContentTypes);
        Assert.Contains(BoundedRequestBodyAttribute.Code, JsonSerializer.Serialize(result.Value));
        // No declared length: the server ceiling is left alone, the filter's read is the bound (fix round 2).
        if (limit is BodyLimit { IsReadOnly: false } writable) Assert.Equal(30_000_000, writable.MaxRequestBodySize);
        if (limit is BodyLimit { IsReadOnly: true } readOnly) Assert.Equal(30_000_000, readOnly.MaxRequestBodySize);
    }

    [Theory]
    [InlineData("HTTP/2")]
    [InlineData("HTTP/3")]
    public async Task An_unframed_body_within_the_limit_reaches_the_action_intact(string protocol)
    {
        var json = Json(100);
        var http = NoFramingRequest(protocol, new CountingStream(Encoding.UTF8.GetBytes(json)), canHaveBody: true, limit: null);

        var run = await RunFilters(http, new BoundedRequestBodyAttribute(1024));

        Assert.True(run.NextRan);
        Assert.Null(run.Result);
        Assert.Equal(json, run.BodySeenByNext);
    }

    [Fact]
    public async Task A_request_the_server_says_has_no_body_is_left_to_the_action()
    {
        var body = new CountingStream(Encoding.UTF8.GetBytes(Json(5000)));
        var http = NoFramingRequest("HTTP/2", body, canHaveBody: false, limit: null);

        var run = await RunFilters(http, new BoundedRequestBodyAttribute(1024));

        Assert.True(run.NextRan);
        Assert.Null(run.Result);
        // The filter read nothing; whatever was read, the action read it from the original stream.
        Assert.Same(body, http.Request.Body);
    }

    // The read never asks for more than limit + 1 bytes in total, even from an endless body.
    [Theory]
    [InlineData(1L)]
    [InlineData(1024L)]
    [InlineData(16 * 1024L)]      // exactly one chunk
    [InlineData(16 * 1024L + 7)]  // a chunk and a bit
    public async Task The_read_stops_at_one_byte_past_the_limit(long limit)
    {
        var endless = new EndlessStream();
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.Body = endless;

        var run = await RunFilters(http, new BoundedRequestBodyAttribute(limit));

        Assert.False(run.NextRan);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, Assert.IsType<ObjectResult>(run.Result).StatusCode);
        Assert.Equal(limit + 1, endless.BytesRequested);
    }

    // Stacked in one pipeline: only the most specific (last) instance reads, and it reads once.
    [Fact]
    public async Task Stacked_filters_read_once_and_the_most_specific_limit_applies()
    {
        var bytes = Encoding.UTF8.GetBytes(Json(500));
        var counting = new CountingStream(bytes);
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.Body = counting;

        var run = await RunFilters(http, new BoundedRequestBodyAttribute(64), new BoundedRequestBodyAttribute(1024));

        Assert.True(run.NextRan);
        Assert.Null(run.Result);
        Assert.Equal(bytes.Length, counting.BytesRead); // the original stream was read exactly once
        Assert.NotSame(counting, http.Request.Body);    // by the filter, into its copy
        Assert.Equal(Encoding.UTF8.GetString(bytes), run.BodySeenByNext);

        var tooLarge = new DefaultHttpContext();
        tooLarge.Request.Method = "POST";
        tooLarge.Request.Body = new CountingStream(Encoding.UTF8.GetBytes(Json(2000)));
        var refused = await RunFilters(tooLarge, new BoundedRequestBodyAttribute(64), new BoundedRequestBodyAttribute(1024));
        Assert.False(refused.NextRan);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, Assert.IsType<ObjectResult>(refused.Result).StatusCode);
    }

    // ── fix round 2 ───────────────────────────────────────────────────────

    // Grok r2 #1: a chunked body of exactly the limit was 413 on Kestrel, because the server ceiling
    // was set to the limit while the filter reads one byte more. Both framings, exact and one over.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Exactly_the_limit_passes_and_one_byte_more_is_413_for_both_framings(bool chunked)
    {
        HttpContent Body(int bytes)
        {
            var json = Encoding.UTF8.GetBytes(Json(bytes - Json(0).Length));
            Assert.Equal(bytes, json.Length);
            return chunked ? new ChunkedContent(json) : new ByteArrayContent(json) { Headers = { ContentType = new("application/json") } };
        }

        var (exact, exactId) = await PostAsync("/p0-probe/bounded", Body(1024));
        Assert.Equal(HttpStatusCode.OK, exact.StatusCode);
        Assert.True(ProbeControllerBase.Ran(exactId));

        var (over, overId) = await PostAsync("/p0-probe/bounded", Body(1025));
        await AssertTooLarge(over);
        Assert.False(ProbeControllerBase.Ran(overId));
    }

    // With a declared length the server ceiling goes to limit + 1 (only ever down); without one it
    // is left alone and the filter's own capped read decides.
    [Fact]
    public async Task The_server_ceiling_goes_to_limit_plus_one_for_a_declared_length_and_only_ever_down()
    {
        DefaultHttpContext Declared(BodyLimit limit, int bytes)
        {
            var body = Encoding.UTF8.GetBytes(Json(bytes));
            var http = NoFramingRequest("HTTP/1.1", new CountingStream(body), canHaveBody: true, limit: limit);
            http.Request.ContentLength = body.Length;
            return http;
        }

        var higher = new BodyLimit(isReadOnly: false) { MaxRequestBodySize = 30_000_000 };
        await RunFilters(Declared(higher, 10), new BoundedRequestBodyAttribute(100));
        Assert.Equal(101, higher.MaxRequestBodySize);

        var stricter = new BodyLimit(isReadOnly: false) { MaxRequestBodySize = 50 };
        await RunFilters(Declared(stricter, 10), new BoundedRequestBodyAttribute(100));
        Assert.Equal(50, stricter.MaxRequestBodySize);

        var untouched = new BodyLimit(isReadOnly: false) { MaxRequestBodySize = 30_000_000 };
        var unframed = NoFramingRequest("HTTP/2", new CountingStream(Encoding.UTF8.GetBytes(Json(10))), canHaveBody: true, limit: untouched);
        await RunFilters(unframed, new BoundedRequestBodyAttribute(100));
        Assert.Equal(30_000_000, untouched.MaxRequestBodySize);
    }

    // Gemini NEW-5: a limit of long.MaxValue must not wrap the read cap negative.
    [Fact]
    public async Task A_limit_of_long_max_value_reads_the_body_normally()
    {
        var json = Json(500);
        var http = NoFramingRequest("HTTP/2", new CountingStream(Encoding.UTF8.GetBytes(json)), canHaveBody: true,
            limit: new BodyLimit(isReadOnly: false));

        var run = await RunFilters(http, new BoundedRequestBodyAttribute(long.MaxValue));

        Assert.True(run.NextRan);
        Assert.Equal(json, run.BodySeenByNext);
    }

    // Gemini NEW-5: Content-Length: 0 with Transfer-Encoding is contradictory; the body is read and capped.
    [Fact]
    public async Task A_zero_length_with_transfer_encoding_is_still_read_and_capped()
    {
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.ContentLength = 0;
        http.Request.Headers.TransferEncoding = "chunked";
        http.Request.Body = new CountingStream(Encoding.UTF8.GetBytes(Json(5000)));

        var run = await RunFilters(http, new BoundedRequestBodyAttribute(1024));

        Assert.False(run.NextRan);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, Assert.IsType<ObjectResult>(run.Result).StatusCode);
    }

    // ── doubles ────────────────────────────────────────────────────────────

    private sealed class BodyDetection(bool canHaveBody) : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody { get; } = canHaveBody;
    }

    private sealed class BodyLimit(bool isReadOnly) : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly { get; } = isReadOnly;
        public long? MaxRequestBodySize { get; set; } = 30_000_000;
    }

    // Wraps a private MemoryStream; every read path counts once.
    private sealed class CountingStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream _inner = new(bytes);
        public long BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) { var n = _inner.Read(buffer, offset, count); BytesRead += n; return n; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var n = _inner.Read(buffer.Span);
            BytesRead += n;
            return ValueTask.FromResult(n);
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => Task.FromResult(Read(buffer, offset, count));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // Returns as many bytes as asked for, forever, and records the total asked for.
    private sealed class EndlessStream : Stream
    {
        public long BytesRequested { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) { BytesRequested += count; buffer.AsSpan(offset, count).Fill((byte)'a'); return count; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            BytesRequested += buffer.Length;
            buffer.Span.Fill((byte)'a');
            return ValueTask.FromResult(buffer.Length);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // No length: forces Transfer-Encoding: chunked.
    private sealed class ChunkedContent : HttpContent
    {
        private readonly byte[] _bytes;

        public ChunkedContent(byte[] bytes)
        {
            _bytes = bytes;
            Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(_bytes, 0, _bytes.Length);
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}

public abstract class ProbeControllerBase : ControllerBase
{
    public const string IdHeader = "X-Probe-Id";
    private static readonly ConcurrentDictionary<string, bool> Hits = new();

    public static bool Ran(string id) => Hits.ContainsKey(id);

    protected OkObjectResult Record(JsonElement body)
    {
        if (Request.Headers.TryGetValue(IdHeader, out var id)) Hits[id.ToString()] = true;
        return Ok(new { pad_length = body.GetProperty("pad").GetString()!.Length });
    }
}

[ApiController]
[Route("p0-probe")]
public sealed class BoundedBodyProbeController : ProbeControllerBase
{
    [HttpPost("bounded")]
    [BoundedRequestBody(1024)]
    public IActionResult Bounded([FromBody] JsonElement body) => Record(body);

    [HttpPost("unbounded")]
    public IActionResult Unbounded([FromBody] JsonElement body) => Record(body);

    [HttpPost("module-off")]
    [RequiresModule(ModuleId.Automation)]
    [BoundedRequestBody(1024)]
    public IActionResult ModuleOff([FromBody] JsonElement body) => Record(body);
}

[ApiController]
[Route("p0-stacked")]
[BoundedRequestBody(64)]
public sealed class StackedBodyProbeController : ProbeControllerBase
{
    [HttpPost("larger")]
    [BoundedRequestBody(1024)]
    public IActionResult Larger([FromBody] JsonElement body) => Record(body);

    [HttpPost("inherited")]
    public IActionResult Inherited([FromBody] JsonElement body) => Record(body);
}
