namespace GlassSettings.Services;

/// <summary>Windows-safe filename validation shared by the hosted save picker.</summary>
internal static class SaveFilePickerPath
{
    public static string? Resolve(string directory, string? fileName, string defaultExtension = ".txt")
    {
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(fileName))
            return null;

        if (fileName.EndsWith(' ') || fileName.EndsWith('.'))
            return null;
        var name = fileName;
        if (name.Length == 0 || name.Length > 255 || name is "." or ".."
            || name.EndsWith('.') || name.EndsWith(' '))
            return null;

        foreach (var c in name)
        {
            if (c < 32 || c is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*')
                return null;
        }

        var stem = name.Split('.')[0].Trim();
        if (string.Equals(stem, "CON", StringComparison.OrdinalIgnoreCase)
            || string.Equals(stem, "PRN", StringComparison.OrdinalIgnoreCase)
            || string.Equals(stem, "AUX", StringComparison.OrdinalIgnoreCase)
            || string.Equals(stem, "NUL", StringComparison.OrdinalIgnoreCase)
            || string.Equals(stem, "CONIN$", StringComparison.OrdinalIgnoreCase)
            || string.Equals(stem, "CONOUT$", StringComparison.OrdinalIgnoreCase)
            || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
                && (stem[3] is (>= '1' and <= '9') or '¹' or '²' or '³')))
            return null;

        if (string.IsNullOrEmpty(Path.GetExtension(name)))
            name += defaultExtension;
        if (name.Length > 255)
            return null;

        try
        {
            if (!ExecutableFilePickerCatalog.IsValidDirectory(directory))
                return null;
            var target = Path.Combine(directory, name);
            return Directory.Exists(target) ? null : target;
        }
        catch
        {
            return null;
        }
    }
}
