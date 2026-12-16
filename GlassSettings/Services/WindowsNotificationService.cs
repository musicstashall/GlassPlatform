using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using GlassSettings.Controls;
using GlassSettings.Core.Platform;
using GlassSettings.Core.Registry;
using GlassSettings.Strings;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace GlassSettings.Services;

/// <summary>
/// Нативные уведомления в Панели уведомлений Windows (Toast Notifications) для:
/// 1) автоматически сформированных хостом платформы отчётов о падениях;
/// 2) уведомлений о выходе новых версий продуктов (GlassPlatform, OpenGlass, SecureUxTheme).
/// Работает для unpackaged WinUI 3 через регистрацию AUMID и HKCU URI-протокола <c>glassplatform-settings:</c>.
/// </summary>
public static class WindowsNotificationService
{
    public const string AppUserModelId = "StanislavKa.GlassPlatform.Settings";
    public const string ProtocolScheme = "glassplatform-settings";
    public const string UriArgFlag = "--uri";
#if DEBUG
    // TEMPORARY DEBUG DEMO: CLI-флаг демонстрации всех системных уведомлений с интервалом 10 с.
    public const string DebugDemoArgFlag = "--debug-demo-notifications";
    private const int DebugDemoIntervalMs = 10_000;
    private const string DebugDemoMutexName = @"Local\GlassPlatform.DebugNotificationDemo";
#endif

    private const string AumidRegPath = @"Software\Classes\AppUserModelId\" + AppUserModelId;
    private const string ProtocolRegPath = @"Software\Classes\" + ProtocolScheme;
    private const string InstallUpdateActionHost = "install-update";
    private const string ToastGroupCrashReports = "gp_crash";
    private const string ToastGroupUpdates = "gp_updates";
    private const string ToastIconCrashReport = "toast-crash-report.png";
    private const string ToastIconUpdateGlass = "toast-update-glass.png";
    private const string ToastIconUpdateOpenGlass = "toast-update-openglass.png";
    private const string ToastIconUpdateSecureUxTheme = "toast-update-secureuxtheme.png";

    public static void EnsureAumidRegistered()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(AumidRegPath);
            if (key is not null)
            {
                key.SetValue("DisplayName", "GlassPlatform", RegistryValueKind.String);
                key.SetValue("IconBackgroundColor", "0", RegistryValueKind.String);

                var iconPath = ResolveIconPath();
                if (!string.IsNullOrWhiteSpace(iconPath))
                    key.SetValue("IconUri", iconPath, RegistryValueKind.String);
            }

