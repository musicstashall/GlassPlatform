namespace GlassSettings.Core.Registry;



using System.Buffers.Binary;
using System.Globalization;
using GlassSettings.Strings;



/// <summary>Периодичность проверки новых версий продукта (единая для всех систем).</summary>

public enum UpdateCheckInterval

{

    Daily = 0,

    Weekly = 1,

    Monthly = 2,

    Never = 3

}



/// <summary>
/// Бинарный fingerprint контролируемых DWM-значений после apply темы (REG_BINARY, 36 байт):
/// поля подряд в little-endian: version (=2), presentMask, 7 DWORD-слотов
/// (см. OpenGlassThemeSection.ComputeSaveDirtyFingerprint).
/// Биты presentMask: 0 GlassType, 1 ColorizationColorOverride, 2 GlassOpacity,
/// 3 ColorizationColorInactive, 4 ColorizationColorBalanceOverride,
/// 5 ColorizationBlurBalanceOverride, 6 ColorizationAfterglowBalanceOverride,
/// 7 — наличие ColorizationAfterglowOverride (значение темы не хранится).
/// Отсутствие слота = бит сброшен, значение поля — 0.
/// </summary>
public readonly record struct ThemeDwmFingerprint(
    uint Version,
    uint PresentMask,
    uint GlassType,
    uint GlassColorOverride,
    uint GlassOpacity,
    uint ColorizationColorInactive,
    uint ColorBalanceOverride,
    uint BlurBalanceOverride,
    uint AfterglowBalanceOverride);



/// <summary>Параметры GlassSettings в HKCU\Software\StanislavKa\GlassPlatform\GlassSettings.</summary>

public static partial class GlassSettingsRegistry

{

    private const string SubKey = "GlassSettings";



    public const string EnableSystemFontValue = "EnableSystemFont";

    /// <summary>Опциональная проверка настроек при старте GlassSettings (карточка в настройках приложения).</summary>
    public const string ValidateSettingsOnStartupValue = "ValidateSettingsOnStartup";

    public const string AppThemeValue = "AppTheme";

    public const string WindowBackdropValue = "WindowBackdrop";

    public const string WindowBusyOverlayModeValue = "WindowBusyOverlayMode";

    public const string OpenGlassUpdateLastCheckUtcValue = "OpenGlassUpdateLastCheckUtc";

    public const string OpenGlassUpdatePendingVersionValue = "OpenGlassUpdatePendingVersion";

    public const string OpenGlassUpdatePendingUrlValue = "OpenGlassUpdatePendingUrl";

    public const string OpenGlassUpdateNoticeDismissedVersionValue = "OpenGlassUpdateNoticeDismissedVersion";

    public const string UpdateCheckIntervalValue = "UpdateCheckInterval";

    public const string AppUiLanguageValue = "AppUiLanguage";

    public const string ExecutableFilePickerLastPathValue = "ExecutableFilePickerLastPath";

    public const string BackupFilePickerLastPathValue = "BackupFilePickerLastPath";

    public const string SaveFilePickerLastPathValue = "SaveFilePickerLastPath";

    public const string LastAppliedThemeFilePathValue = "LastAppliedThemeFilePath";

    /// <summary>Accent baseline исходной темы (0xAARRGGBB) для Default на Colors.</summary>
    public const string LastAppliedThemeAccentColorValue = "LastAppliedThemeAccentColor";

    /// <summary>Fingerprint DWM после apply темы — baseline кнопки «Сохранить» (REG_BINARY, см. ThemeDwmFingerprint).</summary>
    public const string LastAppliedThemeDwmFingerprintValue = "LastAppliedThemeDwmFingerprint";



    // Устаревшие ключи (миграция при чтении).

    private const string LegacyCachedTagValue = "OpenGlassUpdateCachedTag";

    private const string LegacyCachedUrlValue = "OpenGlassUpdateCachedUrl";

    private const string LegacyDismissedTagValue = "OpenGlassUpdateDismissedTag";



    public static bool ReadEnableSystemFont(bool defaultValue = false)

    {

        var value = GlassRegistry.ReadDword(SubKey, EnableSystemFontValue);

        return value.HasValue ? value.Value != 0 : defaultValue;

    }



    public static void WriteEnableSystemFont(bool enabled) =>

        GlassRegistry.WriteDword(SubKey, EnableSystemFontValue, enabled ? 1u : 0u);

