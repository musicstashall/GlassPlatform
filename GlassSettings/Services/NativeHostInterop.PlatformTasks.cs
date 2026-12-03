using System.Runtime.InteropServices;
using GlassSettings.Core.Platform;

namespace GlassSettings.Services;

public static partial class NativeHostInterop
{
    public enum NativeOpenGlassHostUiState
    {
        NoTask = 0,
        Disabled = 1,
        Ready = 2,
        Running = 3
    }

    public enum NativeGlassAutorunUiState
    {
        NoTask = 0,
        Disabled = 1,
        Ready = 2,
        Running = 3
    }

    public static NativeOpenGlassHostUiState QueryOpenGlassHostUiState() =>
        (NativeOpenGlassHostUiState)Native_QueryOpenGlassHostUiState();

    public static bool LegacyHostTaskExists() => Native_LegacyHostTaskExists();

    public static bool TryStartOpenGlassHostNoWait() => Native_TryStartOpenGlassHostNoWait();

    public static bool TryLaunchOpenGlassStartup() => Native_TryLaunchOpenGlassStartup();

    public static bool TryLaunchOpenGlassShutdown() => Native_TryLaunchOpenGlassShutdown();

    public static bool RemoveLegacyHostTaskCompletely() => Native_RemoveLegacyHostTaskCompletely();

    public static NativeGlassAutorunUiState QueryGlassAutorunUiState() =>
        QueryGlassAutorunUiState(GlassPlatformNames.NativeArch);

    public static NativeGlassAutorunUiState QueryGlassAutorunUiState(GlassPlatformArch arch) =>
        (NativeGlassAutorunUiState)Native_QueryGlassAutorunUiStateForArch((int)arch);

    public static bool GlassAutorunTaskExistsNative() =>
        GlassAutorunTaskExistsNative(GlassPlatformNames.NativeArch);

    public static bool GlassAutorunTaskExistsNative(GlassPlatformArch arch) =>
        Native_GlassAutorunTaskExistsForArch((int)arch);

    public static bool SignalPlatformStop() => SignalPlatformStop(GlassPlatformNames.NativeArch);

    public static bool SignalPlatformStop(GlassPlatformArch arch) =>
        Native_SignalPlatformStopForArch((int)arch);

    public static bool WaitForPlatformStopped(uint timeoutMs = 30000) =>
        WaitForPlatformStopped(GlassPlatformNames.NativeArch, timeoutMs);

    public static bool WaitForPlatformStopped(GlassPlatformArch arch, uint timeoutMs = 30000) =>
        Native_WaitForPlatformStoppedForArch((int)arch, timeoutMs);

    /// <summary>
    /// Единый механизм остановки (GlassShared/docs/stop-unification.md).
    /// Все шаги — в нативном Shared::GlassStop::Request: сигнал → ожидание → остановка задачи
    /// → снимок остатков. managed-код не должен сам звать SignalPlatformStop + Wait в цикле.
    /// </summary>
    public static (bool HostGone, bool HostKilledByTask, int Residuals) RequestPlatformStop(
        GlassPlatformArch arch,
        StopReason reason,
        uint gracefulMs = 0,
        uint hostGoneMs = 0,
        bool allowTaskStop = false,
        bool wakeResiduals = false)
    {
        var flags = (allowTaskStop ? 1 : 0) | (wakeResiduals ? 2 : 0);
        var packed = Native_RequestPlatformStopForArch(
            (int)arch, (int)reason, gracefulMs, hostGoneMs, flags);
        return ((packed & 1) != 0, (packed & 2) != 0, packed >> 2);
    }

    /// <summary>Shared::GlassStop::Reason — значения обязаны совпадать порядком.</summary>
    public enum StopReason
    {
        User = 0,
        Installer = 1,
        Uninstaller = 2,
        Crash = 3,
        External = 4,
        HostDead = 5,
    }

    /// <summary>Зомби Task Scheduler Running без mutex — IRegisteredTask::Stop / schtasks /End.</summary>
    public static bool StopOrphanAutorunTaskInstance(GlassPlatformArch arch) =>
        Native_StopOrphanAutorunTaskInstanceForArch((int)arch);

    /// <summary>false — задача «Отключена» или запуск отклонён планировщиком.</summary>
    public static bool StartPlatform() => StartPlatform(GlassPlatformNames.NativeArch);

    public static bool StartPlatform(GlassPlatformArch arch) =>
        Native_StartPlatformForArch((int)arch);

    /// <summary>Режим запуска задачи платформы (Авто / Вручную / Отключена).</summary>
    public static PlatformStartMode QueryGlassAutorunMode(GlassPlatformArch arch) =>
        (PlatformStartMode)Native_QueryGlassAutorunModeForArch((int)arch);

    public static bool SetGlassAutorunMode(GlassPlatformArch arch, PlatformStartMode mode) =>
        Native_SetGlassAutorunModeForArch((int)arch, (int)mode);

    /// <summary>Режим запуска оркестрации OpenGlass (служба или legacy-задача).</summary>
    public static PlatformStartMode QueryOpenGlassOrchestrationMode() =>
        (PlatformStartMode)Native_QueryOpenGlassOrchestrationMode();

    public static bool SetOpenGlassOrchestrationMode(PlatformStartMode mode) =>
        Native_SetOpenGlassOrchestrationMode((int)mode);

