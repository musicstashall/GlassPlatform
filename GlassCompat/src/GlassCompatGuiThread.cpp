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

// Выделено из GlassCompat.cpp (стадия 3 распиловки): GUI-поток, CW-unload watcher, FreeSelf.
// Общие глобалы и функции ядра — GlassCompatInternal.h.
namespace GlassCompat::Detail
{
    // ---------------- GUI‑поток GlassCompat ----------------

    void NotifyExplorerRootBackdropPolicyImpl(BOOL enabled) noexcept
    {
        if (!g_hExplorer)
        {
            DebugLog(
                DBG_WARNING,
                L"[GlassCompat][Core] Explorer backdrop policy: ExplorerCompat not loaded (enabled=%d)",
                enabled ? 1 : 0);
            return;
        }

        using Fn = void(WINAPI*)(BOOL);
        const auto pfn = reinterpret_cast<Fn>(
            GetProcAddress(g_hExplorer, "ExplorerCompat_OnRootBackdropPolicyChanged"));
        if (pfn)
        {
            DebugLog(
                DBG_IMPORTANT,
                L"[GlassCompat][Core] Explorer backdrop policy → ExplorerCompat (enabled=%d)",
                enabled ? 1 : 0);
            pfn(enabled);
            return;
        }

        DebugLog(
            DBG_WARNING,
            L"[GlassCompat][Core] ExplorerCompat_OnRootBackdropPolicyChanged not found (enabled=%d)",
            enabled ? 1 : 0);
    }

    // Ленивое переоткрытие reload-объектов: при старте GUI-потока платформа может ещё не создать семафор/mapping.
    static void TryOpenReloadRenderSync(
        HANDLE& hReloadSemaphore,
        HANDLE& hReloadGenMap,
        HANDLE& hReloadFlagsMap,
        void*& pReloadGenView,
        void*& pReloadFlagsView) noexcept
    {
        if (!hReloadSemaphore)
        {
            HANDLE h = OpenSemaphoreW(SYNCHRONIZE, FALSE, kReloadRenderSemaphoreName);
            if (h)
            {
                hReloadSemaphore = h;
                DebugLog(DBG_IMPORTANT,
                    L"[GlassCompat][Core] GlassGuiThread: reload semaphore opened (lazy)");
            }
        }

        if (!hReloadGenMap || !pReloadGenView)
        {
            if (pReloadGenView)
            {
                UnmapViewOfFile(pReloadGenView);
                pReloadGenView = nullptr;
            }
            if (hReloadGenMap)
            {
                CloseHandle(hReloadGenMap);
                hReloadGenMap = nullptr;
            }
            hReloadGenMap = OpenFileMappingW(FILE_MAP_READ, FALSE, kReloadGenerationMappingName);
            if (hReloadGenMap)
            {
                pReloadGenView = MapViewOfFile(hReloadGenMap, FILE_MAP_READ, 0, 0, sizeof(DWORD));
                if (pReloadGenView)
                {
                    DebugLog(DBG_IMPORTANT,
                        L"[GlassCompat][Core] GlassGuiThread: reload gen mapping mapped (lazy)");
                }
            }
        }

        if (!hReloadFlagsMap || !pReloadFlagsView)
        {
            if (pReloadFlagsView)
            {
                UnmapViewOfFile(pReloadFlagsView);
                pReloadFlagsView = nullptr;
            }
            if (hReloadFlagsMap)
            {
                CloseHandle(hReloadFlagsMap);
                hReloadFlagsMap = nullptr;
            }
            hReloadFlagsMap = OpenFileMappingW(FILE_MAP_READ, FALSE, kReloadRenderFlagsMappingName);
            if (hReloadFlagsMap)
            {
                pReloadFlagsView = MapViewOfFile(hReloadFlagsMap, FILE_MAP_READ, 0, 0, sizeof(DWORD));
                if (pReloadFlagsView)
                {
                    DebugLog(DBG_IMPORTANT,
                        L"[GlassCompat][Core] GlassGuiThread: reload flags mapping mapped (lazy)");
                }
            }
        }
    }

    // Как backup 1510 / 1017-glasscore-residual (рабочая выгрузка): не ждём HostShutdown.
    // pin=2 от GetModuleHandleEx держит DLL на время ExecuteShutdown;
    // UnhookWinEvent снимет OS-pin отдельно (deferred FreeLibrary).
    // H26 EnumWindows+SendMessageTimeout ОТКАТАН: для Taskmgr synced=0 (не помогает);
    // в explorer давал sync WM_NULL на 80+ top-level после S0/S1 — риск для UI restore,
    // но корневой баг шапки при ShellExt-stop — VTC-gate (g_hostBarRestoreOnIslandUiQueue).
    // Раньше [[noreturn]]: теперь возможен ранний return — воркер лога жив,
    // выгружаться нельзя (см. дамп 17.11: тот же сценарий у WndCompat).
    void FreeSelfAndExitThread(
        HMODULE hSelfRef,
        ULONGLONG path) noexcept
    {
        (void)path;

#if defined(GLASS_ENABLE_LOGGING) && !defined(GLASS_LOG_SERVER)
        // Дамп ShellExperienceHost.exe 17.11.2026: Stop() может отсоединить
        // ещё живой воркер лога GlassCompat — его WorkerThreadProc в этом же
        // образе. Не выгружаемся: pin hSelfRef намеренно остаётся и держит
        // DLL (остаток лучше AV), поток просто завершается.
        if (Shared::Log::GlassLogClient::Instance().IsWorkerAlive())
        {
            DebugLog(
                DBG_IMPORTANT,
                L"[GlassCompat][Core] FreeSelf skipped: log worker alive — module kept");
            return;
        }
#endif

        (void)Shared::InjectProcessMap::TryClearPid(GetCurrentProcessId());

        // H69: без DispatchMessage (explorer). H72: wake callback-потоков в GUI до вызова;
        // здесь последний барьер — in-flight WinEventProc после deferred Unhook.
        // path=1 раньше сразу шёл в FLAET → AV в <Unloaded_GlassCompat> (ShellHost/Adobe, 18.08).
        // Remote LoadLibrary (SEH/SMEH/ShellHost): pin LoadLibrary + pin GetModuleHandleEx — после Unhook
        // нужен лишний FreeLibrary, иначе модуль остаётся (скриншот InjectMap).
        const bool hadRemotePin =
            g_remoteLoadLibraryPin.exchange(false, std::memory_order_acq_rel);
        if (hadRemotePin && hSelfRef)
            (void)FreeLibrary(hSelfRef);

        DrainBeforeFreeSelf();

        // H82: если loader-refcount выше наших пинов — deferred OS-free ещё не доставлен.
        // Короткий wake, чтобы idle/PLM успели снять ссылку до FLAET.
        const unsigned ownRefs = 1u + (hadRemotePin ? 1u : 0u);
        unsigned rcBeforeFlaet = Shared::ModuleRef::QueryLoadCount(hSelfRef);
        if (rcBeforeFlaet > ownRefs)
        {
            const ULONGLONG waitT0 = GetTickCount64();
            while (rcBeforeFlaet > ownRefs && GetTickCount64() - waitT0 < 1200)
            {
                (void)WakeAllProcessThreadsWmNull();
                Sleep(150);
                rcBeforeFlaet = Shared::ModuleRef::QueryLoadCount(hSelfRef);
            }
        }
        FreeLibraryAndExitThread(hSelfRef, 0);
    }

