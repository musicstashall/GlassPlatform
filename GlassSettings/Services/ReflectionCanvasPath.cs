namespace GlassSettings.Services;

using System.Text.RegularExpressions;
using GlassSettings.Core.Platform;

/// <summary>Canonical path rules for per-user reflection canvases and legacy flat outputs.</summary>
internal static class ReflectionCanvasPath
{
    private const string Extension = ".png";
    private static readonly Regex ProfileKeyPattern = new(
        @"\A[0-9]+x[0-9]+_(?i:DPI)[0-9]+_[0-9A-Fa-f]{16}\z",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static bool IsProfileKey(string? profileKey) =>
        !string.IsNullOrWhiteSpace(profileKey) && ProfileKeyPattern.IsMatch(profileKey);

    public static bool IsProfileKeyForSize(string? profileKey, int width, int height)
    {
        if (!IsProfileKey(profileKey) || width <= 0 || height <= 0) return false;
        var separator = profileKey!.IndexOf('_');
        var resolution = profileKey[..separator];
        var x = resolution.IndexOf('x');
        return x > 0
            && int.TryParse(resolution[..x], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var profileWidth)
            && int.TryParse(resolution[(x + 1)..], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var profileHeight)
            && profileWidth == width && profileHeight == height;
    }

    public static string ForCurrentUserProfile(string profileKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileKey);
        if (!IsProfileKey(profileKey))
            throw new ArgumentException("Invalid reflection display-profile key.", nameof(profileKey));
        return Path.Combine(PlatformPaths.ReflectionAppliedDirectory, profileKey + Extension);
    }

    public static bool IsCurrentUserCanvas(string? path)
    {
        try { return IsCanvasInDirectory(path, PlatformPaths.ReflectionAppliedDirectory); }
        catch { return false; }
    }

    public static bool IsCurrentUserCanvasForProfile(string? path, string profileKey) =>
        IsProfileKey(profileKey)
        && IsCurrentUserCanvas(path)
        && string.Equals(Path.GetFileName(path), profileKey + Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>Legacy flat path shape. It is not proof of ownership without a matching HKCU record.</summary>
    public static bool IsLegacyCanvas(string? path)
    {
        try { return IsCanvasInDirectory(path, PlatformPaths.ReflectionAppliedRootDirectory); }
        catch { return false; }
    }

    public static bool IsLegacyCanvasForProfile(string? path, string profileKey) =>
        IsProfileKey(profileKey)
        && IsLegacyCanvas(path)
        && string.Equals(Path.GetFileName(path), profileKey + Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>True for anything beneath the published-output root, not just recognized canvases.</summary>
    public static bool IsUnderPublishedRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return false;
        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetFullPath(PlatformPaths.ReflectionAppliedRootDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(full, root, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(root + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>Reject reparse points anywhere in an existing prefix, including the target itself.</summary>
    public static void EnsureNoReparsePoints(string path)
    {
        var current = Path.GetFullPath(path);
        while (!string.IsNullOrEmpty(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Reflection paths must not contain reparse points.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent)
                || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;
            current = parent;
        }
    }

    private static bool IsCanvasInDirectory(string? path, string directory)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return false;
        try
        {
            var full = Path.GetFullPath(path);
            var expectedDirectory = Path.GetFullPath(directory);
            if (!string.Equals(Path.GetDirectoryName(full), expectedDirectory, StringComparison.OrdinalIgnoreCase))
                return false;
            var fileName = Path.GetFileName(full);
            if (!fileName.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
                return false;
            return IsProfileKey(Path.GetFileNameWithoutExtension(fileName));
        }
        catch
        {
            return false;
        }
    }
}