    public static bool SetGlassAutorunTaskSchedulerEnabled(bool enable) =>
        SetGlassAutorunTaskSchedulerEnabled(GlassPlatformNames.NativeArch, enable);

    public static bool SetGlassAutorunTaskSchedulerEnabled(GlassPlatformArch arch, bool enable) =>
        Native_SetGlassAutorunTaskSchedulerEnabledForArch((int)arch, enable);

    /// <summary>Флаги питания/простоя задачи уже не убивают хост?</summary>
    public static bool IsAutorunTaskPowerIndependent(GlassPlatformArch arch) =>
        Native_IsAutorunTaskPowerIndependentForArch((int)arch);

    /// <summary>Перерегистрация задачи без зависимости от питания (нужны права администратора).</summary>
    public static bool ApplyAutorunTaskPowerIndependence(GlassPlatformArch arch) =>
        Native_ApplyAutorunTaskPowerIndependenceForArch((int)arch);

    /// <summary>Переписать TrayXamlPolicy map из реестра (до reload UICompat в SEH).</summary>
    public static bool PublishTrayXamlPolicy() => Native_PublishTrayXamlPolicy();

    [DllImport(Dll, EntryPoint = "GlassSettings_QueryOpenGlassHostUiState")]
    private static extern int Native_QueryOpenGlassHostUiState();

    [DllImport(Dll, EntryPoint = "GlassSettings_LegacyHostTaskExists")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_LegacyHostTaskExists();

    [DllImport(Dll, EntryPoint = "GlassSettings_TryStartOpenGlassHostNoWait")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_TryStartOpenGlassHostNoWait();

    [DllImport(Dll, EntryPoint = "GlassSettings_TryLaunchOpenGlassStartup")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_TryLaunchOpenGlassStartup();

    [DllImport(Dll, EntryPoint = "GlassSettings_TryLaunchOpenGlassShutdown")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_TryLaunchOpenGlassShutdown();

    [DllImport(Dll, EntryPoint = "GlassSettings_RemoveLegacyHostTaskCompletely")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_RemoveLegacyHostTaskCompletely();

    [DllImport(Dll, EntryPoint = "GlassSettings_QueryGlassAutorunUiStateForArch")]
    private static extern int Native_QueryGlassAutorunUiStateForArch(int arch);

    [DllImport(Dll, EntryPoint = "GlassSettings_GlassAutorunTaskExistsForArch")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_GlassAutorunTaskExistsForArch(int arch);

    [DllImport(Dll, EntryPoint = "GlassSettings_SignalPlatformStopForArch")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_SignalPlatformStopForArch(int arch);

    [DllImport(Dll, EntryPoint = "GlassSettings_RequestPlatformStop")]
    private static extern int Native_RequestPlatformStopForArch(
        int arch, int reason, uint gracefulMs, uint hostGoneMs, int flags);

    [DllImport(Dll, EntryPoint = "GlassSettings_WaitForPlatformStoppedForArch")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_WaitForPlatformStoppedForArch(int arch, uint timeoutMs);

    [DllImport(Dll, EntryPoint = "GlassSettings_StopOrphanAutorunTaskInstanceForArch")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_StopOrphanAutorunTaskInstanceForArch(int arch);

    [DllImport(Dll, EntryPoint = "GlassSettings_StartPlatformForArch")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_StartPlatformForArch(int arch);

    [DllImport(Dll, EntryPoint = "GlassSettings_QueryGlassAutorunModeForArch")]
    private static extern int Native_QueryGlassAutorunModeForArch(int arch);

    [DllImport(Dll, EntryPoint = "GlassSettings_SetGlassAutorunModeForArch")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_SetGlassAutorunModeForArch(int arch, int mode);

    [DllImport(Dll, EntryPoint = "GlassSettings_QueryOpenGlassOrchestrationMode")]
    private static extern int Native_QueryOpenGlassOrchestrationMode();

    [DllImport(Dll, EntryPoint = "GlassSettings_SetOpenGlassOrchestrationMode")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_SetOpenGlassOrchestrationMode(int mode);

    [DllImport(Dll, EntryPoint = "GlassSettings_SetGlassAutorunTaskSchedulerEnabledForArch")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_SetGlassAutorunTaskSchedulerEnabledForArch(
        int arch,
        [MarshalAs(UnmanagedType.Bool)] bool enable);

    [DllImport(Dll, EntryPoint = "GlassSettings_IsAutorunTaskPowerIndependentForArch")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_IsAutorunTaskPowerIndependentForArch(int arch);

    [DllImport(Dll, EntryPoint = "GlassSettings_ApplyAutorunTaskPowerIndependenceForArch")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_ApplyAutorunTaskPowerIndependenceForArch(int arch);

    [DllImport(Dll, EntryPoint = "GlassSettings_PublishTrayXamlPolicy")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Native_PublishTrayXamlPolicy();

    public static void InvalidateOGCache() => Native_InvalidateOGCache();

    [DllImport(Dll, EntryPoint = "GlassSettings_InvalidateOGCache")]
    private static extern void Native_InvalidateOGCache();

    public static void NoteUiThread() => Native_NoteUiThread();

    [DllImport(Dll, EntryPoint = "GlassSettings_NoteUiThread")]
    private static extern void Native_NoteUiThread();
}
