namespace GlassPatchStudio.Core;

using System.Runtime.InteropServices;

/// <summary>
/// Зеркало GlassPlatformNames.cs + минимальный SignalReloadRender
/// (дословный порт ReloadRenderService.SignalReloadRender без TaskbarXaml-ветки:
/// Studio шлёт только Patches=0x800, ветка TaskbarXaml не активируется).
/// </summary>
public static class PlatformReload
{
    public const string ReloadRenderSemaphore = "GlassPlatform.ReloadRenderSemaphore";
    public const string ReloadGenerationMapping = "Local\\GlassPlatform.ReloadGeneration";
    public const string ReloadRenderFlagsMapping = "Local\\GlassPlatform.ReloadRenderFlags";
    public const string GlassPlatformMutexX64 = "GlassPlatform.Instance.Mutex.x64";
    public const string GlassPlatformMutexX86 = "GlassPlatform.Instance.Mutex.x86";

    /// <summary>ReloadRenderFlags.Patches (паритет C++ kReloadRenderFlagPatches).</summary>
    public const uint FlagPatches = 0x00000800;

    private const uint Syncronize = 0x00100000;
    private const uint SemaphoreModifyState = 0x00000002;
    private const uint FileMapWrite = 0x0002;

    public static bool IsGlassPlatformRunning(string mutexName)
    {
        // SYNCHRONIZE; bInheritHandle — BOOL (4 байта), не C# bool/I1 (на x86 иначе AV).
        var h = OpenMutex(Syncronize, bInheritHandle: false, mutexName);
        if (h == IntPtr.Zero)
            return false;
        CloseHandle(h);
        return true;
    }

    /// <summary>Хотя бы один хост (x86 или x64) жив — для общего Reload IPC.</summary>
    public static bool IsAnyGlassPlatformRunning() =>
        IsGlassPlatformRunning(GlassPlatformMutexX64) ||
        IsGlassPlatformRunning(GlassPlatformMutexX86);

    /// <summary>
    /// Дренаж семафора → запись flags DWORD → gen++ → ReleaseSemaphore(512)
    /// (паритет GlassPlatformTask::SignalReloadRender; все GUI-потоки GlassCompat).
    /// </summary>
    public static bool SignalReloadRender(uint flags)
    {
        if (!IsAnyGlassPlatformRunning())
            return false;

        var hSem = OpenSemaphore(SemaphoreModifyState | Syncronize, false, ReloadRenderSemaphore);
        var hMap = OpenFileMapping(FileMapWrite, false, ReloadGenerationMapping);
        var hFlagsMap = OpenFileMapping(FileMapWrite, false, ReloadRenderFlagsMapping);

        if (hSem == IntPtr.Zero || hMap == IntPtr.Zero)
        {
            if (hFlagsMap != IntPtr.Zero) CloseHandle(hFlagsMap);
            if (hSem != IntPtr.Zero) CloseHandle(hSem);
            if (hMap != IntPtr.Zero) CloseHandle(hMap);
            return false;
        }

        // Drain: снимаем накопленные сигналы, чтобы не разбудить потоки зря.
        while (WaitForSingleObject(hSem, 0) == 0)
        {
        }

        if (hFlagsMap != IntPtr.Zero)
        {
            var pFlags = MapViewOfFile(hFlagsMap, FileMapWrite, 0, 0, 4);
            if (pFlags != IntPtr.Zero)
            {
                Marshal.WriteInt32(pFlags, unchecked((int)flags));
                UnmapViewOfFile(pFlags);
            }
        }

        var pView = MapViewOfFile(hMap, FileMapWrite, 0, 0, 4);
        if (pView != IntPtr.Zero)
        {
            Marshal.WriteInt32(pView, Marshal.ReadInt32(pView) + 1);
            UnmapViewOfFile(pView);
        }

        const int guiThreadReleaseBudget = 512;
        var ok = ReleaseSemaphore(hSem, guiThreadReleaseBudget, out _);
        if (hFlagsMap != IntPtr.Zero) CloseHandle(hFlagsMap);
        CloseHandle(hSem);
        CloseHandle(hMap);
        return ok;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenMutex(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, string lpName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSemaphore(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, string lpName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenFileMapping(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr MapViewOfFile(IntPtr hFileMappingObject, uint dwDesiredAccess, uint dwFileOffsetHigh, uint dwFileOffsetLow, uint dwNumberOfBytesToMap);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnmapViewOfFile(IntPtr lpBaseAddress);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseSemaphore(IntPtr hSemaphore, int lReleaseCount, out int lpPreviousCount);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
