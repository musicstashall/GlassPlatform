#include "CompatPch.h"
#include "GlassCompat.h"
#include "GlassCompatInternal.h"
#include <UnloadResult.h>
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

// Выделено из GlassCompat.cpp (стадия 1 распиловки): ядро shutdown.
// Общие глобалы и функции ядра — GlassCompatInternal.h.
namespace GlassCompat::Detail
{
    // ---------------- Ядро shutdown (выполняется в GUI‑потоке) ----------------

    static void ReportUnloadResult(DWORD pid, UnloadResult result)
    {
        // Результат выгрузки уходит в слот InjectProcessMap. Отдельного
        // legacy-канала (mapping/событие) больше нет: его создателя и
        // слушателей в репозитории не было, он только давал WARN err=2
        // на каждом штатном стопе.
        (void)Shared::InjectProcessMap::TrySetUnloadResult(
            pid, static_cast<std::uint32_t>(result));
    }

    // S4: зачистка живых окон наших HWND_MESSAGE-классов перед FreeLibrary.
    // Use-after-unload (stale WndProc → CFG fail, explorer.exe.10148.dmp):
    // каждое найденное окно — best-effort destroy.
    // Вызывать ДО FreeLibrary соответствующего модуля, пока его код на месте.
    void AuditGlassMessageWindowsBeforeFree(
        const wchar_t* modTag,
        HMODULE hMod,
        const wchar_t* const* classes,
        size_t classCount) noexcept
    {
        if (!modTag || !classes || classCount == 0)
            return;
        const DWORD curTid = GetCurrentThreadId();
        for (size_t ci = 0; ci < classCount; ++ci)
        {
            const wchar_t* cls = classes[ci];
            if (!cls || !cls[0])
                continue;
            int stuckTotal = 0;
            HWND prev = nullptr;
            for (int i = 0; i < 128; ++i)
            {
                // Итерация через hwndChildAfter — иначе вечный цикл на первом окне.
                const HWND h = FindWindowExW(HWND_MESSAGE, prev, cls, nullptr);
                if (!h || !IsWindow(h))
                    break;
                DWORD wndTid = 0;
                GetWindowThreadProcessId(h, &wndTid);
                if (wndTid != 0 && wndTid == curTid)
                {
                    (void)DestroyWindow(h);
                }
                else
                {
                    // Чужой поток: WM_CLOSE → DefWindowProc → DestroyWindow на владельце.
                    DWORD_PTR result = 0;
                    (void)SendMessageTimeoutW(h, WM_CLOSE, 0, 0,
                        SMTO_ABORTIFHUNG, 2000, &result);
                }
                if (IsWindow(h))
                {
                    // Не сносится (поток висит/игнорирует WM_CLOSE): идём дальше,
                    // после 3 таких — стоп.
                    prev = h; // шаг вперёд мимо несносимого
                    if (++stuckTotal >= 3)
                        break;
                }
                else
                {
                    prev = nullptr; // список сдвинулся — сначала
                }
            }
            // Примечание: Unregister оставшихся классов — владелец DLL Stop, не здесь.
            (void)hMod;
        }
    }

    // выгружаемого модуля. Важно: один только GWLP_WNDPROC ничего не показывает, если субкласс
    // ставился через SetWindowSubclass — тогда GWLP_WNDPROC = thunk comctl32, а наши проки лежат
    // в цепочке comctl32 (property "UxSubclassInfo"). Дамп explorer 39284: CFG fail-fast,
    // цель = WndCompat+0x194240, стек через comctl32 thunk, но proc_inside=0 — ложный «чисто».
    struct ModuleRangeUl
    {
        std::uintptr_t base{};
        std::uintptr_t end{};
        wchar_t name[MAX_PATH]{};
    };

    constexpr unsigned kMaxModuleRanges = 512;
    ModuleRangeUl g_moduleRangesUl[kMaxModuleRanges]{};
    unsigned g_moduleRangeCountUl = 0;

    void RefreshModuleRangesUl() noexcept
    {
        g_moduleRangeCountUl = 0;
        HANDLE snap = CreateToolhelp32Snapshot(
            TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, GetCurrentProcessId());
        if (snap == INVALID_HANDLE_VALUE)
            return;
        MODULEENTRY32W me{};
        me.dwSize = sizeof(me);
        if (Module32FirstW(snap, &me))
        {
            do
            {
                if (g_moduleRangeCountUl >= kMaxModuleRanges)
                    break;
                auto& r = g_moduleRangesUl[g_moduleRangeCountUl++];
                r.base = reinterpret_cast<std::uintptr_t>(me.hModule);
                r.end = r.base + me.modBaseSize;
                wcsncpy_s(r.name, me.szModule, _TRUNCATE);
            } while (Module32NextW(snap, &me));
        }
        CloseHandle(snap);
    }

    [[nodiscard]] const ModuleRangeUl* FindModuleRangeUl(const void* proc) noexcept
    {
        const auto a = reinterpret_cast<std::uintptr_t>(proc);
        for (unsigned i = 0; i < g_moduleRangeCountUl; ++i)
        {
            if (a >= g_moduleRangesUl[i].base && a < g_moduleRangesUl[i].end)
                return &g_moduleRangesUl[i];
        }
        return nullptr;
    }

    // Безопасное чтение чужой (comctl32) структуры: только committed-память, под SEH.
    bool TryReadBlobUl(const void* p, size_t bytes, unsigned long long* out, unsigned maxOut, unsigned& outCount) noexcept
    {
        outCount = 0;
        if (!p || !bytes || !out || !maxOut)
            return false;
        MEMORY_BASIC_INFORMATION mbi{};
        if (VirtualQuery(p, &mbi, sizeof(mbi)) == 0 || mbi.State != MEM_COMMIT)
            return false;
        if ((mbi.Protect & PAGE_NOACCESS) || (mbi.Protect & PAGE_GUARD))
            return false;
        const auto regionEnd =
            reinterpret_cast<std::uintptr_t>(mbi.BaseAddress) + mbi.RegionSize;
        const auto start = reinterpret_cast<std::uintptr_t>(p);
        size_t avail = regionEnd > start ? static_cast<size_t>(regionEnd - start) : 0;
        size_t n = (bytes < avail ? bytes : avail) / sizeof(unsigned long long);
        if (n > maxOut)
            n = maxOut;
        if (!n)
            return false;
        __try
        {
            memcpy(out, p, n * sizeof(unsigned long long));
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            return false;
        }
        outCount = static_cast<unsigned>(n);
        return true;
    }

