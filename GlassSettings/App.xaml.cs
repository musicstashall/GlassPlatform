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
            GlassSettingsDiagnosticLog.WriteException("Unhandled", "XAML unhandled exception", e.Exception);
            if (e.Exception.InnerException is { } inner)
                GlassSettingsDiagnosticLog.WriteException("Unhandled", "XAML inner exception", inner);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            GlassSettingsDiagnosticLog.WriteException("Unhandled", "unobserved task exception", e.Exception);
            e.SetObserved();
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (!SingleInstance.TryAcquire())
        {
            Exit();
            return;
        }

        if (SettingsBackupOpenRequest.FromCommandLine() is { } backupPath)
            SettingsBackupOpenRequest.Set(backupPath);

        GlassSettingsDiagnosticLog.BeginSession();

        // UI-поток: с него нельзя обходить дерево задач планировщика.
        NativeHostInterop.NoteUiThread();

        AppThemeService.ApplyApplicationThemeAtStartup();
        UiLanguageService.ApplyAtStartup();

        var window = new MainWindow();
        ShellWindow = window;
        // Показываем только заставку. Подготовка shell начнётся после её первого кадра.
        window.ActivateAtStartup();
    }
}
