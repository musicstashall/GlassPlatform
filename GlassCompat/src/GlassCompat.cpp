#include "CompatPch.h"
#include "GlassCompat.h"
#include "GlassCompatInternal.h"
#include "GlassSync.h"
#include "PatchStore.h"
#include <windows.h>
#include <dwmapi.h>
#include <tlhelp32.h>
#pragma comment(lib, "dwmapi.lib")
#include <atomic>
#include <string>
#include <format>
#include <algorithm>
#include <thread>
#include <chrono>
#include <cstdio>
#include <cstdarg>
#include <cstdint>
#include <cstring>

#include <DebugLog.h>

#if defined(GLASS_ENABLE_LOGGING) && !defined(GLASS_LOG_SERVER)
#include <GlassLogClient.h>
#endif
#include <InjectionMode.h>
#include <ProcessBlockList.h>
#include <RootPolicyQuery.h>
#include <Helpers/ThemeHelper.h>
#include <Helpers/SystemHelper.h>
#include "AttachList.h"
#include "CoreWindowHostInject.h"
#include "HostPidHelper.h"
#include <GlassPlatformTask.h>
#include <GlassModulePath.h>
#include <InjectProcessMap.h>
#include <GlassMessages.h>
#include "CrashGuard.h"
#include "ShortLivedAgent.h"
#include <RootBackdropPolicy.h>
#include <GlassModuleRefCount.h>
#include <GlassControlKind.h>

// Определён в EXPORTS ниже; watcher polling (H54 WPM).
extern "C" __declspec(dllexport) volatile LONG GlassCompat_CwForceUnloadFlag;
extern "C" __declspec(dllexport) volatile DWORD GlassCompat_GuiThreadId;

// ---------------- Общее состояние GlassCompat::Detail (GlassCompatInternal.h) ----------------
// Определения вынесены из anonymous namespace: их используют другие TU.
// Видимость в этом TU — using-directive после блока.
namespace GlassCompat::Detail
{
    HMODULE g_hCore = nullptr; // GlassCore.dll
    // H64: после Load/Ensure — TRUE только если GlassCore_IsEngineReady.
    // false после SEH-abort: FreeLibrary Core с таймаутом (CRT hang после AV в ucrtbased).
    bool g_coreEngineReady = false;
    HMODULE g_hWndCompat = nullptr; // WndCompat.dll
    HMODULE g_hExplorer = nullptr; // ExplorerCompat.dll (lazy: FileExplorerShellRoot, Win11)
    HMODULE g_hTaskbar = nullptr; // TaskbarCompat.dll (lazy: Tray-attach, Win11)
    HMODULE g_hUICompat = nullptr; // UICompat.dll (lazy: CoreWindow host, Win11)
    // Идемпотентный PostThreadMessage(WM_GLASS_ENSURE_*) до завершения Load.
    std::atomic<bool> g_taskbarEnsurePosted{ false };
    std::atomic<bool> g_explorerEnsurePosted{ false };
    std::atomic<bool> g_uiCompatEnsurePosted{ false };
    std::atomic<ULONG> g_winEventCallbacksInFlight{ 0 };

    // Устанавливается после полного завершения DoInitialize (GlassCore + WndCompat + провайдеры).
    // GlassCompat_WinEventProc не делегирует события в WndCompat до этого момента —
    // иначе субкласс вешается на popup, но провайдеры GlassCore ещё не установлены
    // и MN_SIZEWINDOW / политика тултипов пропускает хуки → первый кадр без кастома.
    // Soft unload сбрасывает флаг; WinEvent постит WM_GLASS_MODULES_REINJECT для повторного DoInitialize.
    std::atomic<bool> g_initDone{ false };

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

    // Кэшированный адрес WndCompat_HandleWinEvent.
    // Читается многими потоками через shared SRWLOCK.
    // Обнуляется GlassGuiThread через exclusive SRWLOCK перед FreeLibrary(g_hWndCompat).
    std::atomic<HandleWinEventFn> g_pfnHandleWinEvent{ nullptr };

    // Кэш ExplorerCompat_HandleWinEvent (только explorer.exe).
    std::atomic<HandleWinEventFn> g_pfnExplorerHandleWinEvent{ nullptr };
    std::atomic<HandleWinEventFn> g_pfnTaskbarHandleWinEvent{ nullptr };

    // Защищает обращение к g_hWndCompat и g_pfnHandleWinEvent:
    //   shared  — в GlassCompat_WinEventProc (много потоков одновременно)
    //   exclusive — в ExecuteShutdown перед FreeLibrary(g_hWndCompat/g_hExplorer)
    // Также защищает g_hExplorer / g_pfnExplorerHandleWinEvent (гонка с WinEvent).
    SRWLOCK g_wndCompatLock = SRWLOCK_INIT;

    HMODULE g_hSelf = nullptr;
    DWORD  g_guiThreadId = 0;
    Shared::InjectionMode g_mode = Shared::InjectionMode::Full;
    std::atomic<bool> g_shutdownComplete{ false };
    // Единый предохранитель: ExecuteShutdown должен стартовать только один раз
    // даже если почти одновременно пришли StopEvent и HostLivenessLost.
    std::atomic<bool> g_shutdownStarted{ false };

    std::atomic<bool> g_initialized{ false };
    // CreateRemoteThread(LoadLibrary) даёт лишний pin; FreeSelf должен снять его отдельно.
    std::atomic<bool> g_remoteLoadLibraryPin{ false };
    std::atomic<bool> g_softModulesUnloaded{ false };
    HANDLE g_guiThreadHandle = nullptr;
    HANDLE g_shutdownEvent = nullptr;
    // Поколение последней обработанной перезагрузки настроек отрисовки (см. kReloadGenerationMappingName).
    std::atomic<DWORD> s_lastHandledReloadGen{ 0 };
}

using namespace GlassCompat::Detail;

namespace
{
    // ---------------- Глобальное состояние ----------------
#include <UnloadResult.h>

    std::atomic<bool> g_shutdownRequested{ false };

    constexpr size_t kWinEventCallbackTargetCapacity = 64;

    struct WinEventCallbackTarget final
    {
        std::atomic<DWORD> threadId{ 0 };
        std::atomic<HWND> hwnd{ nullptr };
    };

    WinEventCallbackTarget g_winEventCallbackTargets[kWinEventCallbackTargetCapacity]{};

    struct WinEventCallbackProbeGuard final
    {
        WinEventCallbackProbeGuard() noexcept
        {
            g_winEventCallbacksInFlight.fetch_add(1, std::memory_order_acq_rel);
        }

        ~WinEventCallbackProbeGuard()
        {
            g_winEventCallbacksInFlight.fetch_sub(1, std::memory_order_acq_rel);
        }
    };

