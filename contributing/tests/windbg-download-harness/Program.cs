using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GlassSettings.Services;

internal static class Program
{
    private static int Main()
    {
        try
        {
            RunAsync().GetAwaiter().GetResult();
            Console.WriteLine("PASS: WinDbg bundle download state (size, ranges, retries, validators and streaming)");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static async Task RunAsync()
    {
        FullHeaderSizeBoundaries();
        PartialHeaderSizeBoundaries();
        await StreamSizeBoundaryAsync();
        await ResumeAtExactOffsetAsync();
        await UnknownTotalIsNotInferredFromContentLengthAsync();
        await InvalidRangeRestartsAsync();
        await RangeLengthAndValidatorsAsync();
        await FullResponseRestartsAsync();
        await UnsatisfiedRangeAsync();
        await IncompleteAndOverdeliveryAsync();
        EncodingAndEmptyResponses();
        await ProgressAsync();
    }

    private static void FullHeaderSizeBoundaries()
    {
        var state = new WinDbgBundleDownloadState();
        Check(state.PrepareResponse(Full(1200000000)) == WinDbgBundleDownloadState.ResponseAction.Full, "1.2 GB header rejected");
        Check(state.TotalBytes == 1200000000, "full header size not recorded");

        state = new WinDbgBundleDownloadState();
        state.PrepareResponse(Full(WinDbgBundleDownloadState.MaxBundleSizeBytes));
        Check(state.TotalBytes == 2147483648L, "2 GiB boundary changed");
        var error = Throws<InvalidOperationException>(() => state.PrepareResponse(Full(WinDbgBundleDownloadState.MaxBundleSizeBytes + 1)));
        Check(error.Message.Contains("reported 2,147,483,649 bytes; limit 2,147,483,648 bytes"), "size error lacks diagnostics");
    }

    private static void PartialHeaderSizeBoundaries()
    {
        var state = new WinDbgBundleDownloadState();
        state.PrepareResponse(Partial(0, 0, 1200000000, 1));
        Check(state.TotalBytes == 1200000000, "large partial total rejected");

        var error = Throws<InvalidOperationException>(() => state.PrepareResponse(Partial(0, 0, WinDbgBundleDownloadState.MaxBundleSizeBytes + 1, 1)));
        Check(error.Message.Contains("safety limit"), "oversized range total was not guarded");
        state = new WinDbgBundleDownloadState();
        error = Throws<InvalidOperationException>(() => state.PrepareResponse(Partial(0, WinDbgBundleDownloadState.MaxBundleSizeBytes, null, null)));
        Check(error.Message.Contains("reported 2,147,483,649 bytes"), "range end overflow not guarded");
    }

    private static async Task StreamSizeBoundaryAsync()
    {
        var state = new WinDbgBundleDownloadState();
        state.PrepareResponse(Full(null));
        var output = new CountingOutputStream();
        var error = await ThrowsAsync<InvalidOperationException>(() => state.CopyAsync(
            new RepeatingStream(WinDbgBundleDownloadState.MaxBundleSizeBytes + 1), output, CancellationToken.None, null, null));
        Check(error.Message.Contains("received 2,147,483,649 bytes; limit 2,147,483,648 bytes"), "stream size error lacks diagnostics");
        Check(output.Length == WinDbgBundleDownloadState.MaxBundleSizeBytes, "oversized stream wrote beyond cap");
        Check(state.Downloaded == WinDbgBundleDownloadState.MaxBundleSizeBytes, "oversized stream changed accounting");
    }

    private static async Task ResumeAtExactOffsetAsync()
    {
        var state = new WinDbgBundleDownloadState();
        var output = new MemoryStream();
        state.PrepareResponse(Full(10, "\"v1\""));
        await ThrowsAsync<IOException>(() => state.CopyAsync(new MemoryStream(Bytes("abcd")), output, CancellationToken.None, null, null));
        Check(state.Downloaded == 4, "interrupted bytes were not retained");
        Check(state.ETag.ToString() == "\"v1\"", "ETag not retained");

        var action = state.PrepareResponse(Partial(4, 9, 10, 6, "\"v1\""));
        Check(action == WinDbgBundleDownloadState.ResponseAction.Resume, "valid range was not resumed");
        output.Position = output.Length;
        var complete = await state.CopyAsync(new MemoryStream(Bytes("efghij")), output, CancellationToken.None, null, null);
        Check(complete && state.Downloaded == 10 && state.TotalBytes == 10, "valid resume did not complete");
        Check(Encoding.ASCII.GetString(output.ToArray()) == "abcdefghij", "resume duplicated or lost bytes");
    }

    private static async Task UnknownTotalIsNotInferredFromContentLengthAsync()
    {
        var state = new WinDbgBundleDownloadState();
        state.PrepareResponse(Full(null));
        await ThrowsAsync<IOException>(() => state.CopyAsync(new FailAfterStream(Bytes("abcd")), new MemoryStream(), CancellationToken.None, null, null));
        Check(state.Downloaded == 4 && state.TotalBytes == null, "unknown initial total changed");

        state.PrepareResponse(Partial(4, 9, null, 6));
        var complete = await state.CopyAsync(new MemoryStream(Bytes("efghij")), new MemoryStream(), CancellationToken.None, null, null);
        Check(!complete && state.TotalBytes == null && state.Downloaded == 10, "segment Content-Length was inferred as full size");
        Check(state.PrepareResponse(Unsatisfied(10)) == WinDbgBundleDownloadState.ResponseAction.Complete, "416 did not confirm exact total");
        Check(state.TotalBytes == 10, "416 total not recorded");

        state = new WinDbgBundleDownloadState();
        state.PrepareResponse(Partial(0, 3, 4, null));
        complete = await state.CopyAsync(new MemoryStream(Bytes("abcd")), new MemoryStream(), CancellationToken.None, null, null);
        Check(complete && state.Downloaded == 4 && state.TotalBytes == 4, "range end was not used when Content-Length was absent");
    }

    private static async Task InvalidRangeRestartsAsync()
    {
        var state = await SeedFourBytes();
        var error = Throws<IOException>(() => state.PrepareResponse(Partial(3, 9, 10, 7)));
        Check(error.Message.Contains("expected 4"), "wrong range offset was not reported");
        Check(state.Downloaded == 0 && state.TotalBytes == null, "wrong offset retained partial data");

        state = await SeedFourBytes();
        error = Throws<IOException>(() => state.PrepareResponse(Partial(4, 9, 10, 10)));
        Check(error.Message.Contains("Content-Length inconsistent"), "full Content-Length was accepted for a segment");
        Check(state.Downloaded == 0, "inconsistent segment retained partial data");

        state = await SeedFourBytes();
        error = Throws<IOException>(() => state.PrepareResponse(Partial(4, 9, 10, WinDbgBundleDownloadState.MaxBundleSizeBytes + 1)));
        Check(error.Message.Contains("Content-Length inconsistent"), "misleading segment length triggered a false cap");

        state = await SeedFourBytes();
        error = Throws<IOException>(() => state.PrepareResponse(Partial(4, 9, 9, 6)));
        Check(error.Message.Contains("beyond"), "range beyond its total accepted");

        state = await SeedFourBytes();
        var noRange = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new UnknownContent() };
        error = Throws<IOException>(() => state.PrepareResponse(noRange));
        Check(error.Message.Contains("without a valid byte range"), "206 without Content-Range was accepted");
    }

    private static async Task RangeLengthAndValidatorsAsync()
    {
        var state = await SeedFourBytes();
        var error = Throws<IOException>(() => state.PrepareResponse(Partial(4, 9, 11, 6)));
        Check(error.Message.Contains("size changed"), "changed total was not detected");
        Check(state.Downloaded == 0, "changed total retained data");

        state = new WinDbgBundleDownloadState();
        state.PrepareResponse(Full(10, "\"one\"", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        await ThrowsAsync<IOException>(() => state.CopyAsync(new MemoryStream(Bytes("abcd")), new MemoryStream(), CancellationToken.None, null, null));
        error = Throws<IOException>(() => state.PrepareResponse(Partial(4, 9, 10, 6, "\"two\"")));
        Check(error.Message.Contains("package changed"), "changed ETag was not detected");
        Check(state.ETag == null && state.LastModified == null, "validators survived restart");

        state = new WinDbgBundleDownloadState();
        var oldDate = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        state.PrepareResponse(Full(10, null, oldDate));
        await ThrowsAsync<IOException>(() => state.CopyAsync(new MemoryStream(Bytes("abcd")), new MemoryStream(), CancellationToken.None, null, null));
        error = Throws<IOException>(() => state.PrepareResponse(Partial(4, 9, 10, 6, null, oldDate.AddDays(1))));
        Check(error.Message.Contains("package changed"), "changed Last-Modified was not detected");

        state = await SeedFourBytes();
        state.PrepareResponse(Partial(4, 6, 10, 3));
        var complete = await state.CopyAsync(new MemoryStream(Bytes("efg")), new MemoryStream(), CancellationToken.None, null, null);
        Check(!complete && state.Downloaded == 7 && state.TotalBytes == 10, "short range falsely marked package complete");
    }

    private static async Task FullResponseRestartsAsync()
    {
        var state = await SeedFourBytes();
        var action = state.PrepareResponse(Full(8, "\"new\""));
        Check(action == WinDbgBundleDownloadState.ResponseAction.Full && state.Downloaded == 0 && state.TotalBytes == 8, "200 did not restart from zero");
        Check(state.ETag.ToString() == "\"new\"", "200 retained a stale ETag");

        state = await SeedFourBytes();
        var fullWithRange = Full(10);
        fullWithRange.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 9, 10);
        Check(state.PrepareResponse(fullWithRange) == WinDbgBundleDownloadState.ResponseAction.Full, "self-consistent 200 range rejected");

        state = await SeedFourBytes();
        var badFull = Full(6);
        badFull.Content.Headers.ContentRange = new ContentRangeHeaderValue(4, 9, 10);
        Throws<IOException>(() => state.PrepareResponse(badFull));
        Check(state.Downloaded == 0 && state.TotalBytes == null, "partial 200 retained prior data");
    }

    private static async Task UnsatisfiedRangeAsync()
    {
        var state = await SeedFourBytes();
        var error = Throws<IOException>(() => state.PrepareResponse(Unsatisfied(10)));
        Check(error.Message.Contains("without confirming"), "416 completed a partial file");
        Check(state.Downloaded == 0, "416 mismatch retained partial data");

        state = new WinDbgBundleDownloadState();
        state.PrepareResponse(Full(4));
        await state.CopyAsync(new MemoryStream(Bytes("abcd")), new MemoryStream(), CancellationToken.None, null, null);
        Check(state.PrepareResponse(Unsatisfied(null)) == WinDbgBundleDownloadState.ResponseAction.Complete, "416 without header did not use verified total");

        state = new WinDbgBundleDownloadState();
        error = Throws<IOException>(() => state.PrepareResponse(Unsatisfied(null)));
        Check(error.Message.Contains("without confirming"), "416 without any known total completed empty download");

        state = new WinDbgBundleDownloadState();
        state.PrepareResponse(Full(4, "\"old\""));
        await state.CopyAsync(new MemoryStream(Bytes("abcd")), new MemoryStream(), CancellationToken.None, null, null);
        error = Throws<IOException>(() => state.PrepareResponse(Unsatisfied(4, "\"new\"")));
        Check(error.Message.Contains("package changed") && state.Downloaded == 0 && state.ETag == null,
            "416 accepted a changed ETag for an equal-length package");

        state = new WinDbgBundleDownloadState();
        var oldDate = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        state.PrepareResponse(Full(4, null, oldDate));
        await state.CopyAsync(new MemoryStream(Bytes("abcd")), new MemoryStream(), CancellationToken.None, null, null);
        error = Throws<IOException>(() => state.PrepareResponse(Unsatisfied(null, null, oldDate.AddDays(1))));
        Check(error.Message.Contains("package changed") && state.Downloaded == 0 && state.LastModified == null,
            "416 accepted changed Last-Modified without a range header");

        state = new WinDbgBundleDownloadState();
        state.PrepareResponse(Full(4, "\"same\"", oldDate));
        await state.CopyAsync(new MemoryStream(Bytes("abcd")), new MemoryStream(), CancellationToken.None, null, null);
        Check(state.PrepareResponse(Unsatisfied(4, "\"same\"", oldDate)) == WinDbgBundleDownloadState.ResponseAction.Complete,
            "416 rejected matching validators for a complete file");

        state = new WinDbgBundleDownloadState();
        var cap = Throws<InvalidOperationException>(() => state.PrepareResponse(Unsatisfied(WinDbgBundleDownloadState.MaxBundleSizeBytes + 1)));
        Check(cap.Message.Contains("safety limit"), "416 oversized advertised total was not guarded");
    }

    private static async Task IncompleteAndOverdeliveryAsync()
    {
        var state = new WinDbgBundleDownloadState();
        state.PrepareResponse(Partial(0, 3, 4, 4));
        var error = await ThrowsAsync<IOException>(() => state.CopyAsync(new MemoryStream(Bytes("abc")), new MemoryStream(), CancellationToken.None, null, null));
        Check(error.Message.Contains("3 / 4 response bytes"), "short range was accepted");
        Check(state.Downloaded == 3, "short range discarded valid bytes");

        state = new WinDbgBundleDownloadState();
        state.PrepareResponse(Partial(0, 3, 4, 4));
        var output = new MemoryStream();
        error = await ThrowsAsync<IOException>(() => state.CopyAsync(new MemoryStream(Bytes("abcde")), output, CancellationToken.None, null, null));
        Check(error.Message.Contains("more bytes"), "overdelivered range was accepted");
        Check(output.Length == 0 && state.Downloaded == 0, "overdelivered bytes were written");
    }

    private static void EncodingAndEmptyResponses()
    {
        var state = new WinDbgBundleDownloadState();
        var gzip = Full(10);
        gzip.Content.Headers.ContentEncoding.Add("gzip");
        var error = Throws<IOException>(() => state.PrepareResponse(gzip));
        Check(error.Message.Contains("identity encoding"), "encoded package was accepted");

        var identity = Full(10);
        identity.Content.Headers.ContentEncoding.Add("identity");
        Check(state.PrepareResponse(identity) == WinDbgBundleDownloadState.ResponseAction.Full, "identity encoding rejected");
        error = Throws<IOException>(() => state.PrepareResponse(Full(0)));
        Check(error.Message.Contains("empty"), "empty package was accepted");
    }

    private static async Task ProgressAsync()
    {
        var state = new WinDbgBundleDownloadState();
        state.PrepareResponse(Full(300000));
        long reported = 0;
        long? total = null;
        await state.CopyAsync(new RepeatingStream(300000), new CountingOutputStream(), CancellationToken.None, null,
            (bytes, size) => { reported = bytes; total = size; });
        Check(reported == 300000 && total == 300000, "final progress did not report exact bytes");
    }

    private static async Task<WinDbgBundleDownloadState> SeedFourBytes()
    {
        var state = new WinDbgBundleDownloadState();
        state.PrepareResponse(Full(10));
        await ThrowsAsync<IOException>(() => state.CopyAsync(new MemoryStream(Bytes("abcd")), new MemoryStream(), CancellationToken.None, null, null));
        Check(state.Downloaded == 4, "seed did not retain four bytes");
        return state;
    }

    private static HttpResponseMessage Full(long? length, string etag = null, DateTimeOffset? modified = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new UnknownContent() };
        if (length.HasValue)
            response.Content.Headers.ContentLength = length.Value;
        if (etag != null)
            response.Headers.ETag = new EntityTagHeaderValue(etag);
        if (modified.HasValue)
            response.Content.Headers.LastModified = modified.Value;
        return response;
    }

    private static HttpResponseMessage Partial(long from, long to, long? total, long? contentLength, string etag = null, DateTimeOffset? modified = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new UnknownContent() };
        response.Content.Headers.ContentRange = total.HasValue
            ? new ContentRangeHeaderValue(from, to, total.Value)
            : new ContentRangeHeaderValue(from, to);
        if (contentLength.HasValue)
            response.Content.Headers.ContentLength = contentLength.Value;
        if (etag != null)
            response.Headers.ETag = new EntityTagHeaderValue(etag);
        if (modified.HasValue)
            response.Content.Headers.LastModified = modified.Value;
        return response;
    }

