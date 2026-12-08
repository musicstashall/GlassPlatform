using System.Runtime.InteropServices.WindowsRuntime;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace GlassSettings.Services;

/// <summary>PNG из буфера, принадлежащие только текущему диалогу. Исходные файлы не удаляет.</summary>
internal sealed class FeedbackClipboardImages : IDisposable
{
    private readonly string _directory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GlassPlatform", "Cache", "Feedback", Guid.NewGuid().ToString("N"));
    private readonly HashSet<string> _owned = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public async Task<string> SaveAsync(DataPackageView data, CancellationToken cancellationToken)
    {
        using var source = await (await data.GetBitmapAsync()).OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(source);
        using var bitmap = await decoder.GetSoftwareBitmapAsync();
        using var encoded = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, encoded);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync();
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        var path = Path.Combine(_directory, $"Screenshot-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.png");
        Directory.CreateDirectory(_directory);
        try
        {
            encoded.Seek(0);
            using (var input = encoded.AsStreamForRead())
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                81920, useAsync: true))
                await input.CopyToAsync(output, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            _owned.Add(path);
            return path;
        }
        catch
        {
            TryDeleteFile(path);
            TryDeleteDirectory();
            throw;
        }
    }

    public void Remove(string path)
    {
        if (_owned.Remove(path))
            TryDeleteFile(path);
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var path in _owned)
            TryDeleteFile(path);
        _owned.Clear();
        TryDeleteDirectory();
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Debug.WriteLine($"Feedback clipboard cleanup failed: {ex}"); }
    }

    private void TryDeleteDirectory()
    {
        try { if (Directory.Exists(_directory)) Directory.Delete(_directory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Debug.WriteLine($"Feedback clipboard directory cleanup failed: {ex}"); }
    }
}