    void RegisterWinEventCallbackTarget(HWND hwnd, DWORD threadId) noexcept
    {
        for (auto& target : g_winEventCallbackTargets)
        {
            DWORD current = target.threadId.load(std::memory_order_acquire);
            if (current == threadId)
            {
                if (hwnd)
                    target.hwnd.store(hwnd, std::memory_order_release);
                return;
            }
            if (current == 0 &&
                target.threadId.compare_exchange_strong(
                    current, threadId, std::memory_order_acq_rel, std::memory_order_acquire))
            {
                target.hwnd.store(hwnd, std::memory_order_release);
                return;
            }
        }
    }

    // IXDE делает LoadLibrary(TAP), не CoLoadLibrary — CoFreeUnusedLibraries не снимает pin.
    // Residual FreeLibrary безопасен только после Shutdown + objectCount==0 + shutdownDone
    // и только если модуль не держат его собственные потоки (бит 33, UICompat ModuleThread):
    // такой поток сам снимет свою ссылку через FreeLibraryAndExitThread, а принудительный
    // FreeLibrary выгрузил бы образ под ним (дамп SEH 26100, 01.11.2026).




    // ---------------- Типы функций из WndCompat / ExplorerCompat ----------------



    // ---------------- InjectionMode ----------------


    // Вперёд-объявление (определение после GetProcessNameLower)
    static Shared::InjectionMode ReadModeFromRegistry();

    // ---------------- Утилиты ----------------

    static Shared::InjectionMode ReadModeFromRegistry()
    {
        static GlassOnce s_initFlag;
        const ULONGLONG tInit0 = GetTickCount64();
        std::wstring processName = GetProcessNameLower();

        // C1: mode уже разрешён (hint / полный путь / Reload) — реестр не трогаем.
        const int cachedMode = g_cachedMode.load(std::memory_order_acquire);
        if (cachedMode >= 0)
        {
            DebugLog(L"[GlassCompat][Core] ReadModeFromRegistry: process=%s mode=%u initMs=0 cached=1",
                processName.c_str(), static_cast<DWORD>(cachedMode));
            return static_cast<Shared::InjectionMode>(cachedMode);
        }

        // S6: чтение реестра (RegEnum в AppContainer — сотни мс) пропускается
        // ТОЛЬКО если hint совпал со встроенным дефолтом этого exe: результат
        // побитово тот же, что дал бы полный путь. Иначе — штатный путь ниже.
        const int hint = g_bootstrapModeHint.exchange(-1, std::memory_order_acq_rel);
        if (hint >= 0 && hint <= 2)
        {
            const Shared::InjectionMode hintMode = static_cast<Shared::InjectionMode>(hint);
            if (hintMode == AttachList::BuiltinDefaultMode(processName))
            {
                g_cachedMode.store(hint, std::memory_order_release);
                DebugLog(L"[GlassCompat][Core] ReadModeFromRegistry: process=%s mode=%u initMs=0 hint=1",
                    processName.c_str(), static_cast<DWORD>(hintMode));
                return hintMode;
            }
        }

        GlassCallOnce(s_initFlag, []() { AttachList::Initialize(); });
        Shared::InjectionMode mode = AttachList::GetProcessMode(processName);
        g_cachedMode.store(static_cast<int>(mode), std::memory_order_release);

        DebugLog(L"[GlassCompat][Core] ReadModeFromRegistry: process=%s mode=%u initMs=%llu hint=%d",
            processName.c_str(), static_cast<DWORD>(mode),
            static_cast<unsigned long long>(GetTickCount64() - tInit0), hint);

        return mode;
    }

    bool FileExists(const std::wstring& path)
    {
        DWORD attr = GetFileAttributesW(path.c_str());
        return (attr != INVALID_FILE_ATTRIBUTES) && !(attr & FILE_ATTRIBUTE_DIRECTORY);
    }

    [[nodiscard]] ULONGLONG GlassToolhelpBits() noexcept
    {
        ULONGLONG bits = 0;
        if (FindModuleViaToolhelp(L"GlassCompat.dll"))
            bits |= 1;
        if (FindModuleViaToolhelp(L"GlassCore.dll"))
            bits |= 2;
        if (FindModuleViaToolhelp(L"WndCompat.dll"))
            bits |= 4;
        if (FindModuleViaToolhelp(L"ExplorerCompat.dll"))
            bits |= 8;
        return bits;
    }

    // ---------------- Ядро shutdown — вынесено в GlassCompatShutdown.cpp ----------------
    // (см. GlassCompatInternal.h; ExecuteShutdown — GlassCompat::Detail::ExecuteShutdown)

    // ---------------- TaskbarCompat / ExplorerCompat: lazy load — вынесено в GlassCompatLazyLoad.cpp ----------------

    // ---------------- GUI‑поток GlassCompat — вынесено в GlassCompatGuiThread.cpp / GlassCompatWatchers.cpp ----------------

} // anonymous namespace

// ---------------- Определения функций GlassCompat::Detail (GlassCompatInternal.h) ----------------
// Тела переехали сюда из anonymous namespace без изменений; вызывающие TU
// (GlassCompatShutdown.cpp) видят их через заголовок.
namespace GlassCompat::Detail
{
    [[nodiscard]] ULONGLONG WakeWinEventCallbackThreads() noexcept
    {
        ULONG targetCount = 0;
        ULONG wakeCount = 0;
        const DWORD pid = GetCurrentProcessId();

        for (const auto& target : g_winEventCallbackTargets)
        {
            const DWORD threadId = target.threadId.load(std::memory_order_acquire);
            if (!threadId)
                continue;

            ++targetCount;
            bool woke = false;
            const HWND hwnd = target.hwnd.load(std::memory_order_acquire);
            if (hwnd)
            {
                DWORD windowPid = 0;
                const DWORD windowTid = GetWindowThreadProcessId(hwnd, &windowPid);
                if (windowPid == pid && windowTid == threadId)
                    woke = PostMessageW(hwnd, WM_NULL, 0, 0) != FALSE;
            }
            if (!woke)
                woke = PostThreadMessageW(threadId, WM_NULL, 0, 0) != FALSE;
            if (woke)
                ++wakeCount;
        }

        return
            (static_cast<ULONGLONG>(targetCount) << 32) |
            static_cast<ULONGLONG>(wakeCount);
    }