    // H91: «внутри диапазона модуля» — ещё не обязательно прок. В blob'е comctl32-цепочки
    // (и в dwRefData/vtable) лежат указатели на ДАННЫЕ модуля. Настоящий прок обязан лежать
    // на исполняемой странице: без этого фильтра prop_inside давал 204 «хита» и не позволял
    // отличить реальную опасность от шума (прогон R2b, explorer 29784).
    bool IsCodePtrInRangeUl(std::uintptr_t a, std::uintptr_t begin, std::uintptr_t end) noexcept
    {
        if (a < begin || a >= end)
            return false;
        MEMORY_BASIC_INFORMATION mbi{};
        if (VirtualQuery(reinterpret_cast<const void*>(a), &mbi, sizeof(mbi)) == 0)
            return false;
        if (mbi.State != MEM_COMMIT)
            return false;
        const DWORD prot = mbi.Protect & 0xFFu;
        return prot == PAGE_EXECUTE || prot == PAGE_EXECUTE_READ ||
               prot == PAGE_EXECUTE_READWRITE || prot == PAGE_EXECUTE_WRITECOPY;
    }

    struct StaleCallbackScan
    {
        DWORD pid{};
        std::uintptr_t begin{};
        std::uintptr_t end{};
        unsigned windows{};
        unsigned marked{};
        unsigned procInside{};      // GWLP_WNDPROC внутри модуля
        unsigned propInside{};      // любые значения цепочки comctl32 внутри модуля (шумно)
        unsigned propCodeInside{};  // из них на исполняемых страницах = реальные проки
        unsigned markedLogged{};
        unsigned details{};
        const char* tag{""};
    };

    void LogMarkedWindowUl(StaleCallbackScan& s, HWND hwnd, GlassShared::GlassControlKind kind,
        LONG_PTR proc, const HANDLE subclassProp) noexcept
    {
        (void)s;
        (void)hwnd;
        (void)kind;
        (void)proc;
        (void)subclassProp;
    }

    void NoteWindowCandidate(StaleCallbackScan& s, HWND hwnd) noexcept
    {
        DWORD wndPid = 0;
        (void)GetWindowThreadProcessId(hwnd, &wndPid);
        if (wndPid != s.pid)
            return;
        ++s.windows;

        const LONG_PTR procRaw = GetWindowLongPtrW(hwnd, GWLP_WNDPROC);
        const auto proc = static_cast<std::uintptr_t>(procRaw);

        // Цепочка субклассов comctl32 (SetWindowSubclass): property = указатель на структуру
        // с {uIdSubclass, pfnSubclass, dwRefData}[]. Точный layout версионный, поэтому
        // ищем не по полям, а по значениям внутри диапазона модуля.
        const HANDLE subclassProp = GetPropW(hwnd, L"UxSubclassInfo");
        unsigned propHits = 0;
        unsigned propCodeHits = 0;
        if (subclassProp)
        {
            unsigned long long words[48]{};
            unsigned got = 0;
            if (TryReadBlobUl(subclassProp, sizeof(words), words, _countof(words), got))
            {
                for (unsigned i = 0; i < got; ++i)
                {
                    const auto v = static_cast<std::uintptr_t>(words[i]);
                    if (v < s.begin || v >= s.end)
                        continue;
                    ++propHits;
                    if (IsCodePtrInRangeUl(v, s.begin, s.end))
                        ++propCodeHits;
                }
            }
        }

        const auto kind = GlassShared::GlassGetWindowKind(hwnd);
        if (kind != GlassShared::GlassControlKind::None)
        {
            ++s.marked;
            if (s.markedLogged < 16)
            {
                ++s.markedLogged;
                LogMarkedWindowUl(s, hwnd, kind, procRaw, subclassProp);
            }
        }

        const bool gwlpInside = (proc >= s.begin && proc < s.end);
        if (gwlpInside)
            ++s.procInside;
        if (propHits)
            s.propInside += propHits;
        if (propCodeHits)
            s.propCodeInside += propCodeHits;

        if (!gwlpInside && !propHits)
            return;
        if (s.details >= 12)
            return;
        ++s.details;
    }

    // R12: EnumChildWindows сам рекурсивно обходит всё поддерево и вызывает callback на
    // каждого потомка. Раньше в callback'е повторно вызывался EnumChildWindows — получался
    // повторный обход на каждой глубине (прогон 12: mmc.exe → windows=924992 при 184
    // реальных окнах, 22 с на один скан, выгрузка «замирала»). Теперь callback только
    // отмечает окно.
    BOOL CALLBACK ScanChildWindowCb(HWND hwnd, LPARAM lp) noexcept
    {
        NoteWindowCandidate(*reinterpret_cast<StaleCallbackScan*>(lp), hwnd);
        return TRUE;
    }

    BOOL CALLBACK ScanWindowProcCb(HWND hwnd, LPARAM lp) noexcept
    {
        auto* s = reinterpret_cast<StaleCallbackScan*>(lp);
        NoteWindowCandidate(*s, hwnd);
        (void)EnumChildWindows(hwnd, ScanChildWindowCb, lp);
        return TRUE;
    }

    BOOL CALLBACK ScanThreadWindowCb(HWND hwnd, LPARAM lp) noexcept
    {
        NoteWindowCandidate(*reinterpret_cast<StaleCallbackScan*>(lp), hwnd);
        // Window'ы не-GUI потоков EnumWindows не видит; их детей обходим явно.
        (void)EnumChildWindows(hwnd, ScanChildWindowCb, lp);
        return TRUE;
    }

    using IsLogWorkerAliveFn = BOOL(WINAPI*)(void);

    // Гейт выгрузки: экспорт Xxx_IsLogWorkerAlive сообщает, что воркер лога
    // модуля ещё исполняет код его образа (Stop() в Shutdown() отсоединил его
    // с бюджетом). Дамп ShellExperienceHost.exe 17.11.2026: FreeLibrary при
    // живом воркере снимал образ под выполняющимся join → c0000005.
    // Экспорт отсутствует (смешанные версии/Release-сборка) — считаем, что
    // воркера нет: поведение как до правки.
    [[nodiscard]] bool IsPeerLogWorkerAlive(HMODULE hMod, const char* exportName) noexcept
    {
        if (!hMod || !exportName)
            return false;
        auto pfn = reinterpret_cast<IsLogWorkerAliveFn>(
            ::GetProcAddress(hMod, exportName));
        return pfn != nullptr && pfn() != FALSE;
    }

