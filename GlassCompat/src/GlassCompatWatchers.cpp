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

// Выделено из GlassCompat.cpp (стадия 3 распиловки): minimal-unload watcher и attach-watcher.
// Общие глобалы и функции ядра — GlassCompatInternal.h.
using namespace GlassCompat::Detail;

namespace GlassCompat::Detail
{
    // INCONTEXT грузит DLL даже в Forbidden/BlockList процессы без GlassGuiThread.
    // Без явного pin+Stop-watcher OS-pin часто остаётся (Taskmgr: mode=0, 7k WinEvent без FreeSelf).
    void LogMinimalUnload(const wchar_t* fmt, ...) noexcept
    {
        wchar_t buf[384]{};
        va_list args;
        va_start(args, fmt);
        _vsnwprintf_s(buf, _TRUNCATE, fmt, args);
        va_end(args);
        OutputDebugStringW(buf);
        OutputDebugStringW(L"\n");
        // Без DebugLog: иначе path=2 поднимает pipe-воркер в BlockList-процессах
        // (msedgewebview2/taskhostw), и при reboot joinable std::thread даёт abort().
    }

    struct MinimalUnloadPack
    {
        HMODULE module{};
        ULONGLONG path{};
    };

    // DIAG-3: субтики EnsureAttachWatcher/StartMinimalUnloadWatcher (читаются
    // в строке Initialize: END). Объявлены здесь — выше использований в MUW/watcher (doinit выше — через extern).
    // Перезаписываются при каждом вызове; для SEH вызов один (из DllMain).
    // S3/D3r: атомарные — пишут стартер-поток watcher (S3) / bootstrap-поток,
    // читают Initialize: END и doinit на GUI-потоке. Порядок дефолтный (DIAG, единицы чтений).
    std::atomic<ULONGLONG> g_ewCheckMs{0};
    std::atomic<ULONGLONG> g_ewSlotMs{0};
    std::atomic<ULONGLONG> g_ewCreateMs{0};

