#pragma once
#include <windows.h>

#ifdef __cplusplus
extern "C" {
#endif

    // Явная инициализация (для ручного тестирования / обратная совместимость)
    __declspec(dllexport) BOOL WINAPI GlassCompat_Initialize(HMODULE hModule);

    // CreateRemoteThread entry после LoadLibrary в AppContainer SEH/SMEH (LPVOID игнор).
    // Возврат: 1 = GUI/init запущен, 0 = нет.
    __declspec(dllexport) DWORD WINAPI GlassCompat_RemoteBootstrap(LPVOID);

    // Host OOC → remote: LPVOID = HWND CoreWindow (SHOW). Синтетический attach UICompat.
    // Возврат: 1 = HandleWinEvent вызван, 0/2/3 = ошибка.
    __declspec(dllexport) DWORD WINAPI GlassCompat_RemoteCoreWindowShow(LPVOID hwndAsPtr);

    // Host → remote: догрузить UICompat если Toolhelp/карта потеряли bit (LPVOID игнор).
    __declspec(dllexport) DWORD WINAPI GlassCompat_RemoteEnsureUICompat(LPVOID);

    // Запрос корректного shutdown
    __declspec(dllexport) BOOL WINAPI GlassCompat_RequestShutdown(HMODULE hSelf);

    // Перечитать AttachList из реестра и обновить режим текущего процесса.
    __declspec(dllexport) BOOL WINAPI GlassCompat_ReloadAttachList() noexcept;

    // Live Root NoBackdrop: forwarder в ExplorerCompat через g_hExplorer (не GetModuleHandle из WndCompat).
    __declspec(dllexport) void WINAPI GlassCompat_NotifyExplorerRootBackdropPolicyChanged(BOOL enabled) noexcept;

    // Запрос загрузки TaskbarCompat после Tray-аттача (Win11; идемпотентно; Load на GlassGuiThread).
    __declspec(dllexport) void WINAPI GlassCompat_EnsureTaskbarCompatLoaded() noexcept;

    // Запрос загрузки ExplorerCompat после FileExplorerShellRoot (Win11; идемпотентно).
    __declspec(dllexport) void WINAPI GlassCompat_EnsureExplorerCompatLoaded() noexcept;

    // Запрос загрузки UICompat после CoreWindow-attach (Win11; SEH/ShellHost/SMEH).
    __declspec(dllexport) void WINAPI GlassCompat_EnsureUICompatLoaded() noexcept;

    // Глобальный WinEvent-колбэк (WINEVENT_INCONTEXT, все процессы/потоки).
    // Устанавливается через SetWinEventHook из Main /start.
    __declspec(dllexport) void CALLBACK GlassCompat_WinEventProc(
        HWINEVENTHOOK, DWORD event, HWND hWnd,
        LONG idObject, LONG idChild, DWORD dwEventThread, DWORD dwmsEventTime);

    // Экспорт для Rundll32:  rundll32 GlassCompat.dll,Main /start|/stop
    __declspec(dllexport) void CALLBACK Main(
        HWND hwnd, HINSTANCE hinst, LPSTR lpszCmdLine, int nCmdShow);

#ifdef __cplusplus
}
#endif

namespace GlassCompat
{
    bool Initialize(HMODULE hSelf);

    /// R12: страховка для процессов, куда DLL попала через глобальный WinEvent-хук и
    /// где WinEventProc ещё не вызывался (DllHost прогона 12: attach_gate + pin_acq,
    /// дальше тишина). Без этого у процесса нет ни GUI-потока, ни minimal watcher'а —
    /// после стопа он держит наши модули вечно. Вызывается из DllMain (attach).
    void EnsureAttachWatcher() noexcept;
    /// S3/S3b: асинхронный вариант для DllMain — без создания потока в DllMain
    /// (gate-событие + QueueUserWorkItem; fallback — стартер-поток S3); watcher
    /// стартует вне loader lock после SignalAttachWatcherGate в конце attach.
    void EnsureAttachWatcherDeferred() noexcept;
    /// S3b: DllMain сигналит gate-событие в конце attach (см. выше).
    void SignalAttachWatcherGate() noexcept;
    /// DIAG (NC latency): GetTickCount64() на входе DllMain PROCESS_ATTACH; 0 — не выставлялся.
    ULONGLONG DllMainTick() noexcept;
    /// DIAG (NC latency): GetTickCount64() на выходе DllMain PROCESS_ATTACH; 0 — attach
    /// не дошёл до конца (gate-отказ).
    ULONGLONG DllMainDoneTick() noexcept;
    /// DIAG-2: длительность gate-блока DllMain (deny-мьютекс + GateAllowsAttach).
    ULONGLONG DllMainGateMs() noexcept;
    /// DIAG-2: длительность EnsureAttachWatcher в DllMain.
    ULONGLONG DllMainWatcherMs() noexcept;
    bool RequestShutdown();
}