    // R5b (прогон 6, explorer 20124): AV 0xC0000005 в Windows.UI.Xaml.dll+0x8E122,
    // чтение по адресу 0x7FF91E2BFBB0 — вне списка модулей (уже размотанный образ).
    // Точный модуль не определить без его размера, поэтому размер пишем в module_free:
    // при следующем падении адрес из дампа сверяется с [base, base+size).
    // Возвращает число найденных «живых» указателей на код модуля (GWLP + comctl32-цепочка).
    unsigned ScanStaleCallbacksBeforeFree(const char* tag, HMODULE hMod) noexcept
    {
        if (!tag || !hMod)
            return 0;
        RefreshModuleRangesUl();

        DWORD imageSize = 0;
        for (unsigned i = 0; i < g_moduleRangeCountUl; ++i)
        {
            if (g_moduleRangesUl[i].base == reinterpret_cast<std::uintptr_t>(hMod))
            {
                imageSize = static_cast<DWORD>(g_moduleRangesUl[i].end - g_moduleRangesUl[i].base);
                break;
            }
        }
        if (!imageSize)
            return 0;

        StaleCallbackScan s;
        s.pid = GetCurrentProcessId();
        s.begin = reinterpret_cast<std::uintptr_t>(hMod);
        s.end = s.begin + imageSize;
        s.tag = tag;

        (void)EnumWindows(ScanWindowProcCb, reinterpret_cast<LPARAM>(&s));

        // Message-only и окна не-GUI потоков EnumWindows не отдаёт.
        HANDLE threads = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
        if (threads != INVALID_HANDLE_VALUE)
        {
            THREADENTRY32 te{};
            te.dwSize = sizeof(te);
            if (Thread32First(threads, &te))
            {
                do
                {
                    if (te.th32OwnerProcessID != s.pid)
                        continue;
                    (void)EnumThreadWindows(
                        te.th32ThreadID, ScanThreadWindowCb, reinterpret_cast<LPARAM>(&s));
                } while (Thread32Next(threads, &te));
            }
            CloseHandle(threads);
        }

        // Реальная опасность = наш КОД в GWLP или в comctl32-цепочке. prop_inside без фильтра
        // по исполняемым страницам содержит указатели на данные и как критерий не годится.
        return s.procInside + s.propCodeInside;
    }

    // HWND_MESSAGE-классы наших DLL (источники stale WndProc при выгрузке).
    static const wchar_t* const kExplorerStopClasses[] = {
        ExplorerCompatMsg::kExplorerXamlShutdownWndClass,
        ExplorerCompatMsg::kExplorerIxdeComReclaimWndClass,
        ExplorerCompatMsg::kExplorerXamlUwpShutdownWndClass,
    };
    static const wchar_t* const kTaskbarStopClasses[] = {
        TaskbarCompatMsg::kTaskbarXamlShutdownWndClass,
    };
    static const wchar_t* const kUiStopClasses[] = {
        UICompatMsg::kUiXamlShutdownWndClass,
    };
    static const wchar_t* const kWndStopClasses[] = {
        L"WndCompat.ControlWindow",
    };

    // R6 (H96): подтверждение «наш ExecuteShutdown в этом процессе выполнялся».
    // Хост (CoreWindowHostInject::ShutdownAckUl) читает его как разрешение на raw
    // CreateRemoteThread(FreeLibrary) в этом процессе: только тогда мы знаем, что
    // UnhookWinEvent/скан колбэков уже прошли и OS не держит указатель на наш код.
    // Процессы, куда GlassCompat попал лишь через WINEVENT_INCONTEXT-инжект user32,
    // ack не создают — их добивать нельзя (прогон 6, pid 35444: AV в выгруженном
    // GlassCompat после sweep'а). Объект живёт до конца процесса (handle не закрываем).
    static void CreateShutdownAckUl() noexcept
    {
        static HANDLE s_ack = nullptr;
        static bool s_created = false;
        if (s_created)
            return;
        s_created = true;
        wchar_t name[80]{};
        swprintf_s(name, L"Local\\GlassCompat_ShutdownDone_%lu",
            static_cast<unsigned long>(GetCurrentProcessId()));
        s_ack = CreateMutexW(nullptr, FALSE, name);
    }

