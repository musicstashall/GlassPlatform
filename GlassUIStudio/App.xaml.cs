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

        // Stage 7 routing: a double-click on a project that is already open
        // in another live studio instance activates that window and exits
        // before any workspace or window is created. Everything else starts
        // a normal new instance.
        var projectArgument = ResolveProjectArgument(commandLine);
        if (projectArgument is not null && TryRouteToOpenInstance(projectArgument))
        {
            Environment.Exit(0);
            return;
        }

        try
        {
            _window = new MainWindow();
            _window.Activate();
            StudioLog.Info("main window activated");
            StudioLog.Info("build stamp: probe-guards eb08333");
            // GlassUIStudio.exe <file.glassproj> opens the project at launch.
            if (projectArgument is not null && _window is MainWindow studio)
            {
                StudioLog.Info("opening project from command line: " + projectArgument);
                studio.OpenProjectFile(projectArgument);
            }
        }
        catch (Exception ex)
        {
            StudioLog.Error("startup failed: " + ex);
            LogCrash("OnLaunched", ex);
            throw;
        }
    }

    // Первый аргумент — существующий файл проекта; null для остальных
    // запусков (в том числе для служебных ключей --validate/--l10n-check,
    // которые обрабатываются раньше).
    private static string? ResolveProjectArgument(string[] commandLine)
    {
        if (commandLine.Length < 2)
            return null;
        var argument = commandLine[1];
        if (!argument.EndsWith(
                GlassUIStudio.Services.Project.StudioProjectFormat.Extension,
                StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(argument))
            return null;
        return Path.GetFullPath(argument);
    }

    // True — проект уже открыт живым экземпляром, его окно активировано и
    // этот процесс должен завершиться. Любая неудача (нет кандидата, окно не
    // поднялось) означает обычный запуск: маршрутизация не блокирует работу.
    private static bool TryRouteToOpenInstance(string projectPath)
    {
        try
        {
            if (!GlassUIStudio.Services.Project.StudioInstanceRouter.TryFindOpenInstance(
                    projectPath, out var session, out var error) ||
                session is null)
            {
                if (!string.IsNullOrEmpty(error))
                    StudioLog.Warn("route: lookup failed: " + error);
                return false;
            }
            if (!GlassUIStudio.Services.Project.StudioInstanceRouter.TryActivate(session))
            {
                StudioLog.Warn(
                    $"route: project is open in pid={session.Pid} but its window did not come to front; starting a new instance.");
                return false;
            }
            StudioLog.Info(
                $"route: project already open in pid={session.Pid} hwnd=0x{session.MainWindow:X}; activated it, exiting this process.");
            return true;
        }
        catch (Exception ex)
        {
            StudioLog.Warn("route: failed: " + ex.Message);
            return false;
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
