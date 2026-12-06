using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using nashira_backend.Configuration;

namespace nashira_backend.Tests.Security.Integrations;

// Hybrid P0: [BoundedRequestBody] caps a request body and answers 413, for a declared length and
// for a chunked body alike, before model binding. Exercised on a real Kestrel bound to loopback.
public class BoundedRequestBodyTests : IAsyncLifetime
{
    private WebApplication? _app;
    private HttpClient? _http;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddControllers().AddApplicationPart(typeof(BoundedBodyProbeController).Assembly);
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

    [Fact]
    public async Task A_body_within_the_limit_reaches_the_action()
    {
        using var response = await _http!.PostAsync("/p0-probe/bounded", new StringContent(Json(100), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"pad_length\":100", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_declared_length_over_the_limit_is_413()
    {
        using var response = await _http!.PostAsync("/p0-probe/bounded", new StringContent(Json(2000), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("payload_too_large", body);
        Assert.Equal(0, BoundedBodyProbeController.Hits(Json(2000).Length));
    }

    [Fact]
    public async Task A_chunked_body_over_the_limit_is_413()
    {
        var content = new ChunkedContent(Encoding.UTF8.GetBytes(Json(5000)));
        using var response = await _http!.PostAsync("/p0-probe/bounded", content);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Contains("payload_too_large", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_chunked_body_within_the_limit_reaches_the_action()
    {
        var content = new ChunkedContent(Encoding.UTF8.GetBytes(Json(50)));
        using var response = await _http!.PostAsync("/p0-probe/bounded", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task An_unbounded_action_is_unchanged()
    {
        using var response = await _http!.PostAsync("/p0-probe/unbounded", new StringContent(Json(5000), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void The_limit_must_be_positive_and_the_hub_limits_are_the_plan_values()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedRequestBodyAttribute(0));
        Assert.Equal(64 * 1024, RequestBodyLimits.McpJsonPaste);
        Assert.Equal(2 * 1024 * 1024, RequestBodyLimits.OpenApiSpec);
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

[ApiController]
[Route("p0-probe")]
public sealed class BoundedBodyProbeController : ControllerBase
{
    private static readonly List<int> Seen = [];

    public static int Hits(int length)
    {
        lock (Seen) return Seen.Count(l => l == length);
    }

    [HttpPost("bounded")]
    [BoundedRequestBody(1024)]
    public IActionResult Bounded([FromBody] JsonElement body) => Record(body);

    [HttpPost("unbounded")]
    public IActionResult Unbounded([FromBody] JsonElement body) => Record(body);

    private OkObjectResult Record(JsonElement body)
    {
        var raw = body.GetRawText();
        lock (Seen) Seen.Add(raw.Length);
        return Ok(new { pad_length = body.GetProperty("pad").GetString()!.Length });
    }
}
