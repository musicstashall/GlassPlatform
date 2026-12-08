using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace GlassSettings.Services;

internal static class DonationQrCache
{
    private const int MaxQrBytes = 512 * 1024;
    private static readonly TimeSpan Freshness = TimeSpan.FromDays(7);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(8);

    private static string CacheFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GlassPlatform", "Cache", "Donation");

    public static async Task<BitmapImage?> LoadAsync(DispatcherQueue dispatcherQueue, string url)
    {
        var cached = await Task.Run(() => ReadCached(url)).ConfigureAwait(false);
        if (cached is not null && await DecodeAsync(dispatcherQueue, cached).ConfigureAwait(false) is { } cachedImage)
            return cachedImage;

        var bytes = await DownloadAsync(url).ConfigureAwait(false);
        if (bytes is null)
            return null;

        var image = await DecodeAsync(dispatcherQueue, bytes).ConfigureAwait(false);
        if (image is not null)
            WriteCache(url, bytes);
        return image;
    }

    private static string CachePath(string url) =>
        Path.Combine(CacheFolder, Path.GetFileName(new Uri(url).LocalPath));

    private static byte[]? ReadCached(string url)
    {
        try
        {
            var path = CachePath(url);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is 0 or > MaxQrBytes || DateTime.UtcNow - info.LastWriteTimeUtc > Freshness)
                return null;

            return File.ReadAllBytes(path);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"GlassSettings donation QR cache read failed: {ex}");
            return null;
        }
    }

    private static async Task<byte[]?> DownloadAsync(string url)
    {
        try
        {
            using var client = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectTimeout = DownloadTimeout
            })
            {
                Timeout = DownloadTimeout,
                MaxResponseContentBufferSize = MaxQrBytes
            };

            using var response = await client.GetAsync(url).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            return bytes.Length is > 0 and <= MaxQrBytes ? bytes : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"GlassSettings donation QR download failed: {ex}");
            return null;
        }
    }

    private static void WriteCache(string url, byte[] bytes)
    {
        try
        {
            Directory.CreateDirectory(CacheFolder);
            File.WriteAllBytes(CachePath(url), bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"GlassSettings donation QR cache write failed: {ex}");
        }
    }

    private static Task<BitmapImage?> DecodeAsync(DispatcherQueue dispatcherQueue, byte[] bytes)
    {
        var tcs = new TaskCompletionSource<BitmapImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => _ = DecodeCoreAsync(bytes, tcs)))
            tcs.TrySetResult(null);

        return tcs.Task;
    }

    private static async Task DecodeCoreAsync(byte[] bytes, TaskCompletionSource<BitmapImage?> tcs)
    {
        try
        {
            var image = new BitmapImage { DecodePixelWidth = 380 };
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            await image.SetSourceAsync(stream);
            tcs.TrySetResult(image);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"GlassSettings donation QR decode failed: {ex}");
            tcs.TrySetResult(null);
        }
    }
}
