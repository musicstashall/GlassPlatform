using System.Globalization;
using System.Runtime.InteropServices;
using GlassSettings.Core.Platform;
using GlassSettings.Strings;
using Microsoft.Win32;

namespace GlassSettings.Services;

/// <summary>Read-only Windows 10 to 11 detection; never infer an upgrade from a missing baseline.</summary>
public static class WindowsUpgradeNoticeService
{
    private const string InstallerKey = @"Software\StanislavKa\GlassPlatform\Installer";
    private const string Platform64 = "{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5071}";
    private const string Platform32 = "{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5072}";
    private static bool _dismissed;
    private static readonly string[] ShellHosts =
        ["SearchHost.exe", "ShellExperienceHost.exe", "ShellHost.exe", "StartMenuExperienceHost.exe"];

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MsiQueryProductStateW(string product);

    private static int WindowsBuild()
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        return int.TryParse(key?.GetValue("CurrentBuildNumber") as string,
            NumberStyles.None, CultureInfo.InvariantCulture, out var build) ? build : 0;
    }

    private static bool NeedsUpdate(RegistryKey? key, string name, string product)
    {
        // INSTALLSTATE_DEFAULT (5): marker alone is not evidence of an installed MSI.
        return MsiQueryProductStateW(product) == 5 && key?.GetValue(name) is int build
            && build > 0 && build < 22000;
    }

    public static bool IsPending()
    {
        try
        {
            if (WindowsBuild() < 22000) return false;
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = machine.OpenSubKey(InstallerKey);
            return (Environment.Is64BitOperatingSystem && NeedsUpdate(key, "PlatformWindowsBuildX64", Platform64))
                || NeedsUpdate(key, "PlatformWindowsBuildX86", Platform32);
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException or DllNotFoundException or EntryPointNotFoundException)
        {
            return false; // unknown is not a confirmed transition
        }
    }

    public static bool ShouldShow => !_dismissed && IsPending();
    public static void Dismiss() => _dismissed = true; // ask again on next launch until resolved

    // Review is independent of the transition marker and does not mutate either list.
    public static bool HasBlockedShellHosts()
    {
        try
        {
            if (WindowsBuild() < 22000) return false;
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\StanislavKa\GlassPlatform\BlockList");
            return ShellHosts.Any(name => key?.GetValue(name) is int value && value != 0);
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    public static async Task OpenSetupAsync()
    {
        var missing = string.IsNullOrEmpty(GlassMaintenanceSetupPaths.SetupExecutablePath());
        if (!missing && GlassMaintenanceSetupLaunchService.TryLaunch()) return;
        await HostedConfirmationDialogService.ConfirmAsync(new HostedConfirmationSpec
        {
            Title = GlassSettingsResources.Get("System_MaintenanceTitle"),
            Body = HostedConfirmationDialogService.CreateBody(GlassSettingsResources.Get(missing
                ? "WindowsUpgrade_CacheUnavailable" : "Home_InstallationMaintenanceLaunchFailed")),
            Footer = HostedConfirmationDialogService.CreateFooter(GlassSettingsResources.Get("Dialog_Close"))
        });
    }
}
