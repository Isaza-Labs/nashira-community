using System.Net;

namespace nashira_backend.Services.Net;

/// <summary>
/// A response body larger than its guarded client allows. A remote server chooses how much it sends; without a cap a
/// hostile one (or its OAuth metadata) could make the backend hold hundreds of megabytes per request. Fixed text: it
/// never names the host or the size the server sent.
/// </summary>
public sealed class ResponseTooLargeException(long limitBytes)
    : HttpRequestException("the remote response exceeded the size this client accepts")
{
    public const string Code = "response_too_large";

    public long LimitBytes { get; } = limitBytes;
}

/// <summary>
/// Caps how many bytes of a response body a guarded client will read. A declared Content-Length over the cap is refused
/// before the body is read; any other body is counted as it is read and refused once it passes the cap. A reader that
/// stops early (the REST executor's own bounded read) is never refused: only bytes actually read count.
/// </summary>
public sealed class ResponseSizeLimitHandler(long maxBytes) : DelegatingHandler
{
    /// <summary>The default cap for guarded clients: far above any tool result, OAuth or notification answer.</summary>
    public const long DefaultMaxBytes = 16 * 1024 * 1024;

    public long MaxBytes { get; } = maxBytes;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var response = await base.SendAsync(request, ct);
        if (response.Content is null) return response;
        if (response.Content.Headers.ContentLength is { } declared && declared > MaxBytes)
        {
            response.Dispose();
            throw new ResponseTooLargeException(MaxBytes);
        }
        response.Content = new CappedContent(response.Content, MaxBytes);
        return response;
    }

    private sealed class CappedContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly long _max;
        private readonly long? _declaredLength;

        public CappedContent(HttpContent inner, long max)
        {
            _inner = inner;
            _max = max;
            // Read once from the inner content: asking this content's own Headers.ContentLength from TryComputeLength
            // would call TryComputeLength again, without end.
            _declaredLength = inner.Headers.ContentLength;
            foreach (var h in inner.Headers) Headers.TryAddWithoutValidation(h.Key, h.Value);
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            await SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            await using var source = new CappedStream(await _inner.ReadAsStreamAsync(ct), _max);
            await source.CopyToAsync(stream, ct);
        }

        protected override async Task<Stream> CreateContentReadStreamAsync() =>
            new CappedStream(await _inner.ReadAsStreamAsync(), _max);

        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken ct) =>
            new CappedStream(await _inner.ReadAsStreamAsync(ct), _max);

        protected override bool TryComputeLength(out long length)
        {
            length = _declaredLength ?? 0;
            return _declaredLength is not null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class CappedStream(Stream inner, long max) : Stream
    {
        private long _read;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            Count(await inner.ReadAsync(buffer, ct));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        private int Count(int n)
        {
            _read += n;
            if (_read > max) throw new ResponseTooLargeException(max);
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }
}
