using System.IO;
using System.Text;
using GlassSettings.Core.Customization;
using GlassSettings.Core.Platform;
using GlassSettings.Core.Snapshot;

namespace GlassSettings.Services;

/// <summary>
/// Отладочная инструментация для вечной точки «Настройки Glass» на Win10:
/// когда nav-точка горит, а ни один спойлер/area не показывает dirty, пишем детализацию на Рабочий стол.
/// Файл: %USERPROFILE%\Desktop\GlassSettings_Win10_NavDot_Debug.log
/// Логирование троттлится (раз в 5 сек) и не бросает исключений в UI-поток.
/// </summary>
internal static class GlassNavDotDiagnostics
{
    private static readonly object Lock = new();
    private static DateTime _lastWriteUtc = DateTime.MinValue;
    private const int ThrottleSeconds = 5;

    public static void TryLogOrphanIfNeeded()
    {
        try
        {
            var session = SettingsSession.Current;
            if (!session.IsBaselineCaptured)
                return;

            var glassDirty = session.HasUnsavedInScope(SettingsCommitScope.GlassPlatform);
            if (!glassDirty)
                return;

            // Если хотя бы одна area (Root/Popup/Taskbar/Text/General) dirty — точка объясняется, не orphan.
            var areasToCheck = new[]
            {
                CustomizationAreaId.General,
                CustomizationAreaId.Root,
                CustomizationAreaId.Popup,
                CustomizationAreaId.Taskbar,
                CustomizationAreaId.Text
            };

            var anyAreaDirty = false;
            foreach (var area in areasToCheck)
            {
                if (session.HasUnsavedInScope(SettingsCommitScope.ForArea(area)))
                {
                    anyAreaDirty = true;
                    break;
                }
            }

            if (anyAreaDirty)
                return; // есть видимая причина — не логируем как orphan

            // Также проверяем flyout-группы, если вдруг area не dirty, но группа dirty (на случай скрытой группы)
            // Если хотя бы одна группа на видимых страницах dirty — не orphan.
            // Для диагностики считаем orphan только когда GlassPlatform dirty, но ни одна area не dirty.
            lock (Lock)
            {
                if (DateTime.UtcNow - _lastWriteUtc < TimeSpan.FromSeconds(ThrottleSeconds))
                    return;
                _lastWriteUtc = DateTime.UtcNow;
            }

            var lines = new List<string>
            {
                $"=== Glass NavDot Orphan {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} ===",
                $"OS: {Environment.OSVersion.Version} Build={Environment.OSVersion.Version.Build} IsWin11OrGreater={WindowsOsHelper.IsWindows11OrGreater()} IsBaselineCaptured={session.IsBaselineCaptured}",
                $"GlassPlatform HasUnsavedInScope={glassDirty} anyAreaDirty={anyAreaDirty}",
            };

            foreach (var area in areasToCheck)
            {
                var dirty = session.HasUnsavedInScope(SettingsCommitScope.ForArea(area));
                lines.Add($"  Area {area}: dirty={dirty}");
            }

            lines.Add($"DwmPlatform dirty={session.HasUnsavedInScope(SettingsCommitScope.DwmPlatform)} All dirty={session.HasUnsavedChanges}");

            try
            {
                var details = session.RegistrySnapshot.DescribeGlassDirtyEntries();
                lines.Add("--- Glass dirty details (snapshot vs registry) ---");
                lines.AddRange(details);
            }
            catch (Exception ex)
            {
                lines.Add($"DescribeGlassDirtyEntries failed: {ex.GetType().Name}: {ex.Message}");
            }

            // Дополнительно: общий fingerprint для сверки
            try
            {
                lines.Add("--- End ---");
            }
            catch { }

            WriteToDesktop(lines);
        }
        catch
        {
            // never throw to UI
        }
    }

    public static void LogStartupCapture()
    {
        try
        {
            var session = SettingsSession.Current;
            var lines = new List<string>
            {
                $"=== Glass Startup Capture {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} ===",
                $"OS: {Environment.OSVersion.Version} Build={Environment.OSVersion.Version.Build} IsWin11OrGreater={WindowsOsHelper.IsWindows11OrGreater()}",
                $"BaselineCaptured={session.IsBaselineCaptured} HasUnsavedChanges={session.HasUnsavedChanges}",
                $"GlassPlatform dirty={session.HasUnsavedInScope(SettingsCommitScope.GlassPlatform)} DwmPlatform dirty={session.HasUnsavedInScope(SettingsCommitScope.DwmPlatform)}",
            };

            foreach (var area in new[] { CustomizationAreaId.General, CustomizationAreaId.Root, CustomizationAreaId.Popup, CustomizationAreaId.Taskbar, CustomizationAreaId.Text })
            {
                lines.Add($"  Area {area}: dirty={session.HasUnsavedInScope(SettingsCommitScope.ForArea(area))}");
            }

            try
            {
                var details = session.RegistrySnapshot.DescribeGlassDirtyEntries();
                lines.Add("--- Initial dirty details (should be empty after Capture) ---");
                lines.AddRange(details);
            }
            catch (Exception ex)
            {
                lines.Add($"Describe failed: {ex.Message}");
            }

            lines.Add("--- End Startup ---");
            WriteToDesktop(lines);
        }
        catch { }
    }

    private static void WriteToDesktop(IReadOnlyList<string> lines)
    {
        try
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            if (string.IsNullOrWhiteSpace(desktop) || !Directory.Exists(desktop))
            {
                var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrWhiteSpace(userProfile))
                {
                    var fallback = Path.Combine(userProfile, "Desktop");
                    if (Directory.Exists(fallback))
                        desktop = fallback;
                    else
                    {
                        // Win10/11 OneDrive Desktop
                        var oneDrive = Path.Combine(userProfile, "OneDrive", "Desktop");
                        if (Directory.Exists(oneDrive))
                            desktop = oneDrive;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(desktop) || !Directory.Exists(desktop))
                return;

            var file = Path.Combine(desktop, "GlassSettings_Win10_NavDot_Debug.log");
            var text = string.Join(Environment.NewLine, lines) + Environment.NewLine + Environment.NewLine;
            File.AppendAllText(file, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch
        {
            // ignore IO errors
        }
    }
}