    // H54: SEH GUI игнорирует WM_QUIT/Stop (лог: host_post posted:true, нет loop_exit).
    // Отдельный waiter на Stop → force ExecuteShutdown; GUI сам FreeSelf. Без TerminateThread.
    void StartCwUnloadWatcher() noexcept;

    DWORD WINAPI GlassGuiThreadProc(LPVOID)
    {
        // Host ForceUnload читает tid через WPM (explorer без bootstrap guiTid).
        InterlockedExchange(
            reinterpret_cast<volatile LONG*>(&GlassCompat_GuiThreadId),
            static_cast<LONG>(GetCurrentThreadId()));

        // Добавляем явную LoadLibrary-ссылку на GlassCompat.dll.
        //
        // Проблема: ОС держит рефкаунт GlassCompat.dll = 1 (через SetWinEventHook/WINEVENT_INCONTEXT).
        // Когда хост вызывает UnhookWinEvent, ОС планирует FreeLibrary в целевом процессе —
        // это происходит практически немедленно при следующем диспатче событий UI-потоком.
        // Если GlassGuiThreadProc в это время ещё выполняет ExecuteShutdown(),
        // DLL размапируется пока мы в ней исполняемся → abort()/крэш во всех процессах.
        //
        // Решение: увеличиваем рефкаунт до 2. Тогда UnhookWinEvent опускает его до 1 (DLL жива),
        // а FreeLibraryAndExitThread в конце атомарно опускает до 0 и завершает поток.
        HMODULE hSelfRef = nullptr;
        GetModuleHandleExW(
            GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
            reinterpret_cast<LPCWSTR>(&GlassGuiThreadProc),
            &hSelfRef);

        DoInitialize(g_hSelf);

        // GlassCore + WndCompat + провайдеры готовы: разрешаем WinEvent-делегирование.
        g_initDone.store(true, std::memory_order_release);

        // Подписываемся на stop-событие платформы: когда хост получит команду /stop,
        // он просигнализирует kStopEventName и все инжектированные GUI-потоки
        // выйдут из цикла и вызовут ExecuteShutdown (снятие blur, FreeLibrary).
        //
        // Если открыть событие не удалось (платформа ещё не создала его или уже
        // удалила) — Fallback: периодически проверяем ReadHostPid(). Когда хост
        // завершился и PID исчез, инициируем shutdown самостоятельно.
        HANDLE hPlatformStop = OpenEventW(SYNCHRONIZE, FALSE, kStopEventName);
        HANDLE hUnloadRequest = Shared::InjectProcessMap::CreateUnloadRequestEvent(nullptr);
        // H71: HostShutdown открываем СРАЗУ (как BlockList watcher), не после ExecuteShutdown.
        // H70 OpenEvent после COMPLETE → часто WAIT_FAILED: хост уже CloseHostShutdownEvent
        // (лог: value1=0xFFFFFFFF у conhost/ollama/RtkAud/NhNotif; FreeSelf без DETACH).
        HANDLE hHostShutdownEarly = OpenEventW(
            SYNCHRONIZE,
            FALSE,
            GlassShared::GlassPlatformTask::kHostShutdownEventName);
        // Dead-man switch хоста: живой хост владеет мьютексом всегда, поэтому любой
        // успешный захват (WAIT_OBJECT_0 или WAIT_ABANDONED) означает его смерть.
        // Закрывает дыру, из-за которой CoreWindow-процессы не выгружались после
        // TerminateProcess от Планировщика: StopEvent в этом случае не приходит никогда,
        // а cwDeferToStop бесконечно сбрасывал PID-счётчик.
        HANDLE hHostAlive = OpenMutexW(
            SYNCHRONIZE, FALSE, GlassShared::GlassPlatformTask::kHostAliveMutexName);
        HANDLE hReloadSemaphore = OpenSemaphoreW(SYNCHRONIZE, FALSE, kReloadRenderSemaphoreName);
        HANDLE hReloadGenMap = OpenFileMappingW(FILE_MAP_READ, FALSE, kReloadGenerationMappingName);
        HANDLE hReloadFlagsMap = OpenFileMappingW(FILE_MAP_READ, FALSE, kReloadRenderFlagsMappingName);
        void* pReloadGenView = nullptr;
        void* pReloadFlagsView = nullptr;
        if (hReloadGenMap)
            pReloadGenView = MapViewOfFile(hReloadGenMap, FILE_MAP_READ, 0, 0, sizeof(DWORD));
        if (hReloadFlagsMap)
            pReloadFlagsView = MapViewOfFile(hReloadFlagsMap, FILE_MAP_READ, 0, 0, sizeof(DWORD));

        DebugLog(L"[GlassCompat][Core] GlassGuiThread: stop event %s, unload request %s",
            hPlatformStop ? L"opened" : L"not found (fallback to PID poll)",
            hUnloadRequest ? L"opened" : L"not created");
        DebugLog(L"[GlassCompat][Core] GlassGuiThread: reload semaphore %s, gen mapping %s",
            hReloadSemaphore ? L"opened" : L"not found",
            pReloadGenView ? L"mapped" : L"not available");

        // Отдельный waiter: MsgWait при непустой QS может никогда не отдать StopEvent.
        // WaitForSingleObject + WM_QUIT гарантирует выход из GUI-цикла (H25).
        // Dup + cancel: нельзя делить hPlatformStop — GUI закрывает его до FreeSelf.
        const DWORD guiTid = GetCurrentThreadId();

        HANDLE hStopQuitCancel = nullptr;
        HANDLE hStopQuitThread = nullptr;
        // H54: для cw — свой OpenEvent(Stop) в waiter (не только Dup GUI-handle).
        if (hPlatformStop || Shared::RootBackdropPolicy::IsCoreWindowHostProcess())
        {
            struct StopQuitParam
            {
                HANDLE stopDup{};
                HANDLE cancel{};
                DWORD tid{};
            };
            HANDLE stopDup = nullptr;
            if (hPlatformStop)
            {
                (void)DuplicateHandle(
                    GetCurrentProcess(),
                    hPlatformStop,
                    GetCurrentProcess(),
                    &stopDup,
                    SYNCHRONIZE,
                    FALSE,
                    0);
            }
            if (!stopDup)
                stopDup = OpenEventW(SYNCHRONIZE, FALSE, kStopEventName);
            if (stopDup)
            {
                hStopQuitCancel = CreateEventW(nullptr, TRUE, FALSE, nullptr);
                auto* param = new (std::nothrow) StopQuitParam{ stopDup, hStopQuitCancel, guiTid };
                if (param && hStopQuitCancel)
                {
                    hStopQuitThread = CreateThread(
                        nullptr,
                        0,
                        [](LPVOID pv) -> DWORD
                        {
                            auto* p = static_cast<StopQuitParam*>(pv);
                            HANDLE waits[2] = { p->stopDup, p->cancel };
                            const DWORD wr = WaitForMultipleObjects(2, waits, FALSE, INFINITE);
                            if (wr == WAIT_OBJECT_0)
                            {
                                const BOOL posted = PostThreadMessageW(p->tid, WM_QUIT, 0, 0);
                            }
                            if (p->stopDup)
                                CloseHandle(p->stopDup);
                            delete p;
                            return 0;
                        },
                        param,
                        0,
                        nullptr);
                    if (!hStopQuitThread)
                    {
                        delete param;
                        CloseHandle(stopDup);
                    }
                }
                else
                {
                    delete param;
                    CloseHandle(stopDup);
                    if (hStopQuitCancel)
                    {
                        CloseHandle(hStopQuitCancel);
                        hStopQuitCancel = nullptr;
                    }
                }
            }
        }

        // Состояние наблюдения за хост-процессом.
        DWORD hostWatchPid = 0;
        HANDLE hostWatchProcess = nullptr;
        int hostDeadConfirmTicks = 0;
        constexpr int kHostDeadConfirmNeed = 2; // debounce: 2 последовательных тика

        bool shutdownByHostLiveness = false;
        HostLivenessReason hostDeadReason = HostLivenessReason::Alive;
        bool softModuleUnloadDone = false;

        MSG msg{};
        const bool cwHostGui = Shared::RootBackdropPolicy::IsCoreWindowHostProcess();
        while (true)
        {
            // Ранний poll Stop — до MsgWait/reload (обход starvation QS_ALLINPUT).
            if (hPlatformStop)
            {
                const DWORD stopWr = WaitForSingleObject(hPlatformStop, 0);
                if (stopWr == WAIT_OBJECT_0)
                {
                    break;
                }
                // H54: битый handle в AppContainer — переоткрыть named Stop.
                if (stopWr == WAIT_FAILED)
                {
                    CloseHandle(hPlatformStop);
                    hPlatformStop = OpenEventW(SYNCHRONIZE, FALSE, kStopEventName);
                    if (hPlatformStop &&
                        WaitForSingleObject(hPlatformStop, 0) == WAIT_OBJECT_0)
                    {
                            break;
                    }
                }
            }

            // H-R2 (log 561350 @73028→73050): в SEH named Wait(Stop) мёртв, StopQuit
            // не стреляет; host WPM force ok, но GUI не поллил флаг → 22s до loop_exit.
            if (cwHostGui && InterlockedCompareExchange(&GlassCompat_CwForceUnloadFlag, 0, 0) != 0)
            {
                break;
            }

            // Файловых операций на GUI-потоке нет: CreateFile в AppContainer мог
            // блокировать poll Stop (H54: процесс замирал до таймаута).

            // Per-PID unload: MsgWait на auto-reset УЖЕ снимает сигнал — нельзя откладывать на poll (H1).
            auto handlePerPidUnload = [&](bool alreadySignaled) -> bool
            {
                if (!hUnloadRequest)
                    return false;
                if (!alreadySignaled &&
                    WaitForSingleObject(hUnloadRequest, 0) != WAIT_OBJECT_0)
                {
                    return false;
                }

                const bool hostShutdownAlready =
                    hHostShutdownEarly &&
                    WaitForSingleObject(hHostShutdownEarly, 0) == WAIT_OBJECT_0;
                const bool hostGone = !GlassShared::GlassPlatformTask::IsGlassPlatformRunning();

                if (!softModuleUnloadDone)
                {
                    // Не трогаем g_shutdownStarted: soft unload ≠ global Stop (reinject + полный Stop).
                    DebugLog(DBG_IMPORTANT,
                        L"[GlassCompat][Core] GlassGuiThread: per-PID soft unload — ExecuteShutdown");
                    ExecuteShutdown();
                    softModuleUnloadDone = true;
                    g_softModulesUnloaded.store(true, std::memory_order_release);
                    g_initDone.store(false, std::memory_order_release);
                    ClearDiagFlagsInMap();
                    // Soft unload не снимает GlassCompat: CrashGuard и WinEventProc остаются.
                    if (GlassCompat::IsProcessCrashGuardInstalled())
                    {
                        (void)Shared::InjectProcessMap::TrySetDiagFlag(
                            GetCurrentProcessId(),
                            Shared::InjectProcessMap::DiagCrashGuard,
                            true);
                    }
                    (void)Shared::InjectProcessMap::TrySetDiagFlag(
                        GetCurrentProcessId(),
                        Shared::InjectProcessMap::DiagWinEventProc,
                        true);
                    (void)Shared::InjectProcessMap::TrySetModuleBits(
                        GetCurrentProcessId(),
                        Shared::InjectProcessMap::ModuleCompat);
                    (void)Shared::InjectProcessMap::TrySetState(
                        GetCurrentProcessId(),
                        Shared::InjectProcessMap::State::Alive);
                }

                if (hostShutdownAlready || hostGone)
                {
                    if (hostGone)
                    {
                        shutdownByHostLiveness = true;
                        hostDeadReason = HostLivenessReason::PidMissing;
                    }
                    return true; // caller breaks
                }
                return false;
            };

            if (handlePerPidUnload(false))
            {
                break;
            }

            TryOpenReloadRenderSync(
                hReloadSemaphore, hReloadGenMap, hReloadFlagsMap,
                pReloadGenView, pReloadFlagsView);

            HANDLE waitArr[4]{};
            unsigned stopIdx = UINT_MAX;
            unsigned reloadIdx = UINT_MAX;
            unsigned unloadIdx = UINT_MAX;
            unsigned hostAliveIdx = UINT_MAX;
            unsigned nH = 0;
            if (hPlatformStop)
            {
                stopIdx = nH;
                waitArr[nH++] = hPlatformStop;
            }
            if (hReloadSemaphore)
            {
                reloadIdx = nH;
                waitArr[nH++] = hReloadSemaphore;
            }
            if (hUnloadRequest)
            {
                unloadIdx = nH;
                waitArr[nH++] = hUnloadRequest;
            }
            if (hHostAlive)
            {
                hostAliveIdx = nH;
                waitArr[nH++] = hHostAlive;
            }

            // H54 SEH: MsgWait+QS при XAML/COM может долго не отдавать Stop; Wait без QS.
            const DWORD r = cwHostGui
                ? ((nH > 0)
                    ? WaitForMultipleObjects(nH, waitArr, FALSE, 200)
                    : WAIT_TIMEOUT)
                : MsgWaitForMultipleObjects(
                    nH, nH ? waitArr : nullptr,
                    FALSE, 1000, QS_ALLINPUT);

            // WAIT_ABANDONED_0 — мьютекс HostAlive от умершего хоста.
            unsigned signaledIdx = UINT_MAX;
            if (nH > 0)
            {
                if (r >= WAIT_OBJECT_0 && r < WAIT_OBJECT_0 + nH)
                    signaledIdx = r - WAIT_OBJECT_0;
                else if (r >= WAIT_ABANDONED_0 && r < WAIT_ABANDONED_0 + nH)
                    signaledIdx = r - WAIT_ABANDONED_0;
            }

            if (signaledIdx != UINT_MAX)
            {
                const unsigned i = signaledIdx;
                if (i == hostAliveIdx)
                {
                    // Отдаём мьютекс дальше: остальные инжектированные процессы
                    // ждут на нём же и должны получить тот же сигнал.
                    (void)ReleaseMutex(hHostAlive);
                    shutdownByHostLiveness = true;
                    hostDeadReason = HostLivenessReason::HostAliveReleased;
                    DebugLog(DBG_IMPORTANT,
                        L"[GlassCompat][HostWatch] host dead detected: HostAlive mutex released");
                    break;
                }
                if (i == stopIdx)
                {
                    DebugLog(L"[GlassCompat][Core] GlassGuiThread: stop event signaled, initiating shutdown");
                    break;
                }
                if (i == unloadIdx)
                {
                    if (handlePerPidUnload(true))
                    {
                                break;
                    }
                    continue;
                }
                if (i == reloadIdx)
                {
                    DWORD gen = 0;
                    if (pReloadGenView)
                    {
                        gen = *static_cast<const DWORD*>(pReloadGenView);
                        const DWORD last = s_lastHandledReloadGen.load(std::memory_order_relaxed);
                        if (gen == last)
                            continue;
                        s_lastHandledReloadGen.store(gen, std::memory_order_relaxed);
                    }

                    DWORD reloadFlags = kReloadRenderFlagAll;
                    if (pReloadFlagsView)
                        reloadFlags = *static_cast<const DWORD*>(pReloadFlagsView);

                    DebugLog(DBG_IMPORTANT,
                        L"[GlassCompat][Core] GlassGuiThread: reload gen=%lu flags=0x%X",
                        static_cast<unsigned long>(gen),
                        reloadFlags);

                    if (g_shutdownStarted.load(std::memory_order_acquire))
                        continue;

                    if ((reloadFlags & kReloadRenderFlagGlassCore) != 0 && g_hCore)
                    {
                        auto fn = reinterpret_cast<GlassCoreOnThemePaintChangedFn>(GetProcAddress(
                            g_hCore, "GlassCore_OnUserThemePaintSettingsChanged"));
                        if (fn)
                        {
                            DebugLog(L"[GlassCompat][Core] GlassGuiThread: reload (gen=%lu) → GlassCore",
                                static_cast<unsigned long>(gen));
                            fn();
                        }
                        using GlassCoreVoidFn = void(WINAPI*)();
                        if ((reloadFlags & kReloadRenderFlagRootBackdropReapply) != 0)
                        {
                            if (auto reapply = reinterpret_cast<GlassCoreVoidFn>(
                                    GetProcAddress(g_hCore, "GlassCore_ReapplyOpenRootBackdrops")))
                            {
                                DebugLog(DBG_IMPORTANT,
                                    L"[GlassCompat][Core] GlassGuiThread: reload (gen=%lu) → ReapplyOpenRootBackdrops",
                                    static_cast<unsigned long>(gen));
                                reapply();
                            }
                            // ExplorerCompat notify — только из WndCompat sweep (без дубля belt).
                        }
                        if (auto syncEx = reinterpret_cast<GlassCoreVoidFn>(
                                GetProcAddress(g_hCore, "GlassCore_SyncExplorerFrameBackdropHookFromRegistry")))
                            syncEx();
                    }
                    if (g_hCore)
                    {
                        using GlassCoreVoidFn = void(WINAPI*)() noexcept;
                        using GlassCoreScopeFn = void(WINAPI*)(DWORD) noexcept;
                        using GlassCoreScopeLPARAMFn = void(WINAPI*)(LPARAM) noexcept;
                        if ((reloadFlags & kReloadRenderFlagRootLiveBackdropAll) != 0)
                        {
                            if (const auto pfn = reinterpret_cast<GlassCoreScopeFn>(
                                    GetProcAddress(g_hCore, "GlassCore_PostLiveRootBackdropReapply")))
                            {
                                DebugLog(DBG_IMPORTANT,
                                    L"[GlassCompat][Core] GlassGuiThread: → PostLiveRootBackdropReapply(AllTracked)");
                                pfn(0);
                            }
                        }
                        if ((reloadFlags & kReloadRenderFlagRootLiveBackdropApplied) != 0)
                        {
                            if (const auto pfn = reinterpret_cast<GlassCoreScopeFn>(
                                    GetProcAddress(g_hCore, "GlassCore_PostLiveRootBackdropReapply")))
                            {
                                DebugLog(DBG_IMPORTANT,
                                    L"[GlassCompat][Core] GlassGuiThread: → PostLiveRootBackdropReapply(AppliedOnly)");
                                pfn(1);
                            }
                        }
                        if ((reloadFlags & kReloadRenderFlagRenderText) != 0)
                        {
                            if (const auto pfn = reinterpret_cast<GlassCoreVoidFn>(
                                    GetProcAddress(g_hCore, "GlassCore_ReloadRenderTextInkFromRegistry")))
                            {
                                DebugLog(DBG_IMPORTANT,
                                    L"[GlassCompat][Core] GlassGuiThread: → ReloadRenderTextInkFromRegistry");
                                pfn();
                            }
                        }
                        if ((reloadFlags & kReloadRenderFlagRootLiveColorizationApplied) != 0)
                        {
                            if (const auto pfn = reinterpret_cast<GlassCoreScopeLPARAMFn>(
                                    GetProcAddress(g_hCore, "GlassCore_PostLiveRootColorizationToAppliedRoots")))
                            {
                                const LPARAM liveRootScope =
                                    GlassShared::GlassPlatformTask::ReadReloadRootLiveScope();
                                DebugLog(DBG_IMPORTANT,
                                    L"[GlassCompat][Core] GlassGuiThread: → PostLiveRootColorizationToAppliedRoots scope=%ld",
                                    liveRootScope);
                                pfn(liveRootScope);
                            }
                        }
                        if ((reloadFlags & kReloadRenderFlagRootLiveThemePaint) != 0)
                        {
                            if (const auto pfn = reinterpret_cast<GlassCoreVoidFn>(
                                    GetProcAddress(g_hCore, "GlassCore_InvalidateThemedChromeOnTrackedRoots")))
                            {
                                DebugLog(DBG_IMPORTANT,
                                    L"[GlassCompat][Core] GlassGuiThread: → InvalidateThemedChromeOnTrackedRoots");
                                pfn();
                            }
                        }
                    }
                    if ((reloadFlags & kReloadRenderFlagTaskbarSwca) != 0)
                    {
                        if (const HMODULE hWndCompat = GetModuleHandleW(L"WndCompat.dll"))
                        {
                            using WndCompatVoidFn = void(WINAPI*)() noexcept;
                            if (const auto pfnTray = reinterpret_cast<WndCompatVoidFn>(
                                    GetProcAddress(hWndCompat, "WndCompat_ReapplyTaskbarBackdrops")))
                            {
                                DebugLog(DBG_IMPORTANT,
                                    L"[GlassCompat][Core] GlassGuiThread: → WndCompat_ReapplyTaskbarBackdrops");
                                pfnTray();
                            }
                        }
                    }
                    if ((reloadFlags & kReloadRenderFlagTaskbarXaml) != 0)
                    {
                        if (const HMODULE hTaskbar = GetModuleHandleW(L"TaskbarCompat.dll"))
                        {
                            using TaskbarVoidFn = void(WINAPI*)() noexcept;
                            if (const auto pfnTb = reinterpret_cast<TaskbarVoidFn>(
                                    GetProcAddress(hTaskbar, "TaskbarCompat_ReloadSettingsAndReapply")))
                            {
                                DebugLog(DBG_IMPORTANT,
                                    L"[GlassCompat][Core] GlassGuiThread: → TaskbarCompat_ReloadSettingsAndReapply");
                                pfnTb();
                            }
                        }
                        // CoreWindow (SEH/NC): окно не уничтожается при Hide — нужен reapply.
                        // paintPathXaml=false (DWM) → Restore как при Stop.
                        if (const HMODULE hUi = GetModuleHandleW(L"UICompat.dll"))
                        {
                            using UiVoidFn = void(WINAPI*)() noexcept;
                            if (const auto pfnUi = reinterpret_cast<UiVoidFn>(
                                    GetProcAddress(hUi, "UICompat_ReloadSettingsAndReapply")))
                            {
                                DebugLog(DBG_IMPORTANT,
                                    L"[GlassCompat][Core] GlassGuiThread: → UICompat_ReloadSettingsAndReapply");
                                pfnUi();
                            }
                        }
                    }
                    if ((reloadFlags & kReloadRenderFlagUiThemeBrushRefresh) != 0)
                    {
                        if (const HMODULE hUi = GetModuleHandleW(L"UICompat.dll"))
                        {
                            using UiVoidFn = void(WINAPI*)() noexcept;
                            if (const auto pfnUi = reinterpret_cast<UiVoidFn>(GetProcAddress(
                                    hUi, "UICompat_RefreshBrushesAfterThemeChange")))
                            {
                                DebugLog(
                                    DBG_IMPORTANT,
                                    L"[GlassCompat][Core] GlassGuiThread: → "
                                    L"UICompat_RefreshBrushesAfterThemeChange");
                                pfnUi();
                            }
                        }
                    }
                    if ((reloadFlags & kReloadRenderFlagAttachList) != 0)
                    {
                        DebugLog(DBG_IMPORTANT,
                            L"[GlassCompat][Core] GlassGuiThread: reload (gen=%lu) → AttachList",
                            static_cast<unsigned long>(gen));
                        ReloadAttachListFromRegistry();
                    }
                    // Не continue в обход post-drain StopEvent poll.
                    if (hPlatformStop && WaitForSingleObject(hPlatformStop, 0) == WAIT_OBJECT_0)
                    {
                        break;
                    }
                    continue;
                }
            }

            // Ограниченный drain: при лавине сообщений (Taskmgr) бесконечный PeekMessage
            // никогда не доходит до WM_QUIT/Stop poll (H28).
            // H-R2: в SEH сначала снимаем WM_QUIT (host_post), иначе XAML Dispatch
            // держит GUI секунды после stop.
            bool quit = false;
            MSG quitMsg{};
            if (PeekMessageW(&quitMsg, nullptr, WM_QUIT, WM_QUIT, PM_REMOVE))
            {
                quit = true;
            }
            int pumped = 0;
            constexpr int kMaxPumpPerTurn = 32;
            while (!quit && pumped < kMaxPumpPerTurn && PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE))
            {
                ++pumped;
                if (msg.message == WM_QUIT) { quit = true; break; }
                if (msg.message == GlassCompatMsg::WM_GLASS_MODULES_REINJECT)
                {
                    const bool isExplorer =
                        _wcsicmp(GetProcessNameLower().c_str(), L"explorer.exe") == 0;
                    if (isExplorer)
                    {
                        continue;
                    }
                    if (softModuleUnloadDone &&
                        !g_initDone.load(std::memory_order_acquire) &&
                        GlassShared::GlassPlatformTask::IsGlassPlatformRunning())
                    {
                        DoInitialize(g_hSelf);
                        softModuleUnloadDone = false;
                        g_softModulesUnloaded.store(false, std::memory_order_release);
                        g_initDone.store(true, std::memory_order_release);
                    }
                    continue;
                }
                if (msg.message == GlassCompatMsg::WM_GLASS_ENSURE_TASKBAR_COMPAT)
                {
                    TryLoadAndInitTaskbarCompat();
                    continue;
                }
                if (msg.message == GlassCompatMsg::WM_GLASS_ENSURE_EXPLORER_COMPAT)
                {
                    TryLoadAndInitExplorerCompat();
                    continue;
                }
                if (msg.message == GlassCompatMsg::WM_GLASS_ENSURE_UI_COMPAT)
                {
                    TryLoadAndInitUICompat();
                    continue;
                }
                if (msg.message == GlassCompatMsg::WM_GLASS_COREWINDOW_ATTACH_EXISTING)
                {
                    // HR16: после initDone / eager Refresh — патч уже существующих cloaked CW.
                    // H49: не из DoInitialize синхронно; только post на GUI.
                    TryLoadAndInitUICompat();
                    if (g_hWndCompat)
                    {
                        using AttachExistingFn = void(WINAPI*)();
                        static AttachExistingFn s_pfn = nullptr;
                        if (!s_pfn)
                        {
                            s_pfn = reinterpret_cast<AttachExistingFn>(
                                GetProcAddress(g_hWndCompat, "WndCompat_AttachExistingCoreWindows"));
                        }
                        if (s_pfn)
                            s_pfn();
                    }
                    continue;
                }
                if (msg.message == GlassCompatMsg::WM_GLASS_COREWINDOW_REMOTE_SHOW)
                {
                    const HWND cwHwnd = reinterpret_cast<HWND>(msg.wParam);
                    BOOL cloaked = FALSE;
                    const bool isCloaked =
                        cwHwnd
                        && SUCCEEDED(DwmGetWindowAttribute(
                            cwHwnd, DWMWA_CLOAKED, &cloaked, sizeof(cloaked)))
                        && cloaked != FALSE;
                    // HR16: cloaked OK (системная анимация). Destroyed / невидимый без cloak — skip.
                    if (!cwHwnd || !IsWindow(cwHwnd))
                        continue;
                    if (!isCloaked && !IsWindowVisible(cwHwnd))
                        continue;
                    TryLoadAndInitUICompat();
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
                        {
                            pfn(
                                EVENT_OBJECT_SHOW,
                                cwHwnd,
                                OBJID_WINDOW,
                                CHILDID_SELF,
                                GetCurrentThreadId(),
                                GetTickCount());
                        }
                    }
                    continue;
                }
                // HR3 SEH: DispatchMessage в XAML/COM после NC держит GUI —
                // нет poll Stop/force-flag (лог: host_post ok, нет loop_exit).
                if (cwHostGui)
                    continue;
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
            if (quit)
            {
                break;
            }

            // MsgWait при непустой очереди возвращает "есть сообщения" и НЕ сообщает
            // о сигнале wait-объектов. После drain обязательно проверяем StopEvent.
            if (hPlatformStop && WaitForSingleObject(hPlatformStop, 0) == WAIT_OBJECT_0)
            {
                DebugLog(L"[GlassCompat][Core] GlassGuiThread: stop event (post-drain poll), initiating shutdown");
                break;
            }

            // Наблюдение за хостом выполняется всегда:
            // это покрывает ручной stop задачи в Планировщике, когда /stop может не вызываться.
            HostLivenessReason lr = HostLivenessReason::Alive;
            if (!CheckHostAlive(hostWatchPid, hostWatchProcess, lr))
            {
                // H51/H52: AppContainer SEH — OpenProcess/PID watch ложно «убивает» хост
                // (лог: hostLiveness:true @55855, host_stop @60016). Пока StopEvent жив и
                // не сигнален — только Stop/WM_QUIT; иначе ранний ExecuteShutdown + UI residual.
                //
                // Бесконечный сброс счётчика больше не запирает процесс: настоящая смерть
                // хоста приходит отдельным сигналом через мьютекс HostAlive выше.
                const bool cwDeferToStop =
                    Shared::RootBackdropPolicy::IsCoreWindowHostProcess()
                    && hPlatformStop
                    && WaitForSingleObject(hPlatformStop, 0) != WAIT_OBJECT_0;
                if (cwDeferToStop)
                {
                    hostDeadConfirmTicks = 0;
                }
                else
                {
                    ++hostDeadConfirmTicks;
                    if (hostDeadConfirmTicks >= kHostDeadConfirmNeed)
                    {
                        shutdownByHostLiveness = true;
                        hostDeadReason = lr;
                            DebugLog(DBG_IMPORTANT,
                            L"[GlassCompat][HostWatch] host dead detected: reason=%s pid=%lu",
                            HostLivenessReasonToString(lr),
                            static_cast<unsigned long>(hostWatchPid));
                        break;
                    }
                }
            }
            else
            {
                hostDeadConfirmTicks = 0;
            }
        }

