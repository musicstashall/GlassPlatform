using System.Diagnostics;

namespace GlassUIStudio.Services.Project;

// Маршрутизация повторного запуска (двойной клик по .glassproj или
// GlassUIStudio.exe <file.glassproj>): если проект уже открыт другим живым
// экземпляром студии, новый процесс активирует его окно и завершается, не
// создавая собственный workspace.
//
// Поиск идёт по каталогам %TEMP%\GlassPlatform\GlassUIStudio\<pid-студии>:
// session.json пишет каждый экземпляр (путь открытого проекта, hwnd окна,
// время старта процесса). Записи мёртвых процессов и переиспользованных ОС
// pid (время старта не совпало) игнорируются: протухший кандидат никогда не
// блокирует открытие проекта.
public static class StudioInstanceRouter
{
    // Сравнение путей: полный путь без хвостовых разделителей, без учёта
    // регистра (Windows). Неразбираемый путь сравнивается как есть.
    public static string NormalizeProjectPath(string path)
    {
        var value = path.Trim();
        try
        {
            value = Path.GetFullPath(value);
        }
        catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException ||
                                   ex is PathTooLongException)
        {
            // Оставляем исходную строку: сравнение всё равно состоится.
        }
        return value.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public static bool PathsEqual(string left, string right) =>
        string.Equals(NormalizeProjectPath(left), NormalizeProjectPath(right),
            StringComparison.OrdinalIgnoreCase);

    // Первый живой экземпляр с тем же открытым проектом. Порядок каталогов
    // не важен: подходящий экземпляр по определению один (маршрутизация не
    // даёт открыть тот же файл дважды), остальные — протухшие записи.
    public static bool TryFindOpenInstance(
        string projectPath, out StudioSessionInfo? session, out string error)
    {
        session = null;
        error = "";
        string[] dirs;
        try
        {
            if (!Directory.Exists(ProjectWorkspace.BaseRoot))
                return false;
            dirs = Directory.GetDirectories(ProjectWorkspace.BaseRoot);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }

        var wanted = NormalizeProjectPath(projectPath);
        foreach (var dir in dirs)
        {
            if (!ProjectWorkspace.TryReadSessionInfo(dir, out var info, out _) || info is null)
            {
                // Корень без визитки (экземпляр ещё стартует или падал) —
                // не кандидат, но и не повод для ошибки.
                continue;
            }
            if (string.IsNullOrWhiteSpace(info.ProjectPath))
                continue;
            if (!PathsEqual(info.ProjectPath, wanted))
                continue;
            if (!IsLive(info))
            {
                StudioLog.Info($"route: stale session for pid={info.Pid} ignored.");
                continue;
            }
            session = info;
            return true;
        }
        return false;
    }

    // Вывести окно найденного экземпляра на передний план. Свёрнутое окно
    // разворачиваем, иначе активация не видна пользователю.
    public static bool TryActivate(StudioSessionInfo session)
    {
        var hwnd = new IntPtr(session.MainWindow);
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
            return false;
        if (NativeMethods.IsIconic(hwnd))
            NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
        return NativeMethods.TryActivateWindow(hwnd);
    }

    // Живой владелец визитки: процесс существует и его время старта совпадает
    // с записанным (иначе pid переиспользован другим процессом).
    private static bool IsLive(StudioSessionInfo session)
    {
        if (session.Pid <= 0 || session.Pid == Environment.ProcessId)
            return false;
        Process process;
        try
        {
            process = Process.GetProcessById(session.Pid);
        }
        catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
        {
            return false;
        }
        using (process)
        {
            try
            {
                return process.StartTime.ToUniversalTime().Ticks == session.OwnerStartTicks;
            }
            catch (Exception ex) when (ex is InvalidOperationException ||
                                       ex is System.ComponentModel.Win32Exception ||
                                       ex is NotSupportedException)
            {
                return false;
            }
        }
    }
}