    // H72: deferred FreeLibrary после Unhook обрабатывается потоками процесса (часто UI),
    // не обязательно GlassGuiThread. SleepEx только на GUI-потоке → FreeSelf при OS-pin
    // (ollama/conhost/igfxEM/NhNotif). HWND_BROADCAST с хоста не будит потоки без HWND.
    // Без DispatchMessage (H68/H69 explorer).
    [[nodiscard]] bool TryDropIxdeResidualModule(
        HMODULE hModule,
        const char* exportName,
        ULONGLONG& comStateOut) noexcept
    {
        comStateOut = 0xFFFFFFFFFFFFFFFFULL;
        if (!hModule || !exportName)
            return false;

        // Своя ссылка на время опроса: модуль мог быть выгружен последним потоком
        // между GetModuleHandle и вызовом экспорта.
        HMODULE pinned = nullptr;
        if (!GetModuleHandleExW(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
                reinterpret_cast<LPCWSTR>(hModule),
                &pinned)
            || pinned != hModule)
        {
            if (pinned)
                FreeLibrary(pinned);
            return false;
        }

        auto pDbg = reinterpret_cast<unsigned long long(WINAPI*)()>(
            GetProcAddress(hModule, exportName));
        if (!pDbg)
        {
            FreeLibrary(pinned);
            return false;
        }

        comStateOut = pDbg();
        const unsigned long long objectCount = comStateOut & 0xFFFFULL;
        const unsigned long long serverLocks = (comStateOut >> 16) & 0xFFFFULL;
        const bool shutdownDone = ((comStateOut >> 32) & 1ULL) != 0;
        const bool moduleThreadsAlive = ((comStateOut >> 33) & 1ULL) != 0;
        FreeLibrary(pinned);
        if (!shutdownDone || objectCount != 0 || serverLocks != 0 || moduleThreadsAlive)
            return false;
        return FreeLibrary(hModule) != FALSE;
    }

    /// Lowercase basename — только для AttachList / BlockList / сравнений политик.
    std::wstring GetProcessNameLower()
    {
        std::wstring name = GetProcessBaseName();
        if (name.empty())
            return {};

        std::transform(name.begin(), name.end(), name.begin(),
            [](wchar_t c) { return static_cast<wchar_t>(towlower(c)); });

        return name;
    }

    void CallGlassCoreShutdown(void (*pShutdown)()) noexcept
    {
        if (!pShutdown)
            return;

        __try
        {
            pShutdown();
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            DebugLog(
                L"[GlassCompat][Core] GlassCore_Shutdown SEH code=0x%08X — continue unload",
                GetExceptionCode());
        }
    }

    // H63: тяжёлый init вне DllMain — после успешного LoadLibrary.
    [[nodiscard]] HMODULE FindModuleViaToolhelp(
        const wchar_t* moduleFileName,
        wchar_t* outPath,
        size_t outPathChars) noexcept
    {
        if (!moduleFileName || !*moduleFileName)
            return nullptr;

        HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, GetCurrentProcessId());
        if (snap == INVALID_HANDLE_VALUE)
            return nullptr;