    void StartMinimalUnloadWatcher(ULONGLONG path) noexcept
    {
        const ULONGLONG tMUW0 = GetTickCount64();
        // R12c: регистрация слота отделена от создания потока. Раньше всё лежало внутри
        // GlassCallOnce (INIT_ONCE), и первый вызов (страховка path=4 из DllMain) навсегда «съедал»
        // право записать более точный путь. Из-за этого процессы из ProcessBlockList и
        // Forbidden больше не помечались Rejected* и пропадали из списка «отвергнутых».
        // Теперь поток создаётся один раз, а слот уточняется при каждом обращении
        // (path=2/3 перекрывает path=4, обратное — нет).
        {
            bool hasSlot = false;
            Shared::InjectProcessMap::Slot slotProbe{};
            {
                static Shared::InjectProcessMap::Slot s_slots[Shared::InjectProcessMap::kSlotCount];
                DWORD slotCount = 0;
                if (Shared::InjectProcessMap::TryReadSlots(
                        s_slots, Shared::InjectProcessMap::kSlotCount, &slotCount))
                {
                    const DWORD self = GetCurrentProcessId();
                    for (DWORD i = 0; i < slotCount; ++i)
                    {
                        if (s_slots[i].pid == self)
                        {
                            hasSlot = true;
                            slotProbe = s_slots[i];
                            break;
                        }
                    }
                }
            }

            // path=4 пишет только «записи нет вовсе»; 2/3 — точнее страховки и перекрывают её.
            const bool watcherOnly = (path == 4);
            const bool slotIsRejected =
                hasSlot && (slotProbe.kind == Shared::InjectProcessMap::Kind::RejectedBlockList
                            || slotProbe.kind == Shared::InjectProcessMap::Kind::RejectedForbidden);
            const bool needWrite = !hasSlot || (!watcherOnly && !slotIsRejected);

            if (needWrite)
            {
                const auto kind = watcherOnly
                    ? Shared::InjectProcessMap::Kind::ActiveGui
                    : ((path == 3) ? Shared::InjectProcessMap::Kind::RejectedForbidden
                                   : Shared::InjectProcessMap::Kind::RejectedBlockList);
                InjectMapUpsert(
                    kind,
                    static_cast<std::uint8_t>(watcherOnly ? 1 : path),
                    Shared::InjectProcessMap::State::Alive,
                    watcherOnly ? CurrentModuleBits()
                                : Shared::InjectProcessMap::ModuleCompat);
            }
        }

        g_ewSlotMs.store(GetTickCount64() - tMUW0);
        const ULONGLONG tMUW1 = GetTickCount64();
        static GlassOnce s_minimalUnloadOnce;
        GlassCallOnce(s_minimalUnloadOnce, [path]() noexcept
        {
            HMODULE hRef = nullptr;
            if (!GetModuleHandleExW(
                    GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
                    reinterpret_cast<LPCWSTR>(&StartMinimalUnloadWatcher),
                    &hRef))
            {
                return;
            }

            auto* pack = new (std::nothrow) MinimalUnloadPack{ hRef, path };
            if (!pack)
            {
                FreeLibrary(hRef);
                return;
            }

            HANDLE hThread = CreateThread(
                nullptr,
                0,
                [](LPVOID pv) -> DWORD
                {
                    auto* p = static_cast<MinimalUnloadPack*>(pv);
                    const HMODULE hMod = p->module;
                    const ULONGLONG watcherPath = p->path;
                    delete p;

                    const std::wstring exe = GetProcessNameLower();
                    LogMinimalUnload(
                        L"[GlassCompat][MinimalUnload] start pid=%u exe=%s path=%llu",
                        GetCurrentProcessId(),
                        exe.c_str(),
                        watcherPath);

                    HANDLE hStop = OpenEventW(SYNCHRONIZE, FALSE, kStopEventName);
                    HANDLE hUnload = Shared::InjectProcessMap::CreateUnloadRequestEvent(nullptr);
                    HANDLE hHostShutdown = OpenEventW(
                        SYNCHRONIZE,
                        FALSE,
                        GlassShared::GlassPlatformTask::kHostShutdownEventName);
                    // Dead-man switch: при убитом хосте StopEvent и HostShutdown не придут
                    // никогда, и watcher висел до таймаута в каждом процессе.
                    HANDLE hHostAlive = OpenMutexW(
                        SYNCHRONIZE,
                        FALSE,
                        GlassShared::GlassPlatformTask::kHostAliveMutexName);
                    if (hStop || hUnload || hHostAlive)
                    {
                        HANDLE waits[3]{};
                        DWORD n = 0;
                        unsigned stopIdx = UINT_MAX;
                        unsigned unloadIdx = UINT_MAX;
                        unsigned hostAliveIdx = UINT_MAX;
                        if (hStop)
                        {
                            stopIdx = n;
                            waits[n++] = hStop;
                        }
                        if (hUnload)
                        {
                            unloadIdx = n;
                            waits[n++] = hUnload;
                        }
                        if (hHostAlive)
                        {
                            hostAliveIdx = n;
                            waits[n++] = hHostAlive;
                        }

                        const DWORD wr = WaitForMultipleObjects(n, waits, FALSE, INFINITE);
                        const unsigned signaled = (wr >= WAIT_ABANDONED_0 && wr < WAIT_ABANDONED_0 + n)
                            ? (wr - WAIT_ABANDONED_0)
                            : (wr - WAIT_OBJECT_0);
                        const bool fromUnload =
                            (unloadIdx != UINT_MAX && signaled == unloadIdx);
                        const bool hostDead =
                            (hostAliveIdx != UINT_MAX && signaled == hostAliveIdx);
                        if (hostDead)
                        {
                            // Передать сигнал следующему ожидающему процессу.
                            (void)ReleaseMutex(hHostAlive);
                                }

                        const wchar_t* trigger = L"stop";
                        if (wr == WAIT_FAILED)
                            trigger = L"wait_failed";
                        else if (hostDead)
                            trigger = L"hostAlive";
                        else if (fromUnload)
                            trigger = L"unload";
                        LogMinimalUnload(
                            L"[GlassCompat][MinimalUnload] wake trigger=%s hostDead=%d fromUnload=%d wr=0x%08X",
                            trigger,
                            hostDead ? 1 : 0,
                            fromUnload ? 1 : 0,
                            wr);

                        if (hStop)
                            CloseHandle(hStop);
                        if (hUnload)
                            CloseHandle(hUnload);

                        // R12: path=4 — страховка на случай, когда Initialize не приходил.
                        // Если за это время GUI-поток всё-таки поднялся, выгрузкой
                        // занимается он; watcher отдаёт свою pin-ссылку и уходит.
                        if (watcherPath == 4 && g_guiThreadId != 0)
                        {
                            FreeLibraryAndExitThread(hMod, 0);
                        }

                        (void)Shared::InjectProcessMap::TrySetState(
                            GetCurrentProcessId(),
                            Shared::InjectProcessMap::State::Unloading);

                        // H58: на глобальном Stop ждём HostShutdown; per-PID unload — FreeSelf сразу.
                        // Хост уже мёртв — HostShutdown не придёт, ждать нечего.
                        if (!fromUnload && !hostDead && hHostShutdown)
                        {
                            HANDLE shutdownWaits[2]{ hHostShutdown, hHostAlive };
                            const DWORD n2 = hHostAlive ? 2u : 1u;
                            const DWORD sr =
                                WaitForMultipleObjects(n2, shutdownWaits, FALSE, 30000);
                            if (hHostAlive
                                && (sr == WAIT_OBJECT_0 + 1 || sr == WAIT_ABANDONED_0 + 1))
                            {
                                (void)ReleaseMutex(hHostAlive);
                            }
                            LogMinimalUnload(
                                L"[GlassCompat][MinimalUnload] HostShutdown wait result=0x%08X",
                                sr);
                        }
                        else
                        {
                            LogMinimalUnload(
                                L"[GlassCompat][MinimalUnload] HostShutdown wait skipped hostDead=%d fromUnload=%d hasEvent=%d",
                                hostDead ? 1 : 0,
                                fromUnload ? 1 : 0,
                                hHostShutdown ? 1 : 0);
                        }

                        (void)WakeWinEventCallbackThreads();
                        DrainBeforeFreeSelf();
                    }
                    else
                    {
                        LogMinimalUnload(
                            L"[GlassCompat][MinimalUnload] fallback PID poll (no Stop/Unload/HostAlive handles)");
                        while (ReadHostPid() != 0)
                            Sleep(500);
                        LogMinimalUnload(
                            L"[GlassCompat][MinimalUnload] wake trigger=pid_gone");
                    }
                    if (hHostShutdown)
                        CloseHandle(hHostShutdown);
                    if (hHostAlive)
                        CloseHandle(hHostAlive);

#if defined(GLASS_ENABLE_LOGGING) && !defined(GLASS_LOG_SERVER)
                    Shared::Log::GlassLogClient::Instance().Stop();
#endif
                    LogMinimalUnload(
                        L"[GlassCompat][MinimalUnload] FreeSelf path=%llu pid=%u",
                        watcherPath,
                        GetCurrentProcessId());
                    FreeSelfAndExitThread(hMod, watcherPath);
                    // FreeSelf мог вернуться (живой воркер лога — модуль
                    // остаётся): поток выходит, pin hMod держит DLL.
                    return 0;
                },
                pack,
                0,
                nullptr);

            if (!hThread)
            {
                FreeLibrary(hRef);
                delete pack;
                return;
            }
            CloseHandle(hThread);
        });
        g_ewCreateMs.store(GetTickCount64() - tMUW1);
    }

