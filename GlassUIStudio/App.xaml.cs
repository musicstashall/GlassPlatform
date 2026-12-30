using GlassUIStudio.Services;
using Microsoft.UI.Xaml;

namespace GlassUIStudio;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            LogCrash("WinUI.UnhandledException", e.Exception);
            // Дублируем в основной журнал студии: если crash-файл не
            // записался (тихий catch в LogCrash), след останется здесь.
            try
            {
                StudioLog.Error("unhandled exception: " + e.Exception);
            }
            catch
            {
                // logging must never mask the original failure
            }
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var commandLine = Environment.GetCommandLineArgs();
        StudioLog.Info($"startup pid={Environment.ProcessId} args=[{string.Join(" ", commandLine.Skip(1))}]");
        if (commandLine.Length >= 2 && commandLine[1] == "--l10n-check")
        {
            var keys = new[] { "App_Title", "Btn_Probe", "Kind_ContainerGeneric", "Role_Control", "Error_CallerInvalid" };
            var ok = true;
            foreach (var tag in new[] { StudioResources.RussianTag, StudioResources.EnglishTag })
            {
                StudioResources.SetLanguage(tag, persist: false);
                ok &= StudioResources.HasLanguageBundle(tag);
                foreach (var key in keys)
                    ok &= !StudioResources.Get(key).StartsWith('!');
            }
            StudioLog.Info("l10n-check: " + (ok ? "ok" : "failed"));
            Environment.Exit(ok ? 0 : 2);
            return;
        }
        if (commandLine.Length >= 3 && commandLine[1] == "--validate")
        {
            var ok = PatchStore.LoadFile(commandLine[2], out _, out var validateError);
            StudioLog.Info($"validate {commandLine[2]}: {(ok ? "ok" : validateError)}");
            Environment.Exit(ok ? 0 : 2);
            return;
        }

        try
        {
            _window = new MainWindow();
            _window.Activate();
            StudioLog.Info("main window activated");
            StudioLog.Info("build stamp: probe-guards eb08333");
            // Stage 5 test enabler (full association + single-instance
            // routing is stage 7): GlassUIStudio.exe <file.glassproj>
            // opens the project at launch.
            if (commandLine.Length >= 2 &&
                commandLine[1].EndsWith(
                    GlassUIStudio.Services.Project.StudioProjectFormat.Extension,
                    StringComparison.OrdinalIgnoreCase) &&
                File.Exists(commandLine[1]) &&
                _window is MainWindow studio)
            {
                StudioLog.Info("opening project from command line: " + commandLine[1]);
                studio.OpenProjectFile(Path.GetFullPath(commandLine[1]));
            }
        }
        catch (Exception ex)
        {
            StudioLog.Error("startup failed: " + ex);
            LogCrash("OnLaunched", ex);
            throw;
        }
    }

    internal static void LogCrash(string source, Exception? ex)
    {
        try
        {
            // Журнал падений — рядом с отчётами платформы (%LOCALAPPDATA%\GlassPlatform),
            // а не в %TEMP%, где его никто не найдёт и чистка ОС может стереть.
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GlassPlatform", "Crashes");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "GlassUIStudio-crash.log");
            File.WriteAllText(path, $"{DateTime.Now:O} {source}\n{ex}\n");
        }
        catch
        {
            // logging must never mask the original failure
        }
    }
}