        MODULEENTRY32W me{};
        me.dwSize = sizeof(me);
        HMODULE found = nullptr;
        if (Module32FirstW(snap, &me))
        {
            do
            {
                if (_wcsicmp(me.szModule, moduleFileName) == 0)
                {
                    found = me.hModule;
                    if (outPath && outPathChars > 0)
                        wcsncpy_s(outPath, outPathChars, me.szExePath, _TRUNCATE);
                    break;
                }
            } while (Module32NextW(snap, &me));
        }
        CloseHandle(snap);
        return found;
    }

    [[nodiscard]] HMODULE FindModuleViaToolhelp(const wchar_t* moduleFileName) noexcept
    {
        return FindModuleViaToolhelp(moduleFileName, nullptr, 0);
    }

    [[nodiscard]] bool IsWin11OrNewerBuild() noexcept
    {
        return Shared::SystemHelper::g_buildNumber >= 22000;
    }

    std::wstring GetModuleDirectory(HMODULE hSelf)
    {
        wchar_t path[MAX_PATH]{};
        if (!GetModuleFileNameW(hSelf, path, MAX_PATH))
            return {};

        std::wstring full = path;
        auto pos = full.find_last_of(L"\\/");
        if (pos != std::wstring::npos)
            full.resize(pos + 1);

        return full;
    }

    [[nodiscard]] std::wstring ResolvePeerDllPath(HMODULE hSelf, const wchar_t* fileName) noexcept
    {
        return GlassShared::GlassModulePath::ResolveGlassModulePathNextToModule(hSelf, fileName);
    }

    /// Basename для InjectMap UI — без смены регистра (как Toolhelp после stop).
    std::wstring GetProcessBaseName()
    {
        wchar_t path[MAX_PATH]{};
        if (!GetModuleFileNameW(nullptr, path, MAX_PATH))
            return {};

        std::wstring full = path;
        auto pos = full.find_last_of(L"\\/");
        return (pos != std::wstring::npos) ? full.substr(pos + 1) : full;
    }

    [[nodiscard]] std::uint32_t CurrentModuleBits() noexcept
    {
        using namespace Shared::InjectProcessMap;
        std::uint32_t bits = ModuleCompat;
        if (g_hCore)
            bits |= ModuleCore;
        if (g_hWndCompat)
            bits |= ModuleWnd;
        if (g_hExplorer)
            bits |= ModuleExplorer;
        if (g_hTaskbar)
            bits |= ModuleTaskbar;
        if (g_hUICompat)
            bits |= ModuleUICompat;
        return bits;
    }

    void InjectMapUpsert(
        Shared::InjectProcessMap::Kind kind,
        std::uint8_t path,
        Shared::InjectProcessMap::State state,
        std::uint32_t moduleBits) noexcept
    {
        const std::wstring exe = GetProcessBaseName();
        (void)Shared::InjectProcessMap::TryUpsert(
            GetCurrentProcessId(),
            kind,
            path,
            state,
            moduleBits,
            exe.c_str());
    }

    /// Диаг-флаги пишутся из Core/Explorer Startup до финального Upsert — без слота теряются (H3).
    void RepublishDiagFlagsFromLoadedModules() noexcept
    {
        const DWORD pid = GetCurrentProcessId();
        if (g_hCore)
        {
            (void)Shared::InjectProcessMap::TrySetDiagFlag(
                pid, Shared::InjectProcessMap::DiagHooks, true);
            (void)Shared::InjectProcessMap::TrySetDiagFlag(
                pid, Shared::InjectProcessMap::DiagPaintDispatcher, true);
            (void)Shared::InjectProcessMap::TrySetDiagFlag(
                pid, Shared::InjectProcessMap::DiagModuleHandler, true);
        }
        if (g_hExplorer)
        {
            (void)Shared::InjectProcessMap::TrySetDiagFlag(
                pid, Shared::InjectProcessMap::DiagExplorer, true);
        }
        if (g_hTaskbar)
        {
            (void)Shared::InjectProcessMap::TrySetDiagFlag(
                pid, Shared::InjectProcessMap::DiagTaskbar, true);

            using GetTaskbarVisualTreeDiagStateFn = DWORD(WINAPI*)();
            const auto getVisualTreeState = reinterpret_cast<GetTaskbarVisualTreeDiagStateFn>(
                GetProcAddress(g_hTaskbar, "TaskbarCompat_GetXamlVisualTreeDiagState"));
            const DWORD visualTreeState = getVisualTreeState ? getVisualTreeState() : 0;
            // 3=exhausted: оба бита false (Inactive + warning-точка в GlassSettings) —
            // намеренно НЕ lifecycle, иначе вечный «Starting» в матрице подсистем.
            (void)Shared::InjectProcessMap::TrySetDiagFlag(
                pid,
                Shared::InjectProcessMap::DiagTaskbarVisualTree,
                visualTreeState == 2);
            (void)Shared::InjectProcessMap::TrySetDiagLifecycle(
                pid,
                Shared::InjectProcessMap::DiagLifecycleTaskbarVisualTree,
                visualTreeState == 1);

            using GetIconEffectsDiagStateFn = DWORD(WINAPI*)();
            const auto getIconEffectsState = reinterpret_cast<GetIconEffectsDiagStateFn>(
                GetProcAddress(g_hTaskbar, "TaskbarCompat_GetIconEffectsDiagState"));
            const DWORD iconEffectsState = getIconEffectsState ? getIconEffectsState() : 0;
            (void)Shared::InjectProcessMap::TrySetDiagFlag(
                pid,
                Shared::InjectProcessMap::DiagTaskbarIconEffects,
                iconEffectsState == 2);
            (void)Shared::InjectProcessMap::TrySetDiagLifecycle(
                pid,
                Shared::InjectProcessMap::DiagLifecycleTaskbarIconEffects,
                iconEffectsState == 1);
        }
        if (g_hUICompat)
        {
            (void)Shared::InjectProcessMap::TrySetDiagFlag(
                pid, Shared::InjectProcessMap::DiagUICompat, true);
        }
        if (GlassCompat::IsProcessCrashGuardInstalled())
        {
            (void)Shared::InjectProcessMap::TrySetDiagFlag(
                pid, Shared::InjectProcessMap::DiagCrashGuard, true);
        }
        // WinEventProc: колбэк GlassCompat_WinEventProc (host SetWinEventHook → INCONTEXT).
        (void)Shared::InjectProcessMap::TrySetDiagFlag(
            pid, Shared::InjectProcessMap::DiagWinEventProc, true);
        // Loader: модули загружены (Running → зелёный).
        if (g_hCore || g_hWndCompat || g_hSelf)
        {
            (void)Shared::InjectProcessMap::TrySetDiagFlag(
                pid, Shared::InjectProcessMap::DiagLoader, true);
        }
    }

    HMODULE LoadOptionalModule(const std::wstring& fullPath, const wchar_t* tag)
    {
        if (!FileExists(fullPath))
        {
            DebugLog(std::format(
                L"[GlassCompat][Core] {}: file not found: {}",
                tag, fullPath
            ).c_str());
            return nullptr;
        }

        DebugLog(std::format(
            L"[GlassCompat][Core] {}: LoadLibrary: {}",
            tag, fullPath
        ).c_str());

        HMODULE h = LoadLibraryW(fullPath.c_str());
        if (!h)
        {
            DebugLog(std::format(
                L"[GlassCompat][Core] {}: LoadLibrary FAILED (err={}): {}",
                tag, GetLastError(), fullPath
            ).c_str());
            return nullptr;
        }

        DebugLog(std::format(
            L"[GlassCompat][Core] {}: loaded at 0x{:X}",
            tag, reinterpret_cast<uintptr_t>(h)
        ).c_str());

        return h;
    }

    // Отдельная функция: __try нельзя в ExecuteShutdown/DoInitialize (C++ unwind).
    // H54: AV/сбой внутри GlassCore_Shutdown не должен сорвать FreeLibrary/FreeSelf Compat.
    void CallGlassCoreEnsureEngine(void (*pEnsure)()) noexcept
    {
        if (!pEnsure)
            return;

        __try
        {
            pEnsure();
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            DebugLog(
                L"[GlassCompat][Core] GlassCore_HostUiEnsureEngine SEH code=0x%08X — keep owned g_hCore",
                GetExceptionCode());
        }
    }

    [[nodiscard]] ULONGLONG WakeAllProcessThreadsWmNull() noexcept
    {
        ULONG seen = 0;
        ULONG posted = 0;
        const DWORD pid = GetCurrentProcessId();
        const HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
        if (snap == INVALID_HANDLE_VALUE)
            return 0;

        THREADENTRY32 te{};
        te.dwSize = sizeof(te);
        if (Thread32First(snap, &te))
        {
            do
            {
                if (te.th32OwnerProcessID != pid)
                    continue;
                ++seen;
                if (PostThreadMessageW(te.th32ThreadID, WM_NULL, 0, 0))
                    ++posted;
            } while (Thread32Next(snap, &te));
        }
        CloseHandle(snap);
        return (static_cast<ULONGLONG>(seen) << 32) | static_cast<ULONGLONG>(posted);
    }

    struct SyncNullPumpCtx final
    {
        DWORD pid;
        ULONG windows;
        ULONG sentOk;
    };

    BOOL CALLBACK PumpWindowSyncNullProc(HWND hwnd, LPARAM lp) noexcept
    {
        auto* ctx = reinterpret_cast<SyncNullPumpCtx*>(lp);
        DWORD wndPid = 0;
        (void)GetWindowThreadProcessId(hwnd, &wndPid);
        if (wndPid != ctx->pid)
            return TRUE;

        ++ctx->windows;
        DWORD_PTR result = 0;
        if (SendMessageTimeoutW(
                hwnd,
                WM_NULL,
                0,
                0,
                SMTO_ABORTIFHUNG | SMTO_BLOCK,
                200,
                &result) != 0)
        {
            ++ctx->sentOk;
        }
        return TRUE;
    }

    // path=2 Adobe: deferred Unhook снимает WinEvent только когда UI-поток реально
    // обработал user callback (дамп c80cbb: __ClientCallWinEventProc после FLAET).
    [[nodiscard]] ULONGLONG PumpAllProcessWindowsSyncWmNull() noexcept
    {
        SyncNullPumpCtx ctx{ GetCurrentProcessId(), 0, 0 };
        (void)EnumWindows(PumpWindowSyncNullProc, reinterpret_cast<LPARAM>(&ctx));
        return
            (static_cast<ULONGLONG>(ctx.windows) << 32) |
            static_cast<ULONGLONG>(ctx.sentOk);
    }

    // H72 + path=2: inFlight==0 не значит «безопасно FLAET» — deferred Unhook/user
    // callback (KiUserCallbackDispatcher / __ClientCallWinEventProc) может прийти позже.
    void DrainBeforeFreeSelf() noexcept
    {
        constexpr int kMinRounds = 8;
        constexpr int kMaxRounds = 24;
        for (int i = 0; i < kMaxRounds; ++i)
        {
            (void)WakeAllProcessThreadsWmNull();
            (void)WakeWinEventCallbackThreads();
            (void)PumpAllProcessWindowsSyncWmNull();
            SleepEx(50, TRUE);
            if (i + 1 >= kMinRounds
                && g_winEventCallbacksInFlight.load(std::memory_order_acquire) == 0)
            {
                break;
            }
        }
    }

    void ClearDiagFlagsInMap() noexcept
    {
        const DWORD pid = GetCurrentProcessId();
        (void)Shared::InjectProcessMap::TrySetDiagFlag(
            pid, Shared::InjectProcessMap::DiagHooks, false);
        (void)Shared::InjectProcessMap::TrySetDiagFlag(
            pid, Shared::InjectProcessMap::DiagPaintDispatcher, false);
        (void)Shared::InjectProcessMap::TrySetDiagFlag(
            pid, Shared::InjectProcessMap::DiagModuleHandler, false);
        (void)Shared::InjectProcessMap::TrySetDiagFlag(
            pid, Shared::InjectProcessMap::DiagExplorer, false);
        (void)Shared::InjectProcessMap::TrySetDiagFlag(
            pid, Shared::InjectProcessMap::DiagTaskbar, false);
        (void)Shared::InjectProcessMap::TrySetDiagFlag(
            pid, Shared::InjectProcessMap::DiagTaskbarVisualTree, false);
        (void)Shared::InjectProcessMap::TrySetDiagLifecycle(
            pid, Shared::InjectProcessMap::DiagLifecycleTaskbarVisualTree, false);
        (void)Shared::InjectProcessMap::TrySetDiagFlag(
            pid, Shared::InjectProcessMap::DiagTaskbarIconEffects, false);
        (void)Shared::InjectProcessMap::TrySetDiagLifecycle(
            pid, Shared::InjectProcessMap::DiagLifecycleTaskbarIconEffects, false);
        (void)Shared::InjectProcessMap::TrySetDiagFlag(
            pid, Shared::InjectProcessMap::DiagUICompat, false);
        (void)Shared::InjectProcessMap::TrySetDiagFlag(
            pid, Shared::InjectProcessMap::DiagWinEventProc, false);
        (void)Shared::InjectProcessMap::TrySetDiagFlag(
            pid, Shared::InjectProcessMap::DiagCrashGuard, false);
        (void)Shared::InjectProcessMap::TrySetDiagFlag(
            pid, Shared::InjectProcessMap::DiagLoader, false);
    }

    // S6: mode-hint хоста через параметр bootstrap-потока (param = mode+1;
    // 0/nullptr = hint нет). Пишет GlassCompat_RemoteBootstrap, потребляет
    // первый ReadModeFromRegistry (exchange в -1 — одноразово).
    std::atomic<int> g_bootstrapModeHint{-1};
    // C1: resolved mode ЭТОГО процесса (hint или полный путь); Reload обновляет.
    // Повторный ReadModeFromRegistry не платит второй RegEnum.
    std::atomic<int> g_cachedMode{-1};

    // Читает режим из реестра (AttachList), используя имя текущего exe.
    // Заменяет старый ReadModeForPid, который зависел от GlassPlatform.
    void ReloadAttachListFromRegistry() noexcept
    {
        AttachList::Initialize();
        ProcessBlockList::Reload();

        const std::wstring processName = GetProcessNameLower();
        const Shared::InjectionMode oldMode = g_mode;
        const Shared::InjectionMode newMode = AttachList::GetProcessMode(processName);
        g_cachedMode.store(static_cast<int>(newMode), std::memory_order_release); // C1

        DebugLog(DBG_IMPORTANT,
            L"[GlassCompat][AttachList] Reload: process=%s oldMode=%u newMode=%u",
            processName.c_str(),
            static_cast<DWORD>(oldMode),
            static_cast<DWORD>(newMode));

        if (oldMode == newMode)
            return;

        const bool wasFull = (oldMode == Shared::InjectionMode::Full);
        const bool isFull = (newMode == Shared::InjectionMode::Full);

        const HMODULE hCore = GetModuleHandleW(L"GlassCore.dll");
        const HMODULE hWnd = GetModuleHandleW(L"WndCompat.dll");

        using CoreSetModeFn = void(WINAPI*)(DWORD);
        using WndSetModeFn = void(WINAPI*)(DWORD) noexcept;
        using ApplyVisualsFn = void(WINAPI*)(DWORD, DWORD) noexcept;

        const auto pCoreSetMode = hCore
            ? reinterpret_cast<CoreSetModeFn>(GetProcAddress(hCore, "GlassCore_SetInjectionMode"))
            : nullptr;
        const auto pWndSetMode = hWnd
            ? reinterpret_cast<WndSetModeFn>(GetProcAddress(hWnd, "WndCompat_SetInjectionMode"))
            : nullptr;
        const auto pApplyVisuals = hWnd
            ? reinterpret_cast<ApplyVisualsFn>(
                  GetProcAddress(hWnd, "WndCompat_ApplyInjectionModeVisuals"))
            : nullptr;

        g_mode = newMode;

        // Сначала mode, затем единый visual sweep (Full-gate локально в Core/Wnd).
        if (pCoreSetMode)
            pCoreSetMode(static_cast<DWORD>(newMode));
        if (pWndSetMode)
            pWndSetMode(static_cast<DWORD>(newMode));

        if (pApplyVisuals && (wasFull != isFull))
            pApplyVisuals(static_cast<DWORD>(oldMode), static_cast<DWORD>(newMode));
    }

    const wchar_t* HostLivenessReasonToString(HostLivenessReason reason) noexcept
    {
        switch (reason)
        {
        case HostLivenessReason::Alive: return L"Alive";
        case HostLivenessReason::PidMissing: return L"PidMissing";
        case HostLivenessReason::OpenProcessFailed: return L"OpenProcessFailed";
        case HostLivenessReason::ProcessSignaled: return L"ProcessSignaled";
        case HostLivenessReason::WaitFailed: return L"WaitFailed";
        case HostLivenessReason::ExitCodeReadFailed: return L"ExitCodeReadFailed";
        case HostLivenessReason::ExitCodeNotActive: return L"ExitCodeNotActive";
        case HostLivenessReason::HostAliveReleased: return L"HostAliveReleased";
        default: return L"Unknown";
        }
    }

    // Проверка живости хоста для инжектированного процесса.
    // Возвращает true, если хост гарантированно жив; false — если считаем, что хост умер.
    bool CheckHostAlive(
        DWORD& cachedPid,
        HANDLE& hostProc,
        HostLivenessReason& reasonOut) noexcept
    {
        reasonOut = HostLivenessReason::Alive;

        const DWORD pid = ReadHostPid();
        if (pid == 0)
        {
            reasonOut = HostLivenessReason::PidMissing;
            return false;
        }

        if (pid != cachedPid || !hostProc)
        {
            if (pid != cachedPid)
            {
                DebugLog(DBG_IMPORTANT,
                    L"[GlassCompat][HostWatch] pid changed: old=%lu new=%lu",
                    static_cast<unsigned long>(cachedPid),
                    static_cast<unsigned long>(pid));
            }

            if (hostProc)
            {
                CloseHandle(hostProc);
                hostProc = nullptr;
            }
            hostProc = OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
            cachedPid = pid;
            if (!hostProc)
            {
                reasonOut = HostLivenessReason::OpenProcessFailed;
                return false;
            }
        }

        const DWORD wait = WaitForSingleObject(hostProc, 0);
        if (wait == WAIT_OBJECT_0)
        {
            reasonOut = HostLivenessReason::ProcessSignaled;
            return false;
        }
        if (wait == WAIT_FAILED)
        {
            reasonOut = HostLivenessReason::WaitFailed;
            return false;
        }

        DWORD exitCode = 0;
        if (!GetExitCodeProcess(hostProc, &exitCode))
        {
            reasonOut = HostLivenessReason::ExitCodeReadFailed;
            return false;
        }
        if (exitCode != STILL_ACTIVE)
        {
            reasonOut = HostLivenessReason::ExitCodeNotActive;
            return false;
        }

        return true;
    }

}

