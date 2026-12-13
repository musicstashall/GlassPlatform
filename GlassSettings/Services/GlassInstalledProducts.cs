using GlassSettings.Core.Platform;
using Microsoft.Win32;

namespace GlassSettings.Services;

/// <summary>
/// Установленные продукты Glass, которые умеет обновлять каталог version.json.
/// Платформа и Resources — DisplayVersion MSI (тот же VERSIONSTRING, что пишет установщик
/// и публикует каталог в products[].version). Не ProductVersion GlassCore.dll:
/// строка в DLL может отставать от версии пакета. Settings — FileVersion GlassSettings.exe
/// против payloadVersion. Коды платформы совпадают с GlassInstallMsi::kProductPlatformX64/X86.
/// </summary>
internal static class GlassInstalledProducts
{
    private const string Platform64ProductCode = "{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5071}";
    private const string Platform32ProductCode = "{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5072}";
    private const string ResourcesProductCode = "{6D6046DB-6B28-4F2C-8A7D-EB6CF13CBBD9}";

    public static bool TryReadVersion(string id, out string version)
    {
        version = string.Empty;
        return id switch
        {
            "platform64" => TryReadPlatform(GlassPlatformArch.X64, out version),
            "platform32" => TryReadPlatform(GlassPlatformArch.X86, out version),
            "settings64" => TryReadSettings(GlassPlatformArch.X64, out version),
            "settings32" => TryReadSettings(GlassPlatformArch.X86, out version),
            "openglassResources" => TryReadResources(out version),
            _ => false
        };
    }

    public static bool IsStillOlder(GlassProductUpdate offer) =>
        TryReadVersion(offer.Id, out var installed)
        && GlassReleaseUpdateService.IsInstalledOlderThan(installed, offer.Version);

    /// <summary>
    /// Lowest registered platform MSI version across installed architectures. This uses the same
    /// source and comparison semantics as bundle-offer reconciliation, unlike the module DLL
    /// ProductVersion used on the Home page for diagnostics.
    /// </summary>
    public static string? TryReadInstalledBundleVersion()
    {
        string? oldest = null;
        foreach (var id in new[] { "platform64", "platform32" })
        {
            if (!TryReadVersion(id, out var installed))
                continue;
            if (oldest is null || GlassReleaseUpdateService.IsInstalledOlderThan(installed, oldest))
                oldest = installed;
        }

        return oldest;
    }

    private static bool TryReadPlatform(GlassPlatformArch arch, out string version)
    {
        version = string.Empty;
        if (arch == GlassPlatformArch.X64 && !Environment.Is64BitOperatingSystem)
            return false;

        var code = arch == GlassPlatformArch.X64 ? Platform64ProductCode : Platform32ProductCode;
        var view = arch == GlassPlatformArch.X64 ? RegistryView.Registry64 : RegistryView.Registry32;
        return TryReadUninstallDisplay(code, view, out version);
    }

    private static bool TryReadSettings(GlassPlatformArch arch, out string version)
    {
        version = string.Empty;
        if (arch == GlassPlatformArch.X64 && !Environment.Is64BitOperatingSystem)
            return false;

        var root = GlassModulePath.GetInstallRootForArch(arch);
        if (string.IsNullOrEmpty(root))
            return false;

        var nested = Path.Combine(root, "GlassSettings", "GlassSettings.exe");
        var flat = Path.Combine(root, "GlassSettings.exe");
        var path = File.Exists(nested) ? nested : File.Exists(flat) ? flat : null;
        return path is not null && PlatformModuleVersions.TryReadFileVersion(path, out version);
    }

    private static bool TryReadResources(out string version)
    {
        version = string.Empty;
        if (!Environment.Is64BitOperatingSystem)
            return false;

        return TryReadUninstallDisplay(ResourcesProductCode, RegistryView.Registry64, out version);
    }

    private static bool TryReadUninstallDisplay(string productCode, RegistryView view, out string version)
    {
        version = string.Empty;
        try
        {
            using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var key = hive.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + productCode);
            var display = key?.GetValue("DisplayVersion") as string;
            if (string.IsNullOrWhiteSpace(display))
                return false;
            version = display.Trim();
            return true;
        }
        catch
        {
            return false;
        }
    }
}