        if (pReloadGenView)
            UnmapViewOfFile(pReloadGenView);
        if (pReloadFlagsView)
            UnmapViewOfFile(pReloadFlagsView);
        if (hReloadGenMap)
            CloseHandle(hReloadGenMap);
        if (hReloadFlagsMap)
            CloseHandle(hReloadFlagsMap);
        if (hStopQuitCancel)
            SetEvent(hStopQuitCancel);
        if (hStopQuitThread)
        {
            WaitForSingleObject(hStopQuitThread, 2000);
            CloseHandle(hStopQuitThread);
            hStopQuitThread = nullptr;
        }
        if (hStopQuitCancel)
        {
            CloseHandle(hStopQuitCancel);
            hStopQuitCancel = nullptr;
        }
        if (hPlatformStop) CloseHandle(hPlatformStop);
        if (hHostAlive) CloseHandle(hHostAlive);
        if (hUnloadRequest) CloseHandle(hUnloadRequest);
        if (hReloadSemaphore) CloseHandle(hReloadSemaphore);
        if (hostWatchProcess) CloseHandle(hostWatchProcess);
        // hHostShutdownEarly держим до Wait после COMPLETE (H71).

        bool expectedShutdownStart = false;
        if (g_shutdownStarted.compare_exchange_strong(
                expectedShutdownStart, true, std::memory_order_acq_rel, std::memory_order_acquire))
        {
            if (shutdownByHostLiveness)
            {
                DebugLog(DBG_IMPORTANT,
                    L"[GlassCompat][Core] GlassGuiThread: stopping by HostLivenessLost (reason=%s)",
                    HostLivenessReasonToString(hostDeadReason));
            }
            // Soft unload уже снимал peer-модули — полный ExecuteShutdown не нужен.
            // UICompat мог вернуться через Ensure после soft → добить Restore/Unadvise.
            if (!softModuleUnloadDone)
            {
                ExecuteShutdown();
            }
            else if (GetModuleHandleW(L"UICompat.dll"))
            {
                DebugLog(L"[GlassCompat][Core] GlassGuiThread: soft-done — UICompat_Shutdown residual");
                if (const HMODULE hUi = GetModuleHandleW(L"UICompat.dll"))
                {
                    using UiShutdownFn = BOOL(WINAPI*)();
                    if (const auto pfn = reinterpret_cast<UiShutdownFn>(
                            GetProcAddress(hUi, "UICompat_Shutdown")))
                        (void)pfn();
                }
            }
        }
        else
        {
            DebugLog(DBG_WARNING,
                L"[GlassCompat][Core] GlassGuiThread: secondary stop trigger ignored (shutdown already started)");
        }