// ---------------- Публичный namespace ----------------

namespace GlassCompat
{
    bool Initialize(HMODULE hSelf)
    {
        bool expected = false;
        if (!g_initialized.compare_exchange_strong(expected, true))
        {
            ProcessBlockList::InitializeBuiltinOnly(); // B1: без реестра до первого Reload
            const bool blocked = ProcessBlockList::IsBlocked(GetProcessNameLower());
            if (blocked)
                return false;
            // Уже пытались: Forbidden держит g_initialized=true без GUI (без retry-спама).
            return g_mode != Shared::InjectionMode::Forbidden;
        }

        g_hSelf = hSelf ? hSelf : GetModuleHandleW(L"GlassCompat.dll");
        const ULONGLONG tPre0 = GetTickCount64();
        const ULONGLONG tReg0 = GetTickCount64();
        g_mode = ReadModeFromRegistry();
        const ULONGLONG regMs = GetTickCount64() - tReg0;
        const ULONGLONG tBlock0 = GetTickCount64();

        // R12: видно, доходил ли процесс до Initialize. В прогоне 12 DllHost 32120 имел
        // attach_gate + pin_acq и дальше тишину — ни лога о причине, ни watcher'а.

        ProcessBlockList::InitializeBuiltinOnly(); // B1: без реестра до первого Reload
        if (ProcessBlockList::IsBlocked(GetProcessNameLower()))
        {
            DebugLog(
                DBG_IMPORTANT,
                L"[GlassCompat][Core] Initialize: process BLOCKLISTED — minimal watcher only");
            StartMinimalUnloadWatcher(2);
            return false;
        }

        if (g_mode == Shared::InjectionMode::Forbidden)
        {
            DebugLog(L"[GlassCompat][Core] Initialize: process FORBIDDEN — lifetime watcher only");
            // Не сбрасываем g_initialized: иначе каждый WinEvent снова читает AttachList
            // (Taskmgr: 7000+ mode resolved за сессию) и так и не получает unload-watcher.
            StartMinimalUnloadWatcher(3);
            return false;
        }

        const ULONGLONG blockMs = GetTickCount64() - tBlock0;
        const ULONGLONG tBeginLog0 = GetTickCount64();
        DebugLog(std::format(
            L"[GlassCompat][Core] Initialize: BEGIN (hSelf=0x{:X})",
            reinterpret_cast<uintptr_t>(g_hSelf)
        ).c_str());
        const ULONGLONG beginLogMs = GetTickCount64() - tBeginLog0;

        const ULONGLONG preMs = GetTickCount64() - tPre0;

        // Normal path=1: UEF/VEH только здесь. BlockList не вызывает Initialize.
        const ULONGLONG tGuard0 = GetTickCount64();
        GlassCompat::InstallProcessCrashGuard();
        const ULONGLONG guardMs = GetTickCount64() - tGuard0;

        const ULONGLONG tGui0 = GetTickCount64();
        StartGuiThreadIfNeeded();
        const ULONGLONG guiMs = GetTickCount64() - tGui0;

        const ULONGLONG dllEntry = GlassCompat::DllMainTick();
        const ULONGLONG dllDone = GlassCompat::DllMainDoneTick();
        const ULONGLONG tEnd = GetTickCount64();
        const bool fromBoot = g_bootEntryTickMs != 0;
        // D3r: читаем атомики заранее — вложенный .load() в аргументах static_cast роняет парсер MSVC (C2143).
        const ULONGLONG ewCheckMsEnd = g_ewCheckMs.load();
        const ULONGLONG ewSlotMsEnd = g_ewSlotMs.load();
        const ULONGLONG ewCreateMsEnd = g_ewCreateMs.load();
        DebugLog(L"[GlassCompat][Core] Initialize: END dllmainTick=%llu dllmainMs=%llu gateMs=%llu watcherMs=%llu regMs=%llu blockMs=%llu beginLogMs=%llu preMs=%llu guardMs=%llu guiMs=%llu guiCreateMs=%llu guiLogMs=%llu boot=%d bootMs=%llu ewCheckMs=%llu ewSlotMs=%llu ewCreateMs=%llu",
            static_cast<unsigned long long>(dllEntry),
            static_cast<unsigned long long>(dllDone >= dllEntry ? dllDone - dllEntry : 0),
            static_cast<unsigned long long>(GlassCompat::DllMainGateMs()),
            static_cast<unsigned long long>(GlassCompat::DllMainWatcherMs()),
            static_cast<unsigned long long>(regMs),
            static_cast<unsigned long long>(blockMs),
            static_cast<unsigned long long>(beginLogMs),
            static_cast<unsigned long long>(preMs),
            static_cast<unsigned long long>(guardMs),
            static_cast<unsigned long long>(guiMs),
            static_cast<unsigned long long>(g_lastGuiCreateMs),
            static_cast<unsigned long long>(g_lastGuiLogMs),
            fromBoot ? 1 : 0,
            static_cast<unsigned long long>(fromBoot ? tEnd - g_bootEntryTickMs : 0),
            static_cast<unsigned long long>(ewCheckMsEnd),
            static_cast<unsigned long long>(ewSlotMsEnd),
            static_cast<unsigned long long>(ewCreateMsEnd));
        return true;
    }

