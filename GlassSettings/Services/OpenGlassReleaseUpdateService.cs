using System.Diagnostics;
using GlassSettings.Core.Registry;
using Microsoft.Win32;

namespace GlassSettings.Services;

public enum OpenGlassReleaseChannel
{
    /// <summary>Тег без суффикса. В официальном EXE это DLL с FileDescription «(MILComp)».</summary>
    Current,

    /// <summary>Тег с суффиксом -legacy. В официальном EXE это DLL с FileDescription «(Legacy)».</summary>
    Legacy
}

public sealed class OpenGlassReleaseInfo
{
    public required string Tag { get; init; }
    public required string Version { get; init; }
    public required string HtmlUrl { get; init; }
    public OpenGlassReleaseChannel Channel { get; init; }
    public bool Repair { get; init; }
}

/// <summary>
/// Чтение pending-предложений OpenGlass из реестра и локальные правила каналов.
/// Сама проверка релизов (GitHub API, выбор по каналу и битности, запись pending)
/// живёт в GlassSettings.Native.
/// </summary>
public static class OpenGlassReleaseUpdateService
{
    /// <summary>Тот же порог, что GlassOpenGlassPackage: сборка Windows от 28000 берёт MILComp.</summary>
    public const int MilCompWindowsBuild = 28000;

    public const string ReleasesPageUrl = "https://github.com/ALTaleX531/OpenGlass/releases";

    /// <summary>Pending из реестра. Канал не дописывается как -legacy, если pending его не хранит.</summary>
    public static OpenGlassReleaseInfo? TryReadPendingRelease()
    {
        var version = GlassSettingsRegistry.ReadOpenGlassUpdatePendingVersion();
        var url = GlassSettingsRegistry.ReadOpenGlassUpdatePendingUrl();
        if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(url))
            return null;

        var channel = OpenGlassReleaseChannel.Legacy;
        if (GlassSettingsRegistry.ReadOpenGlassUpdateChannelId() is { } channelId
            && TryParseChannelId(channelId, out var parsed))
            channel = parsed;
        var repair = GlassSettingsRegistry.IsOpenGlassUpdateRepair();
        return new OpenGlassReleaseInfo
        {
            Tag = channel == OpenGlassReleaseChannel.Legacy ? "v" + version + "-legacy" : "v" + version,
            Version = version,
            HtmlUrl = url,
            Channel = channel,
            Repair = repair
        };
    }

    public static OpenGlassReleaseChannel ChannelForWindowsBuild(int build) =>
        build >= MilCompWindowsBuild ? OpenGlassReleaseChannel.Current : OpenGlassReleaseChannel.Legacy;

    public static int ReadWindowsBuild()
    {
        try
        {
            var view = Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Default;
            using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var key = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var text = key?.GetValue("CurrentBuild") as string
                ?? key?.GetValue("CurrentBuildNumber") as string;
            return int.TryParse(text, out var build) ? build : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>Вариант установленной DLL: суффикс FileDescription, как при разборе официального EXE.</summary>
    public static OpenGlassReleaseChannel? TryGetInstalledChannel(string? dllPath)
    {
        if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
            return null;

        try
        {
            var description = FileVersionInfo.GetVersionInfo(dllPath).FileDescription;
            if (string.IsNullOrWhiteSpace(description))
                return null;
            if (description.EndsWith("(MILComp)", StringComparison.OrdinalIgnoreCase))
                return OpenGlassReleaseChannel.Current;
            if (description.EndsWith("(Legacy)", StringComparison.OrdinalIgnoreCase))
                return OpenGlassReleaseChannel.Legacy;
        }
        catch
        {
            return null;
        }

        return null;
    }

    public static string ChannelId(OpenGlassReleaseChannel channel) =>
        channel == OpenGlassReleaseChannel.Legacy ? "legacy" : "current";

    public static bool TryParseChannelId(string? text, out OpenGlassReleaseChannel channel)
    {
        if (string.Equals(text, "legacy", StringComparison.OrdinalIgnoreCase))
        {
            channel = OpenGlassReleaseChannel.Legacy;
            return true;
        }

        if (string.Equals(text, "current", StringComparison.OrdinalIgnoreCase))
        {
            channel = OpenGlassReleaseChannel.Current;
            return true;
        }

        channel = OpenGlassReleaseChannel.Current;
        return false;
    }

    public static bool IsInstalledOlderThan(string? installedVersion, string latestVersion)
    {
        if (string.IsNullOrWhiteSpace(installedVersion) || string.IsNullOrWhiteSpace(latestVersion))
            return false;

        var installed = ParseVersionParts(installedVersion);
        var latest = ParseVersionParts(latestVersion);
        var count = Math.Max(installed.Length, latest.Length);
        for (var i = 0; i < count; i++)
        {
            var a = i < installed.Length ? installed[i] : 0;
            var b = i < latest.Length ? latest[i] : 0;
            if (a < b) return true;
            if (a > b) return false;
        }

        return false;
    }

    public static bool IsInstalledAtLeast(string? installedVersion, string pendingVersion) =>
        !IsInstalledOlderThan(installedVersion, pendingVersion);

    private static int[] ParseVersionParts(string version)
    {
        var cleaned = version.Trim();
        if (cleaned.StartsWith('v') || cleaned.StartsWith('V'))
            cleaned = cleaned[1..];

        var cut = cleaned.IndexOfAny(['-', ' ']);
        if (cut >= 0)
            cleaned = cleaned[..cut];

        return cleaned.Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => int.TryParse(p, out var n) ? n : 0)
            .ToArray();
    }
}