    public static bool ReadValidateSettingsOnStartup(bool defaultValue = false)
    {
        var value = GlassRegistry.ReadDword(SubKey, ValidateSettingsOnStartupValue);
        return value.HasValue ? value.Value != 0 : defaultValue;
    }

    public static void WriteValidateSettingsOnStartup(bool enabled) =>
        GlassRegistry.WriteDword(SubKey, ValidateSettingsOnStartupValue, enabled ? 1u : 0u);



    public static AppThemeMode ReadAppTheme(AppThemeMode defaultValue = AppThemeMode.System) =>

        ReadEnum(AppThemeValue, defaultValue, static v => v <= (uint)AppThemeMode.Dark);



    public static void WriteAppTheme(AppThemeMode mode) =>

        WriteEnumOrDelete(AppThemeValue, (uint)mode, (uint)AppThemeMode.System);



    public static AppWindowBackdropMode ReadWindowBackdrop(AppWindowBackdropMode defaultValue = AppWindowBackdropMode.System) =>

        ReadEnum(WindowBackdropValue, defaultValue, static v => v <= (uint)AppWindowBackdropMode.Blur);



    public static void WriteWindowBackdrop(AppWindowBackdropMode mode) =>

        WriteEnumOrDelete(WindowBackdropValue, (uint)mode, (uint)AppWindowBackdropMode.System);



    public static WindowBusyOverlayMode ReadWindowBusyOverlayMode(

        WindowBusyOverlayMode defaultValue = WindowBusyOverlayMode.AcrylicChrome) =>

        ReadEnum(WindowBusyOverlayModeValue, defaultValue, static v => v <= (uint)WindowBusyOverlayMode.Dim);



    public static void WriteWindowBusyOverlayMode(WindowBusyOverlayMode mode) =>

        WriteEnumOrDelete(WindowBusyOverlayModeValue, (uint)mode, (uint)WindowBusyOverlayMode.AcrylicChrome);



    /// <summary>BCP-47 или null — системный язык.</summary>
    public static string? ReadAppUiLanguage()
    {
        var stored = ReadString(AppUiLanguageValue);
        if (!string.IsNullOrWhiteSpace(stored))
            return AppUiLanguage.Normalize(stored);

        return ReadLegacyAppUiLanguageDword();
    }



    public static void WriteAppUiLanguage(string? bcp47Tag)
    {
        var normalized = AppUiLanguage.Normalize(bcp47Tag);
        if (normalized is null)
        {
            GlassRegistry.DeleteValue(SubKey, AppUiLanguageValue);
            return;
        }

        if (!UiLanguageCatalog.GetLanguageTags().Contains(normalized, StringComparer.OrdinalIgnoreCase))
            return;

        GlassRegistry.WriteString(SubKey, AppUiLanguageValue, normalized);
    }

    public static string? ReadExecutableFilePickerLastPath() =>
        ReadString(ExecutableFilePickerLastPathValue);

    public static void WriteExecutableFilePickerLastPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        GlassRegistry.WriteString(SubKey, ExecutableFilePickerLastPathValue, path);
    }

    public static string? ReadSaveFilePickerLastPath() =>
        ReadString(SaveFilePickerLastPathValue);

    public static void WriteSaveFilePickerLastPath(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
            GlassRegistry.WriteString(SubKey, SaveFilePickerLastPathValue, path);
    }

    public static string? ReadBackupFilePickerLastPath() =>
        ReadString(BackupFilePickerLastPathValue);

    public static void WriteBackupFilePickerLastPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        GlassRegistry.WriteString(SubKey, BackupFilePickerLastPathValue, path);
    }

    /// <summary>Последний успешно применённый .theme (исходник для Default акцента на Colors).</summary>
    public static string? ReadLastAppliedThemeFilePath() =>
        ReadString(LastAppliedThemeFilePathValue);

    public static void WriteLastAppliedThemeFilePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        GlassRegistry.WriteString(SubKey, LastAppliedThemeFilePathValue, path);
    }

    public static uint? ReadLastAppliedThemeAccentColor() =>
        GlassRegistry.ReadDword(SubKey, LastAppliedThemeAccentColorValue);

    public static void WriteLastAppliedThemeAccentColor(uint colorRefDword) =>
        GlassRegistry.WriteDword(SubKey, LastAppliedThemeAccentColorValue, colorRefDword);

    // Бинарный fingerprint: 9 DWORD подряд little-endian (36 байт) —
    // version, presentMask, 7 слотов. См. ThemeDwmFingerprint.
    private const int ThemeDwmFingerprintByteCount = 36;

    public static ThemeDwmFingerprint? ReadLastAppliedThemeDwmFingerprint()
    {
        var bytes = GlassRegistry.ReadBinary(SubKey, LastAppliedThemeDwmFingerprintValue);
        if (bytes is not null && bytes.Length >= ThemeDwmFingerprintByteCount)
        {
            var version = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4));
            if (version == 2)
            {
                return new ThemeDwmFingerprint(
                    version,
                    BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(16, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(20, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(24, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(28, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(32, 4)));
            }
        }

        // Одноразовая миграция legacy REG_SZ «v2|Name=XXXXXXXX|…» / «v2|Name=-|…».
        var legacy = ReadString(LastAppliedThemeDwmFingerprintValue);
        return legacy is not null ? ParseLegacyFingerprint(legacy) : null;
    }

    public static void WriteLastAppliedThemeDwmFingerprint(ThemeDwmFingerprint fingerprint)
    {
        var bytes = new byte[ThemeDwmFingerprintByteCount];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), fingerprint.Version);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), fingerprint.PresentMask);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8, 4), fingerprint.GlassType);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12, 4), fingerprint.GlassColorOverride);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, 4), fingerprint.GlassOpacity);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20, 4), fingerprint.ColorizationColorInactive);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24, 4), fingerprint.ColorBalanceOverride);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28, 4), fingerprint.BlurBalanceOverride);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32, 4), fingerprint.AfterglowBalanceOverride);
        GlassRegistry.WriteBinary(SubKey, LastAppliedThemeDwmFingerprintValue, bytes);
    }

    private static ThemeDwmFingerprint? ParseLegacyFingerprint(string text)
    {
        var parts = text.Split('|');
        if (parts.Length < 2 || parts[0].Trim() != "v2")
            return null;

        uint mask = 0;
        uint glassType = 0, colorOverride = 0, glassOpacity = 0, colorInactive = 0;
        uint colorBalance = 0, blurBalance = 0, afterglowBalance = 0;
        foreach (var token in parts.Skip(1))
        {
            var eq = token.IndexOf('=');
            if (eq <= 0)
                return null;
            var name = token[..eq].Trim();
            var raw = token[(eq + 1)..].Trim();
            var present = raw != "-";
            uint value = 0;
            if (present
                && !uint.TryParse(raw, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value))
                return null;

            switch (name)
            {
                case "GlassType":
                    if (present) { mask |= 1u << 0; glassType = value; }
                    break;
                case "ColorizationColorOverride":
                    if (present) { mask |= 1u << 1; colorOverride = value; }
                    break;
                case "GlassOpacity":
                    if (present) { mask |= 1u << 2; glassOpacity = value; }
                    break;
                case "ColorizationColorInactive":
                    if (present) { mask |= 1u << 3; colorInactive = value; }
                    break;
                case "ColorizationColorBalanceOverride":
                    if (present) { mask |= 1u << 4; colorBalance = value; }
                    break;
                case "ColorizationBlurBalanceOverride":
                    if (present) { mask |= 1u << 5; blurBalance = value; }
                    break;
                case "ColorizationAfterglowBalanceOverride":
                    if (present) { mask |= 1u << 6; afterglowBalance = value; }
                    break;
                case "ColorizationAfterglowOverride":
                    if (present) { mask |= 1u << 7; }
                    break;
                default:
                    return null;
            }
        }

        return new ThemeDwmFingerprint(2, mask, glassType, colorOverride, glassOpacity,
            colorInactive, colorBalance, blurBalance, afterglowBalance);
    }



    private static string? ReadLegacyAppUiLanguageDword()
    {
        var legacy = GlassRegistry.ReadDword(SubKey, AppUiLanguageValue);
        return legacy switch
        {
            1u => AppUiLanguage.RuRu,
            2u => AppUiLanguage.EnUs,
            _ => null
        };
    }



    public static UpdateCheckInterval ReadUpdateCheckInterval(UpdateCheckInterval defaultValue = UpdateCheckInterval.Daily) =>

        ReadEnum(UpdateCheckIntervalValue, defaultValue, static v => v <= (uint)UpdateCheckInterval.Never);



    public static void WriteUpdateCheckInterval(UpdateCheckInterval value) =>

        WriteEnumOrDelete(UpdateCheckIntervalValue, (uint)value, (uint)UpdateCheckInterval.Daily);



    public static DateTime? ReadOpenGlassUpdateLastCheckUtc() =>
        FromUpdateCheckFileTime(ReadUpdateCheckState().LastCheckOpenGlassUtc);

    public static void WriteOpenGlassUpdateLastCheckUtc(DateTime utc) =>
        MutateUpdateCheckState(state => state with { LastCheckOpenGlassUtc = ToUpdateCheckFileTime(utc) });

    public static string? ReadOpenGlassUpdatePendingVersion() =>

        ReadString(OpenGlassUpdatePendingVersionValue)

        ?? ReadString(LegacyCachedTagValue);



    public static string? ReadOpenGlassUpdatePendingUrl() =>

        ReadString(OpenGlassUpdatePendingUrlValue)

        ?? ReadString(LegacyCachedUrlValue);



    public static bool HasOpenGlassUpdatePending()

    {

        var url = ReadOpenGlassUpdatePendingUrl();

        var version = ReadOpenGlassUpdatePendingVersion();

        return !string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(version);

    }



    public static void WriteOpenGlassUpdatePending(string version, string htmlUrl)

    {

        var previous = ReadOpenGlassUpdatePendingVersion();

        GlassRegistry.WriteString(SubKey, OpenGlassUpdatePendingVersionValue, version);

        GlassRegistry.WriteString(SubKey, OpenGlassUpdatePendingUrlValue, htmlUrl);

        GlassRegistry.DeleteValue(SubKey, LegacyCachedTagValue);

        GlassRegistry.DeleteValue(SubKey, LegacyCachedUrlValue);

        GlassRegistry.DeleteValue(SubKey, LegacyDismissedTagValue);

        if (!string.Equals(previous, version, StringComparison.OrdinalIgnoreCase))

            ClearOpenGlassUpdateNoticeDismissedVersion();

        RefreshUpdateCheckFlags();

    }



    public static string? ReadOpenGlassUpdateNoticeDismissedVersion() =>

        ReadString(OpenGlassUpdateNoticeDismissedVersionValue);



    public static void WriteOpenGlassUpdateNoticeDismissedVersion(string version) =>

        GlassRegistry.WriteString(SubKey, OpenGlassUpdateNoticeDismissedVersionValue, version);



    public static void ClearOpenGlassUpdateNoticeDismissedVersion() =>

        GlassRegistry.DeleteValue(SubKey, OpenGlassUpdateNoticeDismissedVersionValue);



    public static bool IsOpenGlassUpdateNoticeDismissedForPending()

    {

        var dismissed = ReadOpenGlassUpdateNoticeDismissedVersion();

        if (string.IsNullOrWhiteSpace(dismissed))

            return false;



        var identity = ReadOpenGlassPendingIdentity();

        if (!string.IsNullOrWhiteSpace(identity)

            && string.Equals(identity, dismissed, StringComparison.OrdinalIgnoreCase))

            return true;



        if (IsOpenGlassUpdateRepair())

            return false;



        var pending = ReadOpenGlassUpdatePendingVersion();

        return !string.IsNullOrWhiteSpace(pending)

               && string.Equals(pending, dismissed, StringComparison.OrdinalIgnoreCase);

    }



    public static void ClearOpenGlassUpdatePending()

    {

        GlassRegistry.DeleteValue(SubKey, OpenGlassUpdatePendingVersionValue);

        GlassRegistry.DeleteValue(SubKey, OpenGlassUpdatePendingUrlValue);

        GlassRegistry.DeleteValue(SubKey, LegacyCachedTagValue);

        GlassRegistry.DeleteValue(SubKey, LegacyCachedUrlValue);

        GlassRegistry.DeleteValue(SubKey, LegacyDismissedTagValue);

        ClearOpenGlassUpdateChannel();

        ClearOpenGlassUpdateNoticeDismissedVersion();

        RefreshUpdateCheckFlags();

    }



    private static string? ReadString(string valueName)

    {

        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(

            RegistryPaths.GlassRoot + "\\" + SubKey, false);

        return key?.GetValue(valueName) as string;

    }



    private static T ReadEnum<T>(string valueName, T defaultValue, Func<uint, bool> isValid)

        where T : struct, Enum

    {

        var value = GlassRegistry.ReadDword(SubKey, valueName);

        if (!value.HasValue)

            return defaultValue;



        return isValid(value.Value) ? (T)(object)value.Value : defaultValue;

    }



    private static void WriteEnumOrDelete(string valueName, uint value, uint defaultValue)

    {

        if (value == defaultValue)

            GlassRegistry.DeleteValue(SubKey, valueName);

        else

            GlassRegistry.WriteDword(SubKey, valueName, value);

    }

}