    // EnsureAttachWatcher/стартер вынесены в GlassCompatWatchers.cpp.
    bool RequestShutdown()
    {
        // H-R2/HR3: флаг + WM_QUIT до любого лога (CreateFile в AC блокировал thrExit:259).
        InterlockedExchange(&GlassCompat_CwForceUnloadFlag, 1);
        if (g_guiThreadId != 0)
            (void)PostThreadMessageW(g_guiThreadId, WM_QUIT, 0, 0);

        bool expected = false;
        if (!g_shutdownRequested.compare_exchange_strong(expected, true))
        {
            return true;
        }

        return true;
    }
}

// ---------------- EXPORTS ----------------

// H54: SEH не будит Wait на Stop/CwForce named events (лог: force:true, нет stop_seen).
// Хост пишет 1 через WriteProcessMemory — watcher polling, без CreateRemoteThread.
extern "C" __declspec(dllexport) volatile LONG GlassCompat_CwForceUnloadFlag = 0;
extern "C" __declspec(dllexport) volatile DWORD GlassCompat_GuiThreadId = 0;

extern "C"
__declspec(dllexport) BOOL WINAPI GlassCompat_Initialize(HMODULE hModule)
{
    GlassCompat::Initialize(hModule);
    return TRUE;
}

extern "C"
__declspec(dllexport) DWORD WINAPI GlassCompat_RemoteBootstrap(LPVOID param)
{
    g_bootEntryTickMs = GetTickCount64();
    g_remoteLoadLibraryPin.store(true, std::memory_order_release);
    // S6: hint режима от хоста (param = mode+1; nullptr/0 = нет hint — полный путь).
    if (param != nullptr)
    {
        const int hintMode = static_cast<int>(reinterpret_cast<ULONG_PTR>(param)) - 1;
        if (hintMode >= 0 && hintMode <= 2)
            g_bootstrapModeHint.store(hintMode, std::memory_order_release);
    }

    HMODULE hSelf = nullptr;
    GetModuleHandleExW(
        GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
        reinterpret_cast<LPCWSTR>(&GlassCompat_RemoteBootstrap),
        &hSelf);

    const bool ok = GlassCompat::Initialize(hSelf);
    const DWORD exitCode = !ok ? 0u : (g_guiThreadId != 0 ? g_guiThreadId : 1u);

    // 1 = init принят (GUI/watcher стартовал или уже был).
    // H54: хост кэширует GUI tid из exit code (AppContainer mapping Local\ ему не виден).
    return exitCode;
}

