using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace GlassSettings.Services;

/// <summary>Один способ поддержки: QR с сайта и подпись.</summary>
internal sealed record DonationQrTile(string ResourceKey, string Url);
internal sealed record DonationQrImage(DonationQrTile Tile, BitmapImage Image);

/// <summary>
/// QR-коды донатов с сайта проекта + кэш в <c>%LOCALAPPDATA%\GlassPlatform\Cache\Donation</c>.
/// Плитки не бывают пустыми: нет ни сети, ни кэша — карточка показывает только ссылку на сайт.
/// </summary>
internal static class DonationQrCache
{
    private static readonly TimeSpan Freshness = TimeSpan.FromDays(7);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(8);

    public static readonly IReadOnlyList<DonationQrTile> Tiles =
    [
        new("Home_QrSber", GlassSupportLinks.Site + "assets/donation-sber.png"),
        new("Home_QrOzon", GlassSupportLinks.Site + "assets/donation-ozon.png"),
        new("Home_QrYouMoney", GlassSupportLinks.Site + "assets/donation-yoomoney.png"),
    ];

    private static string CacheFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GlassPlatform", "Cache", "Donation");

    /// <summary>Готовые к показу QR (порядок совпадает с <see cref="Tiles"/>); пусто — только ссылка.</summary>
    public static async Task<IReadOnlyList<DonationQrImage>> LoadAsync(DispatcherQueue dispatcherQueue)
    {
        var images = new List<DonationQrImage>(Tiles.Count);
        foreach (var tile in Tiles)
        {
            var bytes = ReadCached(tile.Url) ?? await DownloadAsync(tile.Url).ConfigureAwait(false);
            if (bytes is null)
                continue;

            var image = await DecodeAsync(dispatcherQueue, bytes).ConfigureAwait(false);
            if (image is not null)
                images.Add(new DonationQrImage(tile, image));
        }

        return images;
    }

    private static string CachePath(string url) =>
        Path.Combine(CacheFolder, Path.GetFileName(new Uri(url).LocalPath));

    private static byte[]? ReadCached(string url)
    {
        try
        {
            var path = CachePath(url);
            var info = new FileInfo(path);
            if (!info.Exists || DateTime.UtcNow - info.LastWriteTimeUtc > Freshness)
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
                Timeout = DownloadTimeout
            };

            using var response = await client.GetAsync(url).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            if (bytes.Length == 0 || bytes.Length > 512 * 1024)
                return null;

            WriteCache(url, bytes);
            return bytes;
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
            var image = new BitmapImage { DecodePixelWidth = 192 };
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
