#pragma once

// Внутренний интерфейс GlassCompat: общее состояние и функции, пересекающие TU.
// Определения глобалов и функций — GlassCompat.cpp (namespace GlassCompat::Detail),
// GlassCompatShutdown.cpp видит только объявления здесь.
#include <windows.h>
#include <atomic>
#include <cstdint>
#include <string>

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
}