extern "C"
__declspec(dllexport) DWORD WINAPI GlassCompat_RemoteCoreWindowShow(LPVOID hwndAsPtr)
{
    const HWND hWnd = reinterpret_cast<HWND>(hwndAsPtr);

    if (!hWnd || !IsWindow(hWnd))
        return 0;

    if (!Shared::RootBackdropPolicy::IsCoreWindowHostProcess())
        return 0;

    // HR8: не вызывать Initialize с CRT — гонка с DoInitialize (лог @82458).
    // Только Post; если GUI ещё нет — хост повторит через post_gui после bootstrap.
    const DWORD tid = g_guiThreadId;
    if (tid == 0)
    {
        return 2;
    }

    if (!PostThreadMessageW(
            tid,
            GlassCompatMsg::WM_GLASS_COREWINDOW_REMOTE_SHOW,
            reinterpret_cast<WPARAM>(hWnd),
            0))
    {
        return 3;
    }

    return 1;
}

extern "C"
__declspec(dllexport) BOOL WINAPI GlassCompat_RequestShutdown(HMODULE hSelf)
{
    GlassCompat::RequestShutdown();
    return TRUE;
}

extern "C"
__declspec(dllexport) BOOL WINAPI GlassCompat_ReloadAttachList() noexcept
{
    ReloadAttachListFromRegistry();
    return TRUE;
}

extern "C"
__declspec(dllexport) void WINAPI GlassCompat_NotifyExplorerRootBackdropPolicyChanged(BOOL enabled) noexcept
{
    NotifyExplorerRootBackdropPolicyImpl(enabled);
}

extern "C"
__declspec(dllexport) void WINAPI GlassCompat_EnsureTaskbarCompatLoaded() noexcept
{
    EnsureTaskbarCompatLoadedImpl();
}

extern "C"
__declspec(dllexport) void WINAPI GlassCompat_EnsureExplorerCompatLoaded() noexcept
{
    EnsureExplorerCompatLoadedImpl();
}

extern "C"
__declspec(dllexport) void WINAPI GlassCompat_EnsureUICompatLoaded() noexcept
{
    EnsureUICompatLoadedImpl();
}

extern "C"
__declspec(dllexport) DWORD WINAPI GlassCompat_RemoteEnsureUICompat(LPVOID)
{
    TryLoadAndInitUICompat();
    EnsureUICompatLoadedImpl();
    return g_hUICompat ? 1u : 0u;
}

