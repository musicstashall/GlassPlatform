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

// Выделено из GlassCompat.cpp (стадия 2 распиловки): lazy-загрузка peer-модулей и DoInitialize.
// Общие глобалы и функции ядра — GlassCompatInternal.h.
namespace GlassCompat::Detail
{
    // ---------------- TaskbarCompat / ExplorerCompat: lazy load (Win11) ----------------

    void TryLoadAndInitTaskbarCompat() noexcept
    {
        if (g_hTaskbar)
            return;

        if (!IsWin11OrNewerBuild())
        {
            DebugLog(L"[GlassCompat][Core] TryLoadAndInitTaskbarCompat: skip (Win10)");
            g_taskbarEnsurePosted.store(false, std::memory_order_release);
            return;
        }

        if (g_mode != Shared::InjectionMode::Full || !g_hWndCompat)
        {
            DebugLog(
                L"[GlassCompat][Core] TryLoadAndInitTaskbarCompat: skip (mode=%u wnd=%d)",
                static_cast<DWORD>(g_mode),
                g_hWndCompat ? 1 : 0);
            g_taskbarEnsurePosted.store(false, std::memory_order_release);
            return;
        }

        const std::wstring processName = GetProcessNameLower();
        if (processName != L"explorer.exe")
        {
            DebugLog(L"[GlassCompat][Core] TryLoadAndInitTaskbarCompat: skip (not explorer)");
            g_taskbarEnsurePosted.store(false, std::memory_order_release);
            return;
        }

        HMODULE hSelf = g_hSelf ? g_hSelf : GetModuleHandleW(L"GlassCompat.dll");
        const std::wstring taskbarPath = ResolvePeerDllPath(hSelf, L"TaskbarCompat.dll");

        g_hTaskbar = GetModuleHandleW(L"TaskbarCompat.dll");
        if (g_hTaskbar)
        {
            DebugLog(L"[GlassCompat][Core] TaskbarCompat already loaded — skipping LoadLibrary");
        }
        else if (!taskbarPath.empty())
        {
            g_hTaskbar = LoadOptionalModule(taskbarPath, L"TaskbarCompat");
        }

        if (!g_hTaskbar)
        {
            // Нет файла (типично Win10 layout) — soft skip; posted сброшен для редкого retry.
            g_taskbarEnsurePosted.store(false, std::memory_order_release);
            return;
        }

        auto pInitTaskbar = reinterpret_cast<TaskbarCompatInitFn>(
            GetProcAddress(g_hTaskbar, "TaskbarCompat_Initialize"));
        if (!pInitTaskbar)
        {
            DebugLog(L"[GlassCompat][Core] TaskbarCompat_Initialize not found, unloading");
            FreeLibrary(g_hTaskbar);
            g_hTaskbar = nullptr;
            g_taskbarEnsurePosted.store(false, std::memory_order_release);
            return;
        }

        DebugLog(L"[GlassCompat][Core] Calling TaskbarCompat_Initialize (Tray-attach path)");
        const BOOL ok = pInitTaskbar(hSelf);
        if (!ok)
        {
            DebugLog(L"[GlassCompat][Core] TaskbarCompat_Initialize returned FALSE, unloading");
            FreeLibrary(g_hTaskbar);
            g_hTaskbar = nullptr;
            g_taskbarEnsurePosted.store(false, std::memory_order_release);
            return;
        }

        InjectMapUpsert(
            Shared::InjectProcessMap::Kind::ActiveGui,
            1,
            Shared::InjectProcessMap::State::Alive,
            CurrentModuleBits());
        RepublishDiagFlagsFromLoadedModules();
    }

    void EnsureTaskbarCompatLoadedImpl() noexcept
    {
        if (g_hTaskbar)
            return;

        if (!IsWin11OrNewerBuild())
            return;

        if (g_shutdownStarted.load(std::memory_order_acquire)
            || g_shutdownComplete.load(std::memory_order_acquire))
            return;

        const DWORD tid = g_guiThreadId;
        if (tid == 0)
        {
            DebugLog(L"[GlassCompat][Core] EnsureTaskbarCompatLoaded: no GlassGuiThread yet");
            return;
        }

        bool expected = false;
        if (!g_taskbarEnsurePosted.compare_exchange_strong(
                expected, true, std::memory_order_acq_rel))
            return;

        if (!PostThreadMessageW(tid, GlassCompatMsg::WM_GLASS_ENSURE_TASKBAR_COMPAT, 0, 0))
        {
            g_taskbarEnsurePosted.store(false, std::memory_order_release);
            DebugLog(
                DBG_WARNING,
                L"[GlassCompat][Core] EnsureTaskbarCompatLoaded: PostThreadMessage failed GLE=%u",
                GetLastError());
        }
    }