            EnsureProtocolRegistered();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"WindowsNotificationService.EnsureAumidRegistered failed: {ex.Message}");
        }
    }

    private static void EnsureProtocolRegistered()
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return;

        using var root = Registry.CurrentUser.CreateSubKey(ProtocolRegPath);
        if (root is null)
            return;

        root.SetValue(string.Empty, "URL:GlassPlatform Settings Protocol", RegistryValueKind.String);
        root.SetValue("URL Protocol", string.Empty, RegistryValueKind.String);

        using var cmd = root.CreateSubKey(@"shell\open\command");
        cmd?.SetValue(string.Empty, $"\"{exePath}\" {UriArgFlag} \"%1\"", RegistryValueKind.String);
    }

    public static bool TryParseUriLaunchArgs(string[] args, out string? uri)
    {
        uri = null;
        var idx = Array.FindIndex(args, a => string.Equals(a, UriArgFlag, StringComparison.OrdinalIgnoreCase));
        if (idx < 0 || idx + 1 >= args.Length)
            return false;

        var candidate = args[idx + 1]?.Trim();
        if (string.IsNullOrWhiteSpace(candidate))
            return false;

        uri = candidate;
        return true;
    }

    /// <summary>
    /// Выполняет действие, пришедшее из кнопки системного уведомления по протоколу
    /// <c>glassplatform-settings://...</c> (строгий allowlist без произвольных команд).
    /// </summary>
    public static int ExecuteUriAction(string rawUri)
    {
        try
        {
            if (!Uri.TryCreate(rawUri, UriKind.Absolute, out var uri))
                return 1;
            if (!string.Equals(uri.Scheme, ProtocolScheme, StringComparison.OrdinalIgnoreCase))
                return 1;

            if (string.Equals(uri.Host, InstallUpdateActionHost, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(GlassMaintenanceSetupPaths.SetupExecutablePath()) &&
                    GlassMaintenanceSetupLaunchService.TryLaunch())
                {
                    return 0;
                }

                // Fallback: если кэш GlassSetup отсутствует (например, портативный/dev-запуск),
                // открываем список изменений / страницу релиза вместо тихого бездействия.
                var isOpenGlass = uri.Query.Contains("product=openglass", StringComparison.OrdinalIgnoreCase);
                var isSecureUxTheme = uri.Query.Contains("product=secureuxtheme", StringComparison.OrdinalIgnoreCase);
                if (isOpenGlass)
                {
                    var ogUrl = GlassSettingsRegistry.ReadOpenGlassUpdatePendingUrl();
                    GlassSupportLinks.Open(!string.IsNullOrWhiteSpace(ogUrl) ? ogUrl : OpenGlassReleaseUpdateService.ReleasesPageUrl);
                }
                else if (isSecureUxTheme)
                {
                    var suxUrl = GlassSettingsRegistry.ReadSecureUxThemeUpdatePendingUrl();
                    GlassSupportLinks.Open(!string.IsNullOrWhiteSpace(suxUrl) ? suxUrl : SecureUxThemeReleaseUpdateService.ReleasesPageUrl);
                }
                else
                {
                    GlassSupportLinks.Open(GlassSupportLinks.Changelog);
                }
                return 0;
            }

            return 1;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"WindowsNotificationService.ExecuteUriAction failed: {ex.Message}");
            return 1;
        }
    }

    /// <summary>
    /// Показывает уведомление в Панели уведомлений Windows о готовом отчёте по минидампу.
    /// </summary>
    public static bool TryNotifyCrashReportGenerated(string reportPath, CrashDumpReportSummary? summary = null)
    {
        if (!GlassSettingsRegistry.ReadWindowsNotificationsEnabled())
            return false;
        if (string.IsNullOrWhiteSpace(reportPath))
            return false;

        _ = summary;
        return ShowCrashReportToast(reportPath);
    }

    private static bool ShowCrashReportToast(
        string reportPath,
        string? tagOverride = null)
    {
        try
        {
            var fileName = Path.GetFileName(reportPath);
            var folderPath = Path.GetDirectoryName(reportPath);

            var title = GlassSettingsResources.Get("Toast_CrashReportTitle");

            var reportUri = TryToFileUri(reportPath);
            var folderUri = TryToFileUri(folderPath);

            var actions = new List<(string Content, string Uri)>(2);
            if (!string.IsNullOrWhiteSpace(reportUri))
                actions.Add((GlassSettingsResources.Get("Toast_CrashReportActionOpen"), reportUri));
            if (!string.IsNullOrWhiteSpace(folderUri))
                actions.Add((GlassSettingsResources.Get("Toast_CrashReportActionFolder"), folderUri));

            var tag = string.IsNullOrWhiteSpace(tagOverride)
                ? "cr_" + ShortHash8(reportPath)
                : tagOverride;
            return ShowProtocolToast(
                tag: tag,
                group: ToastGroupCrashReports,
                title: title,
                line1: fileName,
                line2: string.Empty,
                launchUri: reportUri,
                actions: actions,
                appLogoFileName: ToastIconCrashReport);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"WindowsNotificationService.ShowCrashReportToast failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Проверяет ожидающие обновления продуктов и однократно показывает Windows-уведомление
    /// для каждой новой версии, о которой ещё не уведомляли.
    /// </summary>
    public static void TryNotifyPendingUpdates()
    {
        if (!GlassSettingsRegistry.ReadWindowsNotificationsEnabled())
            return;

        TryNotifyGlassUpdate();
        TryNotifyOpenGlassUpdate();
        TryNotifySecureUxThemeUpdate();
    }

    private static void TryNotifyGlassUpdate()
    {
        try
        {
            if (!ProductUpdateCoordinator.ShouldShowGlassNotice)
                return;

            var pending = GlassReleaseUpdateService.TryReadPendingRelease();
            var version = pending?.Version ?? GlassSettingsRegistry.ReadGlassUpdatePendingVersion();
            if (string.IsNullOrWhiteSpace(version))
                return;

            var lastNotified = GlassSettingsRegistry.ReadGlassUpdateNotifiedVersion();
            if (string.Equals(lastNotified, version, StringComparison.OrdinalIgnoreCase))
                return;

            if (ShowGlassUpdateToast(version))
                GlassSettingsRegistry.WriteGlassUpdateNotifiedVersion(version);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"WindowsNotificationService.TryNotifyGlassUpdate failed: {ex.Message}");
        }
    }

    private static bool ShowGlassUpdateToast(string version, string tag = "upd_glass")
    {
        var title = string.Format(
            CultureInfo.CurrentCulture,
            GlassSettingsResources.Get("Toast_UpdateTitleFormat"),
            "GlassPlatform");
        var body = string.Format(
            CultureInfo.CurrentCulture,
            GlassSettingsResources.Get("Toast_UpdateBodySimpleFormat"),
            version);

        return ShowUpdateToast(
            tag,
            title,
            body,
            GlassSupportLinks.Changelog,
            allowInstaller: true,
            productId: "glass",
            appLogoFileName: ToastIconUpdateGlass,
            openActionResourceKey: "Toast_UpdateActionOpenChangelog");
    }

    private static void TryNotifyOpenGlassUpdate()
    {
        try
        {
            if (!ProductUpdateCoordinator.ShouldShowOpenGlassNotice)
                return;

            var identity = GlassSettingsRegistry.ReadOpenGlassPendingIdentity();
            var version = GlassSettingsRegistry.ReadOpenGlassUpdatePendingVersion();
            var url = GlassSettingsRegistry.ReadOpenGlassUpdatePendingUrl();
            if (string.IsNullOrWhiteSpace(identity) || string.IsNullOrWhiteSpace(version))
                return;

            var lastNotified = GlassSettingsRegistry.ReadOpenGlassUpdateNotifiedVersion();
            if (string.Equals(lastNotified, identity, StringComparison.OrdinalIgnoreCase))
                return;

            if (ShowOpenGlassUpdateToast(version, url))
                GlassSettingsRegistry.WriteOpenGlassUpdateNotifiedVersion(identity);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"WindowsNotificationService.TryNotifyOpenGlassUpdate failed: {ex.Message}");
        }
    }

    private static bool ShowOpenGlassUpdateToast(string version, string? releaseUrl, string tag = "upd_og")
    {
        var title = string.Format(
            CultureInfo.CurrentCulture,
            GlassSettingsResources.Get("Toast_UpdateTitleFormat"),
            "OpenGlass");
        var body = string.Format(
            CultureInfo.CurrentCulture,
            GlassSettingsResources.Get("Toast_UpdateBodySimpleFormat"),
            version);

        return ShowUpdateToast(
            tag,
            title,
            body,
            releaseUrl,
            allowInstaller: true,
            productId: "openglass",
            appLogoFileName: ToastIconUpdateOpenGlass);
    }

    private static void TryNotifySecureUxThemeUpdate()
    {
        try
        {
            if (!ProductUpdateCoordinator.ShouldShowSecureUxThemeNotice)
                return;

            var version = GlassSettingsRegistry.ReadSecureUxThemeUpdatePendingVersion();
            var url = GlassSettingsRegistry.ReadSecureUxThemeUpdatePendingUrl();
            if (string.IsNullOrWhiteSpace(version))
                return;

            var lastNotified = GlassSettingsRegistry.ReadSecureUxThemeUpdateNotifiedVersion();
            if (string.Equals(lastNotified, version, StringComparison.OrdinalIgnoreCase))
                return;

            if (ShowSecureUxThemeUpdateToast(version, url))
                GlassSettingsRegistry.WriteSecureUxThemeUpdateNotifiedVersion(version);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"WindowsNotificationService.TryNotifySecureUxThemeUpdate failed: {ex.Message}");
        }
    }

    private static bool ShowSecureUxThemeUpdateToast(string version, string? releaseUrl, string tag = "upd_sux")
    {
        var title = string.Format(
            CultureInfo.CurrentCulture,
            GlassSettingsResources.Get("Toast_UpdateTitleFormat"),
            "SecureUxTheme");
        var body = string.Format(
            CultureInfo.CurrentCulture,
            GlassSettingsResources.Get("Toast_UpdateBodySimpleFormat"),
            version);

        return ShowUpdateToast(
            tag,
            title,
            body,
            releaseUrl,
            allowInstaller: true,
            productId: "secureuxtheme",
            appLogoFileName: ToastIconUpdateSecureUxTheme);
    }

