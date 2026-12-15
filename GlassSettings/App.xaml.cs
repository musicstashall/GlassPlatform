using GlassSettings.Core.Registry;
using GlassSettings.Services;
using Microsoft.UI.Xaml;

namespace GlassSettings;

public partial class App : Application
{
    public static MainWindow? ShellWindow { get; private set; }

    public App()
    {
        // RequestedTheme можно менять только до загрузки App.xaml. В OnLaunched уже поздно:
        // WinUI 3 2.1.3 возвращает 0x80131515, если сохранённая тема отличается от системной.
        AppThemeService.ApplyApplicationThemeBeforeInitialize(this);
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            ManagedCrashLogger.WriteUnhandledException("WinUI.UnhandledException", e.Exception, isTerminating: true);
            System.Diagnostics.Debug.WriteLine($"GlassSettings UnhandledException: {e.Exception}");
            if (e.Exception.StackTrace is not null)
                System.Diagnostics.Debug.WriteLine(e.Exception.StackTrace);
            if (e.Exception.InnerException is not null)
                System.Diagnostics.Debug.WriteLine($"  Inner: {e.Exception.InnerException}");
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                ManagedCrashLogger.WriteUnhandledException("AppDomain.UnhandledException", ex, e.IsTerminating);
        };
        TaskScheduler.UnobservedTaskException += (_, e) => e.SetObserved();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var cmdArgs = Environment.GetCommandLineArgs();
        if (CrashDumpReportService.TryParseWorkerArgs(cmdArgs, out var workerRequest) &&
            workerRequest is not null)
        {
            _ = Task.Run(() =>
            {
                var code = CrashDumpReportService.ExecuteWorkerRequest(workerRequest);
                Environment.Exit(code);
            });
            return;
        }

        if (CrashDumpReportService.TryParseAutoReportArgs(cmdArgs, out var autoDumpPath) &&
            !string.IsNullOrWhiteSpace(autoDumpPath))
        {
            UiLanguageService.ApplyAtStartup();
            _ = Task.Run(() =>
            {
                var code = CrashDumpReportService.ExecuteAutoReportRequest(autoDumpPath);
                Environment.Exit(code);
            });
            return;
        }

        if (CrashDumpReportService.IsSilentUpdateCheckCommandLine(cmdArgs))
        {
            UiLanguageService.ApplyAtStartup();
            _ = Task.Run(() =>
            {
                var code = CrashDumpReportService.ExecuteSilentUpdateCheck();
                Environment.Exit(code);
            });
            return;
        }

        if (WindowsNotificationService.TryParseUriLaunchArgs(cmdArgs, out var launchUri) &&
            !string.IsNullOrWhiteSpace(launchUri))
        {
            _ = Task.Run(() =>
            {
                var code = WindowsNotificationService.ExecuteUriAction(launchUri);
                Environment.Exit(code);
            });
            return;
        }

#if DEBUG
        // TEMPORARY DEBUG DEMO: демонстрация всех системных уведомлений Windows с интервалом 10 с.
        if (WindowsNotificationService.IsDebugDemoCommandLine(cmdArgs))
        {
            UiLanguageService.ApplyAtStartup();
            _ = Task.Run(() =>
            {
                var code = WindowsNotificationService.ExecuteDebugDemoSequence();
                Environment.Exit(code);
            });
            return;
        }
#endif

        if (!SingleInstance.TryAcquire())
        {
            Exit();
            return;
        }

        if (SettingsBackupOpenRequest.FromCommandLine() is { } backupPath)
            SettingsBackupOpenRequest.Set(backupPath);

        // UI-поток: с него нельзя обходить дерево задач планировщика.
        NativeHostInterop.NoteUiThread();

        UiLanguageService.ApplyAtStartup();

        if (GlassSettingsRegistry.ReadWindowsNotificationsEnabled())
            WindowsNotificationService.EnsureAumidRegistered();

        var window = new MainWindow();
        ShellWindow = window;
        // Показываем только заставку. Подготовка shell начнётся после её первого кадра.
        window.ActivateAtStartup();
    }
}
