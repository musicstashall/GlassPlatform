namespace GlassSettings.Core.Registry;

public static partial class GlassSettingsRegistry
{
    public const string WindowsNotificationsEnabledValue = "WindowsNotificationsEnabled";
    public const string GlassUpdateNotifiedVersionValue = "GlassUpdateNotifiedVersion";
    public const string OpenGlassUpdateNotifiedVersionValue = "OpenGlassUpdateNotifiedVersion";
    public const string SecureUxThemeUpdateNotifiedVersionValue = "SecureUxThemeUpdateNotifiedVersion";

    public static bool ReadWindowsNotificationsEnabled(bool defaultValue = false) =>
        ReadBool(WindowsNotificationsEnabledValue, defaultValue);

    public static void WriteWindowsNotificationsEnabled(bool enabled) =>
        WriteBool(WindowsNotificationsEnabledValue, enabled);

    public static string? ReadGlassUpdateNotifiedVersion() =>
        ReadString(GlassUpdateNotifiedVersionValue);

    public static void WriteGlassUpdateNotifiedVersion(string version) =>
        GlassRegistry.WriteString(SubKey, GlassUpdateNotifiedVersionValue, version);

    public static string? ReadOpenGlassUpdateNotifiedVersion() =>
        ReadString(OpenGlassUpdateNotifiedVersionValue);

    public static void WriteOpenGlassUpdateNotifiedVersion(string identity) =>
        GlassRegistry.WriteString(SubKey, OpenGlassUpdateNotifiedVersionValue, identity);

    public static string? ReadSecureUxThemeUpdateNotifiedVersion() =>
        ReadString(SecureUxThemeUpdateNotifiedVersionValue);

    public static void WriteSecureUxThemeUpdateNotifiedVersion(string version) =>
        GlassRegistry.WriteString(SubKey, SecureUxThemeUpdateNotifiedVersionValue, version);
}