    void TryLoadAndInitExplorerCompat() noexcept
    {
        if (g_hExplorer)
            return;

        if (!IsWin11OrNewerBuild())
        {
            DebugLog(L"[GlassCompat][Core] TryLoadAndInitExplorerCompat: skip (Win10)");
            g_explorerEnsurePosted.store(false, std::memory_order_release);
            return;
        }

        if (g_mode != Shared::InjectionMode::Full || !g_hWndCompat)
        {
            DebugLog(
                L"[GlassCompat][Core] TryLoadAndInitExplorerCompat: skip (mode=%u wnd=%d)",
                static_cast<DWORD>(g_mode),
                g_hWndCompat ? 1 : 0);
            g_explorerEnsurePosted.store(false, std::memory_order_release);
            return;
        }

        const std::wstring processName = GetProcessNameLower();
        if (processName != L"explorer.exe")
        {
            DebugLog(L"[GlassCompat][Core] TryLoadAndInitExplorerCompat: skip (not explorer)");
            g_explorerEnsurePosted.store(false, std::memory_order_release);
            return;
        }

        HMODULE hSelf = g_hSelf ? g_hSelf : GetModuleHandleW(L"GlassCompat.dll");
        const std::wstring explorerPath = ResolvePeerDllPath(hSelf, L"ExplorerCompat.dll");

        g_hExplorer = GetModuleHandleW(L"ExplorerCompat.dll");
        if (g_hExplorer)
        {
            DebugLog(L"[GlassCompat][Core] ExplorerCompat already loaded — skipping LoadLibrary");
        }
        else if (!explorerPath.empty())
        {
            g_hExplorer = LoadOptionalModule(explorerPath, L"ExplorerCompat");
        }

        if (!g_hExplorer)
        {
            g_explorerEnsurePosted.store(false, std::memory_order_release);
            return;
        }

        auto pInit = reinterpret_cast<ExplorerCompatInitFn>(
            GetProcAddress(g_hExplorer, "ExplorerCompat_Initialize"));
        if (!pInit)
        {
            DebugLog(L"[GlassCompat][Core] ExplorerCompat_Initialize not found, unloading");
            FreeLibrary(g_hExplorer);
            g_hExplorer = nullptr;
            g_explorerEnsurePosted.store(false, std::memory_order_release);
            return;
        }

        DebugLog(L"[GlassCompat][Core] Calling ExplorerCompat_Initialize (FileExplorerShellRoot path)");
        bool ok = false;
        try
        {
            ok = pInit(hSelf);
        }
        catch (...)
        {
            DebugLog(L"[GlassCompat][Core] EXCEPTION in ExplorerCompat_Initialize");
            ok = false;
        }

        if (!ok)
        {
            DebugLog(L"[GlassCompat][Core] ExplorerCompat_Initialize returned FALSE, unloading");
            FreeLibrary(g_hExplorer);
            g_hExplorer = nullptr;
            g_explorerEnsurePosted.store(false, std::memory_order_release);
            return;
        }

        InjectMapUpsert(
            Shared::InjectProcessMap::Kind::ActiveGui,
            1,
            Shared::InjectProcessMap::State::Alive,
            CurrentModuleBits());
        RepublishDiagFlagsFromLoadedModules();
    }

