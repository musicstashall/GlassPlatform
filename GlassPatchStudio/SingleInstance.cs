namespace GlassPatchStudio;

using System.Diagnostics;
using System.Runtime.InteropServices;

/// <summary>
/// Одиночность GlassPatchStudio: именованный мьютекс (битность) + активация
/// существующего окна через WM_APP+0xA04. Упрощённый порт GlassSettings/SingleInstance.cs:
/// без WM_COPYDATA backup-path (Studio не принимает файлы в аргументах).
/// 0xA03 занят GlassSettings (WmGlassSettingsActivate).
/// </summary>
internal static class SingleInstance
{
    /// <summary>Заголовок окна; суффикс (x86) — для однозначности FindWindowW на x64-ОС.</summary>
    public static readonly string WindowTitle = BuildWindowTitle();

    /// <summary>WM_APP (0x8000) + 0xA04: локальное сообщение активации Studio.</summary>
    public const uint WmGlassPatchStudioActivate = 0x8000 + 0xA04;

    private const uint GwOwner = 4;
    private const int SwRestore = 9;
    private const uint SmtoAbortIfHung = 0x0002;
    private const int ActivatePollStepMs = 150;
    private const int ActivateWaitBudgetMs = 5000;

    private static Mutex? _mutex;
    private static bool _owned;

    private static string MutexName =>
        Environment.Is64BitProcess
            ? "GlassPatchStudio.Instance.Mutex.x64"
            : "GlassPatchStudio.Instance.Mutex.x86";

    private static string BuildWindowTitle()
    {
        var title = "Glass Patch Studio";
        if (!Environment.Is64BitProcess && Environment.Is64BitOperatingSystem)
            title += " (x86)";
        return title;
    }

    /// <summary>
    /// true — это первый экземпляр (работать дальше); false — существующий окон
    /// уже активировано, текущий процесс должен выйти.
    /// </summary>
    public static bool TryAcquire()
    {
        try
        {
            _mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
            _owned = createdNew;
            if (createdNew)
                return true;
        }
        catch (UnauthorizedAccessException)
        {
            // Мьютекс занят чужим пользователем — считаем вторым экземпляром.
            _owned = false;
        }

        TryActivateExistingWithWait();
        return false;
    }

    /// <summary>Вызов перед выходом: отдать мьютекс, чтобы следующий экземпляр стартовал.</summary>
    public static void ReleaseForExit()
    {
        try
        {
            if (_owned && _mutex is not null)
            {
                _mutex.ReleaseMutex();
                _owned = false;
            }
            _mutex?.Dispose();
            _mutex = null;
        }
        catch (ApplicationException)
        {
            // не наш mutex — выходим всё равно
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void TryActivateExistingWithWait()
    {
        // Первый экземпляр может ещё поднимать окно (покадрово) — ждём до 5 с.
        for (var waited = 0; waited <= ActivateWaitBudgetMs; waited += ActivatePollStepMs)
        {
            var hwnd = FindGlassPatchStudioWindow();
            if (hwnd != IntPtr.Zero && ActivateHwnd(hwnd))
                return;
            Thread.Sleep(ActivatePollStepMs);
        }
    }

    private static IntPtr FindGlassPatchStudioWindow()
    {
        var found = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            // Только главные окна (без владельца) и видимые/свёрнутые.
            if (GetWindow(hwnd, GwOwner) != IntPtr.Zero)
                return true;
            if (!IsWindowVisible(hwnd) && !IsIconic(hwnd))
                return true;
            // Внимание: внутри этой лямбды `_` — параметр (IntPtr), а не discard:
            // присваивать сюда нельзя (CS0266).
            GetWindowThreadProcessId(hwnd, out var pid);
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                if (!string.Equals(proc.ProcessName, "GlassPatchStudio",
                        StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch
            {
                return true;
            }

            found = hwnd;
            return false;
        }, IntPtr.Zero);

        if (found == IntPtr.Zero)
        {
            // Fallback: точный заголовок (включая суффикс (x86)).
            found = FindWindowW(null, WindowTitle);
        }

        return found;
    }

    private static bool ActivateHwnd(IntPtr hwnd)
    {
        _ = GetWindowThreadProcessId(hwnd, out var pid);
        _ = AllowSetForegroundWindow(pid);
        // Сначала сообщение (может не дойти при hung — таймаут), затем штатное поднятие.
        _ = SendMessageTimeoutW(hwnd, WmGlassPatchStudioActivate, IntPtr.Zero, IntPtr.Zero,
            SmtoAbortIfHung, 1000, out _);
        _ = ShowWindow(hwnd, SwRestore);
        _ = BringWindowToTop(hwnd);
        return SetForegroundWindow(hwnd);
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint msg, IntPtr wParam,
        IntPtr lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
