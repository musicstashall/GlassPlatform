namespace GlassPatchStudio;

using System.Text.Json;
using GlassPatchStudio.Core;
using Microsoft.UI.Xaml;

/// <summary>
/// Точка входа GlassPatchStudio (Variant 3: хаб NavigationView + Probe-HUD отдельным окном).
/// </summary>
public partial class App : Application
{
    /// <summary>Главное окно (для Probe-HUD и навигации).</summary>
    public static MainWindow? ShellWindow { get; private set; }

    public App()
    {
        // Тема обязана применяться ДО InitializeComponent: после загрузки App.xaml
        // WinUI 3 (WASDK 2.1.3) возвращает 0x80131515 при смене RequestedTheme.
        ApplyThemeBeforeInitialize();
        InitializeComponent();

        UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += static (_, e) => e.SetObserved();
    }

    private static void ApplyThemeBeforeInitialize()
    {
        try
        {
            var settingsPath = Path.Combine(GlassPatchPaths.UserDataDir, "settings.json");
            if (!File.Exists(settingsPath))
                return; // без файла — системная тема (по умолчанию)

            using var doc = JsonDocument.Parse(File.ReadAllText(settingsPath));
            var theme = doc.RootElement.TryGetProperty("theme", out var v)
                ? v.GetString()
                : null;
            if (string.Equals(theme, "dark", StringComparison.OrdinalIgnoreCase))
                Current.RequestedTheme = ApplicationTheme.Dark;
            else if (string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase))
                Current.RequestedTheme = ApplicationTheme.Light;
        }
        catch
        {
            // fail-open: битый settings.json не мешает запуску.
        }
    }

    private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        System.Diagnostics.Debug.WriteLine($"[GlassPatchStudio] Unhandled: {e.Exception}");
        e.Handled = true;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _ = args;
        var cmdArgs = Environment.GetCommandLineArgs();

        // --analyze <pid|path>: запоминаем до выбора страницы (см. AnalyzeSession).
        AnalyzeSession.Parse(cmdArgs);

        if (!SingleInstance.TryAcquire())
        {
            // Второй экземпляр уже активирован (WM_APP+0xA04) — выходим.
            Exit();
            return;
        }

        var window = new MainWindow();
        ShellWindow = window;
        window.Activate();
    }
}