    private static HttpResponseMessage Unsatisfied(long? total, string etag = null, DateTimeOffset? modified = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { Content = new UnknownContent() };
        if (total.HasValue)
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(total.Value);
        if (etag != null)
            response.Headers.ETag = new EntityTagHeaderValue(etag);
        if (modified.HasValue)
            response.Content.Headers.LastModified = modified.Value;
        return response;
    }

    private static byte[] Bytes(string value) { return Encoding.ASCII.GetBytes(value); }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private static T Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T ex) { return ex; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    private static async Task<T> ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action().ConfigureAwait(false); }
        catch (T ex) { return ex; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    private sealed class UnknownContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext context) { return Task.CompletedTask; }
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    private sealed class FailAfterStream : Stream
    {
        private readonly byte[] _data;
        private int _position;
        internal FailAfterStream(byte[] data) { _data = data; }
        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position == _data.Length)
                throw new IOException("simulated connection reset");
            var read = Math.Min(count, _data.Length - _position);
            Array.Copy(_data, _position, buffer, offset, read);
            _position += read;
            return read;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return Task.FromResult(Read(buffer, offset, count));
        }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
    }

    private sealed class RepeatingStream : Stream
    {
        private long _remaining;
        internal RepeatingStream(long length) { _remaining = length; }
        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = (int)Math.Min(count, _remaining);
            _remaining -= read;
            return read;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return Task.FromResult(Read(buffer, offset, count));
        }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
    }

    private sealed class CountingOutputStream : Stream
    {
        private long _written;
        public override bool CanRead { get { return false; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return true; } }
        public override long Length { get { return _written; } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) { return Task.CompletedTask; }
        public override int Read(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { _written += count; }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }
    }
}