#if DEBUG
    // TEMPORARY DEBUG DEMO: последовательная демонстрация всех существующих системных уведомлений
    // с интервалом 10 секунд для согласования текста, визуала и функциональности.
    public static bool IsDebugDemoCommandLine(string[] args) =>
        args.Any(a => string.Equals(a, DebugDemoArgFlag, StringComparison.OrdinalIgnoreCase));

    public static int ExecuteDebugDemoSequence()
    {
        using var mutex = new Mutex(initiallyOwned: false, DebugDemoMutexName);
        var acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
                return 0;

            var demoReportPath = PrepareDebugDemoCrashReportFile();

            var glassVersion = GlassReleaseUpdateService.TryReadPendingRelease()?.Version
                ?? GlassSettingsRegistry.ReadGlassUpdatePendingVersion();
            if (string.IsNullOrWhiteSpace(glassVersion))
                glassVersion = "2.0.0.0137";

            var ogVersion = GlassSettingsRegistry.ReadOpenGlassUpdatePendingVersion();
            if (string.IsNullOrWhiteSpace(ogVersion))
                ogVersion = "3.0.2.3750";
            var ogUrl = GlassSettingsRegistry.ReadOpenGlassUpdatePendingUrl();
            if (string.IsNullOrWhiteSpace(ogUrl))
                ogUrl = OpenGlassReleaseUpdateService.ReleasesPageUrl;

            var suxVersion = GlassSettingsRegistry.ReadSecureUxThemeUpdatePendingVersion();
            if (string.IsNullOrWhiteSpace(suxVersion))
                suxVersion = "4.1.0";
            var suxUrl = GlassSettingsRegistry.ReadSecureUxThemeUpdatePendingUrl();
            if (string.IsNullOrWhiteSpace(suxUrl))
                suxUrl = SecureUxThemeReleaseUpdateService.ReleasesPageUrl;

            Action[] steps =
            [
                () => ShowCrashReportToast(demoReportPath, tagOverride: "demo_cr"),
                () => ShowGlassUpdateToast(glassVersion, tag: "demo_upd_glass"),
                () => ShowOpenGlassUpdateToast(ogVersion, ogUrl, tag: "demo_upd_og"),
                () => ShowSecureUxThemeUpdateToast(suxVersion, suxUrl, tag: "demo_upd_sux"),
            ];

            for (var i = 0; i < steps.Length; i++)
            {
                if (i > 0)
                    Thread.Sleep(DebugDemoIntervalMs);

                try
                {
                    steps[i]();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"WindowsNotificationService.ExecuteDebugDemoSequence step {i + 1} failed: {ex.Message}");
                }
            }

            // Короткая пауза перед завершением процесса, чтобы последний тост гарантированно ушёл в Shell.
            Thread.Sleep(1_000);
            return 0;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"WindowsNotificationService.ExecuteDebugDemoSequence failed: {ex.Message}");
            return 1;
        }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }
    }

    private static string PrepareDebugDemoCrashReportFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "GlassPlatform-DebugDemo");
        var reportPath = Path.Combine(dir, "explorer.exe.4212.dmp.report.txt");
        try
        {
            Directory.CreateDirectory(dir);
            var content =
                "================================================================================\r\n" +
                "Glass Platform Crash Report (DEBUG DEMO)\r\n" +
                "================================================================================\r\n" +
                "Process: explorer.exe (PID=4212, Arch=x64)\r\n" +
                "Exception: 0xC0000005 (EXCEPTION_ACCESS_VIOLATION)\r\n" +
                "FaultingModule: GlassCompat.dll\r\n" +
                "LikelyOwner: Glass Platform (faulting IP inside GlassCompat.dll)\r\n" +
                "\r\n" +
                "Temporary demo file created by Debug build notification preview.\r\n";
            File.WriteAllText(reportPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"WindowsNotificationService.PrepareDebugDemoCrashReportFile failed: {ex.Message}");
        }

        return reportPath;
    }
