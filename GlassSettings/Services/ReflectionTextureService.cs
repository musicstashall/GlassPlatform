namespace GlassSettings.Services;

using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using Microsoft.UI.Xaml.Media.Imaging;
using GlassSettings.Core.Platform;
using Windows.Graphics.Imaging;

/// <summary>Renders PNG tiles/SVG to one published canvas per user SID and display profile.</summary>
public static class ReflectionTextureService
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static uint ReadCurrentAccentColorRgb() =>
        ThemeAccentColorHelper.ToArgbDword(WindowsPersonalizationService.ReadUserAccentColor()) & 0x00FFFFFFu;

    // Theme files may declare a static AppMode; the live Windows app-mode bit is the
    // authoritative value for a color mode that must follow light/dark switches.
    public static bool ReadCurrentThemeIsDark() => !WindowsPersonalizationService.ReadAppsUseLightTheme();

    public static bool IsAccentCanvasStale(ReflectionRenderState.State? state) =>
        state is not null && state.Settings.Enabled && state.Settings.UsesAccentColor
        && state.Settings.NeedsAccentRefresh(state.RenderedAccentRgb, ReadCurrentAccentColorRgb());

    public static bool IsThemeCanvasStale(ReflectionRenderState.State? state) =>
        state is not null && state.Settings.Enabled && state.Settings.UsesThemeColor
        && state.Settings.NeedsThemeRefresh(state.RenderedThemeIsDark, ReadCurrentThemeIsDark());

    public static bool IsDynamicColorCanvasStale(ReflectionRenderState.State? state) =>
        IsAccentCanvasStale(state) || IsThemeCanvasStale(state);

    /// <summary>Whether a source image belongs to the raster Textured gallery.</summary>
    public static bool IsTexture(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || ReflectionCanvasPath.IsUnderPublishedRoot(path))
            return false;
        return string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), "Textured", StringComparison.OrdinalIgnoreCase);
    }

    public static string ResolveSource(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return path;
        var full = Path.GetFullPath(path);
        if (AppliedThemeResourceService.IsUnderCurrentUserAppliedRoot(full))
            return AppliedThemeResourceService.ResolveSourceForDisplay(ThemeResourceCollection.GlassReflection, full) ?? path;
        if (!ReflectionCanvasPath.IsCurrentUserCanvas(full) && !ReflectionCanvasPath.IsLegacyCanvas(full))
            return path;
        var state = ReflectionRenderState.ReadRecipeForOutput(full);
        if (state is null)
            return path;
        // Resolve from the exact per-user recipe even if its output bytes are missing/corrupt;
        // those bytes are separately validated before they can be migrated or adopted.
        return ThemeImageCatalog.LoadReflectionImages().FirstOrDefault(item =>
            string.Equals(Path.GetFullPath(item.FilePath), Path.GetFullPath(state.Source),
                StringComparison.OrdinalIgnoreCase))?.FilePath ?? path;
    }

    public static async Task<string> PrepareAsync(string source, ReflectionRenderSettings? settings = null,
        string? expectedProfile = null, Func<bool>? canPublish = null)
    {
        if (!ThemeResourcePolicy.IsOpenGlassAvailable())
            throw new InvalidOperationException("OpenGlass is not installed.");

        // Resolve the current published canvas back to its recorded source.
        source = ResolveSource(source);
        var isSvg = SvgReflectionRenderer.IsPattern(source);
        settings = (settings ?? ReflectionRenderState.Settings).Normalize();
        await Gate.WaitAsync();
        string? stagingDirectory = null;
        try
        {
            var profile = ReflectionDisplayProfile.Capture();
            if (expectedProfile is not null && expectedProfile != profile.Key)
                throw new IOException("Display configuration changed; reopen reflection settings.");
            int width = profile.Width, height = profile.Height;
            if (width <= 0 || height <= 0 || width > 16384 || height > 16384 ||
                (long)width * height > 33554432)
                throw new InvalidOperationException("Unsupported reflection canvas size.");

            // Persist semantic color modes in the recipe, but render with their live values.
            // The resolved stamps make accent or theme changes invalidate this profile's PNG.
            uint? renderedAccentRgb = settings.Enabled && settings.UsesAccentColor
                ? ReadCurrentAccentColorRgb()
                : null;
            bool? renderedThemeIsDark = settings.Enabled && settings.UsesThemeColor
                ? ReadCurrentThemeIsDark()
                : null;
            uint renderColorRgb = settings.ResolveColorRgb(
                renderedAccentRgb ?? 0, renderedThemeIsDark ?? false);

            // A pre-SID canvas is copied only from the exact ready HKCU profile record,
            // with its original PNG hash verified while the bytes are copied.
            var legacy = ReflectionRenderState.ReadCurrentLegacyProfileRecord(profile.Key);
            if (!settings.UsesAccentColor && !settings.UsesThemeColor && legacy is not null
                && SamePath(legacy.Source, source)
                && legacy.Settings.Normalize() == settings)
            {
                using var migrationMutex = new Mutex(false, ReflectionDisplayProfile.PublicationMutex);
                bool migrationHeld;
                try { migrationHeld = migrationMutex.WaitOne(TimeSpan.FromSeconds(10)); }
                catch (AbandonedMutexException) { migrationHeld = true; }
                if (!migrationHeld) throw new IOException("Reflection profile publication is busy.");
                try
                {
                    if (ReflectionDisplayProfile.Capture().Key == profile.Key)
                    {
                        try
                        {
                            if (TryMigrateLegacyCanvas(legacy, profile.Key) is { } migrated)
                                return migrated;
                        }
                        catch (IOException error)
                        {
                            System.Diagnostics.Trace.TraceWarning("Legacy reflection canvas could not be migrated; trying its recipe: {0}", error);
                        }
                        catch (UnauthorizedAccessException error)
                        {
                            System.Diagnostics.Trace.TraceWarning("Legacy reflection canvas could not be read; trying its recipe: {0}", error);
                        }
                    }
                }
                finally { migrationMutex.ReleaseMutex(); }
            }

            if (!IsTexture(source) && !isSvg)
            {
                if (expectedProfile is not null || ReflectionCanvasPath.IsUnderPublishedRoot(source))
                    throw new InvalidOperationException("A profile recipe cannot use an unsupported or published reflection path as its source.");
                return source;
            }
            var sourceHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(source)));
            var saved = ReflectionRenderState.Read();
            if (saved is not null && saved.Profile == profile.Key
                && ReflectionCanvasPath.IsCurrentUserCanvasForProfile(saved.Output, profile.Key)
                && saved.Source == source && saved.SourceHash == sourceHash
                && saved.Width == width && saved.Height == height && saved.Settings.Normalize() == settings
                && saved.RenderedAccentRgb == renderedAccentRgb
                && saved.RenderedThemeIsDark == renderedThemeIsDark)
                return saved.Output;
            var png = await RenderConfiguredAsync(
                source, width, height, settings, renderColorRgb, renderedThemeIsDark);
            if (sourceHash != Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(source))))
                throw new IOException("Reflection source changed during generation.");
            var directory = Directory.CreateTempSubdirectory("GlassPlatform-Reflection-").FullName;
            stagingDirectory = directory;
            var target = Path.Combine(directory, profile.Key + ".png");
            var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporary, png);
                File.Move(temporary, target, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            // Cross-process exclusion with host reconcile; acquire/release on
            // this thread only, after all asynchronous generation has completed.
            using var publication = new Mutex(false, ReflectionDisplayProfile.PublicationMutex);
            bool held;
            try { held = publication.WaitOne(TimeSpan.FromSeconds(10)); }
            catch (AbandonedMutexException) { held = true; }
            if (!held) throw new IOException("Reflection profile publication is busy.");
            try
            {
                if (ReflectionDisplayProfile.Capture().Key != profile.Key)
                    throw new IOException("Display configuration changed during reflection generation.");
                if (canPublish is not null && !canPublish())
                    throw new OperationCanceledException("Reflection recipe changed before canvas publication.");
                ReflectionRenderState.Invalidate(profile.Key);
                var output = Publish(target);
                ReflectionRenderState.Save(source, output, width, height, sourceHash,
                    Convert.ToHexString(SHA256.HashData(png)), settings, profile.Key,
                    renderedAccentRgb, renderedThemeIsDark);
                return output;
            }
            finally { publication.ReleaseMutex(); }
        }
        finally
        {
            try
            {
                if (stagingDirectory is not null && Directory.Exists(stagingDirectory))
                    Directory.Delete(stagingDirectory, recursive: true);
            }
            catch (IOException error) { System.Diagnostics.Trace.TraceWarning("Reflection staging cleanup: {0}", error); }
            catch (UnauthorizedAccessException error) { System.Diagnostics.Trace.TraceWarning("Reflection staging cleanup: {0}", error); }
            finally { Gate.Release(); }
        }
    }

    public static async Task<byte[]> RenderConfiguredAsync(string source, int width, int height,
        ReflectionRenderSettings settings, uint? resolvedColorRgb = null, bool? resolvedThemeIsDark = null)
    {
        settings = settings.Normalize();
        uint currentAccentRgb = resolvedColorRgb
            ?? (settings.Enabled && settings.UsesAccentColor ? ReadCurrentAccentColorRgb() : 0);
        bool currentThemeIsDark = resolvedThemeIsDark
            ?? (settings.Enabled && settings.UsesThemeColor && ReadCurrentThemeIsDark());
        uint renderColorRgb = settings.ResolveColorRgb(currentAccentRgb, currentThemeIsDark);
        // Keep the disabled recipe in HKCU, but generate a neutral native canvas.
        if (!settings.Enabled) settings = new ReflectionRenderSettings();
        bool isSvg = SvgReflectionRenderer.IsPattern(source);
        if (!IsTexture(source) && !isSvg) throw new InvalidOperationException("Not a generated reflection.");
        if (width <= 0 || height <= 0 || width > 16384 || height > 16384 || (long)width * height > 33554432)
            throw new InvalidOperationException("Unsupported reflection canvas size.");
        if (isSvg && new FileInfo(source).Length > 262144)
            throw new InvalidDataException("SVG source exceeds 256 KiB.");
        var bytes = await File.ReadAllBytesAsync(source);
        if (isSvg) bytes = await Task.Run(() => SvgReflectionRenderer.RenderPng(bytes, width, height));
        using var memory = new MemoryStream(bytes);
        using var input = memory.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(input);
        if (!isSvg && (decoder.PixelWidth > 1024 || decoder.PixelHeight > 1024))
            throw new InvalidDataException("Reflection tile exceeds 1024 pixels.");
        int sw = checked((int)decoder.PixelWidth), sh = checked((int)decoder.PixelHeight);
        if (sw <= 0 || sh <= 0) throw new InvalidDataException("Empty reflection image.");
        var pixels = (await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage)).DetachPixelData();
        var canvas = await Task.Run(() =>
        {
            ReflectionPixelEffects.Colorize(pixels, renderColorRgb);
            if (isSvg)
            {
                if (settings.ScalePercent != 100)
                    pixels = ReflectionPixelEffects.Resize(pixels, sw, sh, width, height, settings.ScalePercent / 100.0);
                ReflectionPixelEffects.ApplyAlpha(pixels, width, height, settings, wrap: false);
                return pixels;
            }
            int tw = Math.Max(1, (int)Math.Round(sw * settings.ScalePercent / 100.0));
            int th = Math.Max(1, (int)Math.Round(sh * settings.ScalePercent / 100.0));
            var tile = ReflectionPixelEffects.Resize(pixels, sw, sh, tw, th);
            // Blur the periodic source cell first, but add noise to the full canvas.
            ReflectionPixelEffects.ApplyAlpha(tile, tw, th,
                settings with { NoisePercent = 0, OpacityPercent = 100 }, wrap: true);
            var repeated = RepeatPixels(tile, tw, th, width, height);
            ReflectionPixelEffects.ApplyAlpha(repeated, width, height,
                settings with { Softness = 0 }, wrap: false);
            return repeated;
        });
        using var encoded = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, encoded);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            (uint)width, (uint)height, 96, 96, canvas);
        await encoder.FlushAsync();
        encoded.Seek(0);
        using var reader = new Windows.Storage.Streams.DataReader(encoded.GetInputStreamAt(0));
        await reader.LoadAsync(checked((uint)encoded.Size));
        var result = new byte[checked((int)encoded.Size)];
        reader.ReadBytes(result);
        return result;
    }

    /// <summary>Preview uses the same native-pixel repetition as the applied canvas.</summary>
    public static async Task<WriteableBitmap> CreatePreviewAsync(string source)
    {
        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(Path.GetFullPath(source));
        using var input = await file.OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(input);
        if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0 ||
            decoder.PixelWidth > 1024 || decoder.PixelHeight > 1024)
            throw new InvalidOperationException("Unsupported reflection preview tile size.");
        // XAML WriteableBitmap expects premultiplied BGRA; PNG generation uses straight alpha.
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        const int width = 148, height = 92;
        var repeated = RepeatPixels(pixels.DetachPixelData(), (int)decoder.PixelWidth,
            (int)decoder.PixelHeight, width, height);
        var bitmap = new WriteableBitmap(width, height);
        using (var stream = bitmap.PixelBuffer.AsStream())
            await stream.WriteAsync(repeated, 0, repeated.Length);
        bitmap.Invalidate();
        return bitmap;
    }

    private static byte[] RepeatPixels(byte[] tile, int tw, int th, int width, int height)
    {
        var result = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x += tw)
                Buffer.BlockCopy(tile, (y % th) * tw * 4, result, (y * width + x) * 4,
                    Math.Min(tw, width - x) * 4);
        return result;
    }

    /// <summary>Copy a legacy canvas only after the exact current-HKCU record and file hash are revalidated.</summary>
    private static string? TryMigrateLegacyCanvas(ReflectionRenderState.State record, string profileKey)
    {
        if (!ReflectionRenderState.IsCurrentProfileLegacyRecord(record, profileKey))
            return null;

        var sourcePath = Path.GetFullPath(record.Output);
        ReflectionCanvasPath.EnsureNoReparsePoints(sourcePath);
        using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 65536, FileOptions.SequentialScan);
        if (source.Length is < 24 or > 67108864)
            return null;

        Span<byte> header = stackalloc byte[24];
        source.ReadExactly(header);
        if (!HasPngHeader(header, record.Width, record.Height))
            return null;
        source.Position = 0;

        EnsurePrivateOutputDirectory();
        var target = ReflectionCanvasPath.ForCurrentUserProfile(profileKey);
        if (target.Length >= 260)
            throw new IOException("Reflection output path exceeds the OpenGlass MAX_PATH limit.");
        ReflectionCanvasPath.EnsureNoReparsePoints(target);
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var destination = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 65536, FileOptions.WriteThrough);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536];
            long copied = 0;
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) != 0)
            {
                copied += read;
                if (copied > 67108864) return null;
                hash.AppendData(buffer, 0, read);
                destination.Write(buffer, 0, read);
            }
            destination.Flush(flushToDisk: true);
            var actualHash = Convert.ToHexString(hash.GetHashAndReset());
            if (copied != source.Length
                || !string.Equals(actualHash, record.OutputHash, StringComparison.OrdinalIgnoreCase))
                return null;

            File.Move(temporary, target, overwrite: true);
            ReflectionRenderState.Save(record.Source, target, record.Width, record.Height,
                record.SourceHash, record.OutputHash, record.Settings, profileKey);
            return target;
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static string Publish(string cachedImage)
    {
        // Check the encoded size before replacing this profile's canvas.
        if (new FileInfo(cachedImage).Length is <= 0 or > 67108864)
            throw new InvalidOperationException("Reflection PNG exceeds the OpenGlass file size limit.");
        var profileKey = Path.GetFileNameWithoutExtension(cachedImage);
        var target = ReflectionCanvasPath.ForCurrentUserProfile(profileKey);
        if (target.Length >= 260)
            throw new IOException("Reflection output path exceeds the OpenGlass MAX_PATH limit.");
        EnsurePrivateOutputDirectory();
        ReflectionCanvasPath.EnsureNoReparsePoints(target);

        // The SID directory has a protected DACL; temporary files inherit it. Other
        // users and display profiles have separate paths and are never inventoried.
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(cachedImage, temporary, overwrite: false);
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        return target;
    }

    private static void EnsurePrivateOutputDirectory()
    {
        var root = Path.GetFullPath(PlatformPaths.ReflectionAppliedRootDirectory);
        ReflectionCanvasPath.EnsureNoReparsePoints(root);
        Directory.CreateDirectory(root);
        ReflectionCanvasPath.EnsureNoReparsePoints(root);

        var directory = Path.GetFullPath(PlatformPaths.ReflectionAppliedDirectory);
        ReflectionCanvasDirectorySecurity.EnsurePrivateDirectory(directory, PlatformPaths.CurrentUserSid);
        ReflectionCanvasPath.EnsureNoReparsePoints(directory);
    }

    private static bool HasPngHeader(ReadOnlySpan<byte> header, int width, int height)
    {
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        return header.Length >= 24 && header[..8].SequenceEqual(signature)
            && System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header[8..12]) == 13
            && header[12..16].SequenceEqual("IHDR"u8)
            && System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header[16..20]) == (uint)width
            && System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header[20..24]) == (uint)height;
    }

    private static bool SamePath(string first, string second)
    {
        try
        {
            return string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);
        }
        catch { return string.Equals(first, second, StringComparison.OrdinalIgnoreCase); }
    }
}
