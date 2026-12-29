#pragma once

// Внутренний интерфейс GlassCompat: общее состояние и функции, пересекающие TU.
// Определения глобалов и функций — GlassCompat.cpp (namespace GlassCompat::Detail),
// GlassCompatShutdown.cpp видит только объявления здесь.
#include <windows.h>
#include <atomic>
#include <cstdint>
#include <string>
#include <InjectionMode.h>
#include <InjectProcessMap.h>

namespace GlassCompat::Detail
{
    // --- Общее состояние ---
    extern HMODULE g_hCore;
    extern HMODULE g_hWndCompat;
    extern HMODULE g_hExplorer;
    extern HMODULE g_hTaskbar;
    extern HMODULE g_hUICompat;
    extern bool g_coreEngineReady;
    extern std::atomic<bool> g_taskbarEnsurePosted;
    extern std::atomic<bool> g_explorerEnsurePosted;
    extern std::atomic<bool> g_uiCompatEnsurePosted;
    extern std::atomic<ULONG> g_winEventCallbacksInFlight;
    extern std::atomic<bool> g_initDone;

    // --- Типы функций peer-DLL ---
    using WndCompatInitFn = BOOL(WINAPI*)(DWORD);
    using WndCompatBeginShutdownFn = void (WINAPI*)(void);
    using WndCompatWaitShutdownFn = void (WINAPI*)(void);
    using WndCompatIsShutdownCompleteFn = BOOL(WINAPI*)(void);

    using ExplorerCompatInitFn = bool (*)(HMODULE);
    using ExplorerCompatShutdownFn = void (*)();
    using TaskbarCompatInitFn = BOOL(WINAPI*)(HMODULE);
    using TaskbarCompatShutdownFn = BOOL(WINAPI*)();
    using TaskbarCompatIsShutdownCompleteFn = BOOL(WINAPI*)();
    using UICompatInitFn = BOOL(WINAPI*)(HMODULE);
    using UICompatShutdownFn = BOOL(WINAPI*)();
    using UICompatIsShutdownCompleteFn = BOOL(WINAPI*)();

    using GlassCoreOnThemePaintChangedFn = void (WINAPI*)(void);

    // Функция из WndCompat, вызываемая при каждом WinEvent из GlassCompat_WinEventProc
    using HandleWinEventFn = void(WINAPI*)(DWORD, HWND, LONG, LONG, DWORD, DWORD);
    extern std::atomic<HandleWinEventFn> g_pfnHandleWinEvent;
    extern std::atomic<HandleWinEventFn> g_pfnExplorerHandleWinEvent;
    extern std::atomic<HandleWinEventFn> g_pfnTaskbarHandleWinEvent;
    extern SRWLOCK g_wndCompatLock;

    // --- Функции ядра (GlassCompat.cpp), вызываемые из GlassCompatShutdown.cpp ---
    void CallGlassCoreShutdown(void (*pShutdown)()) noexcept;
    [[nodiscard]] ULONGLONG WakeWinEventCallbackThreads() noexcept;
    [[nodiscard]] bool TryDropIxdeResidualModule(HMODULE hModule, const char* exportName, ULONGLONG& comStateOut) noexcept;
    std::wstring GetProcessNameLower();
    [[nodiscard]] HMODULE FindModuleViaToolhelp(const wchar_t* moduleFileName, wchar_t* outPath, size_t outPathChars) noexcept;
    [[nodiscard]] HMODULE FindModuleViaToolhelp(const wchar_t* moduleFileName) noexcept;

    // --- Функции GlassCompatShutdown.cpp, вызываемые из ядра ---
    void ExecuteShutdown();

    // --- Состояние (LazyLoad/DoInitialize) ---
    extern HMODULE g_hSelf;
    extern DWORD g_guiThreadId;
    extern Shared::InjectionMode g_mode;
    extern std::atomic<bool> g_shutdownComplete;
    extern std::atomic<bool> g_shutdownStarted;

    // --- Функции ядра, вызываемые из GlassCompatLazyLoad.cpp ---
    [[nodiscard]] bool IsWin11OrNewerBuild() noexcept;
    std::wstring GetModuleDirectory(HMODULE hSelf);
    [[nodiscard]] std::wstring ResolvePeerDllPath(HMODULE hSelf, const wchar_t* fileName) noexcept;
    std::wstring GetProcessBaseName();
    [[nodiscard]] std::uint32_t CurrentModuleBits() noexcept;
    void InjectMapUpsert(Shared::InjectProcessMap::Kind kind, std::uint8_t path,
                         Shared::InjectProcessMap::State state, std::uint32_t moduleBits) noexcept;
    void RepublishDiagFlagsFromLoadedModules() noexcept;
    HMODULE LoadOptionalModule(const std::wstring& fullPath, const wchar_t* tag);
    void CallGlassCoreEnsureEngine(void (*pEnsure)()) noexcept;

    // --- Функции GlassCompatLazyLoad.cpp, вызываемые из ядра ---
    void DoInitialize(HMODULE hSelf);
    void TryLoadAndInitTaskbarCompat() noexcept;
    void EnsureTaskbarCompatLoadedImpl() noexcept;
    void TryLoadAndInitExplorerCompat() noexcept;
    void EnsureExplorerCompatLoadedImpl() noexcept;
    void TryLoadAndInitUICompat() noexcept;
    void EnsureUICompatLoadedImpl() noexcept;

    // --- Состояние (GuiThread/Watchers) ---
    extern std::atomic<bool> g_initialized;
    extern std::atomic<bool> g_remoteLoadLibraryPin;
    extern std::atomic<bool> g_softModulesUnloaded;
    extern HANDLE g_guiThreadHandle;
    extern HANDLE g_shutdownEvent;
    extern std::atomic<DWORD> s_lastHandledReloadGen;
    extern std::atomic<ULONGLONG> g_ewCheckMs;
    extern std::atomic<ULONGLONG> g_ewSlotMs;
    extern std::atomic<ULONGLONG> g_ewCreateMs;
    extern ULONGLONG g_bootEntryTickMs;
    extern ULONGLONG g_lastGuiCreateMs;
    extern ULONGLONG g_lastGuiLogMs;

    enum class HostLivenessReason : uint8_t
    {
        Alive = 0,
        PidMissing,
        OpenProcessFailed,
        ProcessSignaled,
        WaitFailed,
        ExitCodeReadFailed,
        ExitCodeNotActive,
        // Мьютекс GlassPlatform.HostAlive достался нам — хост его больше не держит.
        HostAliveReleased,
    };
    // --- Функции ядра, вызываемые из GuiThread/Watchers TU ---
    void ClearDiagFlagsInMap() noexcept;
    void ReloadAttachListFromRegistry() noexcept;
    void DrainBeforeFreeSelf() noexcept;
    [[nodiscard]] ULONGLONG WakeAllProcessThreadsWmNull() noexcept;
    [[nodiscard]] ULONGLONG PumpAllProcessWindowsSyncWmNull() noexcept;
    const wchar_t* HostLivenessReasonToString(HostLivenessReason reason) noexcept;
    bool CheckHostAlive(DWORD& cachedPid, HANDLE& hostProc, HostLivenessReason& reasonOut) noexcept;

    // --- Функции GlassCompatGuiThread.cpp ---
    void FreeSelfAndExitThread(HMODULE hSelfRef, ULONGLONG path) noexcept;
    void NotifyExplorerRootBackdropPolicyImpl(BOOL enabled) noexcept;
    void StartGuiThreadIfNeeded();

    // --- Функции GlassCompatWatchers.cpp ---
    void StartMinimalUnloadWatcher(ULONGLONG path) noexcept;
}
