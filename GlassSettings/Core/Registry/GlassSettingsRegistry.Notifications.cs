namespace GlassSettings.Core.Registry;

public static partial class GlassSettingsRegistry
{
    public const string WindowsNotificationsEnabledValue = "WindowsNotificationsEnabled";

    public static bool ReadWindowsNotificationsEnabled(bool defaultValue = false) =>
        ReadBool(WindowsNotificationsEnabledValue, defaultValue);

    public static void WriteWindowsNotificationsEnabled(bool enabled) =>
        WriteBool(WindowsNotificationsEnabledValue, enabled);
}
