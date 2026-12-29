namespace GlassSettings.Core.Registry;

/// <summary>
/// Состояние проверки стороннего SecureUxTheme. Не использует ключи Glass и OpenGlass:
/// продукты мониторятся независимо и закрываются отдельно.
/// </summary>
public static partial class GlassSettingsRegistry
{
    public const string SecureUxThemeUpdateLastCheckUtcValue = "SecureUxThemeUpdateLastCheckUtc";
    public const string SecureUxThemeUpdatePendingVersionValue = "SecureUxThemeUpdatePendingVersion";
    public const string SecureUxThemeUpdatePendingUrlValue = "SecureUxThemeUpdatePendingUrl";
    public const string SecureUxThemeUpdateNoticeDismissedVersionValue = "SecureUxThemeUpdateNoticeDismissedVersion";

    public static DateTime? ReadSecureUxThemeUpdateLastCheckUtc() =>
        FromUpdateCheckFileTime(ReadUpdateCheckState().LastCheckSecureUxThemeUtc);

    public static void WriteSecureUxThemeUpdateLastCheckUtc(DateTime utc) =>
        MutateUpdateCheckState(state => state with { LastCheckSecureUxThemeUtc = ToUpdateCheckFileTime(utc) });

    public static string? ReadSecureUxThemeUpdatePendingVersion() =>
        ReadString(SecureUxThemeUpdatePendingVersionValue);

    public static string? ReadSecureUxThemeUpdatePendingUrl() =>
        ReadString(SecureUxThemeUpdatePendingUrlValue);

    /// <summary>Первоисточник существования pending — флаг структуры UpdateCheckState.</summary>
    public static bool HasSecureUxThemeUpdatePending() =>
        (ReadUpdateCheckState().Flags & UpdateFlagSecureUxTheme) != 0;

    private static bool HasSecureUxThemeUpdatePendingPayload() =>
        !string.IsNullOrWhiteSpace(ReadSecureUxThemeUpdatePendingUrl())
        && !string.IsNullOrWhiteSpace(ReadSecureUxThemeUpdatePendingVersion());

    public static void WriteSecureUxThemeUpdatePending(string version, string htmlUrl)
    {
        var previous = ReadSecureUxThemeUpdatePendingVersion();
        GlassRegistry.WriteString(SubKey, SecureUxThemeUpdatePendingVersionValue, version);
        GlassRegistry.WriteString(SubKey, SecureUxThemeUpdatePendingUrlValue, htmlUrl);
        if (!string.Equals(previous, version, StringComparison.OrdinalIgnoreCase))
            ClearSecureUxThemeUpdateNoticeDismissedVersion();
        RefreshUpdateCheckFlags();
    }

    public static string? ReadSecureUxThemeUpdateNoticeDismissedVersion() =>
        ReadString(SecureUxThemeUpdateNoticeDismissedVersionValue);

    public static void WriteSecureUxThemeUpdateNoticeDismissedVersion(string version) =>
        GlassRegistry.WriteString(SubKey, SecureUxThemeUpdateNoticeDismissedVersionValue, version);

    public static void ClearSecureUxThemeUpdateNoticeDismissedVersion() =>
        GlassRegistry.DeleteValue(SubKey, SecureUxThemeUpdateNoticeDismissedVersionValue);

    public static void ClearSecureUxThemeUpdatePending()
    {
        GlassRegistry.DeleteValue(SubKey, SecureUxThemeUpdatePendingVersionValue);
        GlassRegistry.DeleteValue(SubKey, SecureUxThemeUpdatePendingUrlValue);
        ClearSecureUxThemeUpdateNoticeDismissedVersion();
        RefreshUpdateCheckFlags();
    }
}
