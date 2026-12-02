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
            System.Diagnostics.Debug.WriteLine($"GlassSettings UnhandledException: {e.Exception}");
            if (e.Exception.StackTrace is not null)
                System.Diagnostics.Debug.WriteLine(e.Exception.StackTrace);
            if (e.Exception.InnerException is not null)
                System.Diagnostics.Debug.WriteLine($"  Inner: {e.Exception.InnerException}");
        };
        TaskScheduler.UnobservedTaskException += (_, e) => e.SetObserved();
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

        // UI-поток: с него нельзя обходить дерево задач планировщика.
        NativeHostInterop.NoteUiThread();

        UiLanguageService.ApplyAtStartup();

        var window = new MainWindow();
        ShellWindow = window;
        // Показываем только заставку. Подготовка shell начнётся после её первого кадра.
        window.ActivateAtStartup();
    }
}
