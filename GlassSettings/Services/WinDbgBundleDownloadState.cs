// Keep the state independent of WinUI and compilable by the portable C# harness.
#pragma warning disable 8600, 8601, 8602, 8603, 8604, 8618, 8625
using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace GlassSettings.Services
{
    /// <summary>Tracks verified HTTP byte ranges for the official multi-architecture WinDbg bundle.</summary>
    internal sealed class WinDbgBundleDownloadState
    {
        internal const long MaxBundleSizeBytes = 2L * 1024L * 1024L * 1024L;
        internal const int ReadBufferSize = 128 * 1024;
        private const int ProgressIntervalBytes = 256 * 1024;

        internal enum ResponseAction
        {
            Full,
            Resume,
            Complete
        }

        internal long Downloaded { get; private set; }
        internal long? TotalBytes { get; private set; }
        internal EntityTagHeaderValue ETag { get; private set; }
        internal DateTimeOffset? LastModified { get; private set; }

        private bool _partialResponse;
        private long? _segmentLength;

        internal void Reset()
        {
            Downloaded = 0;
            TotalBytes = null;
            ETag = null;
            LastModified = null;
            _partialResponse = false;
            _segmentLength = null;
        }

        internal ResponseAction PrepareResponse(HttpResponseMessage response)
        {
            var headers = response.Content.Headers;
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                return PrepareUnsatisfiedRange(response);

            if (response.StatusCode != HttpStatusCode.OK && response.StatusCode != HttpStatusCode.PartialContent)
            {
                response.EnsureSuccessStatusCode();
                throw new IOException("Unexpected WinDbg download HTTP status: " + (int)response.StatusCode + ".");
            }

            foreach (var encoding in headers.ContentEncoding)
            {
                if (!string.Equals(encoding, "identity", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("WinDbg server returned an encoded package (" + encoding + "); byte ranges require identity encoding.");
            }

            if (response.StatusCode == HttpStatusCode.OK)
                return PrepareFullResponse(response);

            return PreparePartialResponse(response);
        }

        private ResponseAction PrepareFullResponse(HttpResponseMessage response)
        {
            var headers = response.Content.Headers;
            var range = headers.ContentRange;
            if (range != null)
            {
                if (!IsByteRange(range) || !range.From.HasValue || range.From.Value != 0 ||
                    !range.To.HasValue || !range.Length.HasValue || range.Length.Value <= range.To.Value ||
                    range.To.Value != range.Length.Value - 1 ||
                    (headers.ContentLength.HasValue && headers.ContentLength.Value != range.Length.Value))
                {
                    Restart("WinDbg server returned a partial Content-Range with HTTP 200.");
                }
                GuardSize(range.Length.Value, "reported");
            }

            var contentLength = headers.ContentLength;
            if (contentLength.HasValue)
            {
                GuardSize(contentLength.Value, "reported");
                if (contentLength.Value == 0)
                    throw new IOException("WinDbg download is empty.");
            }

            // HTTP 200 ignores Range: never append it to a prior response, even if the total is unchanged.
            Reset();

            _partialResponse = false;
            _segmentLength = contentLength ?? (range == null ? (long?)null : range.Length);
            TotalBytes = _segmentLength;
            CaptureValidators(response);
            return ResponseAction.Full;
        }

        private ResponseAction PreparePartialResponse(HttpResponseMessage response)
        {
            var headers = response.Content.Headers;
            var range = headers.ContentRange;
            if (!IsByteRange(range) || !range.From.HasValue || !range.To.HasValue || range.To.Value < range.From.Value)
            {
                Restart("WinDbg server returned HTTP 206 without a valid byte range.");
            }

            if (range.From.Value != Downloaded)
            {
                Restart("WinDbg server returned range offset " + range.From.Value + "; expected " + Downloaded + ".");
            }
            if (Downloaded == 0)
                Reset();

            if (range.To.Value >= MaxBundleSizeBytes)
                GuardSize(range.To.Value == long.MaxValue ? long.MaxValue : range.To.Value + 1, "reported");

            if (range.Length.HasValue)
            {
                GuardSize(range.Length.Value, "reported");
                if (range.Length.Value <= range.To.Value)
                    Restart("WinDbg server returned a byte range beyond its reported package size.");
                if (TotalBytes.HasValue && TotalBytes.Value != range.Length.Value)
                    Restart("WinDbg package size changed while resuming the download.");
                TotalBytes = range.Length.Value;
            }
            else if (TotalBytes.HasValue && range.To.Value >= TotalBytes.Value)
            {
                Restart("WinDbg server returned a byte range beyond the previously reported package size.");
            }

            var segmentLength = range.To.Value - range.From.Value + 1;
            if (headers.ContentLength.HasValue && headers.ContentLength.Value != segmentLength)
            {
                Restart("WinDbg server returned a Content-Length inconsistent with its byte range.");
            }

            if (Downloaded > 0 && ValidatorsConflict(response))
                Restart("WinDbg package changed while resuming the download.");

            CaptureValidators(response);
            _partialResponse = true;
            _segmentLength = segmentLength;
            return Downloaded == 0 ? ResponseAction.Full : ResponseAction.Resume;
        }

        private ResponseAction PrepareUnsatisfiedRange(HttpResponseMessage response)
        {
            var range = response.Content.Headers.ContentRange;
            if (Downloaded > 0 && ValidatorsConflict(response))
                Restart("WinDbg package changed before the download could complete.");

            if (range != null)
            {
                if (!IsByteRange(range) || range.From.HasValue || range.To.HasValue)
                    Restart("WinDbg server returned an invalid unsatisfied byte range.");
                if (range.Length.HasValue)
                {
                    GuardSize(range.Length.Value, "reported");
                    if (TotalBytes.HasValue && TotalBytes.Value != range.Length.Value)
                        Restart("WinDbg package size changed before the download could complete.");
                    if (Downloaded > 0 && Downloaded == range.Length.Value)
                    {
                        TotalBytes = range.Length.Value;
                        return ResponseAction.Complete;
                    }
                }
            }
            else if (Downloaded > 0 && TotalBytes.HasValue && Downloaded == TotalBytes.Value)
            {
                return ResponseAction.Complete;
            }

            Restart("WinDbg server rejected the download range without confirming the completed package size.");
            return ResponseAction.Full; // Unreachable; Restart always throws.
        }

        private void CaptureValidators(HttpResponseMessage response)
        {
            if (response.Headers.ETag != null)
                ETag = response.Headers.ETag;
            if (response.Content.Headers.LastModified.HasValue)
                LastModified = response.Content.Headers.LastModified.Value;
        }

        private bool ValidatorsConflict(HttpResponseMessage response)
        {
            var currentEtag = response.Headers.ETag;
            var currentModified = response.Content.Headers.LastModified;
            return (ETag != null && currentEtag != null && !string.Equals(ETag.ToString(), currentEtag.ToString(), StringComparison.Ordinal)) ||
                   (LastModified.HasValue && currentModified.HasValue && LastModified.Value != currentModified.Value);
        }

        private static bool IsByteRange(ContentRangeHeaderValue range)
        {
            return range != null && string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase);
        }

        // [DoesNotReturn]: потоковый анализ после гарда знает, что ветка
        // с Restart никогда не продолжается, и сужает long? через .Value.
        [DoesNotReturn]
        private void Restart(string message)
        {
            Reset();
            throw new IOException(message);
        }

        private static void GuardSize(long size, string source)
        {
            if (size > MaxBundleSizeBytes)
            {
                throw new InvalidOperationException("WinDbg package size exceeds safety limit (" + source + " " +
                    size.ToString("N0", CultureInfo.InvariantCulture) + " bytes; limit " +
                    MaxBundleSizeBytes.ToString("N0", CultureInfo.InvariantCulture) + " bytes).");
            }
        }

        internal async Task<bool> CopyAsync(
            Stream input,
            Stream output,
            CancellationToken cancellationToken,
            Action<int> reportBytes,
            Action<long, long?> reportProgress)
        {
            var buffer = new byte[ReadBufferSize];
            long segmentBytes = 0;
            var lastReported = Downloaded;
            while (true)
            {
                var read = await input.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;

                if (read > MaxBundleSizeBytes - Downloaded)
                    GuardSize(Downloaded + read, "received");
                if (_segmentLength.HasValue && read > _segmentLength.Value - segmentBytes)
                    Restart("WinDbg server sent more bytes than its response range advertised.");
                if (TotalBytes.HasValue && read > TotalBytes.Value - Downloaded)
                    Restart("WinDbg server sent more bytes than the reported package size.");

                await output.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
                Downloaded += read;
                segmentBytes += read;
                if (reportBytes != null)
                    reportBytes(read);

                if (Downloaded - lastReported >= ProgressIntervalBytes || (TotalBytes.HasValue && Downloaded == TotalBytes.Value))
                {
                    lastReported = Downloaded;
                    if (reportProgress != null)
                        reportProgress(Downloaded, TotalBytes);
                }
            }

            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            if (_segmentLength.HasValue && segmentBytes != _segmentLength.Value)
                throw new IOException("Incomplete WinDbg download (received " + segmentBytes + " / " + _segmentLength.Value + " response bytes).");
            if (Downloaded == 0)
                throw new IOException("WinDbg download is empty.");

            if (!_partialResponse)
                return true;
            if (TotalBytes.HasValue && Downloaded == TotalBytes.Value)
                return true;

            // A 206 without a full length (or ending before it) is not proof that the package is complete.
            return false;
        }
    }
}