    // DIAG-2: субтики Initialize/Bootstrap (читаются в строке Initialize: END).
    // Пишет только поток-победитель CAS g_initialized; гонок нет.
}

namespace GlassCompat
{
    // R12: процесс получил DLL (обычно через глобальный WinEvent-хук), но WinEventProc
    // ещё ни разу не вызывался — GlassCompat::Initialize не выполнялся, значит нет ни
    // GUI-потока, ни minimal watcher'а. После стопа такой процесс не выгрузит модули
    // никогда (прогон 12: DllHost 32120 — attach_gate + pin_acq и тишина до конца лога).
    // Ставим watcher path=4 здесь же: он ждёт StopEvent/HostAlive и выгружает модуль.
    void EnsureAttachWatcher() noexcept
    {
        const ULONGLONG tEW0 = GetTickCount64();
        if (g_guiThreadId != 0)
            return;

        // Хост и короткоживущие агенты (rundll32 /stop,/forceUnload) управляют
        // своей выгрузкой сами — лишний watcher там только мешает (двойной FreeSelf).
        const DWORD hostPid = ReadHostPid();
        if (hostPid != 0 && hostPid == GetCurrentProcessId())
            return;
        if (IsShortLivedGlassCompatProcess())
            return;

        // rundll32 — это всегда наш хост (/start) или короткоживущий агент
        // (/stop,/forceUnload): у них своя выгрузка. В момент DllMain хост
        // мог ещё не записать HostPid, поэтому проверяем по имени процесса.
        {
            wchar_t exePath[MAX_PATH]{};
            const DWORD exeLen = GetModuleFileNameW(nullptr, exePath, _countof(exePath));
            const wchar_t* leaf = exePath;
            for (DWORD i = exeLen; i > 0; --i)
            {
                if (exePath[i - 1] == L'\\' || exePath[i - 1] == L'/')
                {
                    leaf = exePath + i;
                    break;
                }
            }
            if (_wcsicmp(leaf, L"rundll32.exe") == 0)
                return;
        }

        if (ProcessBlockList::IsBlocked(GetProcessNameLower()))
        {
            g_ewCheckMs.store(GetTickCount64() - tEW0);
            StartMinimalUnloadWatcher(2);
            return;
        }

        g_ewCheckMs.store(GetTickCount64() - tEW0);
        StartMinimalUnloadWatcher(4);
    }

    // S3 (NC latency): EnsureAttachWatcher стоил ~0.9 с ВНУТРИ DllMain под loader
    // lock (холодный SEH), сериализуя inject-путь. Выносим в стартер-поток:
    // DllMain возвращается через мс, watcher догоняет параллельно с пост-загрузкой
    // хоста и bootstrap. Проигрыш гонки с GUI-потоком = штатный early-return
    // (DoInitialize сам пишет слот ActiveGui; выгрузкой владеет GUI-поток).
    // CreateThread здесь уже использовался (StartMinimalUnloadWatcher) — новых
    // рисков нет. Fallback при отказе CreateThread = сегодняшнее поведение.
    DWORD WINAPI AttachWatcherStarterProc(LPVOID) noexcept
    {
        EnsureAttachWatcher();
        return 0;
    }

    void EnsureAttachWatcherDeferred() noexcept
    {
        const HANDLE hStarter = CreateThread(
            nullptr, 0, AttachWatcherStarterProc, nullptr, 0, nullptr);
        if (hStarter)
            CloseHandle(hStarter);
        else
            EnsureAttachWatcher();
    }

}