        g_shutdownComplete.store(true, std::memory_order_release);
        if (g_shutdownEvent)
            SetEvent(g_shutdownEvent);

        DebugLog(L"[GlassCompat][Core] GlassGuiThread: shutdown complete");

#if defined(GLASS_ENABLE_LOGGING) && !defined(GLASS_LOG_SERVER) && defined(_DEBUG)
        Shared::Log::GlassLogClient::Instance().Stop();
#endif

        // H71: path=1 ждёт HostShutdown на handle, открытом при старте GUI-потока.
        // Не OpenEvent после COMPLETE (H70 → WAIT_FAILED, гонка с Close на хосте).
        // H51: даже при HostLivenessLost ждём, если HostShutdown ещё не сигнален —
        // иначе ложный OpenProcessFailed в AppContainer даёт FreeSelf до Unhook.
        // Не ReadHostPid()==0 как успех (H55/H56). Без DispatchMessage (H68/H69).
        {
            if (hHostShutdownEarly)
            {
                // здесь процесс висит 30 с, держа GlassCompat (наблюдение «модуль остался»).
                const BOOL already = (WaitForSingleObject(hHostShutdownEarly, 0) == WAIT_OBJECT_0);
                if (!already)
                    (void)WaitForSingleObject(hHostShutdownEarly, 30000);
                CloseHandle(hHostShutdownEarly);
                hHostShutdownEarly = nullptr;
            }

            // H72: после HostShutdown OS-pin ещё может быть — будим ВСЕ потоки процесса
            // (WM_NULL) + WinEvent-callback targets, плюс alertable SleepEx (как 23.07: 8 раундов).
            constexpr int drainRounds = 8;
            for (int round = 0; round < drainRounds; ++round)
            {
                (void)WakeAllProcessThreadsWmNull();
                (void)WakeWinEventCallbackThreads();
                SleepEx(50, TRUE);
            }
        }