    void ExecuteShutdown()
    {
        g_initDone.store(false, std::memory_order_release);
        CreateShutdownAckUl();

        DWORD pid = GetCurrentProcessId();
        DebugLog(L"[GlassCompat][Core] ExecuteShutdown: BEGIN");
        (void)Shared::InjectProcessMap::TrySetState(
            pid, Shared::InjectProcessMap::State::Unloading);

        // Loader: начало выгрузки модулей (clear diagFlag → серый через isProcessStopping).
        (void)Shared::InjectProcessMap::TrySetDiagFlag(
            pid, Shared::InjectProcessMap::DiagLoader, false);

        std::wstring processName = GetProcessNameLower();
        UnloadResult result = UnloadResult::Success;
        const bool isExplorer = (processName == L"explorer.exe");
        ULONGLONG forcedUnloadMask = 0;
        // true — хоть один модуль оставлен намеренно (stale-колбэки или живой
        // воркер лога). Тогда фазу CompatDone не публикуем: слепой ForceUnload
        // снаружи снял бы образ под оставленным кодом (дамп 17.11).
        bool anyModuleKept = false;
        // Пин образа WndCompat на время BeginShutdown (см. шаг 3 ниже) —
        // снимается в блоке решения о выгрузке WndCompat.
        HMODULE wndShutdownPin = nullptr;

        // STOP S0: passthrough explorerframe ExtendFrame/DWM до XAML CHROME_REDRAW (glass ON, policy ещё true).
        if (isExplorer && g_hCore)
        {
            using BeginChromeRestoreFn = void(WINAPI*)() noexcept;
            const auto pfnBeginRestore = reinterpret_cast<BeginChromeRestoreFn>(
                GetProcAddress(g_hCore, "GlassCore_BeginExplorerShellChromeRestore"));
            if (pfnBeginRestore)
            {
                DebugLog(L"[GlassCompat][Core] [Shutdown] Calling GlassCore_BeginExplorerShellChromeRestore");
                pfnBeginRestore();
            }
        }

        // 0. UICompat (CoreWindow hosts) — Unadvise до остального XAML.
        // Soft/remote Ensure мог загрузить UICompat без удержания g_hUICompat.
        HMODULE hUiShutdown = g_hUICompat ? g_hUICompat : GetModuleHandleW(L"UICompat.dll");
        if (hUiShutdown)
        {
            auto pUiShutdown = reinterpret_cast<UICompatShutdownFn>(
                GetProcAddress(hUiShutdown, "UICompat_Shutdown"));
            auto pUiIsShutdownComplete = reinterpret_cast<UICompatIsShutdownCompleteFn>(
                GetProcAddress(hUiShutdown, "UICompat_IsShutdownComplete"));
            if (pUiShutdown)
            {
                (void)Shared::InjectProcessMap::TrySetShutdownPhase(
                    GetCurrentProcessId(),
                    Shared::InjectProcessMap::ShutdownPhaseUiDetaching);
                DebugLog(L"[GlassCompat][Core] [Shutdown] Calling UICompat_Shutdown");
                (void)pUiShutdown();
                int waitedMs = 0;
                int complete = 0;
                if (pUiIsShutdownComplete)
                {
                    constexpr int kUiShutdownWaitMs = 1500;
                    while (waitedMs < kUiShutdownWaitMs)
                    {
                        if (pUiIsShutdownComplete())
                            break;
                        Sleep(50);
                        waitedMs += 50;
                    }
                    complete = pUiIsShutdownComplete() ? 1 : 0;
                }
                (void)Shared::InjectProcessMap::TrySetShutdownPhase(
                    GetCurrentProcessId(),
                    Shared::InjectProcessMap::ShutdownPhaseUiDone);
            }
        }

        // 1. TaskbarCompat до ExplorerCompat: Unadvise/RestoreAll на STA трея до RedrawWindow(Shell_TrayWnd)
        // в ExplorerCompat_Shutdown (runtime: BgRegistry/Reassert на tid трея + paint после Core-off).
        if (isExplorer && g_hTaskbar)
        {
            auto pTaskbarShutdown = reinterpret_cast<TaskbarCompatShutdownFn>(
                GetProcAddress(g_hTaskbar, "TaskbarCompat_Shutdown"));
            auto pTaskbarIsShutdownComplete = reinterpret_cast<TaskbarCompatIsShutdownCompleteFn>(
                GetProcAddress(g_hTaskbar, "TaskbarCompat_IsShutdownComplete"));
            if (pTaskbarShutdown)
            {
                DebugLog(L"[GlassCompat][Core] [Shutdown] Calling TaskbarCompat_Shutdown (before ExplorerCompat)");
                (void)pTaskbarShutdown();
                int waitedMs = 0;
                int complete = 0;
                if (pTaskbarIsShutdownComplete)
                {
                    constexpr int kTaskbarShutdownWaitMs = 1500;
                    while (waitedMs < kTaskbarShutdownWaitMs)
                    {
                        if (pTaskbarIsShutdownComplete())
                            break;
                        Sleep(50);
                        waitedMs += 50;
                    }
                    complete = pTaskbarIsShutdownComplete() ? 1 : 0;
                    DebugLog(
                        DBG_IMPORTANT,
                        L"[GlassCompat][Core] [Shutdown] TaskbarCompat wait: waitedMs=%d complete=%d",
                        waitedMs,
                        complete);
                }
            }
        }

        // 2. ExplorerCompat (XAML Restore/Unadvise на STA до снятия Core-хуков).
        if (isExplorer && g_hExplorer)
        {
            auto pExplorerShutdown = reinterpret_cast<ExplorerCompatShutdownFn>(
                GetProcAddress(g_hExplorer, "ExplorerCompat_Shutdown"));

            if (pExplorerShutdown)
            {
                result |= UnloadResult::ExplorerShutdown_Called;
                DebugLog(L"[GlassCompat][Core] [Shutdown] Calling ExplorerCompat_Shutdown (before Core)");
                pExplorerShutdown();
                result |= UnloadResult::ExplorerShutdown_Returned;
            }
        }
        else
        {
            result |= UnloadResult::ExplorerShutdown_Skipped;
        }

        // 3. GlassCore_Shutdown — только g_hCore / GetModuleHandle.
        // HWiNFO zombie (LoadLibrary fail + Toolhelp): НЕ брать Toolhelp-base и НЕ FreeLibrary —
        // H60/H61: unmap без полного teardown → AV в <unknown> / hang (доказано runtime).
        {
            HMODULE hCoreForShutdown = g_hCore ? g_hCore : GetModuleHandleW(L"GlassCore.dll");

            if (hCoreForShutdown)
            {
                auto pCoreShutdown = reinterpret_cast<void(*)()>(
                    GetProcAddress(hCoreForShutdown, "GlassCore_Shutdown"));

                if (pCoreShutdown)
                {
                    result |= UnloadResult::CoreShutdown_Called;
                    (void)Shared::InjectProcessMap::TrySetShutdownPhase(
                        GetCurrentProcessId(),
                        Shared::InjectProcessMap::ShutdownPhaseCoreDetaching);
                    DebugLog(L"[GlassCompat][Core] [Shutdown] Calling GlassCore_Shutdown");
                    CallGlassCoreShutdown(pCoreShutdown);
                    (void)Shared::InjectProcessMap::TrySetShutdownPhase(
                        GetCurrentProcessId(),
                        Shared::InjectProcessMap::ShutdownPhaseCoreDone);
                    result |= UnloadResult::CoreShutdown_Returned;
                }
                else
                {
                    result |= UnloadResult::CoreShutdown_NotFound;
                    DebugLog(L"[GlassCompat][Core] [Shutdown] GlassCore_Shutdown not found");
                }
            }
            else
            {
                result |= UnloadResult::CoreShutdown_NotLoaded;
                DebugLog(L"[GlassCompat][Core] [Shutdown] GlassCore not loaded, skipping shutdown");
            }
        }

        // 3. WndCompat_BeginShutdown (синхронный, внутри таймаут 2с)
        // После GlassCore_Shutdown: при Root_DetachAll и RedrawWindow хуки Core уже сняты.
        if (g_hWndCompat)
        {
            auto pWndShutdown = reinterpret_cast<WndCompatBeginShutdownFn>(
                GetProcAddress(g_hWndCompat, "WndCompat_BeginShutdown"));

            if (pWndShutdown)
            {
                result |= UnloadResult::BeginWnd_Called;

                // Пин образа WndCompat на всё время BeginShutdown и до решения
                // о выгрузке. Дамп ShellExperienceHost.exe 17.11.2026: единственный
                // кадр AV — join+0x81 на GUI-потоке (стек на строке 1368, до
                // FreeLibrary(savedWnd) не дошёл), выгрузивший поток в дампе не
                // виден, в исходниках других FreeLibrary(WndCompat) нет.
                // WndCompat снимает свои WinEvent/GetMessage-хуки внутри
                // BeginShutdown до Stop — OS-ссылка на модуль уходит
                // deferred-фрилом ещё в окне join, и остаётся ровно наша
                // LoadLibrary-ссылка: ОДНОГО чужого FreeLibrary (remote
                // CreateRemoteThread и т.п.) хватает для unmap под выполняющимся
                // потоком. Пин = вторая ссылка (тот же приём, что пин=2
                // GlassCompat-самому на время ExecuteShutdown): один чужой
                // FreeLibrary снимает пин, образ остаётся живым.
                (void)::GetModuleHandleExW(
                    GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
                    reinterpret_cast<LPCWSTR>(pWndShutdown),
                    &wndShutdownPin);

                (void)Shared::InjectProcessMap::TrySetShutdownPhase(
                    GetCurrentProcessId(),
                    Shared::InjectProcessMap::ShutdownPhaseWndDetaching);
                DebugLog(L"[GlassCompat][Core] [Shutdown] Calling WndCompat_BeginShutdown");
                pWndShutdown();
                (void)Shared::InjectProcessMap::TrySetShutdownPhase(
                    GetCurrentProcessId(),
                    Shared::InjectProcessMap::ShutdownPhaseWndDone);
                result |= UnloadResult::BeginWnd_Returned;
                DebugLog(L"[GlassCompat][Core] [Shutdown] WndCompat_BeginShutdown returned");
                // wndShutdownPin снимается ниже — в блоке решения о выгрузке
                // WndCompat (где учитывается и живой воркер лога).
            }
            else
            {
                result |= UnloadResult::BeginWnd_NotFound;
                DebugLog(L"[GlassCompat][Core] [Shutdown] WndCompat_BeginShutdown not found");
            }
        }
        else
        {
            result |= UnloadResult::BeginWnd_NotLoaded;
            DebugLog(L"[GlassCompat][Core] [Shutdown] WndCompat not loaded, skipping BeginShutdown");
        }

        // 4. FreeLibrary GlassCore — только owned LoadLibrary / GetModuleHandle (не Toolhelp-zombie).
        {
            HMODULE hCoreFree = g_hCore;
            g_hCore = nullptr;
            if (!hCoreFree)
                hCoreFree = GetModuleHandleW(L"GlassCore.dll");

            const bool engineReady = g_coreEngineReady;
            g_coreEngineReady = false;

            unsigned freed = 0;
            if (hCoreFree && !engineReady)
            {
                // H64/H66: после init-AV FreeLibrary(Core) на Stop зависает / UAF (H65 early free).
                // Residual Core; Compat/Wnd выгружаются. Не worker (loader lock).
                DebugLog(
                    DBG_IMPORTANT,
                    L"[GlassCompat][Core] [Shutdown] skip FreeLibrary GlassCore (init failed / not ready)");
                hCoreFree = nullptr;
            }

            // Дамп 17.11: воркер лога GlassCore ещё исполняет код образа
            // (Stop() отсоединил его с бюджетом) — не выгружаем.
            if (hCoreFree && IsPeerLogWorkerAlive(hCoreFree, "GlassCore_IsLogWorkerAlive"))
            {
                DebugLog(
                    DBG_IMPORTANT,
                    L"[GlassCompat][Core] [Shutdown] skip FreeLibrary GlassCore (log worker alive)");
                hCoreFree = nullptr;
                anyModuleKept = true;
            }

            // Единая с зондом дисциплина выгрузки: Engine::Shutdown
            // останавливает ApiProbe первой ступенью; если зонд всё ещё
            // активен (detach/drain не удался в бюджет), образ не
            // освобождаем — детур продолжит исполнение в снятом образе.
            // Экспорт отсутствует (старый GlassCore) — зонда нет.
            if (hCoreFree && IsPeerLogWorkerAlive(hCoreFree, "GlassCore_IsApiProbeActive"))
            {
                DebugLog(
                    DBG_IMPORTANT,
                    L"[GlassCompat][Core] [Shutdown] skip FreeLibrary GlassCore (api probe active)");
                hCoreFree = nullptr;
                anyModuleKept = true;
            }

            if (hCoreFree)
            {
                result |= UnloadResult::FreeCore_Called;
                constexpr unsigned kMaxCoreFreeAttempts = 4;
                for (; freed < kMaxCoreFreeAttempts;)
                {
                    DebugLog(
                        L"[GlassCompat][Core] [Shutdown] FreeLibrary GlassCore (attempt=%u)",
                        freed + 1);
                    FreeLibrary(hCoreFree);
                    ++freed;
                    result |= UnloadResult::FreeCore_Returned;

                    hCoreFree = GetModuleHandleW(L"GlassCore.dll");
                    if (!hCoreFree)
                        break;
                    Sleep(20);
                }
            }

            const bool stillGmh = GetModuleHandleW(L"GlassCore.dll") != nullptr;
            const bool stillToolhelp = FindModuleViaToolhelp(L"GlassCore.dll") != nullptr;
            DebugLog(
                DBG_IMPORTANT,
                L"[GlassCompat][Core] [Shutdown] GlassCore after FreeLibrary: gmh=%s toolhelp=%s "
                L"(freed=%u ready=%d)",
                stillGmh ? L"LOADED" : L"gone",
                stillToolhelp ? L"LOADED" : L"gone",
                freed,
                engineReady ? 1 : 0);
        }

        // ExplorerCompat + WndCompat: одна exclusive-секция — иначе WinEvent может вызвать
        // ExplorerCompat_HandleWinEvent после FreeLibrary(ExplorerCompat).
        if (g_hExplorer || g_hTaskbar || g_hUICompat || g_hWndCompat)
        {
            if (g_hExplorer)
                result |= UnloadResult::FreeExplorer_Called;
            if (g_hWndCompat)
                result |= UnloadResult::FreeWnd_Called;

            DebugLog(L"[GlassCompat][Core] [Shutdown] FreeLibrary Explorer/Taskbar/UI/Wnd (under SRWLOCK)");

            HMODULE savedExplorer = nullptr;
            HMODULE savedTaskbar = nullptr;
            HMODULE savedUICompat = nullptr;
            HMODULE savedWnd = nullptr;
            AcquireSRWLockExclusive(&g_wndCompatLock);
            savedExplorer = g_hExplorer;
            g_hExplorer = nullptr;
            g_explorerEnsurePosted.store(false, std::memory_order_release);
            g_pfnExplorerHandleWinEvent.store(nullptr, std::memory_order_release);
            savedTaskbar = g_hTaskbar;
            g_hTaskbar = nullptr;
            g_taskbarEnsurePosted.store(false, std::memory_order_release);
            g_pfnTaskbarHandleWinEvent.store(nullptr, std::memory_order_release);
            savedUICompat = g_hUICompat;
            g_hUICompat = nullptr;
            g_uiCompatEnsurePosted.store(false, std::memory_order_release);
            savedWnd = g_hWndCompat;
            g_hWndCompat = nullptr;
            g_pfnHandleWinEvent.store(nullptr, std::memory_order_release);
            ReleaseSRWLockExclusive(&g_wndCompatLock);

            // HWiNFO: FreeLibrary(WndCompat) при живом in-flight WinEvent → UAF на другом tid
            // (fault IP в бывшем образе WndCompat, module=<unknown>).
            // H-R2 SEH: MsgWait+DispatchMessage на GUI после XAML Unadvise зависает
            // (лог: ui_shutdown_marshalled → нет uicompat_free_result). Только Sleep.
            if (savedWnd)
            {
                const bool cwHost = Shared::RootBackdropPolicy::IsCoreWindowHostProcess();
                for (int i = 0; i < 50; ++i)
                {
                    if (g_winEventCallbacksInFlight.load(std::memory_order_acquire) == 0)
                        break;
                    (void)WakeWinEventCallbackThreads();
                    if (cwHost)
                    {
                        Sleep(10);
                        continue;
                    }
                    MsgWaitForMultipleObjects(0, nullptr, FALSE, 10, QS_ALLINPUT);
                    MSG msg{};
                    int pumped = 0;
                    while (pumped < 32 && PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE))
                    {
                        ++pumped;
                        TranslateMessage(&msg);
                        DispatchMessageW(&msg);
                    }
                }
            }

            if (savedExplorer)
            {
                AuditGlassMessageWindowsBeforeFree(L"ExplorerCompat", savedExplorer,
                    kExplorerStopClasses, _countof(kExplorerStopClasses));
                const unsigned staleExplorer = ScanStaleCallbacksBeforeFree("ExplorerCompat", savedExplorer);
                const bool exLogAlive =
                    IsPeerLogWorkerAlive(savedExplorer, "ExplorerCompat_IsLogWorkerAlive");
                if (staleExplorer > 0 || exLogAlive)
                {
                    // H91: указатели на код модуля ещё лежат в чужих окнах — выгрузка
                    // превратила бы их в висячие. Оставляем модуль жить до снятия ссылок.
                    // Дамп 17.11: то же для живого воркера лога внутри образа.
                    anyModuleKept = true;
                    DebugLog(
                        DBG_IMPORTANT,
                        L"[GlassCompat][Core] [Shutdown] ExplorerCompat kept: stale=%u logWorkerAlive=%d",
                        staleExplorer, exLogAlive ? 1 : 0);
                }
                else
                {
                FreeLibrary(savedExplorer);
                result |= UnloadResult::FreeExplorer_Returned;
                HMODULE hCheckEx = GetModuleHandleW(L"ExplorerCompat.dll");
                DebugLog(
                    DBG_IMPORTANT,
                    L"[GlassCompat][Core] [Shutdown] ExplorerCompat after FreeLibrary: %s",
                    hCheckEx ? L"STILL LOADED (refcount/COM)" : L"unloaded OK");

                // IXDE держит LoadLibrary-pin вне COM free-list.
                // Residual FreeLibrary — только при objectCount==0 и shutdownDone (эталон 1017).
                if (hCheckEx)
                {
                    forcedUnloadMask |= 0x1ULL;
                    CoFreeUnusedLibraries();
                    HMODULE hCheckEx2 = GetModuleHandleW(L"ExplorerCompat.dll");
                    unsigned long long comState = 0xFFFFFFFFFFFFFFFFULL;
                    bool residualDropped = false;
                    if (hCheckEx2)
                    {
                        residualDropped = TryDropIxdeResidualModule(
                            hCheckEx2, "ExplorerCompat_DebugComState", comState);
                        if (residualDropped)
                            forcedUnloadMask |= 0x10ULL;
                        hCheckEx2 = GetModuleHandleW(L"ExplorerCompat.dll");
                    }
                    if (hCheckEx2)
                    {
                        forcedUnloadMask |= 0x2ULL;
                        // COM-counted watcher (например, callback в XAML LVT) всё ещё
                        // удерживает образ. Не публиковать CompatDone: внешний
                        // ForceUnload не должен снять модуль под живым vtable.
                        anyModuleKept = true;
                    }
                    DebugLog(
                        DBG_IMPORTANT,
                        L"[GlassCompat][Core] [Shutdown] ExplorerCompat after residual reclaim: %s (dropped=%d)",
                        hCheckEx2 ? L"STILL LOADED" : L"unloaded OK",
                        residualDropped ? 1 : 0);
                }
                } // else (keepModules guard)
            }
            if (savedTaskbar)
            {
                DebugLog(L"[GlassCompat][Core] [Shutdown] FreeLibrary TaskbarCompat");
                AuditGlassMessageWindowsBeforeFree(L"TaskbarCompat", savedTaskbar,
                    kTaskbarStopClasses, _countof(kTaskbarStopClasses));
                // R5b: та же защита, что для WndCompat/ExplorerCompat. Раньше TaskbarCompat и
                // UICompat выгружались вообще без скана. Падение в XAML (см. комментарий у
                // ImageSizeUl) указывает именно на «размотали модуль, а указатель на него
                // остался в чужом коде».
                const unsigned staleTaskbar =
                    ScanStaleCallbacksBeforeFree("TaskbarCompat", savedTaskbar);
                const bool tbLogAlive =
                    IsPeerLogWorkerAlive(savedTaskbar, "TaskbarCompat_IsLogWorkerAlive");
                if (staleTaskbar > 0 || tbLogAlive)
                {
                    // H91: то же, что для ExplorerCompat — без снятия ссылок модуль не выгружаем.
                    // Дамп 17.11: + живой воркер лога в образе модуля.
                    anyModuleKept = true;
                    DebugLog(
                        DBG_IMPORTANT,
                        L"[GlassCompat][Core] [Shutdown] TaskbarCompat kept: stale=%u logWorkerAlive=%d",
                        staleTaskbar, tbLogAlive ? 1 : 0);
                }
                else
                {
                FreeLibrary(savedTaskbar);
                CoFreeUnusedLibraries();
                constexpr int kTaskbarReclaimWaitMs = 2000;
                int reclaimWaitedMs = 0;
                HMODULE hCheckTaskbar = GetModuleHandleW(L"TaskbarCompat.dll");
                while (hCheckTaskbar && reclaimWaitedMs < kTaskbarReclaimWaitMs)
                {
                    Sleep(50);
                    reclaimWaitedMs += 50;
                    CoFreeUnusedLibraries();
                    hCheckTaskbar = GetModuleHandleW(L"TaskbarCompat.dll");
                }

                DebugLog(
                    DBG_IMPORTANT,
                    L"[GlassCompat][Core] [Shutdown] TaskbarCompat after FreeLibrary: %s (waitedMs=%d)",
                    hCheckTaskbar ? L"STILL LOADED (refcount/COM)" : L"unloaded OK",
                    reclaimWaitedMs);

                if (hCheckTaskbar)
                {
                    forcedUnloadMask |= 0x4ULL;
                    // IXDE host may hold several LoadLibrary references to the
                    // image (one per diagnostics connection / fresh burst), and
                    // a single residual drop only decrements one of them —
                    // field log: dropped=1 yet STILL LOADED. Repeat the safe
                    // drop (TryDropIxdeResidualModule re-checks COM counters
                    // and module-thread liveness before every decrement) until
                    // the image is gone or the bounded budget expires.
                    constexpr int kTaskbarResidualReclaimMs = 10000;
                    int residualWaitedMs = 0;
                    int residualDrops = 0;
                    unsigned long long comState = 0xFFFFFFFFFFFFFFFFULL;
                    HMODULE hCheckTaskbar2 = GetModuleHandleW(L"TaskbarCompat.dll");
                    while (hCheckTaskbar2 && residualWaitedMs < kTaskbarResidualReclaimMs)
                    {
                        CoFreeUnusedLibraries();
                        if (TryDropIxdeResidualModule(
                                hCheckTaskbar2, "TaskbarCompat_DebugComState", comState))
                        {
                            ++residualDrops;
                            forcedUnloadMask |= 0x20ULL;
                        }
                        hCheckTaskbar2 = GetModuleHandleW(L"TaskbarCompat.dll");
                        if (!hCheckTaskbar2)
                            break;
                        Sleep(50);
                        residualWaitedMs += 50;
                    }
                    if (hCheckTaskbar2)
                    {
                        forcedUnloadMask |= 0x8ULL;
                        // Образ оставлен с живыми COM-ссылками (например, watcher в LVT
                        // после неудачного Unadvise — дамп explorer.exe.11524). CompatDone
                        // не публикуем: слепой ForceUnload извне снял бы образ под callback.
                        anyModuleKept = true;
                    }
                    DebugLog(
                        DBG_IMPORTANT,
                        L"[GlassCompat][Core] [Shutdown] TaskbarCompat after residual reclaim: %s (drops=%d waitedMs=%d comState=0x%016llX)",
                        hCheckTaskbar2 ? L"STILL LOADED" : L"unloaded OK",
                        residualDrops,
                        residualWaitedMs,
                        comState);
                }
                else
                {
                    DebugLog(
                        DBG_IMPORTANT,
                        L"[GlassCompat][Core] [Shutdown] TaskbarCompat final unload state: unloaded OK");
                }
                } // else (keepModules/stale guard)
            }
            if (savedUICompat)
            {
                // Как TaskbarCompat: FreeLibrary → CoFree wait ≤2s → TryDropIxdeResidualModule.
                DebugLog(L"[GlassCompat][Core] [Shutdown] FreeLibrary UICompat");
                AuditGlassMessageWindowsBeforeFree(L"UICompat", savedUICompat,
                    kUiStopClasses, _countof(kUiStopClasses));
                const unsigned staleUi = ScanStaleCallbacksBeforeFree("UICompat", savedUICompat);
                const bool uiLogAlive =
                    IsPeerLogWorkerAlive(savedUICompat, "UICompat_IsLogWorkerAlive");
                if (staleUi > 0 || uiLogAlive)
                {
                    // H91: то же, что для ExplorerCompat — без снятия ссылок модуль не выгружаем.
                    // Дамп 17.11: + живой воркер лога в образе модуля.
                    anyModuleKept = true;
                    DebugLog(
                        DBG_IMPORTANT,
                        L"[GlassCompat][Core] [Shutdown] UICompat kept: stale=%u logWorkerAlive=%d",
                        staleUi, uiLogAlive ? 1 : 0);
                }
                else
                {
                FreeLibrary(savedUICompat);
                const bool cwUiHost = Shared::RootBackdropPolicy::IsCoreWindowHostProcess();

                // HR7 (лог 561350 @81939): SEH FreeLibrary → still:true → CoFreeUnusedLibraries
                // не возвращается (нет uicompat_free_result). IXDE pin не через CoLoad —
                // CoFree бесполезен и блокирует FreeSelf. Сразу TryDrop.
                HMODULE hCheckUi = GetModuleHandleW(L"UICompat.dll");
                int reclaimWaitedMs = 0;
                if (!cwUiHost)
                {
                    CoFreeUnusedLibraries();
                    constexpr int kUiReclaimWaitMs = 2000;
                    while (hCheckUi && reclaimWaitedMs < kUiReclaimWaitMs)
                    {
                        Sleep(50);
                        reclaimWaitedMs += 50;
                        CoFreeUnusedLibraries();
                        hCheckUi = GetModuleHandleW(L"UICompat.dll");
                    }
                }
                else if (hCheckUi)
                {
                    // CW host: UICompat ещё загружена — ShellHost держит COM proxies.
                    // Агрессивный drain с msg pump + CoFreeUnusedLibraries.
                    forcedUnloadMask |= 0x40ULL;
                    for (int round = 0; round < 8; ++round)
                    {
                        CoFreeUnusedLibraries();
                        for (int m = 0; m < 300; m += 10)
                        {
                            MSG msg;
                            PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE | PM_NOYIELD);
                            Sleep(10);
                        }
                        CoFreeUnusedLibraries();
                        hCheckUi = GetModuleHandleW(L"UICompat.dll");
                        if (!hCheckUi)
                            break;
                    }
                }

                DebugLog(
                    DBG_IMPORTANT,
                    L"[GlassCompat][Core] [Shutdown] UICompat after FreeLibrary: %s (waitedMs=%d)",
                    hCheckUi ? L"STILL LOADED (refcount/COM)" : L"unloaded OK",
                    reclaimWaitedMs);

                unsigned long long comState = 0xFFFFFFFFFFFFFFFFULL;
                bool residualDropped = false;
                if (hCheckUi)
                {
                    forcedUnloadMask |= 0x40ULL;
                    if (!cwUiHost)
                        CoFreeUnusedLibraries();
                    HMODULE hCheckUi2 = GetModuleHandleW(L"UICompat.dll");
                    if (hCheckUi2)
                    {
                        residualDropped = TryDropIxdeResidualModule(
                            hCheckUi2, "UICompat_DebugComState", comState);
                        if (residualDropped)
                            forcedUnloadMask |= 0x80ULL;
                        hCheckUi2 = GetModuleHandleW(L"UICompat.dll");
                    }
                    hCheckUi = hCheckUi2;
                    if (hCheckUi2)
                    {
                        // COM-counted watcher (например, callback в XAML LVT) всё ещё
                        // удерживает образ. Не публиковать CompatDone: внешний
                        // ForceUnload не должен снять модуль под живым vtable.
                        anyModuleKept = true;
                    }
                }
                // comState: биты 0..15 objectCount, 16..31 serverLocks, 32 shutdownDone,
                // 33 живые потоки модуля (ModuleThread) — при 33 drop не делается намеренно.
                DebugLog(
                    DBG_IMPORTANT,
                    L"[GlassCompat][Core] [Shutdown] UICompat after residual reclaim: %s (dropped=%d comState=0x%016llX)",
                    hCheckUi ? L"STILL LOADED" : L"unloaded OK",
                    residualDropped ? 1 : 0,
                    comState);
                } // else (keepModules/stale guard)
            }
            if (savedWnd)
            {
                AuditGlassMessageWindowsBeforeFree(L"WndCompat", savedWnd,
                    kWndStopClasses, _countof(kWndStopClasses));
                // H91: не unmap WndCompat, пока скан видит наш код в GWLP/comctl32-цепочке.
                const unsigned staleWndProcs = ScanStaleCallbacksBeforeFree("WndCompat", savedWnd);
                // Дамп ShellExperienceHost.exe 17.11.2026: Stop() в конце
                // WndCompat::Shutdown() отсоединил ещё живой воркер лога —
                // WorkerThreadProc в этом же образе. Не выгружаем, пока воркер
                // не завершится (иначе тот же SEH уже на самом воркере).
                const bool wndLogAlive =
                    IsPeerLogWorkerAlive(savedWnd, "WndCompat_IsLogWorkerAlive");
                if (staleWndProcs == 0 && !wndLogAlive)
                {
                    (void)FreeLibrary(savedWnd);
                    result |= UnloadResult::FreeWnd_Returned;

                    // Снять пин BeginShutdown (шаг 3). Если чужой FreeLibrary
                    // уже отнял нашу базовую ссылку, этот же FreeLibrary(savedWnd)
                    // снял остаток и модуль ушёл — пин снимать нечего
                    // (GetModuleHandle == null); если модуль жив — снимаем пин.
                    if (wndShutdownPin && GetModuleHandleW(L"WndCompat.dll"))
                        (void)::FreeLibrary(wndShutdownPin);
                }
                else
                {
                    // Пин остаётся и держит модуль вместе с гейтом воркера —
                    // как FreeSelf-gate выше (остаток лучше AV).
                    anyModuleKept = true;
                    DebugLog(
                        DBG_IMPORTANT,
                        L"[GlassCompat][Core] [Shutdown] WndCompat kept: stale=%u logWorkerAlive=%d pin=%d",
                        staleWndProcs, wndLogAlive ? 1 : 0,
                        wndShutdownPin ? 1 : 0);
                }
            }
        }

        // 5. Терминальные фазы ExecuteShutdown: CompatDone (все выгружены) или
        // CompatKept (что-то удержано LoadLibrary-ссылками после полного
        // внутрипроцессного shutdown). Только после этих фаз явный
        // ForceUnload снаружи разрешён (гейт в ForceUnloadGlassModules;
        // дамп SEH 17.11 — про слепой force во время фаз 1..6).
        if (anyModuleKept)
        {
            // Shutdown выполнен целиком, код остановлен, но образы удержаны
            // LoadLibrary-ссылками (IXDE-пины): публикуем терминальную фазу
            // CompatKept — явный ForceUnload из GlassSettings после этого
            // разрешён (Unlocker-стиль, успех только по исчезновению модулей);
            // фазы 1..6 по-прежнему блокируют слепой force (дамп 17.11).
            (void)Shared::InjectProcessMap::TrySetShutdownPhase(
                pid, Shared::InjectProcessMap::ShutdownPhaseCompatKept);
            DebugLog(
                DBG_IMPORTANT,
                L"[GlassCompat][Core] [Shutdown] CompatKept published: modules kept (explicit force-unload allowed)");
        }
        else
        {
            (void)Shared::InjectProcessMap::TrySetShutdownPhase(
                pid, Shared::InjectProcessMap::ShutdownPhaseCompatDone);
        }

        // 6. Сообщаем результат в GlassPlatform.
        // Физическую верификацию выгрузки делает GlassPlatform снаружи через Toolhelp —
        // GetModuleHandleW здесь ненадёжен из-за async системного cleanup.
        DebugLog(L"[GlassCompat][Core] ExecuteShutdown: COMPLETE, reporting result=0x%08X",
            static_cast<uint32_t>(result));

        ReportUnloadResult(pid, result);
    }

}