    void EnsureExplorerCompatLoadedImpl() noexcept
    {
        if (g_hExplorer)
            return;

        if (!IsWin11OrNewerBuild())
            return;

        if (g_shutdownStarted.load(std::memory_order_acquire)
            || g_shutdownComplete.load(std::memory_order_acquire))
            return;

        const DWORD tid = g_guiThreadId;
        if (tid == 0)
        {
            DebugLog(L"[GlassCompat][Core] EnsureExplorerCompatLoaded: no GlassGuiThread yet");
            return;
        }

        bool expected = false;
        if (!g_explorerEnsurePosted.compare_exchange_strong(
                expected, true, std::memory_order_acq_rel))
            return;

        if (!PostThreadMessageW(tid, GlassCompatMsg::WM_GLASS_ENSURE_EXPLORER_COMPAT, 0, 0))
        {
            g_explorerEnsurePosted.store(false, std::memory_order_release);
            DebugLog(
                DBG_WARNING,
                L"[GlassCompat][Core] EnsureExplorerCompatLoaded: PostThreadMessage failed GLE=%u",
                GetLastError());
        }
    }

    void TryLoadAndInitUICompat() noexcept
    {
        if (g_hUICompat)
            return;

        if (!IsWin11OrNewerBuild())
        {
            DebugLog(L"[GlassCompat][Core] TryLoadAndInitUICompat: skip (Win10)");
            g_uiCompatEnsurePosted.store(false, std::memory_order_release);
            return;
        }

        if (!Shared::RootBackdropPolicy::IsCoreWindowHostProcess())
        {
            DebugLog(L"[GlassCompat][Core] TryLoadAndInitUICompat: skip (not CoreWindow host)");
            g_uiCompatEnsurePosted.store(false, std::memory_order_release);
            return;
        }

        // SEH/ShellHost: UICompat обязателен даже без WndCompat (IXDE TAP-only иначе
        // Shutdown no-op → NC без restore). Full+Wnd — как раньше для прочих.
        if (g_mode != Shared::InjectionMode::Full)
        {
            DebugLog(
                L"[GlassCompat][Core] TryLoadAndInitUICompat: skip (mode=%u)",
                static_cast<DWORD>(g_mode));
            g_uiCompatEnsurePosted.store(false, std::memory_order_release);
            return;
        }

        HMODULE hSelf = g_hSelf ? g_hSelf : GetModuleHandleW(L"GlassCompat.dll");
        const std::wstring uiPath = ResolvePeerDllPath(hSelf, L"UICompat.dll");

        // Remote inject мог LoadLibrary UICompat до Ensure. GetModuleHandle НЕ
        // держит ref → CoFree/soft FreeLibrary снимает единственный pin без
        // UICompat_Shutdown → NC кастом остаётся (лог Stop: no_uicompat, нет restore_all).
        // GetModuleHandleEx(0) инкрементирует refcount (как наш LoadLibrary).
        {
            HMODULE pinned = nullptr;
            if (GetModuleHandleExW(0, L"UICompat.dll", &pinned) && pinned)
            {
                g_hUICompat = pinned;
                DebugLog(
                    L"[GlassCompat][Core] UICompat already loaded — pinned via GetModuleHandleEx");
            }
            else if (!uiPath.empty())
            {
                const DWORD attr = GetFileAttributesW(uiPath.c_str());
                (void)attr;
                SetLastError(0);
                g_hUICompat = LoadOptionalModule(uiPath, L"UICompat");
            }
        }

        if (!g_hUICompat)
        {
            g_uiCompatEnsurePosted.store(false, std::memory_order_release);
            return;
        }

        auto pInit = reinterpret_cast<UICompatInitFn>(
            GetProcAddress(g_hUICompat, "UICompat_Initialize"));
        if (!pInit)
        {
            DebugLog(L"[GlassCompat][Core] UICompat_Initialize not found, unloading");
            FreeLibrary(g_hUICompat);
            g_hUICompat = nullptr;
            g_uiCompatEnsurePosted.store(false, std::memory_order_release);
            return;
        }

        DebugLog(L"[GlassCompat][Core] Calling UICompat_Initialize (CoreWindow host path)");
        if (!pInit(hSelf))
        {
            DebugLog(L"[GlassCompat][Core] UICompat_Initialize returned FALSE, unloading");
            FreeLibrary(g_hUICompat);
            g_hUICompat = nullptr;
            g_uiCompatEnsurePosted.store(false, std::memory_order_release);
            return;
        }

        const std::uint32_t bits = CurrentModuleBits();
        const std::wstring exe = GetProcessBaseName();
        const bool upsertOk = Shared::InjectProcessMap::TryUpsert(
            GetCurrentProcessId(),
            Shared::InjectProcessMap::Kind::ActiveGui,
            1,
            Shared::InjectProcessMap::State::Alive,
            bits,
            exe.c_str());
        RepublishDiagFlagsFromLoadedModules();

    }

