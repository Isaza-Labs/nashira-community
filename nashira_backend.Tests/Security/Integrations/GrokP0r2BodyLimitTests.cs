using System.Net;
using System.Net.Http.Headers;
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

// Round 2: try to break the fixed [BoundedRequestBody]. Exact sizes, a Content-Length that
// disagrees with the bytes on the stream, a stack whose last limit is the small one, and the
// module gate ordered ahead of the body filter. No live socket is given a short body under a
// longer declared length; Kestrel waits for those bytes.
public class GrokP0r2BodyLimitTests : IAsyncLifetime
{
    private WebApplication? _app;
    private HttpClient? _http;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(GrokP0r2CapController).Assembly);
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

    private async Task<HttpResponseMessage> PostAsync(string path, HttpContent content) =>
        await _http!.PostAsync(path, content);

    private static ByteArrayContent Raw(int count, byte fill = (byte)'a')
    {
        var data = new byte[count];
        Array.Fill(data, fill);
        var content = new ByteArrayContent(data);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return content;
    }

    private static async Task AssertTooLarge(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains(BoundedRequestBodyAttribute.Code, text);
        Assert.DoesNotContain("SUPERSECRETMARKER", text);
    }

    [Fact]
    public async Task GrokP0r2_a_body_of_exactly_the_limit_reaches_the_action()
    {
        var response = await PostAsync("/p0-grok-r2/cap64", Raw(64));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"n\":64", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task GrokP0r2_one_byte_over_the_limit_is_413()
    {
        var response = await PostAsync("/p0-grok-r2/cap64", Raw(65));
        await AssertTooLarge(response);
    }

    [Fact]
    public async Task GrokP0r2_a_chunked_body_of_exactly_the_limit_reaches_the_action()
    {
        var response = await PostAsync("/p0-grok-r2/cap64", new ChunkedContent(new byte[64]));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"n\":64", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task GrokP0r2_a_chunked_body_one_byte_over_the_limit_is_413()
    {
        var response = await PostAsync("/p0-grok-r2/cap64", new ChunkedContent(new byte[65]));
        await AssertTooLarge(response);
    }

    [Theory]
    [InlineData(20, 200)]
    [InlineData(64, 200)]
    [InlineData(65, 413)]
    [InlineData(100, 413)]
    public async Task GrokP0r2_a_tighter_action_limit_wins_over_a_wider_controller_limit(int bytes, int status)
    {
        var response = await PostAsync("/p0-grok-r2/wide/tight", Raw(bytes));
        Assert.Equal(status, (int)response.StatusCode);
    }

    [Theory]
    [InlineData(100, 200)]
    [InlineData(1024, 200)]
    [InlineData(1025, 413)]
    public async Task GrokP0r2_an_action_without_its_own_limit_keeps_the_controller_limit(int bytes, int status)
    {
        var response = await PostAsync("/p0-grok-r2/wide/inherited", Raw(bytes));
        Assert.Equal(status, (int)response.StatusCode);
    }

    [Fact]
    public async Task GrokP0r2_the_413_problem_does_not_echo_the_payload()
    {
        var marker = Encoding.UTF8.GetBytes("SUPERSECRETMARKER");
        var data = new byte[200];
        marker.CopyTo(data, 0);
        var content = new ByteArrayContent(data);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var response = await PostAsync("/p0-grok-r2/cap64", content);
        await AssertTooLarge(response);
    }

    [Fact]
    public async Task GrokP0r2_an_unframed_body_of_exactly_the_limit_is_kept_and_one_more_byte_is_413()
    {
        var exact = await RunFilters(Unframed(Repeat(32)), new BoundedRequestBodyAttribute(32));
        Assert.True(exact.NextRan);
        Assert.Null(exact.Result);
        Assert.Equal(32, exact.BodySeenByNext?.Length);

        var over = await RunFilters(Unframed(Repeat(33)), new BoundedRequestBodyAttribute(32));
        Assert.False(over.NextRan);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, Assert.IsType<ObjectResult>(over.Result).StatusCode);
    }

    [Fact]
    public async Task GrokP0r2_a_content_length_below_the_real_size_does_not_authorize_the_rest()
    {
        var stream = new CountingStream(Repeat(5000));
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.Body = stream;
        http.Request.ContentLength = 10;

        var run = await RunFilters(http, new BoundedRequestBodyAttribute(1024));

        Assert.False(run.NextRan);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, Assert.IsType<ObjectResult>(run.Result).StatusCode);
        Assert.True(stream.BytesRead > 10);
        Assert.Equal(1025, stream.BytesRead);
    }

    [Fact]
    public async Task GrokP0r2_a_content_length_over_the_limit_is_refused_before_any_read()
    {
        var stream = new CountingStream(Encoding.UTF8.GetBytes("SUPERSECRETMARKER"));
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.Body = stream;
        http.Request.ContentLength = 8000;

        var run = await RunFilters(http, new BoundedRequestBodyAttribute(100));

        Assert.False(run.NextRan);
        Assert.Equal(0, stream.BytesRead);
        var result = Assert.IsType<ObjectResult>(run.Result);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, result.StatusCode);
        Assert.DoesNotContain("SUPERSECRETMARKER", JsonSerializer.Serialize(result.Value));
    }

    [Fact]
    public async Task GrokP0r2_a_content_length_equal_to_the_limit_still_rejects_a_longer_stream()
    {
        var stream = new CountingStream(Repeat(40));
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.Body = stream;
        http.Request.ContentLength = 32;

        var run = await RunFilters(http, new BoundedRequestBodyAttribute(32));

        Assert.False(run.NextRan);
        Assert.Equal(33, stream.BytesRead);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, Assert.IsType<ObjectResult>(run.Result).StatusCode);
    }

    [Fact]
    public async Task GrokP0r2_a_declared_zero_length_is_the_only_framing_that_skips_the_read()
    {
        var stream = new CountingStream(Repeat(50));
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.Body = stream;
        http.Request.ContentLength = 0;

        var run = await RunFilters(http, new BoundedRequestBodyAttribute(8));

        Assert.True(run.NextRan);
        Assert.Null(run.Result);
        Assert.Same(stream, http.Request.Body);
    }

    [Fact]
    public async Task GrokP0r2_three_stacked_limits_use_the_last_one_even_when_the_middle_is_huge()
    {
        var pass = await RunFilters(Plain(Repeat(40)),
            new BoundedRequestBodyAttribute(10),
            new BoundedRequestBodyAttribute(100_000),
            new BoundedRequestBodyAttribute(50));
        Assert.True(pass.NextRan);
        Assert.Equal(40, pass.BodySeenByNext?.Length);

        var fail = await RunFilters(Plain(Repeat(80)),
            new BoundedRequestBodyAttribute(10),
            new BoundedRequestBodyAttribute(100_000),
            new BoundedRequestBodyAttribute(50));
        Assert.False(fail.NextRan);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, Assert.IsType<ObjectResult>(fail.Result).StatusCode);
    }

    [Fact]
    public async Task GrokP0r2_the_last_stacked_limit_applies_when_it_is_the_smaller_one()
    {
        var pass = await RunFilters(Plain(Repeat(20)),
            new BoundedRequestBodyAttribute(1024), new BoundedRequestBodyAttribute(64));
        Assert.True(pass.NextRan);

        var fail = await RunFilters(Plain(Repeat(100)),
            new BoundedRequestBodyAttribute(1024), new BoundedRequestBodyAttribute(64));
        Assert.False(fail.NextRan);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, Assert.IsType<ObjectResult>(fail.Result).StatusCode);
    }

    [Fact]
    public async Task GrokP0r2_a_stricter_writable_server_limit_is_left_in_place()
    {
        var feature = new BodyLimit(isReadOnly: false) { MaxRequestBodySize = 8 };
        var http = Plain(Repeat(4));
        http.Features.Set<IHttpMaxRequestBodySizeFeature>(feature);

        var run = await RunFilters(http, new BoundedRequestBodyAttribute(100));

        Assert.True(run.NextRan);
        Assert.Equal(8, feature.MaxRequestBodySize);
    }

    [Fact]
    public async Task GrokP0r2_the_module_gate_runs_before_the_body_filter_and_reads_nothing()
    {
        var off = new CountingStream(Repeat(5000));
        var disabled = await RunOrdered(
            PostBody(off),
            ModuleSelection.Parse("chat,ai-studio,integrations"),
            new BoundedRequestBodyAttribute(64));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, disabled.Status);
        Assert.Equal(0, off.BytesRead);
        Assert.Contains(ModuleAvailabilityFilter.ModuleDisabledCode, disabled.Body);

        var on = new CountingStream(Repeat(5000));
        var enabled = await RunOrdered(
            PostBody(on),
            ModuleSelection.Parse("chat,ai-studio,integrations,automation"),
            new BoundedRequestBodyAttribute(64));
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, enabled.Status);
        Assert.Equal(65, on.BytesRead);
    }

    [Fact]
    public async Task GrokP0r2_a_server_413_after_the_read_becomes_the_same_problem_and_a_400_does_not()
    {
        var tooLarge = await FinishWith(new BadHttpRequestException("no", StatusCodes.Status413PayloadTooLarge));
        var problem = Assert.IsType<ObjectResult>(tooLarge.Result);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, problem.StatusCode);
        Assert.True(tooLarge.ExceptionHandled);
        Assert.DoesNotContain("no", JsonSerializer.Serialize(problem.Value));

        var badRequest = await FinishWith(new BadHttpRequestException("bad request", StatusCodes.Status400BadRequest));
        Assert.Null(badRequest.Result);
        Assert.False(badRequest.ExceptionHandled);
    }

    private sealed class FilterRun
    {
        public bool NextRan;
        public IActionResult? Result;
        public string? BodySeenByNext;
    }

    private static byte[] Repeat(int count)
    {
        var data = new byte[count];
        Array.Fill(data, (byte)'b');
        return data;
    }

    private static DefaultHttpContext Plain(byte[] body)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.Body = new MemoryStream(body);
        http.Request.ContentLength = body.Length;
        return http;
    }

    private static DefaultHttpContext Unframed(byte[] body)
    {
        var http = new DefaultHttpContext();
        http.Request.Protocol = "HTTP/2";
        http.Request.Method = "POST";
        http.Request.Body = new MemoryStream(body);
        Assert.Null(http.Request.ContentLength);
        Assert.Equal(0, http.Request.Headers.TransferEncoding.Count);
        return http;
    }

    private static DefaultHttpContext PostBody(Stream body)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.Body = body;
        return http;
    }

    private static async Task<FilterRun> RunFilters(HttpContext http, params BoundedRequestBodyAttribute[] filters)
    {
        var actionContext = new ActionContext(http, new RouteData(), new ControllerActionDescriptor());
        var filterList = new List<IFilterMetadata>(filters);
        var run = new FilterRun();

        async Task<ResourceExecutedContext> Invoke(int i)
        {
            if (i == filters.Length)
            {
                run.NextRan = true;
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

    private static async Task<(int? Status, string Body)> RunOrdered(
        HttpContext http, ModuleSelection selection, BoundedRequestBodyAttribute body)
    {
        var module = new ModuleAvailabilityFilter(selection);
        var descriptor = new ControllerActionDescriptor();
        descriptor.EndpointMetadata = new List<object> { new RequiresModuleAttribute(ModuleId.Automation) };
        var actionContext = new ActionContext(http, new RouteData(), descriptor);
        IFilterMetadata[] filters = [body, module];
        var ordered = filters.OrderBy(f => f is IOrderedFilter o ? o.Order : 0).ToArray();
        Assert.IsType<ModuleAvailabilityFilter>(ordered[0]);
        var filterList = new List<IFilterMetadata>(ordered);
        IActionResult? result = null;

        async Task<ResourceExecutedContext> Invoke(int i)
        {
            if (i == ordered.Length)
            {
                var seen = new char[64];
                await new StreamReader(http.Request.Body).ReadBlockAsync(seen, 0, seen.Length);
                return new ResourceExecutedContext(actionContext, filterList);
            }
            var context = new ResourceExecutingContext(actionContext, filterList, new List<IValueProviderFactory>());
            ResourceExecutedContext? executed = null;
            await ((IAsyncResourceFilter)ordered[i]).OnResourceExecutionAsync(context, async () => executed = await Invoke(i + 1));
            result ??= context.Result;
            return executed ?? new ResourceExecutedContext(actionContext, filterList) { Result = context.Result };
        }

        await Invoke(0);
        var objectResult = Assert.IsType<ObjectResult>(result);
        return (objectResult.StatusCode, JsonSerializer.Serialize(objectResult.Value));
    }

    private static async Task<ResourceExecutedContext> FinishWith(Exception error)
    {
        var http = Plain(Repeat(4));
        var filter = new BoundedRequestBodyAttribute(100);
        var actionContext = new ActionContext(http, new RouteData(), new ControllerActionDescriptor());
        var filterList = new List<IFilterMetadata> { filter };
        var executing = new ResourceExecutingContext(actionContext, filterList, new List<IValueProviderFactory>());
        ResourceExecutedContext? executed = null;
        await filter.OnResourceExecutionAsync(executing, () =>
        {
            executed = new ResourceExecutedContext(actionContext, filterList) { Exception = error };
            return Task.FromResult(executed);
        });
        return executed!;
    }

    private sealed class BodyLimit(bool isReadOnly) : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly { get; } = isReadOnly;
        public long? MaxRequestBodySize { get; set; }
    }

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
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = _inner.Read(buffer, offset, count);
            BytesRead += n;
            return n;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var n = _inner.Read(buffer.Span);
            BytesRead += n;
            return ValueTask.FromResult(n);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ChunkedContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(bytes, 0, bytes.Length);
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}

[ApiController]
[Route("p0-grok-r2")]
public sealed class GrokP0r2CapController : ControllerBase
{
    [HttpPost("cap64")]
    [BoundedRequestBody(64)]
    public async Task<IActionResult> Cap64()
    {
        using var copy = new MemoryStream();
        await Request.Body.CopyToAsync(copy);
        return Ok(new { n = copy.Length });
    }
}

[ApiController]
[Route("p0-grok-r2/wide")]
[BoundedRequestBody(1024)]
public sealed class GrokP0r2WideController : ControllerBase
{
    [HttpPost("tight")]
    [BoundedRequestBody(64)]
    public async Task<IActionResult> Tight()
    {
        using var copy = new MemoryStream();
        await Request.Body.CopyToAsync(copy);
        return Ok(new { n = copy.Length });
    }

    [HttpPost("inherited")]
    public async Task<IActionResult> Inherited()
    {
        using var copy = new MemoryStream();
        await Request.Body.CopyToAsync(copy);
        return Ok(new { n = copy.Length });
    }
}
