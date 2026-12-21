using GlassUIStudio.Services;
using Microsoft.UI.Xaml;

namespace GlassUIStudio;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => LogCrash("WinUI.UnhandledException", e.Exception);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var commandLine = Environment.GetCommandLineArgs();
        if (commandLine.Length >= 3 && commandLine[1] == "--validate")
        {
            var ok = PatchStore.LoadFile(commandLine[2], out _, out _);
            Environment.Exit(ok ? 0 : 2);
            return;
        }

        try
        {
            _window = new MainWindow();
            _window.Activate();
        }
        catch (Exception ex)
        {
            LogCrash("OnLaunched", ex);
            throw;
        }
    }

    private static void LogCrash(string source, Exception? ex)
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "GlassUIStudio-crash.log");
            File.WriteAllText(path, $"{DateTime.Now:O} {source}\n{ex}\n");
        }
        catch
        {
            // logging must never mask the original failure
        }
    }
}