// ── Глобальный WinEvent-колбэк (WINEVENT_INCONTEXT, все процессы) ────────────
//
// Вызывается ОС в контексте потока-источника события:
//   – в хост-процессе (Rundll32): немедленно возвращаемся
//   – в целевом процессе: однократная инициализация → делегируем в WndCompat
//
// Не вызывает LoadLibrary напрямую — инициализация происходит в GUI-потоке
// GlassCompat (StartGuiThreadIfNeeded / DoInitialize).
extern "C" __declspec(dllexport)
void CALLBACK GlassCompat_WinEventProc(
    HWINEVENTHOOK,
    DWORD  event,
    HWND   hWnd,
    LONG   idObject,
    LONG   idChild,
    DWORD  dwEventThread,
    DWORD  dwmsEventTime)
{
    WinEventCallbackProbeGuard callbackProbeGuard;
    RegisterWinEventCallbackTarget(hWnd, GetCurrentThreadId());

#if defined(GLASS_ENABLE_LOGGING) && !defined(GLASS_LOG_SERVER)
    // Диагностика INCONTEXT: в каком процессе реально вызывается колбэк (см. план host ping).
    // Первые N вызовов на процесс — без спама в долгой работе.
    {
        static std::atomic<unsigned> s_winEventDiagCount{ 0 };
        const unsigned n = s_winEventDiagCount.fetch_add(1, std::memory_order_relaxed);
        if (n < 64)
        {
            wchar_t mod[MAX_PATH]{};
            (void)GetModuleFileNameW(nullptr, mod, MAX_PATH);
            const wchar_t* base = wcsrchr(mod, L'\\');
            if (base)
                ++base;
            else
                base = mod;
            DebugLog(DBG_NORMAL,
                L"[GlassCompat][WinEventDiag] event=%u hwnd=0x%p evTid=%u pid=%u mod=%ls",
                event, hWnd, dwEventThread, GetCurrentProcessId(), base);
        }
    }
#endif

    // Классификация процесса (один раз на процесс). ReadHostPid() дорог — не вызывать на каждый WinEvent.
    //
    // HostProcess / ShortLivedAgent: только return — shutdown и CloseHandle(mutex) в EntryRundll::Main.
    //   Watcher с FreeLibraryAndExitThread здесь гоняется с done: хоста → Abort и «висящий» mutex.
    // BlockedProcess: watcher для явной выгрузки после StopEvent (нет GlassGuiThread).
    enum class WinEventInjectKind : uint8_t
    {
        Normal = 0,
        HostProcess,
        ShortLivedAgent,
        BlockedProcess,
    };

    static const WinEventInjectKind s_injectKind = []() noexcept -> WinEventInjectKind
    {
        const DWORD hostPid = ReadHostPid();
        if (hostPid && hostPid == GetCurrentProcessId())
            return WinEventInjectKind::HostProcess;

        if (GlassCompat::IsShortLivedGlassCompatProcess())
            return WinEventInjectKind::ShortLivedAgent;

        ProcessBlockList::InitializeBuiltinOnly(); // B1: без реестра до первого Reload
        if (ProcessBlockList::IsBlocked(GetProcessNameLower()))
            return WinEventInjectKind::BlockedProcess;

        return WinEventInjectKind::Normal;
    }();

    if (s_injectKind == WinEventInjectKind::HostProcess ||
        s_injectKind == WinEventInjectKind::ShortLivedAgent)
    {
        // AppContainer: глобальный INCONTEXT часто доставляет событие в хост (OOC).
        // Forward remote SHOW/UNCLOAKED → GUI Attach+Reapply в SEH/ShellHost.
        if (s_injectKind == WinEventInjectKind::HostProcess
            && hWnd
            && idObject == OBJID_WINDOW
            && idChild == CHILDID_SELF)
        {
            // LOCATIONCHANGE: SEH NC часто CREATE как 1×1, размер позже (лог H12 defer).
            const bool wakeEvent =
                event == EVENT_OBJECT_CREATE
                || event == EVENT_OBJECT_SHOW
                || event == EVENT_SYSTEM_FOREGROUND
                || event == EVENT_OBJECT_UNCLOAKED
                || event == EVENT_OBJECT_LOCATIONCHANGE;
            if (wakeEvent)
            {
                wchar_t cls[96]{};
                if (GetClassNameW(hWnd, cls, 96) > 0
                    && (_wcsicmp(cls, L"Windows.UI.Core.CoreWindow") == 0
                        || _wcsicmp(cls, L"ControlCenterWindow") == 0))
                {
                    // LOCATIONCHANGE шумный — только при ненулевом client (sized).
                    if (event == EVENT_OBJECT_LOCATIONCHANGE)
                    {
                        RECT rc{};
                        if (!GetClientRect(hWnd, &rc))
                            return;
                        const int cx = rc.right - rc.left;
                        const int cy = rc.bottom - rc.top;
                        if (cx <= 0 || cy <= 0)
                            return;
                    }

                    DWORD wndPid = 0;
                    GetWindowThreadProcessId(hWnd, &wndPid);
                    if (wndPid != 0 && wndPid != GetCurrentProcessId())
                    {
                        GlassCompat::CoreWindowHostInject::NotifyRemoteCoreWindowShow(
                            wndPid, hWnd);
                    }
                }
            }
        }
        return;
    }

    if (s_injectKind == WinEventInjectKind::BlockedProcess)
    {
        // ProcessBlockList: без GUI, но DLL уже в процессе (INCONTEXT) — тот же minimal watcher.
        StartMinimalUnloadWatcher(2);
        return;
    }

    // Однократная инициализация в целевом процессе
    ProcessBlockList::InitializeBuiltinOnly(); // B1: без реестра до первого Reload
    if (ProcessBlockList::IsBlocked(GetProcessNameLower()))
    {
        StartMinimalUnloadWatcher(2);
        return;
    }

    if (!GlassCompat::Initialize(nullptr))
        return;

    // DoInitialize ещё не завершён: GlassCore/WndCompat/провайдеры не готовы.
    // Если делегировать сейчас, субкласс встанет, но GetMenuEventProvider() → nullptr
    // и MN_SIZEWINDOW / политика тултипов пропустит хуки → первый кадр без кастома.
    if (!g_initDone.load(std::memory_order_acquire))
    {
        // Soft unload: reinject на GUI-потоке. Explorer — НЕ reinject (H6: Stop AV после soft+reinject).
        if (g_softModulesUnloaded.load(std::memory_order_acquire) &&
            g_guiThreadId != 0 &&
            GlassShared::GlassPlatformTask::IsGlassPlatformRunning())
        {
            const bool isExplorer =
                _wcsicmp(GetProcessNameLower().c_str(), L"explorer.exe") == 0;
            if (!isExplorer)
            {
                (void)PostThreadMessageW(
                    g_guiThreadId,
                    GlassCompatMsg::WM_GLASS_MODULES_REINJECT,
                    0,
                    0);
            }
        }
        return;
    }

    // SRWLOCK (shared): g_hWndCompat / g_hExplorer не обнулятся под exclusive FreeLibrary
    // пока мы внутри колбэков WinEvent.
    if (!g_hWndCompat && !g_hExplorer)
        return;

    AcquireSRWLockShared(&g_wndCompatLock);

    if (g_hWndCompat)
    {
        HandleWinEventFn pfn = g_pfnHandleWinEvent.load(std::memory_order_acquire);
        if (!pfn)
        {
            pfn = reinterpret_cast<HandleWinEventFn>(
                GetProcAddress(g_hWndCompat, "WndCompat_HandleWinEvent"));
            if (pfn)
                g_pfnHandleWinEvent.store(pfn, std::memory_order_release);
        }
        if (pfn)
            pfn(event, hWnd, idObject, idChild, dwEventThread, dwmsEventTime);
    }

    if (g_hExplorer)
    {
        HandleWinEventFn epfn = g_pfnExplorerHandleWinEvent.load(std::memory_order_acquire);
        if (!epfn)
        {
            epfn = reinterpret_cast<HandleWinEventFn>(
                GetProcAddress(g_hExplorer, "ExplorerCompat_HandleWinEvent"));
            if (epfn)
                g_pfnExplorerHandleWinEvent.store(epfn, std::memory_order_release);
        }
        if (epfn)
            epfn(event, hWnd, idObject, idChild, dwEventThread, dwmsEventTime);
    }

    if (g_hTaskbar)
    {
        HandleWinEventFn tpfn = g_pfnTaskbarHandleWinEvent.load(std::memory_order_acquire);
        if (!tpfn)
        {
            tpfn = reinterpret_cast<HandleWinEventFn>(
                GetProcAddress(g_hTaskbar, "TaskbarCompat_HandleWinEvent"));
            if (tpfn)
                g_pfnTaskbarHandleWinEvent.store(tpfn, std::memory_order_release);
        }
        if (tpfn)
            tpfn(event, hWnd, idObject, idChild, dwEventThread, dwmsEventTime);
    }

    ReleaseSRWLockShared(&g_wndCompatLock);
}