#endif

    private static bool ShowUpdateToast(
        string tag,
        string title,
        string body,
        string? releaseUrl,
        bool allowInstaller,
        string productId,
        string appLogoFileName,
        string openActionResourceKey = "Toast_UpdateActionOpenRelease")
    {
        var safeUrl = TryToHttpsUri(releaseUrl);
        var actions = new List<(string Content, string Uri)>(2);
        if (!string.IsNullOrWhiteSpace(safeUrl))
            actions.Add((GlassSettingsResources.Get(openActionResourceKey), safeUrl));
        if (allowInstaller)
        {
            var installUri = $"{ProtocolScheme}://{InstallUpdateActionHost}?product={Uri.EscapeDataString(productId)}";
            actions.Add((GlassSettingsResources.Get("Toast_UpdateActionInstall"), installUri));
        }

        return ShowProtocolToast(
            tag: tag,
            group: ToastGroupUpdates,
            title: title,
            line1: body,
            line2: string.Empty,
            launchUri: safeUrl,
            actions: actions,
            appLogoFileName: appLogoFileName);
    }

    private static bool ShowProtocolToast(
        string tag,
        string group,
        string title,
        string line1,
        string line2,
        string? launchUri,
        IReadOnlyList<(string Content, string Uri)> actions,
        string? appLogoFileName = null)
    {
        EnsureAumidRegistered();

        var binding = new XElement("binding",
            new XAttribute("template", "ToastGeneric"),
            new XElement("text", title));

        if (!string.IsNullOrWhiteSpace(line1))
            binding.Add(new XElement("text", line1));
        if (!string.IsNullOrWhiteSpace(line2))
            binding.Add(new XElement("text", line2));

        var appLogoUri = ResolveNotificationIconUri(appLogoFileName);
        if (!string.IsNullOrWhiteSpace(appLogoUri))
        {
            binding.Add(new XElement("image",
                new XAttribute("placement", "appLogoOverride"),
                new XAttribute("hint-crop", "none"),
                new XAttribute("src", appLogoUri)));
        }

        var toastElem = new XElement("toast",
            new XElement("visual", binding));

        if (!string.IsNullOrWhiteSpace(launchUri))
        {
            toastElem.Add(new XAttribute("activationType", "protocol"));
            toastElem.Add(new XAttribute("launch", launchUri));
        }

        if (actions.Count > 0)
        {
            var actionsElem = new XElement("actions");
            foreach (var (content, uri) in actions)
            {
                actionsElem.Add(new XElement("action",
                    new XAttribute("content", content),
                    new XAttribute("activationType", "protocol"),
                    new XAttribute("arguments", uri)));
            }
            toastElem.Add(actionsElem);
        }

        var xmlDoc = new XmlDocument();
        xmlDoc.LoadXml(toastElem.ToString(SaveOptions.DisableFormatting));

        var toast = new ToastNotification(xmlDoc)
        {
            Tag = tag.Length > 16 ? tag[..16] : tag,
            Group = group.Length > 16 ? group[..16] : group,
        };

        ToastNotificationManager.CreateToastNotifier(AppUserModelId).Show(toast);
        return true;
    }

    private static string? ResolveNotificationIconUri(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return null;

        try
        {
            var baseDir = AppContext.BaseDirectory;
            if (string.IsNullOrWhiteSpace(baseDir))
                return null;

            var path = Path.Combine(baseDir, "Assets", "Notifications", fileName);
            return File.Exists(path) ? TryToFileUri(path) : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveIconPath()
    {
        try
        {
            // The shell's attribution icon is independent of appLogoOverride. Render the
            // same system font glyph as the navigation pane without redistributing the font.
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GlassPlatform", "NotificationAssets");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "identity-glassplatform-e950-v1.png");
            if (File.Exists(path))
                return path;

            using var bitmap = new System.Drawing.Bitmap(128, 128, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using var graphics = System.Drawing.Graphics.FromImage(bitmap);
            graphics.Clear(System.Drawing.Color.Transparent);
            graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using var font = new System.Drawing.Font("Segoe MDL2 Assets", 88, System.Drawing.FontStyle.Regular, System.Drawing.GraphicsUnit.Pixel);
            using var format = new System.Drawing.StringFormat
            {
                Alignment = System.Drawing.StringAlignment.Center,
                LineAlignment = System.Drawing.StringAlignment.Center,
            };
            graphics.DrawString(SettingsSectionGlyphs.GlassPlatform, font, System.Drawing.Brushes.White,
                new System.Drawing.RectangleF(0, 0, 128, 128), format);

            // Notifications may be sent by several short-lived processes at once.
            var temporaryPath = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".png");
            try
            {
                bitmap.Save(temporaryPath, System.Drawing.Imaging.ImageFormat.Png);
                File.Move(temporaryPath, path, overwrite: false);
            }
            catch (IOException) when (File.Exists(path))
            {
                // Another sender already produced the same asset.
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
            return path;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"WindowsNotificationService.ResolveIconPath failed: {ex.Message}");
            return null;
        }
    }

    private static string? TryToFileUri(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            return new Uri(Path.GetFullPath(path)).AbsoluteUri;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryToHttpsUri(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) &&
            string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return uri.AbsoluteUri;
        }
        return null;
    }

    private static string ShortHash8(string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text.ToUpperInvariant()));
        return Convert.ToHexString(bytes, 0, 4).ToLowerInvariant();
    }
}