    void EnsureUICompatLoadedImpl() noexcept
    {
        if (g_hUICompat)
            return;

        if (!IsWin11OrNewerBuild())
            return;

        if (g_shutdownStarted.load(std::memory_order_acquire)
            || g_shutdownComplete.load(std::memory_order_acquire))
            return;

        const DWORD tid = g_guiThreadId;
        if (tid == 0)
        {
            DebugLog(L"[GlassCompat][Core] EnsureUICompatLoaded: no GlassGuiThread yet");
            return;
        }

        bool expected = false;
        if (!g_uiCompatEnsurePosted.compare_exchange_strong(
                expected, true, std::memory_order_acq_rel))
            return;

        if (!PostThreadMessageW(tid, GlassCompatMsg::WM_GLASS_ENSURE_UI_COMPAT, 0, 0))
        {
            g_uiCompatEnsurePosted.store(false, std::memory_order_release);
            DebugLog(
                DBG_WARNING,
                L"[GlassCompat][Core] EnsureUICompatLoaded: PostThreadMessage failed GLE=%u",
                GetLastError());
        }
    }

    // ---------------- Инициализация (в GUI‑потоке) ----------------


    void DoInitialize(HMODULE hSelf)
    {
        DebugLog(std::format(
            L"[GlassCompat][Core] DoInitialize: BEGIN (hSelf=0x{:X})",
            reinterpret_cast<uintptr_t>(hSelf)
        ).c_str());

        // читаем режим до загрузки модулей

        DebugLog(L"[GlassCompat][Core] InjectionMode=%u", static_cast<DWORD>(g_mode));

        Shared::ThemeHelper::TryEnableProcessDarkMode();

        std::wstring dir = GetModuleDirectory(hSelf);
        std::wstring processName = GetProcessNameLower();
        ProcessBlockList::InitializeBuiltinOnly(); // B1: без реестра до первого Reload
        if (ProcessBlockList::IsBlocked(processName))
        {
            DebugLog(
                DBG_IMPORTANT,
                L"[GlassCompat][Core] DoInitialize: blocked process — skip peer modules");
            return;
        }
        // Центр патчей (этап 3): один раз на процесс, до GlassCore и WndCompat.
        // Только индекс хоста в общей памяти — файлы Patches не читаются.
        GlassCompat::PatchStore::LoadForCurrentProcess();

        const std::wstring corePath = ResolvePeerDllPath(hSelf, L"GlassCore.dll");
        const std::wstring wndPath = ResolvePeerDllPath(hSelf, L"WndCompat.dll");
        DebugLog(std::format(L"[GlassCompat][Core] Process name: {}", processName).c_str());
        DebugLog(std::format(L"[GlassCompat][Core] Module directory: {}", dir).c_str());
        DebugLog(std::format(L"[GlassCompat][Core] GlassCore path: {}", corePath).c_str());

        // Слот до LoadLibrary(Core): иначе TrySetDiagFlag в Startup → no_slot (H3).
        InjectMapUpsert(
            Shared::InjectProcessMap::Kind::ActiveGui,
            1,
            Shared::InjectProcessMap::State::Alive,
            Shared::InjectProcessMap::ModuleCompat);

        // Loader: начало загрузки модулей (Starting → жёлтый).
        (void)Shared::InjectProcessMap::TrySetDiagLifecycle(
            GetCurrentProcessId(),
            Shared::InjectProcessMap::DiagLifecycleLoader,
            true);

        // ---------------------------------------------------------
        // 1. GlassCore — всегда LoadLibrary (свой ref). H64: init в DllMain под SEH + EnsureEngine.
        // HWiNFO: AV → LoadLibrary OK, engine not ready → FreeLibrary с таймаутом на Stop.
        // H32: SEH/ShellHost/SMEH (AppContainer) — НЕ грузим GlassCore: IAT/Immersive ломают
        // CoreWindow (SHOW→HIDE в логе; SMEH PID-churn). UICompat работает без Core ModuleHandler.
        // ---------------------------------------------------------
        g_coreEngineReady = false;
        const bool skipCoreForCwHost = Shared::RootBackdropPolicy::IsCoreWindowHostProcess();
        if (skipCoreForCwHost)
        {
            DebugLog(
                DBG_IMPORTANT,
                L"[GlassCompat][Core] CoreWindow host — GlassCore skipped (UICompat-only path)");
        }
        else
        {
            g_hCore = corePath.empty() ? nullptr : LoadOptionalModule(corePath, L"GlassCore");

            wchar_t thPath[MAX_PATH]{};
            const HMODULE thCore = FindModuleViaToolhelp(L"GlassCore.dll", thPath, MAX_PATH);
            const bool zombieToolhelp =
                !g_hCore && thCore && thPath[0] && _wcsicmp(thPath, corePath.c_str()) == 0;

            if (zombieToolhelp)
            {
                DebugLog(
                    L"[GlassCompat][Core] HWiNFO-style zombie GlassCore in Toolhelp — leave mapped "
                    L"(no orphan FreeLibrary; see H60/H61 crash evidence)");
            }

            if (g_hCore)
            {
                auto pEnsure = reinterpret_cast<void (*)()>(
                    GetProcAddress(g_hCore, "GlassCore_HostUiEnsureEngine"));
                CallGlassCoreEnsureEngine(pEnsure);

                // GPA по короткому имени: GlassCore.def (x86 WINAPI иначе _Name@N → null).
                using IsReadyFn = BOOL(WINAPI*)();
                auto pReady = reinterpret_cast<IsReadyFn>(
                    GetProcAddress(g_hCore, "GlassCore_IsEngineReady"));
                g_coreEngineReady = pReady && pReady();
                if (!pReady)
                {
                    DebugLog(
                        DBG_IMPORTANT,
                        L"[GlassCompat][Core] GetProcAddress(GlassCore_IsEngineReady) failed — "
                        L"rebuild GlassCore with GlassCore.def");
                }

                // H65 early FreeLibrary ОТКАЧЕН (H66): step=4 Install уже был, Free не снял модуль
                // (value1=3) → живые IAT без образа → UAF HookHelper + hang Stop. Держим Core mapped.
                if (g_coreEngineReady)
                {
                    using SetModeFn = void(WINAPI*)(DWORD);
                    auto pSetMode = reinterpret_cast<SetModeFn>(
                        GetProcAddress(g_hCore, "GlassCore_SetInjectionMode"));
                    if (pSetMode)
                        pSetMode(static_cast<DWORD>(g_mode));
                    else
                    {
                        DebugLog(
                            DBG_IMPORTANT,
                            L"[GlassCompat][Core] GetProcAddress(GlassCore_SetInjectionMode) failed — "
                            L"rebuild GlassCore with GlassCore.def");
                    }
                }
                else
                {
                    DebugLog(
                        DBG_IMPORTANT,
                        L"[GlassCompat][Core] Engine not ready after init AV — keep owned GlassCore "
                        L"(no early FreeLibrary; H65/H60 evidence)");
                }
            }
        }

        const bool coreShutdownExport =
            g_hCore && GetProcAddress(g_hCore, "GlassCore_Shutdown") != nullptr;
        (void)coreShutdownExport;

        // ---------------------------------------------------------
        // 2. WndCompat — всегда LoadLibrary (свой ref), затем Initialize
        // ---------------------------------------------------------
        g_hWndCompat = wndPath.empty() ? nullptr : LoadOptionalModule(wndPath, L"WndCompat");

        // Если WndCompat загружен — вызываем Initialize (идемпотентно внутри DLL)
        if (g_hWndCompat)
        {
            auto pInitWnd = reinterpret_cast<WndCompatInitFn>(
                GetProcAddress(g_hWndCompat, "WndCompat_Initialize"));

            if (pInitWnd)
            {
                DebugLog(L"[GlassCompat][Core] Calling WndCompat_Initialize(mode=%u)",
                    static_cast<DWORD>(g_mode));

                BOOL ok = FALSE;
                try
                {
                    // передаём mode как DWORD
                    ok = pInitWnd(static_cast<DWORD>(g_mode));
                }
                catch (...)
                {
                    DebugLog(L"[GlassCompat][Core] EXCEPTION in WndCompat_Initialize");
                    ok = FALSE;
                }

                if (!ok)
                {
                    DebugLog(L"[GlassCompat][Core] WndCompat_Initialize returned FALSE, unloading");
                    FreeLibrary(g_hWndCompat);
                    g_hWndCompat = nullptr;
                }
            }
            else
            {
                DebugLog(L"[GlassCompat][Core] WndCompat_Initialize not found, unloading");
                FreeLibrary(g_hWndCompat);
                g_hWndCompat = nullptr;
            }
        }

        // ---------------------------------------------------------
        // 3. ExplorerCompat — НЕ грузим здесь: lazy по FileExplorerShellRoot (Win11)
        //    (CabinetWClass/ExploreWClass → ExplorerRoot::Attach → EnsureExplorerCompatLoaded).
        // 4. TaskbarCompat — lazy по Tray-аттачу (Win11)
        //    (Shell_*TrayWnd → TaskbarHost_Attach → EnsureTaskbarCompatLoaded).
        // ---------------------------------------------------------

        // ---------------------------------------------------------
        // Итог
        // ---------------------------------------------------------
        DebugLog(L"[GlassCompat][Core] === INITIALIZATION SUMMARY ===");
        DebugLog(std::format(
            L"[GlassCompat][Core] InjectionMode: {}",
            g_mode == Shared::InjectionMode::Full ? L"Full" : L"PopupOnly"
        ).c_str());
        DebugLog(std::format(
            L"[GlassCompat][Core] GlassCore: {}",
            g_hCore ? L"LOADED" : L"NOT LOADED"
        ).c_str());
        DebugLog(std::format(
            L"[GlassCompat][Core] WndCompat: {}",
            g_hWndCompat ? L"LOADED" : L"NOT LOADED"
        ).c_str());
        DebugLog(std::format(
            L"[GlassCompat][Core] ExplorerCompat: {} (lazy: FileExplorerShellRoot, Win11)",
            g_hExplorer ? L"LOADED" : L"PENDING/NOT LOADED"
        ).c_str());
        DebugLog(std::format(
            L"[GlassCompat][Core] TaskbarCompat: {} (lazy: Tray-attach, Win11)",
            g_hTaskbar ? L"LOADED" : L"PENDING/NOT LOADED"
        ).c_str());
        DebugLog(L"[GlassCompat][Core] === END SUMMARY ===");

        GlassCompat::ReassertProcessCrashGuard();

        // Loader: загрузка модулей завершена (Running → зелёный).
        (void)Shared::InjectProcessMap::TrySetDiagFlag(
            GetCurrentProcessId(),
            Shared::InjectProcessMap::DiagLoader,
            true);
        (void)Shared::InjectProcessMap::TrySetDiagLifecycle(
            GetCurrentProcessId(),
            Shared::InjectProcessMap::DiagLifecycleLoader,
            false);

        // H35: в SEH/ShellHost/SMEH UICompat иначе никогда не грузится (Ensure ждёт Attach,
        // Attach ждёт remote SHOW, remote SHOW ждал initDone на чужом потоке → not_ready).
        if (skipCoreForCwHost && g_hWndCompat)
        {
            TryLoadAndInitUICompat();
            // S3/H49: НЕ AttachExisting синхронно в DoInitialize (WerFault).
            // HR16: post на GUI после COMPLETE — патч cloaked CW до анимации NC.
            if (g_guiThreadId != 0)
            {
                (void)PostThreadMessageW(
                    g_guiThreadId,
                    GlassCompatMsg::WM_GLASS_COREWINDOW_ATTACH_EXISTING,
                    0,
                    0);
            }
        }

        DebugLog(L"[GlassCompat][Core] DoInitialize: COMPLETE");
        {
            const std::uint32_t bits = CurrentModuleBits();
            const std::wstring exe = GetProcessBaseName();
            const bool upsertOk = Shared::InjectProcessMap::TryUpsert(
                GetCurrentProcessId(),
                Shared::InjectProcessMap::Kind::ActiveGui,
                1,
                Shared::InjectProcessMap::State::Alive,
                bits,
                exe.c_str());
            RepublishDiagFlagsFromLoadedModules();
        }
    }

}
