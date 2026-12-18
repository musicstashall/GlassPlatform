namespace GlassSettings.Core.Registry;

/// <summary>Снимок пользовательских параметров формирования отчётов о падениях.</summary>
public sealed record CrashReportOptions(
    bool Enabled,
    bool AllowWinDbgDownload,
    bool AllowSymbolDownload,
    bool AutoGenerateOnCrash,
    bool IncludeSystemInfo,
    bool IncludeModules,
    bool IncludeExtendedContext,
    bool RedactUserPaths);

public static partial class GlassSettingsRegistry
{
    public const string CrashReportEnabledValue = "CrashReportEnabled";
    public const string CrashReportAllowWinDbgDownloadValue = "CrashReportAllowWinDbgDownload";
    public const string CrashReportAllowSymbolDownloadValue = "CrashReportAllowSymbolDownload";
    public const string CrashReportAutoGenerateValue = "CrashReportAutoGenerate";
    public const string CrashReportIncludeSystemInfoValue = "CrashReportIncludeSystemInfo";
    public const string CrashReportIncludeModulesValue = "CrashReportIncludeModules";
    public const string CrashReportIncludeExtendedContextValue = "CrashReportIncludeExtendedContext";
    public const string CrashReportRedactUserPathsValue = "CrashReportRedactUserPaths";

    /// <summary>Срабатывает при изменении любого параметра отчётов о падениях в текущем процессе.</summary>
    public static event EventHandler? CrashReportSettingsChanged;

    public static bool ReadCrashReportEnabled(bool defaultValue = false) =>
        ReadBool(CrashReportEnabledValue, defaultValue);

    public static void WriteCrashReportEnabled(bool enabled)
    {
        if (enabled)
        {
            // Persist missing defaults for the native auto-report watcher as well.
            // An explicit user choice (including false) is never overwritten.
            foreach (var value in new[]
            {
                CrashReportAllowWinDbgDownloadValue, CrashReportAllowSymbolDownloadValue, CrashReportAutoGenerateValue,
                CrashReportIncludeSystemInfoValue, CrashReportIncludeModulesValue, CrashReportIncludeExtendedContextValue,
                CrashReportRedactUserPathsValue,
            })
            {
                if (!GlassRegistry.ReadDword(SubKey, value).HasValue)
                    WriteBool(value, true);
            }
        }
        WriteBool(CrashReportEnabledValue, enabled);
        CrashReportSettingsChanged?.Invoke(null, EventArgs.Empty);
    }

    public static bool ReadCrashReportAllowWinDbgDownload(bool defaultValue = false) =>
        ReadBool(CrashReportAllowWinDbgDownloadValue, ReadCrashReportEnabled() || defaultValue);

    public static void WriteCrashReportAllowWinDbgDownload(bool allowed)
    {
        WriteBool(CrashReportAllowWinDbgDownloadValue, allowed);
        CrashReportSettingsChanged?.Invoke(null, EventArgs.Empty);
    }

    public static bool ReadCrashReportAllowSymbolDownload(bool defaultValue = false) =>
        ReadBool(CrashReportAllowSymbolDownloadValue, ReadCrashReportEnabled() || defaultValue);

    public static void WriteCrashReportAllowSymbolDownload(bool allowed)
    {
        WriteBool(CrashReportAllowSymbolDownloadValue, allowed);
        CrashReportSettingsChanged?.Invoke(null, EventArgs.Empty);
    }

    public static bool ReadCrashReportAutoGenerate(bool defaultValue = false) =>
        ReadBool(CrashReportAutoGenerateValue, ReadCrashReportEnabled() || defaultValue);

    public static void WriteCrashReportAutoGenerate(bool enabled)
    {
        WriteBool(CrashReportAutoGenerateValue, enabled);
        CrashReportSettingsChanged?.Invoke(null, EventArgs.Empty);
    }

    public static bool ReadCrashReportIncludeSystemInfo(bool defaultValue = true) =>
        ReadBool(CrashReportIncludeSystemInfoValue, defaultValue);

    public static void WriteCrashReportIncludeSystemInfo(bool include)
    {
        WriteBool(CrashReportIncludeSystemInfoValue, include);
        CrashReportSettingsChanged?.Invoke(null, EventArgs.Empty);
    }

    public static bool ReadCrashReportIncludeModules(bool defaultValue = true) =>
        ReadBool(CrashReportIncludeModulesValue, defaultValue);

    public static void WriteCrashReportIncludeModules(bool include)
    {
        WriteBool(CrashReportIncludeModulesValue, include);
        CrashReportSettingsChanged?.Invoke(null, EventArgs.Empty);
    }

    public static bool ReadCrashReportIncludeExtendedContext(bool defaultValue = true) =>
        ReadBool(CrashReportIncludeExtendedContextValue, defaultValue);

    public static void WriteCrashReportIncludeExtendedContext(bool include)
    {
        WriteBool(CrashReportIncludeExtendedContextValue, include);
        CrashReportSettingsChanged?.Invoke(null, EventArgs.Empty);
    }

    public static bool ReadCrashReportRedactUserPaths(bool defaultValue = true) =>
        ReadBool(CrashReportRedactUserPathsValue, defaultValue);

    public static void WriteCrashReportRedactUserPaths(bool redact)
    {
        WriteBool(CrashReportRedactUserPathsValue, redact);
        CrashReportSettingsChanged?.Invoke(null, EventArgs.Empty);
    }

    public static CrashReportOptions ReadCrashReportOptions() =>
        new(
            Enabled: ReadCrashReportEnabled(),
            AllowWinDbgDownload: ReadCrashReportAllowWinDbgDownload(),
            AllowSymbolDownload: ReadCrashReportAllowSymbolDownload(),
            AutoGenerateOnCrash: ReadCrashReportAutoGenerate(),
            IncludeSystemInfo: ReadCrashReportIncludeSystemInfo(),
            IncludeModules: ReadCrashReportIncludeModules(),
            IncludeExtendedContext: ReadCrashReportIncludeExtendedContext(),
            RedactUserPaths: ReadCrashReportRedactUserPaths());

    private static bool ReadBool(string valueName, bool defaultValue)
    {
        var value = GlassRegistry.ReadDword(SubKey, valueName);
        return value.HasValue ? value.Value != 0 : defaultValue;
    }

    private static void WriteBool(string valueName, bool value) =>
        GlassRegistry.WriteDword(SubKey, valueName, value ? 1u : 0u);
}
