using GlassSettings.Core.Registry;

namespace GlassSettings.Services;

public sealed class SecureUxThemeReleaseInfo
{
    public required string Tag { get; init; }
    public required string Version { get; init; }
    public required string HtmlUrl { get; init; }
}

/// <summary>
/// Сторонний продукт: свой GitHub-релиз, свои ключи последней проверки и предложения.
/// Не читает catalog Glass, не зависит от проверки OpenGlass. Сама проверка
/// (GitHub API, сравнение с MSI-версией, запись pending) живёт в GlassSettings.Native;
/// здесь только чтение pending из реестра.
/// </summary>
public static class SecureUxThemeReleaseUpdateService
{
    public const string ReleasesPageUrl = "https://github.com/namazso/SecureUxTheme/releases/latest";

    /// <summary>Pending из отдельного ключа. Никаких версий из Glass/OpenGlass.</summary>
    public static SecureUxThemeReleaseInfo? TryReadPendingRelease()
    {
        var version = GlassSettingsRegistry.ReadSecureUxThemeUpdatePendingVersion();
        var url = GlassSettingsRegistry.ReadSecureUxThemeUpdatePendingUrl();
        if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(url))
            return null;

        return new SecureUxThemeReleaseInfo
        {
            Tag = "v" + version,
            Version = version,
            HtmlUrl = url
        };
    }
}
