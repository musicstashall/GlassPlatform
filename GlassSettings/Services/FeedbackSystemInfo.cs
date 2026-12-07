using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace GlassSettings.Services;

/// <summary>
/// Сведения о системе для заявки GlassFeedbackBot: версия Windows (DisplayVersion + сборка + UBR),
/// архитектура процесса и версии установленных продуктов. Только версии — без путей и имён устройства.
/// </summary>
internal static class FeedbackSystemInfo
{
    private const string CurrentVersionKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
    private const int MaxWindowsVersionLength = 56;
    private const int MaxProductVersionLength = 24;

    /// <summary>Например <c>24H2 (10.0.26100.3915)</c>; при недоступности реестра — <c>unknown</c>.</summary>
    public static string GetWindowsVersion()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(CurrentVersionKey, writable: false);
            if (key is null)
                return "unknown";

            var display = (key.GetValue("DisplayVersion") as string)?.Trim();
            var buildText = (key.GetValue("CurrentBuildNumber") as string)?.Trim();
            var build = int.TryParse(buildText, out var parsedBuild) ? parsedBuild : 0;
            var ubr = key.GetValue("UBR") is int revision ? revision : 0;

            var assembly = string.Empty;
            if (build > 0)
            {
                var osVersion = Environment.OSVersion.Version;
                assembly = ubr > 0
                    ? $"({osVersion.Major}.{osVersion.Minor}.{build}.{ubr})"
                    : $"({osVersion.Major}.{osVersion.Minor}.{build})";
            }

            var built = string.IsNullOrEmpty(display) ? assembly : $"{display} {assembly}".Trim();
            var sanitized = SanitizeVersion(built, MaxWindowsVersionLength, allowParens: true);
            return sanitized.Length == 0 ? "unknown" : sanitized;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"GlassSettings feedback OS version failed: {ex}");
            return "unknown";
        }
    }

    public static string GetArchitecture() => RuntimeInformation.OSArchitecture switch
    {
        Architecture.X64 => "x64",
        Architecture.X86 => "x86",
        Architecture.Arm64 => "arm64",
        Architecture.Arm => "arm",
        _ => "unknown"
    };

    /// <summary>
    /// Известные продукты с версиями. Неизвестные и неустановленные пропускаются,
    /// чтобы сервер не отклонял заявку по неизвестному ключу.
    /// </summary>
    public static IReadOnlyDictionary<string, string> GetProducts()
    {
        var products = new SortedDictionary<string, string>(StringComparer.Ordinal);

        TryAdd(products, "settings", ReadSettingsVersion());
        TryAdd(products, "platform-x64", ReadProductVersion("platform64"));
        TryAdd(products, "platform-x86", ReadProductVersion("platform32"));
        TryAdd(products, "openglass-resources", ReadProductVersion("openglassResources"));
        TryAdd(products, "openglass", ReadOpenGlassVersion());
        TryAdd(products, "secureuxtheme", ReadSecureUxThemeVersion());

        return products;
    }

    /// <summary>FileVersion запущенного GlassSettings.exe.</summary>
    private static string? ReadSettingsVersion()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(path))
                return null;

            return PlatformModuleVersions.TryReadFileVersion(path, out var version) ? version : null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"GlassSettings feedback settings version failed: {ex}");
            return null;
        }
    }

    private static string? ReadProductVersion(string id) =>
        GlassInstalledProducts.TryReadVersion(id, out var version) ? version : null;

    private static string? ReadOpenGlassVersion()
    {
        try
        {
            return OpenGlassVersionService.TryGetInstalledVersion(out var version, out _) ? version : null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"GlassSettings feedback OpenGlass version failed: {ex}");
            return null;
        }
    }

    private static string? ReadSecureUxThemeVersion()
    {
        try
        {
            return SecureUxThemeMsiService.TryReadInstalledVersion();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"GlassSettings feedback SecureUxTheme version failed: {ex}");
            return null;
        }
    }

    private static void TryAdd(IDictionary<string, string> products, string id, string? version)
    {
        var normalized = SanitizeVersion(version, MaxProductVersionLength, allowParens: false);
        if (normalized.Length > 0 && normalized != "unknown")
            products[id] = normalized;
    }

    /// <summary>Версия из допустимого набора символов; лишнее приводит к <c>unknown</c>.</summary>
    private static string SanitizeVersion(string? value, int maxLength, bool allowParens)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var trimmed = value.Trim();
        if (trimmed.Length > maxLength)
            return string.Empty;

        foreach (var c in trimmed)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+')
                continue;
            if (allowParens && c is ' ' or '(' or ')')
                continue;

            return string.Empty;
        }

        return trimmed;
    }
}
