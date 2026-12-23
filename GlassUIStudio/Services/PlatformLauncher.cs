using System.Diagnostics;
using Microsoft.Win32;

namespace GlassUIStudio.Services;

// Запуск платформы GlassPlatform битности целевого процесса.
// Механика — как в LogViewer (UiMainWindow_ImplPlatform.StartPlatform):
// rundll32 "<GlassCompat.dll>",Main /start; остановка — тот же путь с /stop
// (EntryRundll → GlassStop::Request; сигнал GlassPlatform.StopEvent).
public static class PlatformLauncher
{
    private static readonly IntPtr HWND_MESSAGE = new(-3);
    private const string ControlClassName = "WndCompat.ControlWindow";
    private const string InstallKeyPath = @"Software\GlassPlatform";

    // GlassCompat.dll битности arch: рядом со студией (dev-выкладка
    // Build\<arch>\Debug\GlassUIStudioUnpackaged\ -> родительский каталог)
    // или в установленной платформе (InstallPathX64/InstallPathX86 — корни
    // по битностям, GlassCompat.dll лежит прямо в корне битности).
    public static string? ResolveCompatDll(string arch)
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new List<string>
        {
            Path.Combine(baseDir, "GlassCompat.dll"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "GlassCompat.dll")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "GlassCompat.dll")),
        };
        foreach (var rootDir in InstallRoots(arch))
            candidates.Add(Path.Combine(rootDir, "GlassCompat.dll"));
        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static List<string> InstallRoots(string arch)
    {
        var roots = new List<string>();
        var values = arch == "x86"
            ? new[] { "InstallPathX86", "InstallPath" }
            : new[] { "InstallPathX64", "InstallPath" };
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var key = baseKey.OpenSubKey(InstallKeyPath);
                if (key is null)
                    continue;
                foreach (var name in values)
                {
                    if (key.GetValue(name) is string path && !string.IsNullOrWhiteSpace(path))
                        roots.Add(path);
                }
            }
        }
        return roots;
    }

    // rundll32 битности arch: x86 целям нужен SysWOW64\rundll32.exe,
    // даже если студия сама x64 (и наоборот — System32).
    public static string? ResolveRundll32(string arch)
    {
        var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (string.IsNullOrEmpty(windowsDir))
            return null;
        var candidates = arch == "x86"
            ? new[]
            {
                Path.Combine(windowsDir, "SysWOW64", "rundll32.exe"),
                Path.Combine(windowsDir, "System32", "rundll32.exe"),
            }
            : new[] { Path.Combine(windowsDir, "System32", "rundll32.exe") };
        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    public static bool TryStartPlatform(string arch, out string? error)
    {
        error = null;
        var dll = ResolveCompatDll(arch);
        var rundll = ResolveRundll32(arch);
        if (dll is null || rundll is null)
        {
            error = $"compat={(dll is null ? "missing" : dll)} rundll={(rundll is null ? "missing" : rundll)}";
            StudioLog.Warn("platform launch unresolved: " + error);
            return false;
        }
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = rundll,
                Arguments = $"\"{dll}\",Main /start",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            StudioLog.Info($"platform launch arch={arch} rundll={rundll} dll={dll} started={proc is not null}");
            return proc is not null;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            StudioLog.Warn("platform launch failed: " + ex.Message);
            return false;
        }
    }

    // Остановка платформы битности arch: тот же rundll32-путь, что и старт,
    // но с /stop (EntryRundll: GlassStop::Request — хост выгружает GlassCore
    // из всех процессов и завершается). Короткоживущий rundll32 возвращается
    // сразу; фактическую остановку подтверждает IsPlatformRunning.
    // Перестроить индекс патчей хоста (этап 3/6): после добавления патча
    // и после загрузки с сервера. Процессы подхватывают индекс при старте.
    public static bool RebuildPatchIndex(string arch, out string? error)
    {
        error = null;
        var dll = ResolveCompatDll(arch);
        var rundll = ResolveRundll32(arch);
        if (dll is null || rundll is null)
        {
            error = $"compat={(dll is null ? "missing" : dll)} rundll={(rundll is null ? "missing" : rundll)}";
            StudioLog.Warn("patch index rebuild unresolved: " + error);
            return false;
        }
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = rundll,
                Arguments = $"\"{dll}\",Main /rebuild-patches",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            StudioLog.Info($"patch index rebuild arch={arch} started={proc is not null}");
            return proc is not null;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            StudioLog.Warn("patch index rebuild failed: " + ex.Message);
            return false;
        }
    }

    public static bool TryStopPlatform(string arch, out string? error)
    {
        error = null;
        var dll = ResolveCompatDll(arch);
        var rundll = ResolveRundll32(arch);
        if (dll is null || rundll is null)
        {
            error = $"compat={(dll is null ? "missing" : dll)} rundll={(rundll is null ? "missing" : rundll)}";
            StudioLog.Warn("platform stop unresolved: " + error);
            return false;
        }
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = rundll,
                Arguments = $"\"{dll}\",Main /stop",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            StudioLog.Info($"platform stop arch={arch} rundll={rundll} dll={dll} started={proc is not null}");
            return proc is not null;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            StudioLog.Warn("platform stop failed: " + ex.Message);
            return false;
        }
    }

    // Платформа битности arch запущена, если жив хост со своим Instance-
    // мьютексом — ровно критерий GlassPlatformTask::IsGlassPlatformRunning
    // (GlassPlatform.Instance.Mutex.x86/.x64, создаёт только хост и держит
    // всю жизнь). HostAlive-мьютекс для этого НЕ годится: его handle держат
    // клиенты в инжектированных процессах, объект переживает остановленного
    // хоста — студия показывала «Остановить» при остановленной платформе.
    public static bool IsPlatformRunning(string arch)
    {
        var name = arch == "x86" ? "GlassPlatform.Instance.Mutex.x86" : "GlassPlatform.Instance.Mutex.x64";
        var handle = NativeMethods.OpenMutexW(NativeMethods.MUTEX_SYNCHRONIZE, false, name);
        if (handle == IntPtr.Zero)
            return false;
        NativeMethods.CloseHandle(handle);
        return true;
    }

    // Единственный поиск control-окна платформы: окно создано с HWND_MESSAGE,
    // и EnumWindows его НЕ перечисляет (прежний поиск через EnumWindows в
    // ProcessStateQuery всегда возвращал «не подключено»).
    public static IntPtr FindControlWindow(uint pid)
    {
        var child = IntPtr.Zero;
        while (true)
        {
            child = NativeMethods.FindWindowExW(HWND_MESSAGE, child, ControlClassName, null);
            if (child == IntPtr.Zero)
                return IntPtr.Zero;
            NativeMethods.GetWindowThreadProcessId(child, out var ownerPid);
            if (ownerPid == pid)
                return child;
        }
    }

    // Платформа подключена к процессу, если у него есть control-окно WndCompat.
    public static bool HasControlWindow(uint pid) => FindControlWindow(pid) != IntPtr.Zero;

    // GlassCore.dll загружена в целевом процессе (платформа активна даже без
    // control-окна): Probe туда инжектить НЕЛЬЗЯ — две копии Detours в одном
    // процессе цепочкой в вызове портят аргументы (дамп 86976). Трасса в этом
    // случае — только сессионная через PaintTrace.
    public static bool HasGlassCoreLoaded(uint pid)
    {
        if (pid == 0)
            return false;
        var snapshot = NativeMethods.CreateToolhelp32Snapshot(
            NativeMethods.TH32CS_SNAPMODULE | NativeMethods.TH32CS_SNAPMODULE32, pid);
        if (snapshot == IntPtr.Zero || snapshot.ToInt64() == -1)
            return false;
        try
        {
            var me = new NativeMethods.MODULEENTRY32W
            {
                dwSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MODULEENTRY32W>(),
            };
            if (!NativeMethods.Module32FirstW(snapshot, ref me))
                return false;
            do
            {
                if (string.Equals(me.szModule, "GlassCore.dll", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            while (NativeMethods.Module32NextW(snapshot, ref me));
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            NativeMethods.CloseHandle(snapshot);
        }
    }
}