        InterlockedExchange(
            reinterpret_cast<volatile LONG*>(&GlassCompat_GuiThreadId), 0);

        // FreeLibraryAndExitThread — атомарно освобождает нашу явную ссылку на GlassCompat.dll
        // и завершает поток. Это единственный безопасный способ: нельзя вызвать FreeLibrary
        // и затем return, так как после FreeLibrary DLL может быть немедленно размапирована
        // и код ниже окажется недоступен.
        //
        // К моменту вызова ExecuteShutdown() уже завершён, все in-flight вызовы
        // GlassCompat_WinEventProc закончились (UnhookWinEvent снял хук до или во время
        // нашего shutdown). Поэтому падение рефкаунта до 0 здесь безопасно.
        if (hSelfRef)
            FreeSelfAndExitThread(hSelfRef, 1);

        return 0;
    }

    void StartCwUnloadWatcher() noexcept
    {
        static GlassOnce s_cwUnloadOnce;
        GlassCallOnce(s_cwUnloadOnce, []() noexcept
        {
            if (!Shared::RootBackdropPolicy::IsCoreWindowHostProcess())
                return;

            HMODULE hRef = nullptr;
            if (!GetModuleHandleExW(
                    GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
                    reinterpret_cast<LPCWSTR>(&StartCwUnloadWatcher),
                    &hRef))
            {
                return;
            }

            HANDLE hThread = CreateThread(
                nullptr,
                0,
                [](LPVOID pv) -> DWORD
                {
                    const HMODULE hPin = static_cast<HMODULE>(pv);

                    HANDLE hStop = OpenEventW(SYNCHRONIZE, FALSE, kStopEventName);
                    // H54: Stop Wait в SEH не будит — ждём ещё Local\GlassCompat.CwForce.<pid>.
                    wchar_t forceName[80]{};
                    swprintf_s(
                        forceName,
                        L"Local\\GlassCompat.CwForce.%u",
                        GetCurrentProcessId());
                    HANDLE hForce = OpenEventW(SYNCHRONIZE, FALSE, forceName);

                    // Named Wait в SEH ненадёжен (force open ok, SetEvent не будит).
                    // HR5: только poll Stop/Force/flag — без WaitForMultipleObjects
                    // (лог: flag=1 WPM, wake через ~10s только по stop).
                    DWORD wake = WAIT_TIMEOUT;
                    const char* wakeSrc = "complete";
                    for (;;)
                    {
                        if (InterlockedCompareExchange(&GlassCompat_CwForceUnloadFlag, 0, 0) != 0)
                        {
                            wakeSrc = "wpm_flag";
                            wake = 0;
                            break;
                        }
                        if (!hForce)
                            hForce = OpenEventW(SYNCHRONIZE, FALSE, forceName);
                        if (hStop && WaitForSingleObject(hStop, 0) == WAIT_OBJECT_0)
                        {
                            wakeSrc = "stop";
                            wake = 0;
                            break;
                        }
                        if (hForce && WaitForSingleObject(hForce, 0) == WAIT_OBJECT_0)
                        {
                            wakeSrc = "force";
                            wake = 0;
                            break;
                        }
                        if (g_shutdownComplete.load(std::memory_order_acquire))
                        {
                            wakeSrc = "complete";
                            break;
                        }
                        if (ReadHostPid() == 0)
                        {
                            wakeSrc = "pid_gone";
                            break;
                        }
                        Sleep(50);
                    }
                    if (hStop)
                        CloseHandle(hStop);
                    if (hForce)
                        CloseHandle(hForce);


                    // HR3: сначала WM_QUIT, потом лог — CreateFile в AC раньше
                    // блокировал PostThreadMessage (нет stop_seen / residual SEH).
                    if (g_guiThreadId != 0)
                        (void)PostThreadMessageW(g_guiThreadId, WM_QUIT, 0, 0);

                    // H54: SEH теперь видит Stop (wake:stop) и доходит до ExecuteShutdown,
                    // но FreeSelf ещё ждёт HostShutdown+H72 (~секунды). Watcher не
                    // TerminateThread(GUI) и не FLAET, пока GUI жив — иначе AV в
                    // <Unloaded_GlassCompat> (ShellHost dump 18.08).
                    const bool shutdownAlready =
                        g_shutdownStarted.load(std::memory_order_acquire)
                        || g_shutdownComplete.load(std::memory_order_acquire);
                    const int waitIters = shutdownAlready ? 600 : 120; // 30s / 6s
                    for (int i = 0; i < waitIters; ++i)
                    {
                        if (g_shutdownComplete.load(std::memory_order_acquire))
                        {
                            FreeLibrary(hPin);
                            return 0;
                        }
                        if (GetModuleHandleW(L"GlassCompat.dll") == nullptr)
                        {
                            FreeLibrary(hPin);
                            return 0;
                        }
                        // GUI уже в path=1 — не форсим.
                        if (g_shutdownStarted.load(std::memory_order_acquire) && i + 1 == waitIters)
                            break;
                        Sleep(50);
                    }

                    if (g_shutdownStarted.load(std::memory_order_acquire)
                        || g_shutdownComplete.load(std::memory_order_acquire))
                    {
                        for (int i = 0; i < 600; ++i)
                        {
                            if (g_shutdownComplete.load(std::memory_order_acquire)
                                || GetModuleHandleW(L"GlassCompat.dll") == nullptr)
                                break;
                            Sleep(50);
                        }
                        FreeLibrary(hPin);
                        return 0;
                    }

                    bool expected = false;
                    if (g_shutdownStarted.compare_exchange_strong(
                            expected, true, std::memory_order_acq_rel, std::memory_order_acquire))
                    {
                        ExecuteShutdown();
                    }

                    // HostShutdown обычно уже signaled (ForceUnload после него на хосте).
                    if (HANDLE hHs = OpenEventW(
                            SYNCHRONIZE,
                            FALSE,
                            GlassShared::GlassPlatformTask::kHostShutdownEventName))
                    {
                        (void)WaitForSingleObject(hHs, 5000);
                        CloseHandle(hHs);
                    }

                    const DWORD guiTid = g_guiThreadId;
                    if (guiTid != 0)
                    {
                        (void)PostThreadMessageW(guiTid, WM_QUIT, 0, 0);
                        (void)WakeAllProcessThreadsWmNull();
                        (void)WakeWinEventCallbackThreads();
                        if (HANDLE hGui = OpenThread(
                                THREAD_QUERY_INFORMATION | SYNCHRONIZE, FALSE, guiTid))
                        {
                            for (int i = 0; i < 40; ++i)
                            {
                                DWORD ec = 0;
                                if (!GetExitCodeThread(hGui, &ec) || ec != STILL_ACTIVE)
                                    break;
                                if (g_shutdownComplete.load(std::memory_order_acquire)
                                    || GetModuleHandleW(L"GlassCompat.dll") == nullptr)
                                    break;
                                (void)PostThreadMessageW(guiTid, WM_QUIT, 0, 0);
                                (void)WakeWinEventCallbackThreads();
                                Sleep(50);
                            }
                            CloseHandle(hGui);
                        }
                    }

                    // GUI сам path=1 FreeSelf, либо ещё жив — FLAET из watcher запрещён.
                    if (g_shutdownComplete.load(std::memory_order_acquire)
                        || GetModuleHandleW(L"GlassCompat.dll") == nullptr
                        || GlassCompat_GuiThreadId != 0)
                    {
                        DebugLog(
                            DBG_IMPORTANT,
                            L"[GlassCompat][CW] watcher skip FreeSelf (complete=%d loaded=%d guiTid=%u)",
                            g_shutdownComplete.load(std::memory_order_acquire) ? 1 : 0,
                            GetModuleHandleW(L"GlassCompat.dll") ? 1 : 0,
                            static_cast<unsigned>(GlassCompat_GuiThreadId));
                        FreeLibrary(hPin);
                        return 0;
                    }

                    g_shutdownComplete.store(true, std::memory_order_release);
                    if (g_shutdownEvent)
                        SetEvent(g_shutdownEvent);

                    FreeSelfAndExitThread(hPin, 1);
                    return 0;
                },
                hRef,
                0,
                nullptr);

            if (!hThread)
            {
                FreeLibrary(hRef);
                return;
            }
            CloseHandle(hThread);
        });
    }

    ULONGLONG g_bootEntryTickMs = 0;
    ULONGLONG g_lastGuiCreateMs = 0;
    ULONGLONG g_lastGuiLogMs = 0;
    void StartGuiThreadIfNeeded()
    {
        // Если FreeLibraryAndExitThread снял наш pin, но OS-pin остался (Taskmgr),
        // DLL жива со static-состоянием и мёртвым GUI-потоком — без resurrect
        // второй Stop никогда не получит watcher (H27).
        if (g_guiThreadHandle)
        {
            const DWORD wr = WaitForSingleObject(g_guiThreadHandle, 0);
            if (wr == WAIT_TIMEOUT)
                return;

            CloseHandle(g_guiThreadHandle);
            g_guiThreadHandle = nullptr;
            g_guiThreadId = 0;
        }

        g_shutdownStarted.store(false, std::memory_order_release);
        g_shutdownComplete.store(false, std::memory_order_release);
        if (!g_shutdownEvent)
            g_shutdownEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        else
            ResetEvent(g_shutdownEvent);

        const ULONGLONG tGuiCreate0 = GetTickCount64();
        g_guiThreadHandle = CreateThread(
            nullptr,
            0,
            GlassGuiThreadProc,
            nullptr,
            0,
            &g_guiThreadId
        );
        g_lastGuiCreateMs = GetTickCount64() - tGuiCreate0;

        if (!g_guiThreadHandle)
        {
            DebugLog(L"[GlassCompat][Core] FAILED to create GlassGuiThread");
            // R11/5.2: без GUI-потока у процесса не было бы ни ожидания StopEvent,
            // ни abandoned HostAlive — DLL осталась бы висеть до смерти процесса.
            // MinimalUnloadWatcher даёт liveness-ожидание любому процессу с нашей DLL.
            StartMinimalUnloadWatcher(1);
        }
        else
        {
            const ULONGLONG tGuiLog0 = GetTickCount64();
            DebugLog(L"[GlassCompat][Core] GlassGuiThread created");
            g_lastGuiLogMs = GetTickCount64() - tGuiLog0;
        }
    }
}
