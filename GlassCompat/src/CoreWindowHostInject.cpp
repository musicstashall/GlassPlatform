#include "CompatPch.h"
#include "GlassSync.h"
#include "CoreWindowHostInject.h"
#include "GlassCompat.h"
#include "AttachList.h"
#include "HostPidHelper.h"

#include <GlassMessages.h>
#include <ForceUnloadGlassModules.h>
#include <InjectProcessMap.h>
#include <RootBackdropPolicy.h>
#include <GlassModuleRefCount.h>
#include <aclapi.h>
#include <appmodel.h>
#include <sddl.h>
#include <shobjidl.h>
#include <tlhelp32.h>

#include <algorithm>
#include <atomic>
#include <memory>
#include <mutex>
#include <new>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#pragma comment(lib, "advapi32.lib")
#pragma comment(lib, "dwmapi.lib")
#pragma comment(lib, "ole32.lib")
#include <dwmapi.h>

namespace
{
    struct ThreadHook
    {
        DWORD         pid = 0;
        DWORD         tid = 0;
        HWINEVENTHOOK hook = nullptr; // CREATE..SHOW
        HWINEVENTHOOK uncloakHook = nullptr; // UNCLOAKED (вне диапазона CREATE..SHOW)
        // QS ControlCenter: SHOW при cx=cy=0; размер → LOCATIONCHANGE → Attach/IXDE.
        HWINEVENTHOOK locationHook = nullptr;
    };

    GlassMutex g_mx;
    std::unordered_map<unsigned long long, ThreadHook> g_hooks; // key = (pid<<32)|tid
    std::unordered_set<DWORD> g_bootstrappedPids;
    std::unordered_set<DWORD> g_remoteLoadPids;
    std::unordered_map<DWORD, DWORD> g_remoteGuiTids; // pid → GlassGuiThread tid (bootstrap exit)
    // HR12: EnumWindows не видит SEH AppContainer (hwndNull:0 @84414) — копим HWND из OOC/SHOW.
    std::unordered_map<DWORD, std::vector<HWND>> g_remoteCwHwnds;
    std::unordered_set<DWORD> g_attachExistingPosted; // HR16/17: один AttachExisting на pid
    std::unordered_map<DWORD, HANDLE> g_cwForceEvents; // host→SEH: Stop в AC не будит Wait
    // Stop hang: Refresh блокировался на Wait(8s)×failed SEH/SearchHost и не видел StopEvent.
    std::unordered_map<DWORD, ULONGLONG> g_remoteLoadFailUntilMs; // pid → GetTickCount64 cooldown
    // HR18: пакеты, для которых мы вызвали EnableDebugging (нужен парный DisableDebugging).
    std::unordered_set<std::wstring> g_sehPlmDebugPkgs;
    std::unordered_set<DWORD> g_sehPlmWakeLoggedPids; // одноразовые логи провала wake
    bool g_aclDone = false;

    // Inject workers: один поток на CW-хост. Раньше вся цепочка (probe → PLM wake →
    // LoadLibrary → bootstrap) шла последовательно на потоке хоста: SEH ждал своей
    // очереди за SearchHost/SMEH (~5 с на старте, лог NC-latency), а OOC WinEvent не
    // доставлялись, пока Refresh не закончит.
    std::unordered_map<DWORD, HANDLE> g_injectWorkers; // pid → handle потока (в работе / не убран)
    // SetWinEventHook привязан к потоку-владельцу → ставит только поток хоста (PumpHost).
    std::unordered_set<DWORD> g_pendingHookPids;
    // OOC SHOW, пришедший до конца bootstrap: воркер пошлёт REMOTE_SHOW последнему hwnd.
    std::unordered_map<DWORD, HWND> g_pendingShowHwnds;
    std::atomic<DWORD> g_hostThreadId{ 0 };
    std::atomic<bool> g_injectAbort{ false };
    HANDLE g_injectAbortEvent = nullptr; // manual-reset; создаётся на потоке хоста до воркеров

    [[nodiscard]] bool IsPlatformStopSignaled() noexcept
    {
        if (g_injectAbort.load(std::memory_order_acquire))
            return true;
        HANDLE hStop = OpenEventW(SYNCHRONIZE, FALSE, kStopEventName);
        if (!hStop)
            return false;
        const bool signaled = WaitForSingleObject(hStop, 0) == WAIT_OBJECT_0;
        CloseHandle(hStop);
        return signaled;
    }

    // Ожидание remote-потока, прерываемое остановкой платформы и Shutdown хоста.
    // WAIT_OBJECT_0 — поток завершился; любое другое значение — не завершился.
    [[nodiscard]] DWORD WaitRemoteThread(HANDLE hThread, DWORD timeoutMs) noexcept
    {
        HANDLE handles[3] = { hThread, nullptr, nullptr };
        DWORD count = 1;
        if (g_injectAbortEvent)
            handles[count++] = g_injectAbortEvent;
        HANDLE hStop = OpenEventW(SYNCHRONIZE, FALSE, kStopEventName);
        if (hStop)
            handles[count++] = hStop;
        const DWORD wait = WaitForMultipleObjects(count, handles, FALSE, timeoutMs);
        if (hStop)
            CloseHandle(hStop);
        return wait;
    }

    [[nodiscard]] bool IsRemoteLoadCoolingDown(DWORD pid) noexcept
    {
        GlassLockGuard lock(g_mx);
        const auto it = g_remoteLoadFailUntilMs.find(pid);
        if (it == g_remoteLoadFailUntilMs.end())
            return false;
        return GetTickCount64() < it->second;
    }

    void MarkRemoteLoadFailed(DWORD pid) noexcept
    {
        GlassLockGuard lock(g_mx);
        g_remoteLoadFailUntilMs[pid] = GetTickCount64() + 30000ull;
    }

    void ClearRemoteLoadFail(DWORD pid) noexcept
    {
        GlassLockGuard lock(g_mx);
        g_remoteLoadFailUntilMs.erase(pid);
    }

    void CwForceEventName(DWORD pid, wchar_t (&out)[80]) noexcept
    {
        swprintf_s(out, L"Local\\GlassCompat.CwForce.%u", pid);
    }

    [[nodiscard]] PSECURITY_DESCRIPTOR CreateWdAcSd() noexcept
    {
        PSECURITY_DESCRIPTOR sd = nullptr;
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
                L"D:(A;;GA;;;WD)(A;;GA;;;AC)",
                SDDL_REVISION_1,
                &sd,
                nullptr))
        {
            return nullptr;
        }
        return sd;
    }

    // H54: SEH OpenEvent(Stop) ok, но Wait не просыпается (нет cw_watcher_stop_seen).
    // Хост создаёт отдельный event и SetEvent в ForceUnload.
    void EnsureCwForceEvent(DWORD pid) noexcept
    {
        if (!pid)
            return;
        GlassLockGuard lock(g_mx);
        if (g_cwForceEvents.contains(pid))
            return;

        PSECURITY_DESCRIPTOR sd = CreateWdAcSd();
        SECURITY_ATTRIBUTES sa{};
        sa.nLength = sizeof(sa);
        sa.lpSecurityDescriptor = sd;

        wchar_t name[80]{};
        CwForceEventName(pid, name);
        HANDLE hEvt = CreateEventW(sd ? &sa : nullptr, TRUE, FALSE, name);
        if (sd)
            LocalFree(sd);
        if (hEvt)
            g_cwForceEvents.emplace(pid, hEvt);
    }

    void SignalCwForceEvent(DWORD pid) noexcept
    {
        HANDLE hEvt = nullptr;
        {
            GlassLockGuard lock(g_mx);
            if (const auto it = g_cwForceEvents.find(pid); it != g_cwForceEvents.end())
                hEvt = it->second;
        }
        if (hEvt)
            SetEvent(hEvt);
        else
        {
            wchar_t name[80]{};
            CwForceEventName(pid, name);
            if (HANDLE h = OpenEventW(EVENT_MODIFY_STATE, FALSE, name))
            {
                SetEvent(h);
                CloseHandle(h);
            }
        }
    }

    bool SignalCwForceUnloadFlag(DWORD pid) noexcept; // после ModuleBaseInProcess
    void WakeRemoteCwProcess(DWORD pid) noexcept;     // HR8: power (не будит job-freeze)
    void PostWmNullToTrackedHwnds(DWORD pid) noexcept;

    void CloseCwForceEvents() noexcept
    {
        GlassLockGuard lock(g_mx);
        for (auto& [pid, h] : g_cwForceEvents)
        {
            (void)pid;
            if (h)
                CloseHandle(h);
        }
        g_cwForceEvents.clear();
    }

    [[nodiscard]] unsigned long long MakeKey(DWORD pid, DWORD tid) noexcept
    {
        return (static_cast<unsigned long long>(pid) << 32) | tid;
    }

    [[nodiscard]] bool IsCoreWindowHostExe(const wchar_t* base) noexcept
    {
        if (!base)
            return false;
        // Start/Search: TAP на UI-потоке CoreWindow (см. UICompat-CoreWindow.md).
        // H49 был от Attach/IXDE не с UI-потока + без фильтра tid в VTC.
        return _wcsicmp(base, L"ShellExperienceHost.exe") == 0
            || _wcsicmp(base, L"ShellHost.exe") == 0
            || _wcsicmp(base, L"StartMenuExperienceHost.exe") == 0
            || _wcsicmp(base, L"SearchHost.exe") == 0
            || _wcsicmp(base, L"SearchApp.exe") == 0;
    }

    [[nodiscard]] bool IsShellExperienceHostExe(const wchar_t* base) noexcept
    {
        return base && _wcsicmp(base, L"ShellExperienceHost.exe") == 0;
    }

    [[nodiscard]] bool IsShellHostExe(const wchar_t* base) noexcept
    {
        return base && _wcsicmp(base, L"ShellHost.exe") == 0;
    }

    // NC-latency stagger: видимые поверхности (SEH = штора уведомлений,
    // ShellHost = быстрые настройки) инжектятся первыми; SMEH/SearchHost
    // откладываются, пока приоритет не готов (см. Refresh).
    [[nodiscard]] bool IsStaggerPriorityExe(const wchar_t* base) noexcept
    {
        return IsShellExperienceHostExe(base) || IsShellHostExe(base);
    }

    [[nodiscard]] bool QueryProcessExeBase(DWORD pid, wchar_t* baseOut, size_t baseCch) noexcept
    {
        if (!baseOut || baseCch == 0)
            return false;
        baseOut[0] = L'\0';
        wchar_t exe[MAX_PATH]{};
        DWORD n = MAX_PATH;
        HANDLE hp = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
        if (!hp)
            return false;
        const BOOL ok = QueryFullProcessImageNameW(hp, 0, exe, &n);
        CloseHandle(hp);
        if (!ok)
            return false;
        const wchar_t* base = wcsrchr(exe, L'\\');
        base = base ? base + 1 : exe;
        wcsncpy_s(baseOut, baseCch, base, _TRUNCATE);
        return true;
    }

    // Packaged/AppContainer CW-hosts с PLM job freeze (Paused в Task Manager).
    [[nodiscard]] bool IsPlmFreezableCwHostExe(const wchar_t* base) noexcept
    {
        if (!base)
            return false;
        return IsShellExperienceHostExe(base)
            || _wcsicmp(base, L"StartMenuExperienceHost.exe") == 0
            || _wcsicmp(base, L"SearchHost.exe") == 0
            || _wcsicmp(base, L"SearchApp.exe") == 0;
    }

    [[nodiscard]] bool GrantFileAppPackagesRx(const wchar_t* path) noexcept
    {
        if (!path || !path[0])
            return false;

        PSECURITY_DESCRIPTOR pSd = nullptr;
        PACL pOldDacl = nullptr;
        if (GetNamedSecurityInfoW(
                path,
                SE_FILE_OBJECT,
                DACL_SECURITY_INFORMATION,
                nullptr,
                nullptr,
                &pOldDacl,
                nullptr,
                &pSd) != ERROR_SUCCESS)
        {
            return false;
        }

        PSID pSid = nullptr;
        // ALL APPLICATION PACKAGES
        if (!ConvertStringSidToSidW(L"S-1-15-2-1", &pSid) || !pSid)
        {
            if (pSd)
                LocalFree(pSd);
            return false;
        }

        EXPLICIT_ACCESSW ea{};
        ea.grfAccessPermissions = GENERIC_READ | GENERIC_EXECUTE;
        ea.grfAccessMode = GRANT_ACCESS;
        ea.grfInheritance = NO_INHERITANCE;
        ea.Trustee.TrusteeForm = TRUSTEE_IS_SID;
        ea.Trustee.TrusteeType = TRUSTEE_IS_WELL_KNOWN_GROUP;
        ea.Trustee.ptstrName = reinterpret_cast<LPWSTR>(pSid);

        PACL pNewDacl = nullptr;
        const DWORD setEa = SetEntriesInAclW(1, &ea, pOldDacl, &pNewDacl);
        LocalFree(pSid);
        if (setEa != ERROR_SUCCESS || !pNewDacl)
        {
            if (pSd)
                LocalFree(pSd);
            return false;
        }

        const DWORD setInfo = SetNamedSecurityInfoW(
            const_cast<LPWSTR>(path),
            SE_FILE_OBJECT,
            DACL_SECURITY_INFORMATION,
            nullptr,
            nullptr,
            pNewDacl,
            nullptr);

        LocalFree(pNewDacl);
        if (pSd)
            LocalFree(pSd);
        return setInfo == ERROR_SUCCESS;
    }

    [[nodiscard]] std::wstring PeerDllPath(HMODULE hSelf, const wchar_t* dllName) noexcept
    {
        wchar_t path[MAX_PATH]{};
        if (!hSelf || !dllName)
            return {};
        if (GetModuleFileNameW(hSelf, path, MAX_PATH) == 0)
            return {};
        wchar_t* slash = wcsrchr(path, L'\\');
        if (!slash)
            return {};
        slash[1] = L'\0';
        std::wstring full = path;
        full += dllName;
        return full;
    }

    [[nodiscard]] HMODULE ModuleBaseInProcess(DWORD pid, const wchar_t* moduleName) noexcept
    {
        HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, pid);
        if (snap == INVALID_HANDLE_VALUE)
            return nullptr;
        // F5: length-aware compare — длина имени записи проверяется ДО _wcsicmp.
        const SIZE_T leafLen = wcslen(moduleName);
        MODULEENTRY32W me{};
        me.dwSize = sizeof(me);
        HMODULE base = nullptr;
        if (Module32FirstW(snap, &me))
        {
            do
            {
                SIZE_T len = 0;
                while (len <= leafLen && len < _countof(me.szModule) && me.szModule[len] != L'\0')
                    ++len;
                if (len != leafLen)
                    continue;
                if (_wcsicmp(me.szModule, moduleName) == 0)
                {
                    base = me.hModule;
                    break;
                }
            } while (Module32NextW(snap, &me));
        }
        CloseHandle(snap);
        return base;
    }

    [[nodiscard]] bool ModuleLoadedInProcess(DWORD pid, const wchar_t* moduleName) noexcept
    {
        return ModuleBaseInProcess(pid, moduleName) != nullptr;
    }

    // S5 (NC latency): Toolhelp-снапшот модулей на холодном SEH стоит ~235 мс
    // (CreateToolhelp32Snapshot конкурирует с loader lock / AV-сканом).
    // PEB-walk через ReadProcessMemory по уже открытому prep.hProcess даёт ту же
    // базу за единицы мс. Только native==native (обе стороны одной битности —
    // x64↔x64 для CoreWindow-хостов); любая аномалия → false и штатный снапшот.
    [[nodiscard]] bool TryRemoteModuleBaseByPebWalk(
        HANDLE hProcess, const wchar_t* leaf, HMODULE* baseOut, bool* completedOut = nullptr) noexcept
    {
        if (completedOut)
            *completedOut = false;
        if (baseOut)
            *baseOut = nullptr;
        // F5: длина искомого имени — один раз; completedOut=true только при
        // авторитетном исходе (найден / полный круг), аномалии — false.
        const SIZE_T leafLen = (leaf && leaf[0]) ? wcslen(leaf) : 0;
        if (!hProcess || !leaf || !leaf[0] || !baseOut)
            return false;

        // Битность: смещения PEB/LDR совпадают, только если обе стороны native.
        // IsWow64Process2 есть с Win10 — через GetProcAddress, нет = fallback.
        using Wow64Process2Fn = BOOL(WINAPI*)(HANDLE, USHORT*, USHORT*);
        const HMODULE k32 = GetModuleHandleW(L"kernel32.dll");
        auto* const wow64 = k32 ? reinterpret_cast<Wow64Process2Fn>(
            GetProcAddress(k32, "IsWow64Process2")) : nullptr;
        if (!wow64)
            return false;
        USHORT selfMachine = 0, selfNative = 0, procMachine = 0, procNative = 0;
        if (!wow64(GetCurrentProcess(), &selfMachine, &selfNative)
            || !wow64(hProcess, &procMachine, &procNative))
            return false;
        if (selfMachine != IMAGE_FILE_MACHINE_UNKNOWN
            || procMachine != IMAGE_FILE_MACHINE_UNKNOWN)
            return false;

        // Адрес PEB (маска prep.hProcess уже включает QUERY_INFORMATION|VM_READ).
        // PROCESS_EXTENDED_BASIC_INFORMATION, info-class 0 (как в QueryProcessFrozenBit).
        struct ExtendedBasicInfo
        {
            SIZE_T Size;
            PVOID Reserved1;
            PVOID PebBaseAddress;
            PVOID Reserved2[2];
            ULONG_PTR UniqueProcessId;
            PVOID Reserved3;
            ULONG Flags;
        };
        using NtQueryInformationProcessFn = LONG(WINAPI*)(
            HANDLE, INT, PVOID, ULONG, PULONG);
        const HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
        auto* const ntQIP = ntdll ? reinterpret_cast<NtQueryInformationProcessFn>(
            GetProcAddress(ntdll, "NtQueryInformationProcess")) : nullptr;
        if (!ntQIP)
            return false;
        ExtendedBasicInfo info{};
        info.Size = sizeof(info);
        constexpr INT kProcessBasicInformation = 0;
        if (ntQIP(hProcess, kProcessBasicInformation, &info, sizeof(info), nullptr) < 0
            || !info.PebBaseAddress)
            return false;

        // Смещения стабильны со времён NT 5.x; валидация ниже ловит сюрпризы.
#ifdef _WIN64
        constexpr SIZE_T kPebLdrOff = 0x18;    // PEB.Ldr
        constexpr SIZE_T kLdrListOff = 0x20;   // PEB_LDR_DATA.InMemoryOrderModuleList
        constexpr SIZE_T kEntryLinkOff = 0x10; // LDR.InMemoryOrderLinks
        constexpr SIZE_T kEntryBaseOff = 0x30; // LDR.DllBase
        constexpr SIZE_T kEntryNameOff = 0x58; // LDR.BaseDllName
#else
        constexpr SIZE_T kPebLdrOff = 0x0C;
        constexpr SIZE_T kLdrListOff = 0x14;
        constexpr SIZE_T kEntryLinkOff = 0x08;
        constexpr SIZE_T kEntryBaseOff = 0x18;
        constexpr SIZE_T kEntryNameOff = 0x2C;
#endif
        struct RemoteUnicode
        {
            USHORT Length;
            USHORT MaximumLength;
            PVOID Buffer;
        };
        static_assert(sizeof(RemoteUnicode) == sizeof(void*) * 2, "unicode layout");

        auto readRemote = [hProcess](const void* addr, void* buf, SIZE_T n) noexcept -> bool
        {
            SIZE_T done = 0;
            return ReadProcessMemory(hProcess, addr, buf, n, &done) && done == n;
        };

        const BYTE* const peb = static_cast<const BYTE*>(info.PebBaseAddress);
        PVOID ldr = nullptr;
        if (!readRemote(peb + kPebLdrOff, &ldr, sizeof(ldr)) || !ldr)
            return false;
        const BYTE* const headAddr = static_cast<const BYTE*>(ldr) + kLdrListOff;
        PVOID link = nullptr;
        if (!readRemote(headAddr, &link, sizeof(link)) || !link)
            return false;
        constexpr SIZE_T kNameCap = 260;
        wchar_t nameBuf[kNameCap]{};
        const UINT_PTR headVal = reinterpret_cast<UINT_PTR>(headAddr);
        bool completed = false;
        for (int i = 0; i < 4096 && link; ++i)
        {
            if (reinterpret_cast<UINT_PTR>(link) == headVal)
            {
                completed = true; // полный круг — модуля нет (авторитетно)
                break;
            }
            const BYTE* const entry = static_cast<const BYTE*>(link) - kEntryLinkOff;
            PVOID dllBase = nullptr;
            RemoteUnicode un{};
            PVOID next = nullptr;
            if (!readRemote(entry + kEntryBaseOff, &dllBase, sizeof(dllBase))
                || !readRemote(entry + kEntryNameOff, &un, sizeof(un))
                || !readRemote(link, &next, sizeof(next)))
                return false;
            link = next;
            if (!dllBase || un.Length == 0 || un.Length > 512 || (un.Length & 1) || !un.Buffer)
                continue;
            const SIZE_T chars = un.Length / sizeof(wchar_t);
            if (chars != leafLen)
                continue; // F5: длина не совпала — буфер имени не читаем (RPM на каждый модуль — главный расход)
            if (chars >= kNameCap)
                continue;
            if (!readRemote(un.Buffer, nameBuf, un.Length))
                return false;
            // F5-фикс терминатора: было L'\\0' (мультисимвольный литерал вместо NUL) — walk никогда не совпадал и всегда шёл в Toolhelp-fallback.
            nameBuf[chars] = L'\0';
            if (_wcsicmp(nameBuf, leaf) == 0)
            {
                *baseOut = static_cast<HMODULE>(dllBase);
                if (completedOut)
                    *completedOut = true;
                return true;
            }
        }
        if (completedOut)
            *completedOut = completed;
        return false;
    }

    // H54: named Wait в SEH мёртв — пишем export GlassCompat_CwForceUnloadFlag через WPM.
    bool SignalCwForceUnloadFlag(DWORD pid) noexcept
    {
        const HMODULE remoteBase = ModuleBaseInProcess(pid, L"GlassCompat.dll");
        const HMODULE localBase = GetModuleHandleW(L"GlassCompat.dll");
        if (!remoteBase || !localBase)
            return false;

        const FARPROC localFlag = GetProcAddress(localBase, "GlassCompat_CwForceUnloadFlag");
        if (!localFlag)
            return false;

        const auto offset =
            reinterpret_cast<const BYTE*>(localFlag) - reinterpret_cast<const BYTE*>(localBase);
        void* remoteFlag = reinterpret_cast<BYTE*>(remoteBase) + offset;

        HANDLE hProcess = OpenProcess(
            PROCESS_VM_OPERATION | PROCESS_VM_WRITE | PROCESS_VM_READ | PROCESS_QUERY_INFORMATION,
            FALSE,
            pid);
        if (!hProcess)
            return false;

        LONG one = 1;
        SIZE_T written = 0;
        const BOOL ok = WriteProcessMemory(
            hProcess, remoteFlag, &one, sizeof(one), &written);
        const DWORD gle = ok ? 0u : GetLastError();
        LONG readBack = -1;
        SIZE_T readN = 0;
        const BOOL readOk = ok
            && ReadProcessMemory(
                hProcess, remoteFlag, &readBack, sizeof(readBack), &readN);
        CloseHandle(hProcess);

        return ok && written == sizeof(one);
    }

    // HR14b: UWP job freeze → CRT LoadLibrary висит/WerFault (лог @85242).
    // Probe: kernel32!Sleep(1) ≤150ms; если STILL_ACTIVE — процесс не планируется.
    [[nodiscard]] bool IsRemoteProcessSchedulable(DWORD pid) noexcept
    {
        // kernel32 отображается по одному адресу во всех процессах сеанса (на это же
        // опирается LoadLibraryW в TryRemoteLoadLibrary) — снимок модулей не нужен.
        const HMODULE localK32 = GetModuleHandleW(L"kernel32.dll");
        if (!localK32)
            return false;
        const FARPROC localSleep = GetProcAddress(localK32, "Sleep");
        if (!localSleep)
            return false;
        auto* remoteSleep = reinterpret_cast<LPTHREAD_START_ROUTINE>(localSleep);

        HANDLE hProcess = OpenProcess(
            PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION | PROCESS_VM_OPERATION
                | PROCESS_VM_WRITE | PROCESS_VM_READ,
            FALSE,
            pid);
        if (!hProcess)
            return false;

        HANDLE hThread = CreateRemoteThread(
            hProcess,
            nullptr,
            0,
            remoteSleep,
            reinterpret_cast<LPVOID>(static_cast<ULONG_PTR>(1)),
            0,
            nullptr);
        bool ok = false;
        DWORD wait = WAIT_FAILED;
        DWORD exitCode = 0;
        if (hThread)
        {
            wait = WaitForSingleObject(hThread, 150);
            (void)GetExitCodeThread(hThread, &exitCode);
            if (wait == WAIT_TIMEOUT)
                (void)TerminateThread(hThread, 0); // не оставлять зомби в frozen
            CloseHandle(hThread);
            ok = (wait == WAIT_OBJECT_0);
        }
        CloseHandle(hProcess);

        return ok;
    }

    // NC-latency: бит IsFrozen вместо 150-мс probe для ПЕРВИЧНОГО решения
    // frozen/wake. Probe на замороженном занимал ~1.6 с (таймаут + замороженные
    // syscalls); чтение бита — микросекунды. Финальный 150-мс probe-гейт перед
    // CreateRemoteThread сохраняется (@85242 freeze→WerFault).
    // Возврат false = бит прочитать не удалось (frozenOut=true, безопасный путь).
    [[nodiscard]] bool QueryProcessFrozenBit(DWORD pid, bool& frozenOut) noexcept
    {
        frozenOut = true;
        HANDLE hProcess = OpenProcess(PROCESS_QUERY_INFORMATION, FALSE, pid);
        if (!hProcess)
            return false;
        // PROCESS_EXTENDED_BASIC_INFORMATION (ProcessBasicInformation, info-class 0).
        struct ExtendedBasicInfo
        {
            SIZE_T Size;
            PVOID Reserved1;
            PVOID PebBaseAddress;
            PVOID Reserved2[2];
            ULONG_PTR UniqueProcessId;
            PVOID Reserved3;
            union
            {
                ULONG Flags;
                struct
                {
                    ULONG IsProtectedProcess : 1;
                    ULONG IsWow64Process : 1;
                    ULONG IsProcessDeleting : 1;
                    ULONG IsCrossSessionCreate : 1;
                    ULONG IsFrozen : 1;
                    ULONG IsBackground : 1;
                    ULONG IsStronglyNamed : 1;
                    ULONG IsSecureProcess : 1;
                    ULONG IsSubsystemProcess : 1;
                    ULONG SpareBits : 23;
                } Bits;
            } u;
        };
        using NtQueryInformationProcessFn = LONG(WINAPI*)(
            HANDLE, INT, PVOID, ULONG, PULONG);
        const HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
        auto* const ntQIP = ntdll ? reinterpret_cast<NtQueryInformationProcessFn>(
            GetProcAddress(ntdll, "NtQueryInformationProcess")) : nullptr;
        bool ok = false;
        if (ntQIP)
        {
            ExtendedBasicInfo info{};
            info.Size = sizeof(info);
            constexpr INT kProcessBasicInformation = 0;
            if (ntQIP(hProcess, kProcessBasicInformation, &info, sizeof(info), nullptr) >= 0)
            {
                frozenOut = info.u.Bits.IsFrozen != 0;
                ok = true;
            }
        }
        CloseHandle(hProcess);
        return ok;
    }

    // HR18: «Paused» в Task Manager у SEH = PLM suspend (не NtSuspend; HR13 resumedThr:0).
    // Microsoft: IPackageDebugSettings (PLMDebug) — EnableDebugging отключает auto-suspend,
    // Resume явно будит; Suspend+DisableDebugging возвращает управление PLM.
    // Windhawk этого цикла не делает (CRT/APC + ACL AppContainer).
    [[nodiscard]] bool QueryPackageFullNameForPid(DWORD pid, std::wstring& out) noexcept
    {
        out.clear();
        HANDLE hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
        if (!hProcess)
            return false;
        UINT32 len = 0;
        LONG rc = GetPackageFullName(hProcess, &len, nullptr);
        if (rc != ERROR_INSUFFICIENT_BUFFER || len == 0)
        {
            CloseHandle(hProcess);
            return false;
        }
        out.assign(static_cast<size_t>(len), L'\0');
        rc = GetPackageFullName(hProcess, &len, out.data());
        CloseHandle(hProcess);
        if (rc != ERROR_SUCCESS)
        {
            out.clear();
            return false;
        }
        while (!out.empty() && out.back() == L'\0')
            out.pop_back();
        return !out.empty();
    }

    [[nodiscard]] IPackageDebugSettings* CreatePackageDebugSettings() noexcept
    {
        IPackageDebugSettings* settings = nullptr;
        const HRESULT hr = CoCreateInstance(
            CLSID_PackageDebugSettings,
            nullptr,
            CLSCTX_INPROC_SERVER,
            IID_PPV_ARGS(&settings));
        if (FAILED(hr))
            return nullptr;
        return settings;
    }

    void LogSehPlmWakeFailureOnce(DWORD pid, const std::wstring& pkg, HRESULT hrEnable, HRESULT hrResume) noexcept
    {
        bool first = false;
        {
            GlassLockGuard lock(g_mx);
            first = g_sehPlmWakeLoggedPids.insert(pid).second;
        }
        if (!first)
            return;
        DebugLog(
            DBG_WARNING,
            L"[GlassCompat][CWInject] PLM wake failed pid=%u pkg=%s hrEnable=%08X hrResume=%08X",
            static_cast<unsigned>(pid), pkg.empty() ? L"<none>" : pkg.c_str(),
            static_cast<unsigned>(hrEnable), static_cast<unsigned>(hrResume));
    }

    // Будит PLM-suspended пакет: EnableDebugging + Resume. Возвращает true если после этого
    // remote Sleep-probe проходит (процесс снова планируется).
    // fastProbe=true: только Enable+Resume, sched — по frozen-биту (мкс), без
    // дорогого remote-probe. Только для overlapped-пути: гейт ниже проверит
    // по-настоящему (бит + fallback на probe). Shutdown-caller'ы — default.
    [[nodiscard]] bool TrySehPlmWake(DWORD pid, bool fastProbe = false) noexcept
    {
        std::wstring pkg;
        const bool gotPkg = QueryPackageFullNameForPid(pid, pkg);
        if (!gotPkg)
        {
            LogSehPlmWakeFailureOnce(pid, pkg, E_FAIL, E_FAIL);
            return false;
        }

        const ULONGLONG tCo0 = GetTickCount64();
        const HRESULT hrInit = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        const bool needUninit = SUCCEEDED(hrInit);

        IPackageDebugSettings* settings = CreatePackageDebugSettings();
        const ULONGLONG coMs = GetTickCount64() - tCo0;
        HRESULT hrEn = E_FAIL;
        HRESULT hrRes = E_FAIL;
        ULONGLONG enMs = 0;
        ULONGLONG resMs = 0;
        // Воркеры разных pid идут параллельно: право на EnableDebugging пакета берём
        // атомарно (insert под g_mx), иначе два потока удвоят refcount PLMDebug.
        bool claimedEnable = false;
        {
            GlassLockGuard lock(g_mx);
            claimedEnable = g_sehPlmDebugPkgs.insert(pkg).second;
        }
        if (settings)
        {
            // Повторный EnableDebugging увеличивает refcount PLMDebug — Disable один раз
            // не снимает режим (утечка «не suspend»).
            if (!claimedEnable)
                hrEn = S_OK;
            else
            {
                const ULONGLONG tEn0 = GetTickCount64();
                hrEn = settings->EnableDebugging(pkg.c_str(), nullptr, nullptr);
                enMs = GetTickCount64() - tEn0;
            }
            const ULONGLONG tRes0 = GetTickCount64();
            hrRes = settings->Resume(pkg.c_str());
            resMs = GetTickCount64() - tRes0;
            settings->Release();
        }
        if (claimedEnable && FAILED(hrEn))
        {
            GlassLockGuard lock(g_mx);
            g_sehPlmDebugPkgs.erase(pkg);
        }

        const ULONGLONG tChk0 = GetTickCount64();
        bool sched = false;
        if (fastProbe)
        {
            bool frozenBit = true;
            sched = QueryProcessFrozenBit(pid, frozenBit) && !frozenBit;
        }
        else
        {
            sched = IsRemoteProcessSchedulable(pid);
        }
        const ULONGLONG chkMs = GetTickCount64() - tChk0;
        if (!sched)
            LogSehPlmWakeFailureOnce(pid, pkg, hrEn, hrRes);
        // DIAG (NC latency): HRESULT wake'а на КАЖДОЙ попытке (успех — тоже), тик для host-таймлайна.
        DebugLog(
            DBG_IMPORTANT,
            L"[GlassCompat][CWInject][Diag] wake tick=%llu pid=%u pkg=%s hrEnable=%08X hrResume=%08X sched=%d coMs=%llu enMs=%llu resMs=%llu chkMs=%llu",
            static_cast<unsigned long long>(GetTickCount64()),
            static_cast<unsigned>(pid), pkg.c_str(),
            static_cast<unsigned>(hrEn), static_cast<unsigned>(hrRes), sched ? 1 : 0,
            static_cast<unsigned long long>(coMs),
            static_cast<unsigned long long>(enMs),
            static_cast<unsigned long long>(resMs),
            static_cast<unsigned long long>(chkMs));

        if (needUninit)
            CoUninitialize();
        return sched;
    }

    // HR18b (лог @3677–3678): Suspend при stillLoaded:true заморозил FreeSelf —
    // DLL ушла только после NC thaw. Компромисс: НЕ Suspend; DisableDebugging
    // только когда модуль уже снят; иначе оставить EnableDebugging (система/PLM
    // сами поставят на паузу после Disable, когда auto-suspend снова разрешён).
    void TrySehPlmRest(DWORD pid, bool /*suspendToo*/) noexcept
    {
        std::wstring pkg;
        if (!QueryPackageFullNameForPid(pid, pkg))
            return;

        bool weEnabled = false;
        {
            GlassLockGuard lock(g_mx);
            weEnabled = g_sehPlmDebugPkgs.find(pkg) != g_sehPlmDebugPkgs.end();
        }
        if (!weEnabled)
            return;

        const HRESULT hrInit = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        const bool needUninit = SUCCEEDED(hrInit);

        IPackageDebugSettings* settings = CreatePackageDebugSettings();
        HRESULT hrDis = E_FAIL;
        if (settings)
        {
            // Suspend намеренно НЕ вызываем (HR18b).
            hrDis = settings->DisableDebugging(pkg.c_str());
            settings->Release();
        }
        if (SUCCEEDED(hrDis))
        {
            GlassLockGuard lock(g_mx);
            g_sehPlmDebugPkgs.erase(pkg);
        }

        if (needUninit)
            CoUninitialize();
    }

    // NC-latency: подготовка remote LoadLibrary, отделённая от создания потока.
    // Begin (pre-check + OpenProcess + alloc + write) безопасен на frozen-процессе и
    // идёт параллельно с async PLM-wake; Finish создаёт поток только после wake.
    // S5b: pre-check — PEB-walk по prep.hProcess (мс); Toolhelp-снапшот — только
    // fallback (отказ OpenProcess / аномалия walk), семантика 1:1.
    struct RemoteLoadPrep
    {
        HANDLE hProcess = nullptr;
        void* remote = nullptr;
        ULONGLONG snapPreMs = 0;
        ULONGLONG prepMs = 0;
        ULONGLONG openMs = 0; // DIAG-4: OpenProcess отдельно от alloc+write (prepMs)
    };

    void AbortRemoteLoadPrep(RemoteLoadPrep& prep) noexcept
    {
        if (prep.remote && prep.hProcess)
            VirtualFreeEx(prep.hProcess, prep.remote, 0, MEM_RELEASE);
        if (prep.hProcess)
            CloseHandle(prep.hProcess);
        prep = RemoteLoadPrep{};
    }

    // Возврат: 1 — уже загружен (база в outBase), 0 — prep готов к Finish,
    // -1 — фатально (prep пуст, отменять нечего).
    [[nodiscard]] int BeginRemoteLoadLibrary(
        DWORD pid,
        const std::wstring& dllPath,
        const wchar_t* loadedLeafName,
        RemoteLoadPrep& prep,
        HMODULE* outBase = nullptr) noexcept
    {
        prep = RemoteLoadPrep{};
        if (outBase)
            *outBase = nullptr;
        if (dllPath.empty() || !loadedLeafName || !loadedLeafName[0])
            return -1;

        // S5b: OpenProcess первым, pre-check — PEB-walk по хэндлу (мс вместо
        // Toolhelp-снапшота ~235 мс на non-frozen пути). Fallback на старый порядок
        // при отказе OpenProcess: уже-загруженность показывает только снапшот —
        // семантика 1:1 (уже загружен => возврат 1 даже без хэндла процесса).
        const ULONGLONG tOpen0 = GetTickCount64();
        prep.hProcess = OpenProcess(
            PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION | PROCESS_VM_OPERATION
                | PROCESS_VM_WRITE | PROCESS_VM_READ,
            FALSE,
            pid);
        prep.openMs = GetTickCount64() - tOpen0;
        if (!prep.hProcess)
        {
            const ULONGLONG tSnap0 = GetTickCount64();
            const HMODULE already = ModuleBaseInProcess(pid, loadedLeafName);
            prep.snapPreMs = GetTickCount64() - tSnap0;
            if (already)
            {
                if (outBase)
                    *outBase = already;
                return 1;
            }
            return -1;
        }
        if (IsPlatformStopSignaled())
        {
            AbortRemoteLoadPrep(prep);
            return -1;
        }
        {
            // S5b: тот же PEB-walk, что и пост-проверка в Finish (S5). Завершённый
            // walk (найден / полный круг) авторитетен; аномалия (completed=false) —
            // штатный Toolhelp-снапшот, как раньше.
            HMODULE base = nullptr;
            bool walkCompleted = false;
            const ULONGLONG tWalk0 = GetTickCount64();
            const bool foundWalk =
                TryRemoteModuleBaseByPebWalk(prep.hProcess, loadedLeafName, &base, &walkCompleted) && base;
            const ULONGLONG walkMs = GetTickCount64() - tWalk0;
            if (foundWalk)
            {
                if (outBase)
                    *outBase = base;
                AbortRemoteLoadPrep(prep);
                return 1;
            }
            if (!walkCompleted)
            {
                const ULONGLONG tSnap0 = GetTickCount64();
                const HMODULE already = ModuleBaseInProcess(pid, loadedLeafName);
                prep.snapPreMs = GetTickCount64() - tSnap0;
                if (already)
                {
                    if (outBase)
                        *outBase = already;
                    AbortRemoteLoadPrep(prep);
                    return 1;
                }
            }
            else
            {
                prep.snapPreMs = walkMs; // load-строка DIAG: snapMs = время pre-check
            }
        }

        const ULONGLONG tPrep0 = GetTickCount64();
        const SIZE_T bytes = (dllPath.size() + 1) * sizeof(wchar_t);
        prep.remote = VirtualAllocEx(prep.hProcess, nullptr, bytes, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        if (!prep.remote)
        {
            AbortRemoteLoadPrep(prep);
            return -1;
        }
        if (!WriteProcessMemory(prep.hProcess, prep.remote, dllPath.c_str(), bytes, nullptr))
        {
            AbortRemoteLoadPrep(prep);
            return -1;
        }
        prep.prepMs = GetTickCount64() - tPrep0;
        return 0;
    }

    // gate: -1 — гейт не выполнялся (fromShow/не-frozen путь), 0/1 — результат
    // финального probe перед CreateRemoteThread (см. FrozenLoadWithAsyncWake).
    [[nodiscard]] bool FinishRemoteLoadLibrary(
        DWORD pid,
        const wchar_t* loadedLeafName,
        RemoteLoadPrep& prep,
        int gate,
        ULONGLONG gateMs,
        HMODULE* outBase = nullptr,
        ULONGLONG proMs = 0,
        HANDLE* processOut = nullptr) noexcept
    {
        if (outBase)
            *outBase = nullptr;
        if (processOut)
            *processOut = nullptr;
        HANDLE hProcess = prep.hProcess;
        void* remote = prep.remote;
        const ULONGLONG snapPreMs = prep.snapPreMs;
        const ULONGLONG prepMs = prep.prepMs;
        const ULONGLONG openMs = prep.openMs;
        prep = RemoteLoadPrep{};
        if (!hProcess || !remote || !loadedLeafName || !loadedLeafName[0])
        {
            if (remote && hProcess)
                VirtualFreeEx(hProcess, remote, 0, MEM_RELEASE);
            if (hProcess)
                CloseHandle(hProcess);
            return false;
        }

        bool ok = false;
        bool threadPending = false;
        {
            HMODULE hKernel = GetModuleHandleW(L"kernel32.dll");
            auto* pLoad = hKernel
                ? reinterpret_cast<LPTHREAD_START_ROUTINE>(GetProcAddress(hKernel, "LoadLibraryW"))
                : nullptr;
            if (pLoad)
            {
                // DIAG (NC latency): tickCreate->dllmainTick (SEH) покажет, стартует ли поток внутри сразу.
                const ULONGLONG tickCreate = GetTickCount64();
                HANDLE hThread = CreateRemoteThread(hProcess, nullptr, 0, pLoad, remote, 0, nullptr);
                const DWORD gleCreate = hThread ? 0 : GetLastError();
                DWORD waitRes = WAIT_FAILED;
                ULONGLONG tickWaitDone = GetTickCount64();
                ULONGLONG snapPostMs = 0;
                ULONGLONG freeMs = 0; // DIAG-4: PEB-walk пост-проверки отдельно
                int resKind = 0; // S5: 0 = Toolhelp-снапшот, 1 = PEB-walk
                if (hThread)
                {
                    // Ожидание идёт в inject-воркере и прерывается остановкой платформы.
                    waitRes = WaitRemoteThread(hThread, 2000);
                    tickWaitDone = GetTickCount64();
                    threadPending = waitRes != WAIT_OBJECT_0;
                    CloseHandle(hThread);
                    const ULONGLONG tSnapPost0 = GetTickCount64();
                    // S5: база через PEB-walk (мс) вместо снапшота (~235 мс);
                    // неудача = штатный снапшот (статус-кво).
                    HMODULE base = nullptr;
                    {
                        const ULONGLONG tFree0 = GetTickCount64();
                        const bool pebOk =
                            TryRemoteModuleBaseByPebWalk(hProcess, loadedLeafName, &base) && base;
                        freeMs = GetTickCount64() - tFree0;
                        if (pebOk)
                            resKind = 1;
                    }
                    if (!resKind)
                        base = ModuleBaseInProcess(pid, loadedLeafName);
                    snapPostMs = GetTickCount64() - tSnapPost0;
                    ok = base != nullptr;
                    if (outBase)
                        *outBase = base;
                }
                DebugLog(
                    DBG_IMPORTANT,
                    L"[GlassCompat][CWInject][Diag] load pid=%u dll=%s tickCreate=%llu tickWaitDone=%llu waitRes=%lu ok=%d gleCreate=%lu snapMs=%llu prepMs=%llu gateMs=%llu gate=%d snapPostMs=%llu res=%d openMs=%llu freeMs=%llu proMs=%llu",
                    static_cast<unsigned>(pid), loadedLeafName,
                    static_cast<unsigned long long>(tickCreate),
                    static_cast<unsigned long long>(tickWaitDone),
                    static_cast<unsigned long>(waitRes), ok ? 1 : 0,
                    static_cast<unsigned long>(gleCreate),
                    static_cast<unsigned long long>(snapPreMs),
                    static_cast<unsigned long long>(prepMs),
                    static_cast<unsigned long long>(gateMs), gate,
                    static_cast<unsigned long long>(snapPostMs), resKind,
                    static_cast<unsigned long long>(openMs),
                    static_cast<unsigned long long>(freeMs),
                    static_cast<unsigned long long>(proMs));
            }
        }

        // Поток ещё не дошёл до LoadLibraryW (frozen / занятый loader lock): путь должен
        // пережить ожидание, иначе LoadLibraryW прочитает освобождённую память.
        // Один буфер пути на неудачную попытку остаётся в целевом процессе.
        if (!threadPending)
            VirtualFreeEx(hProcess, remote, 0, MEM_RELEASE);
        // S4: успешный load без висящего потока — prep.hProcess переиспользуется
        // для bootstrap (ownership переходит вызывающему; закроет bootstrap/воркер).
        if (processOut && ok && !threadPending)
            *processOut = hProcess;
        else
            CloseHandle(hProcess);
        if (ok && _wcsicmp(loadedLeafName, L"GlassCompat.dll") == 0)
        {
            GlassLockGuard lock(g_mx);
            g_remoteLoadPids.insert(pid);
        }
        return ok;
    }

    // Remote LoadLibrary произвольного peer DLL (GlassCompat / UICompat / …).
    bool TryRemoteLoadLibrary(
        DWORD pid,
        const std::wstring& dllPath,
        const wchar_t* loadedLeafName,
        HMODULE* outBase = nullptr,
        HANDLE* processOut = nullptr) noexcept
    {
        if (processOut)
            *processOut = nullptr;
        RemoteLoadPrep prep;
        const int begun = BeginRemoteLoadLibrary(pid, dllPath, loadedLeafName, prep, outBase);
        if (begun > 0)
            return true;
        if (begun < 0)
            return false;
        return FinishRemoteLoadLibrary(pid, loadedLeafName, prep, -1, 0, outBase, 0, processOut);
    }

    DWORD WINAPI PlmWakeThreadProc(LPVOID param) noexcept
    {
        const DWORD pid = static_cast<DWORD>(reinterpret_cast<ULONG_PTR>(param));
        const bool sched = TrySehPlmWake(pid, true);
        return sched ? 1u : 0u;
    }

    // NC-latency: frozen-путь с overlap. PLM-wake (COM RPC, ~2 с) идёт в отдельном
    // потоке параллельно с подготовкой загрузки (снапшот + alloc + write безопасны
    // на frozen-процессе). Финальный гейт перед CreateRemoteThread: сначала
    // frozen-бит (мкс, gate=2), probe 150 мс — только если бит говорит
    // frozen/неизвестен (gate=1). Порядок wake-before-load (@85242 freeze→WerFault)
    // не нарушается: бит — то же PLM-состояние, что снимает Resume.
    [[nodiscard]] bool FrozenLoadWithAsyncWake(
        DWORD pid,
        const std::wstring& dllPath,
        HMODULE* outBase = nullptr,
        HANDLE* processOut = nullptr) noexcept
    {
        if (outBase)
            *outBase = nullptr;
        if (processOut)
            *processOut = nullptr;
        HANDLE hWake = CreateThread(
            nullptr, 0, PlmWakeThreadProc,
            reinterpret_cast<LPVOID>(static_cast<ULONG_PTR>(pid)), 0, nullptr);
        if (!hWake)
        {
            // Нет потока — старое синхронное поведение (wake здесь, гейт ниже).
            // Re-probe не нужен и здесь: гейт ниже проверит сам.
            (void)TrySehPlmWake(pid, true);
        }
        RemoteLoadPrep prep;
        const int begun = BeginRemoteLoadLibrary(pid, dllPath, L"GlassCompat.dll", prep, outBase);
        if (begun > 0)
        {
            // Уже загружен (гонка со снапшотом воркера): wake не нужен.
            if (hWake)
                CloseHandle(hWake);
            return true;
        }
        if (begun < 0)
        {
            if (hWake)
                CloseHandle(hWake);
            // Аналог load-fail старого кода: 30-с cooldown (gate-fail ниже —
            // аналог wake-fail, без cooldown, повтор через 3 с).
            MarkRemoteLoadFailed(pid);
            return false;
        }
        if (hWake)
        {
            // Join отзывчив к Stop и ограничен 20 с; при таймауте поток бросаем
            // (завершится сам, утечка — один поток на попытку) и решает гейт.
            ULONGLONG waitedMs = 0;
            for (;;)
            {
                if (WaitForSingleObject(hWake, 500) == WAIT_OBJECT_0)
                    break;
                if (IsPlatformStopSignaled())
                    break;
                waitedMs += 500;
                if (waitedMs >= 20000)
                    break;
            }
            CloseHandle(hWake);
        }
        if (IsPlatformStopSignaled())
        {
            AbortRemoteLoadPrep(prep);
            return false;
        }
        const ULONGLONG tGate0 = GetTickCount64();
        int gateKind = 1;
        bool frozenBit = true;
        bool gate = false;
        ULONGLONG proMs = 0; // DIAG-4: 150-мс probe отдельно от frozen-бита (мкс)
        if (QueryProcessFrozenBit(pid, frozenBit) && !frozenBit)
        {
            gate = true;
            gateKind = 2;
        }
        else
        {
            const ULONGLONG tPro0 = GetTickCount64();
            gate = IsRemoteProcessSchedulable(pid);
            proMs = GetTickCount64() - tPro0;
        }
        const ULONGLONG gateMs = GetTickCount64() - tGate0;
        if (!gate)
        {
            DebugLog(
                DBG_IMPORTANT,
                L"[GlassCompat][CWInject][Diag] gate pid=%u gateMs=%llu proMs=%llu ok=0",
                static_cast<unsigned>(pid),
                static_cast<unsigned long long>(gateMs),
                static_cast<unsigned long long>(proMs));
            AbortRemoteLoadPrep(prep);
            return false;
        }
        return FinishRemoteLoadLibrary(pid, L"GlassCompat.dll", prep, gateKind, gateMs, outBase, proMs, processOut);
    }

    // knownBase: база GlassCompat из только что сделанного снимка (экономит снимок модулей).
    // diagLog: DIAG (NC latency) — тики remote-потока Initialize.
    // S4: reuseProcess — уже открытый prep.hProcess загрузки (ownership переходит
    // сюда: функция закрывает его во ВСЕХ выходах). bootParam: S6-hint режима
    // для таргета (nullptr — старого поведения нет hint'а).
    bool TryRemoteBootstrap(DWORD pid, HMODULE knownBase = nullptr, bool diagLog = false, HANDLE reuseProcess = nullptr, LPVOID bootParam = nullptr) noexcept
    {
        auto closeReuse = [&reuseProcess]() noexcept
        {
            if (reuseProcess)
            {
                CloseHandle(reuseProcess);
                reuseProcess = nullptr;
            }
        };
        {
            GlassLockGuard lock(g_mx);
            if (g_bootstrappedPids.contains(pid))
            {
                closeReuse();
                return true;
            }
        }

        const HMODULE remoteBase =
            knownBase ? knownBase : ModuleBaseInProcess(pid, L"GlassCompat.dll");
        const HMODULE localBase = GetModuleHandleW(L"GlassCompat.dll");
        if (!remoteBase || !localBase)
        {
            closeReuse();
            return false;
        }

        const FARPROC localFn = GetProcAddress(localBase, "GlassCompat_RemoteBootstrap");
        if (!localFn)
        {
            closeReuse();
            return false;
        }

        const auto offset =
            reinterpret_cast<const BYTE*>(localFn) - reinterpret_cast<const BYTE*>(localBase);
        auto* remoteFn = reinterpret_cast<LPTHREAD_START_ROUTINE>(
            reinterpret_cast<BYTE*>(remoteBase) + offset);

        HANDLE hProcess = reuseProcess; // S4: второй OpenProcess не нужен
        reuseProcess = nullptr;         // владение ниже у hProcess (CloseHandle в конце)
        if (!hProcess)
        {
            hProcess = OpenProcess(
                PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION | PROCESS_VM_OPERATION
                    | PROCESS_VM_WRITE | PROCESS_VM_READ,
                FALSE,
                pid);
            if (!hProcess)
                return false;
        }

        DWORD exitCode = 0;
        bool ok = false;
        const ULONGLONG tickCreate = GetTickCount64();
        HANDLE hThread = CreateRemoteThread(hProcess, nullptr, 0, remoteFn, bootParam, 0, nullptr);
        DWORD waitRes = WAIT_FAILED;
        if (hThread)
        {
            // Незавершённый поток даёт STILL_ACTIVE (259) — это не GUI tid.
            waitRes = WaitRemoteThread(hThread, 15000);
            const bool finished = waitRes == WAIT_OBJECT_0;
            if (finished)
                GetExitCodeThread(hThread, &exitCode);
            CloseHandle(hThread);
            // H54: exit = GlassGuiThread tid (или 1 на legacy).
            ok = finished && (exitCode != 0);
        }
        const DWORD gle = GetLastError();
        CloseHandle(hProcess);
        if (diagLog)
        {
            DebugLog(
                DBG_IMPORTANT,
                L"[GlassCompat][CWInject][Diag] bootstrap pid=%u tickCreate=%llu tickDone=%llu waitRes=%lu exit=%lu ok=%d",
                static_cast<unsigned>(pid),
                static_cast<unsigned long long>(tickCreate),
                static_cast<unsigned long long>(GetTickCount64()),
                static_cast<unsigned long>(waitRes),
                static_cast<unsigned long>(exitCode), ok ? 1 : 0);
        }

        if (ok)
        {
            {
                GlassLockGuard lock(g_mx);
                g_bootstrappedPids.insert(pid);
                g_remoteLoadPids.insert(pid);
                if (exitCode > 1u)
                    g_remoteGuiTids[pid] = exitCode;
            }
            EnsureCwForceEvent(pid);
        }
        return ok;
    }

    // Explorer WinEvent-inject: нет bootstrap exit-tid — читаем GlassCompat_GuiThreadId.
    // ok=true: RPM успешен (tid может быть 0 после FreeSelf). ok=false: нет модуля / нет доступа.
    [[nodiscard]] bool TryReadRemoteGuiThreadIdEx(DWORD pid, DWORD* outTid) noexcept
    {
        if (outTid)
            *outTid = 0;
        const HMODULE remoteBase = ModuleBaseInProcess(pid, L"GlassCompat.dll");
        const HMODULE localBase = GetModuleHandleW(L"GlassCompat.dll");
        if (!remoteBase || !localBase)
            return false;

        const FARPROC localTid = GetProcAddress(localBase, "GlassCompat_GuiThreadId");
        if (!localTid)
            return false;

        const auto offset =
            reinterpret_cast<const BYTE*>(localTid) - reinterpret_cast<const BYTE*>(localBase);
        void* remoteTid = reinterpret_cast<BYTE*>(remoteBase) + offset;

        HANDLE hProcess = OpenProcess(
            PROCESS_VM_READ | PROCESS_QUERY_INFORMATION, FALSE, pid);
        if (!hProcess)
            return false;

        DWORD tid = 0;
        SIZE_T readN = 0;
        const BOOL ok = ReadProcessMemory(hProcess, remoteTid, &tid, sizeof(tid), &readN);
        CloseHandle(hProcess);
        if (!ok || readN != sizeof(tid))
            return false;
        if (outTid)
            *outTid = tid;
        return true;
    }

    [[nodiscard]] DWORD TryReadRemoteGuiThreadId(DWORD pid) noexcept
    {
        DWORD tid = 0;
        if (!TryReadRemoteGuiThreadIdEx(pid, &tid) || tid <= 1u)
            return 0;
        return tid;
    }

    [[nodiscard]] bool IsThreadAlive(DWORD tid) noexcept
    {
        if (tid <= 1u)
            return false;
        HANDLE h = OpenThread(SYNCHRONIZE | THREAD_QUERY_LIMITED_INFORMATION, FALSE, tid);
        if (!h)
            return false;
        const DWORD wr = WaitForSingleObject(h, 0);
        CloseHandle(h);
        // WAIT_TIMEOUT = ещё жив; WAIT_OBJECT_0 = уже завершён.
        return wr == WAIT_TIMEOUT;
    }

    /// Live GuiTid: успешный WPM=0 (FreeSelf) не откатывается на cache.
    [[nodiscard]] DWORD ResolveLiveGuiTid(DWORD pid) noexcept
    {
        DWORD wpmTid = 0;
        const bool wpmOk = TryReadRemoteGuiThreadIdEx(pid, &wpmTid);
        DWORD cached = 0;
        {
            GlassLockGuard lock(g_mx);
            if (const auto it = g_remoteGuiTids.find(pid); it != g_remoteGuiTids.end())
                cached = it->second;
        }

        DWORD tid = 0;
        if (wpmOk)
        {
            // FreeSelf пишет 0 — не подставлять stale bootstrap tid.
            tid = (wpmTid > 1u && IsThreadAlive(wpmTid)) ? wpmTid : 0;
        }
        else if (cached > 1u && IsThreadAlive(cached))
        {
            tid = cached;
        }

        {
            GlassLockGuard lock(g_mx);
            if (tid > 1u)
                g_remoteGuiTids[pid] = tid;
            else
                g_remoteGuiTids.erase(pid);
        }
        return tid;
    }

    void PostWmNullAllThreads(DWORD pid) noexcept
    {
        HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
        if (snap == INVALID_HANDLE_VALUE)
            return;
        THREADENTRY32 te{};
        te.dwSize = sizeof(te);
        if (Thread32First(snap, &te))
        {
            do
            {
                if (te.th32OwnerProcessID != pid)
                    continue;
                (void)PostThreadMessageW(te.th32ThreadID, WM_NULL, 0, 0);
            } while (Thread32Next(snap, &te));
        }
        CloseHandle(snap);
    }

    // H54: PostThreadMessage(WM_QUIT) только на GlassGuiThread.
    // Сигнал unload без ожидания (HR6: параллельно всем CW PID).
    bool SignalRemoteUnload(DWORD pid) noexcept
    {
        const bool flagOk = SignalCwForceUnloadFlag(pid);
        SignalCwForceEvent(pid);
        WakeRemoteCwProcess(pid);

        const DWORD guiTid = ResolveLiveGuiTid(pid);
        if (guiTid > 1u)
        {
            (void)PostThreadMessageW(guiTid, WM_QUIT, 0, 0);
        }
        else
        {
            // FreeSelf уже сбросил GuiThreadId / поток мёртв — только WM_NULL.
            // WM_QUIT всем потокам explorer → чёрный рабочий стол.
            PostWmNullAllThreads(pid);
        }
        return flagOk;
    }

    // ShellHost: после HostShutdown + успешного Unhook всех WinEvent-hook,
    // завершённого path=1 (GuiTid=0) и снятия remote/self pins может остаться
    // только deferred INCONTEXT-ref Windows. Remote FreeLibrary — только после
    // wake-шторма; иначе callback в unmapped образе (dump 18.08).
    [[nodiscard]] bool TryRemoteDropShellHostResidualPin(DWORD pid) noexcept
    {
        const DWORD guiTid0 = ResolveLiveGuiTid(pid);
        const bool loaded0 = ModuleLoadedInProcess(pid, L"GlassCompat.dll");
        if (guiTid0 != 0)
        {
            DebugLog(
                DBG_IMPORTANT,
                L"[GlassCompat][CWInject] residual skip pid=%u (gui live)",
                static_cast<unsigned>(pid));
            return false;
        }

        if (!loaded0)
            return true;

        constexpr int kWakeRounds = 8;
        for (int i = 0; i < kWakeRounds; ++i)
        {
            PostWmNullToTrackedHwnds(pid);
            WakeRemoteCwProcess(pid);
            PostWmNullAllThreads(pid);
            Sleep(50);
            if (!ModuleLoadedInProcess(pid, L"GlassCompat.dll"))
                return true;
            if (ResolveLiveGuiTid(pid) != 0)
            {
                DebugLog(
                    DBG_IMPORTANT,
                    L"[GlassCompat][CWInject] residual skip pid=%u (gui revived)",
                    static_cast<unsigned>(pid));
                return false;
            }
        }

        if (!ModuleLoadedInProcess(pid, L"GlassCompat.dll"))
            return true;

        const HMODULE remoteCompat = ModuleBaseInProcess(pid, L"GlassCompat.dll");
        const HMODULE remoteKernel = ModuleBaseInProcess(pid, L"kernel32.dll");
        const HMODULE localKernel = GetModuleHandleW(L"kernel32.dll");
        if (!remoteCompat || !remoteKernel || !localKernel)
            return false;

        const FARPROC localFreeLibrary = GetProcAddress(localKernel, "FreeLibrary");
        if (!localFreeLibrary)
            return false;
        const auto offset =
            reinterpret_cast<const BYTE*>(localFreeLibrary)
            - reinterpret_cast<const BYTE*>(localKernel);
        auto* remoteFreeLibrary = reinterpret_cast<LPTHREAD_START_ROUTINE>(
            reinterpret_cast<BYTE*>(remoteKernel) + offset);

        HANDLE process = OpenProcess(
            PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION
                | PROCESS_VM_OPERATION | PROCESS_VM_WRITE | PROCESS_VM_READ,
            FALSE,
            pid);
        if (!process)
            return false;

        HANDLE thread = CreateRemoteThread(
            process,
            nullptr,
            0,
            remoteFreeLibrary,
            remoteCompat,
            0,
            nullptr);
        if (thread)
        {
            (void)WaitForSingleObject(thread, 3000);
            CloseHandle(thread);
        }
        CloseHandle(process);

        for (int i = 0;
             i < 20 && ModuleLoadedInProcess(pid, L"GlassCompat.dll");
             ++i)
        {
            Sleep(25);
        }
        const bool still = ModuleLoadedInProcess(pid, L"GlassCompat.dll");
        return !still;
    }

    bool TryRemoteRequestShutdown(DWORD pid) noexcept
    {
        // Будим CwUnloadWatcher: WPM-флаг + named event + WM_QUIT.
        SignalRemoteUnload(pid);
        WakeRemoteCwProcess(pid);
        PostWmNullToTrackedHwnds(pid);

        // FreeSelf уже вышел (GuiThreadId==0): остался OS-pin — не жечь 40+60×50ms soft-wait.
        // Лог: free_self @4765 → wait1 только @118796 (~7s CRT/wait на residual).
        if (ResolveLiveGuiTid(pid) == 0)
        {
            for (int i = 0; i < 12 && ModuleLoadedInProcess(pid, L"GlassCompat.dll"); ++i)
            {
                PostWmNullToTrackedHwnds(pid);
                WakeRemoteCwProcess(pid);
                if ((i % 4) == 0)
                    PostWmNullAllThreads(pid);
                Sleep(50);
            }
            if (!ModuleLoadedInProcess(pid, L"GlassCompat.dll"))
                return true;

            wchar_t base[MAX_PATH]{};
            const bool isShellHost = QueryProcessExeBase(pid, base, MAX_PATH) && IsShellHostExe(base);
            if (isShellHost)
                return TryRemoteDropShellHostResidualPin(pid);
            if (!IsPlmFreezableCwHostExe(base))
                return false;
            // PLM (SEH/Start/Search): GuiTid==0 мог быть ложным чтением frozen-процесса.
            // Поток RequestShutdown всё равно ставим в очередь ниже — выполнится при thaw
            // и разбудит watcher/флаг (иначе unload не произойдёт никогда).
        }
        else
        {
        for (int i = 0; i < 40 && ModuleLoadedInProcess(pid, L"GlassCompat.dll"); ++i)
        {
            // FreeSelf сбросил GuiThreadId mid-wait — дальше только OS-pin storm.
            if (ResolveLiveGuiTid(pid) == 0)
            {
                for (int j = 0; j < 12 && ModuleLoadedInProcess(pid, L"GlassCompat.dll"); ++j)
                {
                    PostWmNullToTrackedHwnds(pid);
                    WakeRemoteCwProcess(pid);
                    if ((j % 4) == 0)
                        PostWmNullAllThreads(pid);
                    Sleep(50);
                }
                return !ModuleLoadedInProcess(pid, L"GlassCompat.dll");
            }
            if ((i % 10) == 0)
            {
                SignalRemoteUnload(pid);
                WakeRemoteCwProcess(pid);
            }
            Sleep(50);
        }
        if (!ModuleLoadedInProcess(pid, L"GlassCompat.dll"))
            return true;
        }

        // Idle ShellHost: GUI не качает очередь → CreateRemoteThread(RequestShutdown)
        // будит watcher/флаг без открытия ControlCenterWindow.
        const HMODULE remoteBase = ModuleBaseInProcess(pid, L"GlassCompat.dll");
        const HMODULE localBase = GetModuleHandleW(L"GlassCompat.dll");
        if (!remoteBase || !localBase)
            return false;

        const FARPROC localFn = GetProcAddress(localBase, "GlassCompat_RequestShutdown");
        if (!localFn)
            return false;

        const auto offset =
            reinterpret_cast<const BYTE*>(localFn) - reinterpret_cast<const BYTE*>(localBase);
        auto* remoteFn = reinterpret_cast<LPTHREAD_START_ROUTINE>(
            reinterpret_cast<BYTE*>(remoteBase) + offset);

        HANDLE hProcess = OpenProcess(
            PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION | PROCESS_VM_OPERATION
                | PROCESS_VM_WRITE | PROCESS_VM_READ,
            FALSE,
            pid);
        if (!hProcess)
            return false;

        HANDLE hThread = CreateRemoteThread(
            hProcess, nullptr, 0, remoteFn, remoteBase, 0, nullptr);
        if (hThread)
        {
            WaitForSingleObject(hThread, 3000);
            CloseHandle(hThread);
        }
        CloseHandle(hProcess);

        for (int i = 0; i < 60 && ModuleLoadedInProcess(pid, L"GlassCompat.dll"); ++i)
        {
            if ((i % 10) == 0)
                WakeRemoteCwProcess(pid);
            Sleep(50);
        }

        const bool gone = !ModuleLoadedInProcess(pid, L"GlassCompat.dll");
        return gone;
    }

    void InstallProcessHook(HMODULE hSelf, DWORD pid) noexcept
    {
        // tid=0: все потоки процесса. Per-thread часто мимо UI-потока CoreWindow.
        // H46: process-wide FOREGROUND ОТКАТАН — сразу после fgOk:true в логе WerFault +
        // хост перезапускается (краш AppContainer при Attach/IXDE на FOREGROUND).
        // H47: не держать g_mx вокруг SetWinEventHook (reentrancy / чужой callback).
        const auto key = MakeKey(pid, 0);
        {
            GlassLockGuard lock(g_mx);
            if (g_hooks.contains(key))
                return;
        }

        HWINEVENTHOOK hook = SetWinEventHook(
            EVENT_OBJECT_CREATE,
            EVENT_OBJECT_SHOW,
            hSelf,
            GlassCompat_WinEventProc,
            pid,
            0,
            WINEVENT_INCONTEXT);

        if (!hook)
            return;

        // QS/NC: SHOW часто cloaked → пустое дерево; патч на UNCLOAKED.
        HWINEVENTHOOK uncloakHook = SetWinEventHook(
            EVENT_OBJECT_UNCLOAKED,
            EVENT_OBJECT_UNCLOAKED,
            hSelf,
            GlassCompat_WinEventProc,
            pid,
            0,
            WINEVENT_INCONTEXT);

        HWINEVENTHOOK locationHook = SetWinEventHook(
            EVENT_OBJECT_LOCATIONCHANGE,
            EVENT_OBJECT_LOCATIONCHANGE,
            hSelf,
            GlassCompat_WinEventProc,
            pid,
            0,
            WINEVENT_INCONTEXT);

        {
            GlassLockGuard lock(g_mx);
            if (g_hooks.contains(key))
            {
                UnhookWinEvent(hook);
                if (uncloakHook)
                    UnhookWinEvent(uncloakHook);
                if (locationHook)
                    UnhookWinEvent(locationHook);
                return;
            }
            g_hooks.emplace(
                key, ThreadHook{ pid, 0, hook, uncloakHook, locationHook });
        }
        unsigned hooksForPid = 0;
        {
            GlassLockGuard lock(g_mx);
            for (const auto& [k, th] : g_hooks)
            {
                (void)k;
                if (th.pid != pid)
                    continue;
                if (th.hook)
                    ++hooksForPid;
                if (th.uncloakHook)
                    ++hooksForPid;
                if (th.locationHook)
                    ++hooksForPid;
            }
        }
    }

    struct VisibleCwEnumCtx
    {
        DWORD interestedPids[8]{};
        unsigned pidCount = 0;
    };

    // H40/H42: AppContainer Toolhelp с хоста часто неполный (только GlassCompat).
    // Не затираем уже известные UI/Wnd биты — OR со слотом карты.
    void HostPublishInjectMapSlot(DWORD pid, const wchar_t* exeName) noexcept
    {
        if (!pid)
            return;

        using namespace Shared::InjectProcessMap;
        std::uint32_t scanned = 0;
        if (ModuleLoadedInProcess(pid, L"GlassCompat.dll"))
            scanned |= ModuleCompat;
        if (ModuleLoadedInProcess(pid, L"WndCompat.dll"))
            scanned |= ModuleWnd;
        if (ModuleLoadedInProcess(pid, L"UICompat.dll"))
            scanned |= ModuleUICompat;
        if (scanned == 0)
            return;

        std::uint32_t prev = 0;
        (void)TryGetModuleBits(pid, prev);
        // Неполный snap: scanned ⊂ prev → оставляем prev|scanned (не сужаем).
        const std::uint32_t bits = prev | scanned;

        // Регистр имени как у Toolhelp (szExeFile) — не towlower для UI InjectMap.
        const bool ok = TryUpsert(
            pid,
            Kind::ActiveGui,
            1,
            State::Alive,
            bits,
            (exeName && exeName[0]) ? exeName : L"");

    }

    bool TryRemoteEnsureUICompat(DWORD pid) noexcept
    {
        const HMODULE remoteBase = ModuleBaseInProcess(pid, L"GlassCompat.dll");
        const HMODULE localBase = GetModuleHandleW(L"GlassCompat.dll");
        if (!remoteBase || !localBase)
            return false;

        const FARPROC localFn = GetProcAddress(localBase, "GlassCompat_RemoteEnsureUICompat");
        if (!localFn)
            return false;

        const auto offset =
            reinterpret_cast<const BYTE*>(localFn) - reinterpret_cast<const BYTE*>(localBase);
        auto* remoteFn = reinterpret_cast<LPTHREAD_START_ROUTINE>(
            reinterpret_cast<BYTE*>(remoteBase) + offset);

        HANDLE hProcess = OpenProcess(
            PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION | PROCESS_VM_OPERATION
                | PROCESS_VM_WRITE | PROCESS_VM_READ,
            FALSE,
            pid);
        if (!hProcess)
            return false;

        HANDLE hThread = CreateRemoteThread(hProcess, nullptr, 0, remoteFn, nullptr, 0, nullptr);
        const bool started = hThread != nullptr;
        if (hThread)
        {
            WaitForSingleObject(hThread, 3000);
            CloseHandle(hThread);
        }
        CloseHandle(hProcess);

        return started;
    }

    void TryRemoteUICompatShutdown(DWORD pid) noexcept
    {
        const HMODULE remoteUi = ModuleBaseInProcess(pid, L"UICompat.dll");
        const HMODULE localUi = GetModuleHandleW(L"UICompat.dll");
        if (!remoteUi || !localUi)
            return;

        const FARPROC localFn = GetProcAddress(localUi, "UICompat_Shutdown");
        if (!localFn)
            return;

        const auto offset =
            reinterpret_cast<const BYTE*>(localFn) - reinterpret_cast<const BYTE*>(localUi);
        auto* remoteFn = reinterpret_cast<LPTHREAD_START_ROUTINE>(
            reinterpret_cast<BYTE*>(remoteUi) + offset);

        HANDLE hProcess = OpenProcess(
            PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION | PROCESS_VM_OPERATION
                | PROCESS_VM_WRITE | PROCESS_VM_READ,
            FALSE,
            pid);
        if (!hProcess)
            return;

        // Idle ShellHost: без wake UI-поток не качает SendMessageTimeout marshal
        // → Restore не стартует. Wait должен покрывать UiTapSite 15s+30s.
        WakeRemoteCwProcess(pid);
        PostWmNullToTrackedHwnds(pid);

        HANDLE hThread = CreateRemoteThread(hProcess, nullptr, 0, remoteFn, nullptr, 0, nullptr);
        if (hThread)
        {
            // UiTapSite marshal: до 15s (+повтор 30s). 5s/8s обрывало Restore → кастом в QS.
            DWORD waitMs = 20000;
            wchar_t base[MAX_PATH]{};
            if (QueryProcessExeBase(pid, base, MAX_PATH) && IsShellHostExe(base))
                waitMs = 50'000; // 15s + 30s + запас
            const DWORD wr = WaitForSingleObject(hThread, waitMs);
            if (wr == WAIT_TIMEOUT)
            {
                DebugLog(
                    DBG_CRITICAL,
                    L"[GlassCompat][CWInject] UICompat_Shutdown wait TIMEOUT pid=%u waitMs=%u",
                    static_cast<unsigned>(pid),
                    static_cast<unsigned>(waitMs));
            }
            CloseHandle(hThread);
        }
        CloseHandle(hProcess);

    }

    BOOL CALLBACK EnumCoreWindowCatchUpProc(HWND hwnd, LPARAM lp) noexcept
    {
        auto* ctx = reinterpret_cast<VisibleCwEnumCtx*>(lp);
        // H41: Start CoreWindow часто cloaked/не IsWindowVisible до FOREGROUND —
        // visible-only catch-up мимо SMEH; берём любой живой CoreWindow interested PID.
        if (!ctx || !IsWindow(hwnd))
            return TRUE;

        wchar_t cls[96]{};
        if (GetClassNameW(hwnd, cls, static_cast<int>(std::size(cls))) <= 0)
            return TRUE;
        // CoreWindow (SEH/Start/Search) или ControlCenterWindow (ShellHost QS).
        if (_wcsicmp(cls, L"Windows.UI.Core.CoreWindow") != 0
            && _wcsicmp(cls, L"ControlCenterWindow") != 0)
            return TRUE;

        DWORD pid = 0;
        GetWindowThreadProcessId(hwnd, &pid);
        if (!pid)
            return TRUE;

        bool interested = false;
        for (unsigned i = 0; i < ctx->pidCount; ++i)
        {
            if (ctx->interestedPids[i] == pid)
            {
                interested = true;
                break;
            }
        }
        if (!interested)
            return TRUE;

        GlassCompat::CoreWindowHostInject::NotifyRemoteCoreWindowShow(pid, hwnd);
        return TRUE;
    }

    void CatchUpCoreWindowsForPids(const VisibleCwEnumCtx& vis) noexcept
    {
        if (vis.pidCount == 0)
            return;
        // H46: EnumThreadWindows по всем tid ОТКАТАН (нагрузка + remote SHOW storm → WerFault).
        EnumWindows(
            EnumCoreWindowCatchUpProc,
            reinterpret_cast<LPARAM>(const_cast<VisibleCwEnumCtx*>(&vis)));
    }

    void RememberRemoteCwHwnd(DWORD pid, HWND hwnd) noexcept
    {
        if (!pid || !hwnd)
            return;
        GlassLockGuard lock(g_mx);
        auto& vec = g_remoteCwHwnds[pid];
        for (const HWND known : vec)
        {
            if (known == hwnd)
                return;
        }
        if (vec.size() < 16)
            vec.push_back(hwnd);
    }

    // Fire-and-forget: нельзя Wait из WinEventProc хоста.
    // HR8 (лог 561350 @82458): CreateRemoteThread(RemoteCoreWindowShow) во время
    // DoInitialize → WerFault (initDone:false, нет attach). Только Post на GUI tid.
    bool TryRemoteCoreWindowShowAsync(DWORD pid, HWND hwnd) noexcept
    {
        if (!hwnd || !IsWindow(hwnd) || !ModuleLoadedInProcess(pid, L"GlassCompat.dll"))
            return false;

        // HR12: cloaked HWND тоже нужен для wake / early patch.
        RememberRemoteCwHwnd(pid, hwnd);

        // HR16: патчить пока DWM cloaked (системная анимация) — не ждать uncloak.
        // HR8 remote_show_skip cloaked ОТКАТАН (первый кадр дефолт; hide запрещён).
        DWORD guiTid = 0;
        {
            GlassLockGuard lock(g_mx);
            if (const auto it = g_remoteGuiTids.find(pid); it != g_remoteGuiTids.end())
                guiTid = it->second;
        }

        bool posted = false;
        DWORD gle = 0;
        const char* via = "no_gui";
        if (guiTid > 1u)
        {
            posted = PostThreadMessageW(
                guiTid,
                GlassCompatMsg::WM_GLASS_COREWINDOW_REMOTE_SHOW,
                reinterpret_cast<WPARAM>(hwnd),
                0) != FALSE;
            gle = posted ? 0u : GetLastError();
            via = "post_gui";
        }

        return posted;
    }

    // HR16: после eager bootstrap — AttachExisting на GUI (cloaked CoreWindow до анимации).
    // HR17: один раз на pid (Refresh спамил post каждые ~4с).
    void PostRemoteAttachExisting(DWORD pid) noexcept
    {
        {
            GlassLockGuard lock(g_mx);
            if (g_attachExistingPosted.contains(pid))
                return;
            g_attachExistingPosted.insert(pid);
        }

        DWORD guiTid = 0;
        {
            GlassLockGuard lock(g_mx);
            if (const auto it = g_remoteGuiTids.find(pid); it != g_remoteGuiTids.end())
                guiTid = it->second;
        }
        bool posted = false;
        if (guiTid > 1u)
        {
            posted = PostThreadMessageW(
                        guiTid,
                        GlassCompatMsg::WM_GLASS_COREWINDOW_ATTACH_EXISTING,
                        0,
                        0)
                != FALSE;
        }
        if (posted)
        {
            // DIAG-5: тик post на GUI-поток таргета (GetTickCount64 — часы общие
            // для хоста и SEH, дельты между процессами осмысленны).
            DebugLog(DBG_IMPORTANT,
                L"[GlassCompat][CWInject][Diag] attachExPost tick=%llu pid=%u",
                static_cast<unsigned long long>(GetTickCount64()),
                static_cast<unsigned>(pid));
        }
        if (!posted)
        {
            GlassLockGuard lock(g_mx);
            g_attachExistingPosted.erase(pid);
        }
    }

    // HR12: PostMessage(WM_NULL) на известные CoreWindow (EnumWindows SEH = 0).
    // Само по себе не будит job freeze; полезно сразу после сигнала пока SEH thawed.
    void PostWmNullToTrackedHwnds(DWORD pid) noexcept
    {
        std::vector<HWND> hwnds;
        {
            GlassLockGuard lock(g_mx);
            if (const auto it = g_remoteCwHwnds.find(pid); it != g_remoteCwHwnds.end())
                hwnds = it->second;
        }

        unsigned hwndOk = 0;
        unsigned tidOk = 0;
        unsigned alive = 0;
        for (const HWND hwnd : hwnds)
        {
            if (!hwnd || !IsWindow(hwnd))
                continue;
            ++alive;
            if (PostMessageW(hwnd, WM_NULL, 0, 0))
                ++hwndOk;
            DWORD wpid = 0;
            const DWORD tid = GetWindowThreadProcessId(hwnd, &wpid);
            if (tid && wpid == pid && PostThreadMessageW(tid, WM_NULL, 0, 0))
                ++tidOk;
        }

    }

    // HR8: ProcessPowerThrottling + WM_NULL потокам (ShellHost OK; SEH job-freeze — нет).
    // HR13 REJECTED: NtResumeProcess ntStatus:0 resumedThr:0 — не NtSuspend, а UWP job freeze.
    void WakeRemoteCwProcess(DWORD pid) noexcept
    {
        HANDLE hProcess = OpenProcess(
            PROCESS_SET_INFORMATION | PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_QUERY_INFORMATION,
            FALSE,
            pid);
        BOOL powerOk = FALSE;
        if (hProcess)
        {
#if defined(PROCESS_POWER_THROTTLING_CURRENT_VERSION)
            PROCESS_POWER_THROTTLING_STATE pts{};
            pts.Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION;
            pts.ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED;
            pts.StateMask = 0;
            powerOk = SetProcessInformation(
                hProcess,
                ProcessPowerThrottling,
                &pts,
                sizeof(pts));
#endif
            CloseHandle(hProcess);
        }

        unsigned posted = 0;
        HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
        if (snap != INVALID_HANDLE_VALUE)
        {
            THREADENTRY32 te{};
            te.dwSize = sizeof(te);
            if (Thread32First(snap, &te))
            {
                do
                {
                    if (te.th32OwnerProcessID != pid)
                        continue;
                    if (PostThreadMessageW(te.th32ThreadID, WM_NULL, 0, 0))
                        ++posted;
                } while (Thread32Next(snap, &te));
            }
            CloseHandle(snap);
        }

    }

    struct InjectWorkerCtx
    {
        DWORD   pid = 0;
        HWND    showHwnd = nullptr;   // OOC SHOW, запустивший воркер (иначе nullptr)
        HMODULE modulePin = nullptr;  // своя ссылка потока на GlassCompat.dll хоста
        wchar_t exe[MAX_PATH]{};
    };

    // Хуки ставит поток хоста: воркер только просит и будит MsgWait.
    void RequestProcessHook(DWORD pid) noexcept
    {
        {
            GlassLockGuard lock(g_mx);
            if (g_hooks.contains(MakeKey(pid, 0)))
                return; // уже стоит — цикл хоста зря не будим
            if (!g_pendingHookPids.insert(pid).second)
                return; // уже запрошен
        }
        if (const DWORD tid = g_hostThreadId.load(std::memory_order_acquire))
            (void)PostThreadMessageW(tid, WM_NULL, 0, 0);
    }

    void RunInjectForPid(const InjectWorkerCtx& ctx) noexcept
    {
        if (IsPlatformStopSignaled())
            return;

        HMODULE hSelf = nullptr;
        GetModuleHandleExW(
            GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
            reinterpret_cast<LPCWSTR>(&RunInjectForPid),
            &hSelf);
        if (!hSelf)
            return;

        const DWORD pid = ctx.pid;
        const bool fromShow = ctx.showHwnd != nullptr;
        const bool cwHost = IsCoreWindowHostExe(ctx.exe);
        const ULONGLONG tChk0 = GetTickCount64();
        HMODULE remoteBase = ModuleBaseInProcess(pid, L"GlassCompat.dll");
        const ULONGLONG chkMs = GetTickCount64() - tChk0;
        HANDLE reusedProcess = nullptr; // S4: prep.hProcess загрузки — bootstrap переиспользует и закрывает
        bool bootstrapped = false;
        {
            GlassLockGuard lock(g_mx);
            bootstrapped = g_bootstrappedPids.contains(pid);
        }

        // DIAG (NC latency): таймлайн воркера. Периодический Refresh запускает воркер и
        // для уже готовых хостов (контроль, что модуль на месте) — такие проходы не пишем.
        const bool diag = cwHost && (!remoteBase || !bootstrapped);
        if (diag)
        {
            DebugLog(
                DBG_IMPORTANT,
                L"[GlassCompat][CWInject][Diag] worker tick=%llu pid=%u exe=%s show=%d loaded=%d chkMs=%llu",
                static_cast<unsigned long long>(GetTickCount64()),
                static_cast<unsigned>(pid), ctx.exe, fromShow ? 1 : 0, remoteBase ? 1 : 0,
                static_cast<unsigned long long>(chkMs));
        }

        if (!remoteBase)
        {
            // HR14b: SEH AppContainer — INCONTEXT не грузит (лог: skip → glassLoaded:false
            // навсегда, только OOC event:3). Нужен CRT LoadLibrary, но НЕ в job freeze
            // (HR14 skip_seh_crt сломал NC custom; @85242 freeze→WerFault).
            // HR18: перед skip — PLM thaw (IPackageDebugSettings EnableDebugging+Resume).
            // Start/Search — тот же job freeze, что SEH.
            // OOC SHOW — процесс заведомо разморожен: без probe и без cooldown.
            const std::wstring compatPath = PeerDllPath(hSelf, L"GlassCompat.dll");
            bool needSyncLoad = true;
            if (!fromShow && IsPlmFreezableCwHostExe(ctx.exe))
            {
                // NC-latency: первичное решение frozen/wake — по биту IsFrozen (мкс),
                // а не 150-мс probe (~1.6 с на замороженном). Финальный probe-гейт
                // остался внутри FrozenLoadWithAsyncWake перед CreateRemoteThread.
                const ULONGLONG tFrozen0 = GetTickCount64();
                bool frozenBit = true;
                (void)QueryProcessFrozenBit(pid, frozenBit);
                const ULONGLONG frozenMs = GetTickCount64() - tFrozen0;
                DebugLog(
                    DBG_IMPORTANT,
                    L"[GlassCompat][CWInject][Diag] encounter tick=%llu pid=%u exe=%s frozen=%d frozenMs=%llu",
                    static_cast<unsigned long long>(GetTickCount64()),
                    static_cast<unsigned>(pid), ctx.exe, frozenBit ? 1 : 0,
                    static_cast<unsigned long long>(frozenMs));
                if (frozenBit)
                {
                    if (!FrozenLoadWithAsyncWake(pid, compatPath, &remoteBase, &reusedProcess))
                    {
                        RequestProcessHook(pid);
                        return;
                    }
                    ClearRemoteLoadFail(pid);
                    needSyncLoad = false;
                }
                // !frozen: обычный синхронный путь ниже, без единого probe.
            }
            if (needSyncLoad)
            {
                if (!fromShow && IsRemoteLoadCoolingDown(pid))
                    return;
                if (IsPlatformStopSignaled())
                    return;
                // H46: не erase g_bootstrappedPids на Toolhelp false-negative —
                // иначе лишний LoadLibrary pin + повторный bootstrap.
                if (!TryRemoteLoadLibrary(pid, compatPath, L"GlassCompat.dll", &remoteBase, &reusedProcess))
                {
                    if (!fromShow)
                        MarkRemoteLoadFailed(pid);
                    return;
                }
                if (!fromShow)
                    ClearRemoteLoadFail(pid);
            }
        }

        // S1 ui_remote_load UICompat ОТКАТАН → 0947: UICompat грузится
        // из DoInitialize/Ensure (log 561350: remote UI в ShellHost + SEH crash на 1-м NC).

        // LoadLibrary сам по себе не вызывает WinEventProc → нужен RemoteBootstrap
        // (иначе нет патча и нет FreeSelf после stop). Остановка между загрузкой и
        // bootstrap: модуль снимет watcher из DllMain (EnsureAttachWatcher).
        if (IsPlatformStopSignaled())
        {
            if (reusedProcess)
                CloseHandle(reusedProcess);
            return;
        }
        bool bootOk = false;
        if (remoteBase)
        {
            // S6: хост (не AppContainer) свежо читает AttachList (~мс) и передаёт
            // режим параметром bootstrap-потока (значение = mode+1; 0/nullptr —
            // hint нет). Таргет пропускает RegEnum только при hint == встроенному
            // дефолту этого exe — семантика побитово та же.
            LPVOID bootParam = nullptr;
            {
                static GlassMutex s_attachListHintMx;
                GlassLockGuard lock(s_attachListHintMx);
                AttachList::Initialize();
                const Shared::InjectionMode hostMode =
                    AttachList::GetProcessMode(std::wstring(ctx.exe));
                bootParam = reinterpret_cast<LPVOID>(
                    static_cast<ULONG_PTR>(static_cast<unsigned>(hostMode) + 1u));
            }
            bootOk = TryRemoteBootstrap(pid, remoteBase, diag, reusedProcess, bootParam);
            reusedProcess = nullptr; // S4: bootstrap закрыл хэндл во всех выходах
        }
        else if (reusedProcess)
        {
            CloseHandle(reusedProcess);
            reusedProcess = nullptr;
        }

        RequestProcessHook(pid);

        // HR16: eager SEH/ShellHost inject при старте → AttachExisting на GUI
        // (пока CoreWindow ещё DWM-cloaked, до анимации NC).
        if (bootOk && cwHost)
            PostRemoteAttachExisting(pid);

        // HR18: EnableDebugging держим до ForceUnload — иначе PLM снова freeze
        // до обработки AttachExisting. Rest(Suspend+Disable) только на stop.

        // OOC SHOW, пришедшие до конца bootstrap (включая запустивший воркер).
        HWND pendingShow = nullptr;
        {
            GlassLockGuard lock(g_mx);
            if (const auto it = g_pendingShowHwnds.find(pid); it != g_pendingShowHwnds.end())
            {
                pendingShow = it->second;
                g_pendingShowHwnds.erase(it);
            }
        }
        if (pendingShow)
            (void)TryRemoteCoreWindowShowAsync(pid, pendingShow);

        if (diag)
        {
            DebugLog(
                DBG_IMPORTANT,
                L"[GlassCompat][CWInject][Diag] done tick=%llu pid=%u boot=%d show=%d",
                static_cast<unsigned long long>(GetTickCount64()),
                static_cast<unsigned>(pid), bootOk ? 1 : 0, pendingShow ? 1 : 0);
        }

        // H47 kill-switch: HostPublishInjectMapSlot — хост AV (dump pid=rundll32)
        // сразу после process_wide_hook, до host_inject_map_upsert. Bisect: пропускаем.
        // H42 sticky map временно off; InjectMap bits остаются из in-process upsert.
        if (false && bootOk)
            HostPublishInjectMapSlot(pid, ctx.exe);
    }

    DWORD WINAPI InjectWorkerProc(LPVOID param) noexcept
    {
        HMODULE pin = nullptr;
        {
            const std::unique_ptr<InjectWorkerCtx> ctx(static_cast<InjectWorkerCtx*>(param));
            pin = ctx->modulePin;
            RunInjectForPid(*ctx);
            // Ранний выход (frozen / cooldown / неудача загрузки): SHOW не держим.
            GlassLockGuard lock(g_mx);
            g_pendingShowHwnds.erase(ctx->pid);
        }
        // Поток держит свою ссылку на модуль: если Shutdown не дождался воркера (5 с),
        // FreeLibrary хоста не выгрузит код под работающим потоком.
        if (pin)
            FreeLibraryAndExitThread(pin, 0);
        return 0;
    }

    // Не более одного воркера на pid. false — воркер уже работает или не создан.
    bool StartInjectWorker(DWORD pid, const wchar_t* exe, HWND showHwnd) noexcept
    {
        if (!pid || g_injectAbort.load(std::memory_order_acquire))
            return false;

        GlassLockGuard lock(g_mx);
        if (const auto it = g_injectWorkers.find(pid); it != g_injectWorkers.end())
        {
            if (WaitForSingleObject(it->second, 0) == WAIT_TIMEOUT)
                return false;
            CloseHandle(it->second);
            g_injectWorkers.erase(it);
        }

        auto* ctx = new (std::nothrow) InjectWorkerCtx{};
        if (!ctx)
            return false;
        ctx->pid = pid;
        ctx->showHwnd = showHwnd;
        if (exe)
            wcsncpy_s(ctx->exe, exe, _TRUNCATE);
        (void)GetModuleHandleExW(
            GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
            reinterpret_cast<LPCWSTR>(&InjectWorkerProc),
            &ctx->modulePin);

        HANDLE hThread = CreateThread(nullptr, 0, InjectWorkerProc, ctx, 0, nullptr);
        if (!hThread)
        {
            if (ctx->modulePin)
                FreeLibrary(ctx->modulePin);
            delete ctx;
            return false;
        }
        g_injectWorkers.emplace(pid, hThread);
        return true;
    }

    // Убрать handle завершившихся воркеров (pid процесса мог уже исчезнуть).
    void ReapFinishedInjectWorkers() noexcept
    {
        GlassLockGuard lock(g_mx);
        for (auto it = g_injectWorkers.begin(); it != g_injectWorkers.end();)
        {
            if (WaitForSingleObject(it->second, 0) != WAIT_TIMEOUT)
            {
                CloseHandle(it->second);
                it = g_injectWorkers.erase(it);
            }
            else
            {
                ++it;
            }
        }
    }
}

namespace GlassCompat::CoreWindowHostInject
{
    void GrantPeerDllsAppPackagesAccess() noexcept
    {
        if (g_aclDone)
            return;
        g_aclDone = true;

        HMODULE hSelf = nullptr;
        GetModuleHandleExW(
            GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
            reinterpret_cast<LPCWSTR>(&GrantPeerDllsAppPackagesAccess),
            &hSelf);

        static const wchar_t* kDlls[] = {
            L"GlassCompat.dll",
            L"GlassCore.dll",
            L"WndCompat.dll",
            L"UICompat.dll",
            L"TaskbarCompat.dll",
            L"ExplorerCompat.dll",
        };

        unsigned ok = 0;
        for (const wchar_t* name : kDlls)
        {
            const std::wstring path = PeerDllPath(hSelf, name);
            if (!path.empty() && GetFileAttributesW(path.c_str()) != INVALID_FILE_ATTRIBUTES)
            {
                if (GrantFileAppPackagesRx(path.c_str()))
                    ++ok;
            }
        }

    }

    void Refresh() noexcept
    {
        // Хост MsgWait ждёт Stop; длинный Refresh → /stop «зависает».
        if (IsPlatformStopSignaled())
            return;

        // HR17: CreateProcessW(SEH) без AppX-активации → FailFast 0xC0000409 (цикл).
        // SEH не поднимаем: ждём системный старт (NC) или уже живой процесс.

        GrantPeerDllsAppPackagesAccess();

        HMODULE hSelf = nullptr;
        GetModuleHandleExW(
            GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
            reinterpret_cast<LPCWSTR>(&Refresh),
            &hSelf);
        if (!hSelf)
            return;

        // Поток хоста: владелец WinEvent-хуков и получатель WM_NULL от воркеров.
        g_hostThreadId.store(GetCurrentThreadId(), std::memory_order_release);
        if (!g_injectAbortEvent)
            g_injectAbortEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);

        PumpHost();
        ReapFinishedInjectWorkers();

        struct CwHost
        {
            DWORD        pid = 0;
            std::wstring exe;
        };
        std::vector<CwHost> hosts;

        HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == INVALID_HANDLE_VALUE)
            return;

        PROCESSENTRY32W pe{};
        pe.dwSize = sizeof(pe);
        if (Process32FirstW(snap, &pe))
        {
            do
            {
                if (IsCoreWindowHostExe(pe.szExeFile))
                    hosts.push_back(CwHost{ pe.th32ProcessID, pe.szExeFile });
            } while (Process32NextW(snap, &pe));
        }
        CloseHandle(snap);

        // SEH первым: панель уведомлений — самый заметный для пользователя хост.
        std::stable_partition(
            hosts.begin(), hosts.end(),
            [](const CwHost& h) { return IsShellExperienceHostExe(h.exe.c_str()); });

        // NC-latency stagger: 4 параллельных холодных инъекции устраивают thundering
        // herd (маппинг Debug-DLL + AV-скан), старт потоков SEH задерживался на ~2 с.
        // Приоритет — видимые поверхности (SEH + ShellHost); SMEH/SearchHost идут,
        // когда приоритет готов или вышло окно (4 цикла Refresh, ~12 с). OOC SHOW
        // (NotifyRemoteCoreWindowShow) stagger обходит: там пользователь уже ждёт.
        static int s_refreshCycle = 0;
        ++s_refreshCycle;
        bool priorityReady = true;
        {
            GlassLockGuard lock(g_mx);
            for (const CwHost& host : hosts)
            {
                if (!IsStaggerPriorityExe(host.exe.c_str()))
                    continue;
                if (!g_bootstrappedPids.contains(host.pid))
                {
                    priorityReady = false;
                    break;
                }
            }
        }
        const bool staggerActive = !priorityReady && s_refreshCycle <= 4;
        unsigned staggerDeferred = 0;

        // Вся цепочка wake → LoadLibrary → bootstrap идёт в воркере pid:
        // хосты не ждут друг друга, поток хоста продолжает качать сообщения.
        for (const CwHost& host : hosts)
        {
            if (IsPlatformStopSignaled())
                break;
            if (staggerActive && !IsStaggerPriorityExe(host.exe.c_str()))
            {
                ++staggerDeferred;
                continue;
            }
            (void)StartInjectWorker(host.pid, host.exe.c_str(), nullptr);
        }
        if (staggerDeferred > 0)
        {
            DebugLog(
                DBG_IMPORTANT,
                L"[GlassCompat][CWInject][Diag] stagger tick=%llu deferred=%u cycle=%d",
                static_cast<unsigned long long>(GetTickCount64()),
                staggerDeferred, s_refreshCycle);
        }

        // H47 kill-switch: CatchUp (remote SHOW) — второй кандидат на host AV / storm.
        if (false)
        {
            VisibleCwEnumCtx vis{};
            {
                GlassLockGuard lock(g_mx);
                for (DWORD pid : g_remoteLoadPids)
                {
                    if (vis.pidCount >= 8u)
                        break;
                    if (ModuleLoadedInProcess(pid, L"GlassCompat.dll"))
                        vis.interestedPids[vis.pidCount++] = pid;
                }
                for (DWORD pid : g_bootstrappedPids)
                {
                    if (vis.pidCount >= 8u)
                        break;
                    bool dup = false;
                    for (unsigned i = 0; i < vis.pidCount; ++i)
                    {
                        if (vis.interestedPids[i] == pid)
                        {
                            dup = true;
                            break;
                        }
                    }
                    if (!dup && ModuleLoadedInProcess(pid, L"GlassCompat.dll"))
                        vis.interestedPids[vis.pidCount++] = pid;
                }
            }
            CatchUpCoreWindowsForPids(vis);
        }

    }

    void NotifyRemoteCoreWindowShow(DWORD pid, HWND hwnd) noexcept
    {
        if (!pid || !hwnd)
            return;

        // Дебаунс: один SHOW на hwnd раз в 750 ms (OOC сыплет CREATE/SHOW).
        static HWND s_lastHwnd = nullptr;
        static ULONGLONG s_lastMs = 0;
        const ULONGLONG now = GetTickCount64();
        if (hwnd == s_lastHwnd && (now - s_lastMs) < 750ull)
            return;
        s_lastHwnd = hwnd;
        s_lastMs = now;

        // H55: OOC SHOW до Refresh — glass только со 2-го показа.
        // HR15/HR15b ОТКАТАНЫ: SW_HIDE/DWMWA_CLOAK ломают анимацию NC (окно остаётся скрытым).
        RememberRemoteCwHwnd(pid, hwnd);

        // S1 remote UICompat здесь ОТКАТАН (0947: только GlassCompat + bootstrap).
        bool bootstrapped = false;
        {
            GlassLockGuard lock(g_mx);
            bootstrapped = g_bootstrappedPids.contains(pid);
            if (!bootstrapped)
                g_pendingShowHwnds[pid] = hwnd;
        }
        if (!bootstrapped)
        {
            // Мы внутри WinEventProc хоста: LoadLibrary + bootstrap (ожидание до 17 с)
            // уходят в воркер; в конце он пошлёт REMOTE_SHOW последнему hwnd из
            // g_pendingShowHwnds. Воркер уже работает — он же и подхватит это окно.
            wchar_t exe[MAX_PATH]{};
            (void)QueryProcessExeBase(pid, exe, _countof(exe));
            (void)StartInjectWorker(pid, exe, hwnd);
            return;
        }

        (void)TryRemoteCoreWindowShowAsync(pid, hwnd);
    }

    void PumpHost() noexcept
    {
        std::vector<DWORD> pids;
        {
            GlassLockGuard lock(g_mx);
            if (g_pendingHookPids.empty())
                return;
            pids.assign(g_pendingHookPids.begin(), g_pendingHookPids.end());
            g_pendingHookPids.clear();
        }
        if (IsPlatformStopSignaled())
            return;

        HMODULE hSelf = nullptr;
        GetModuleHandleExW(
            GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
            reinterpret_cast<LPCWSTR>(&PumpHost),
            &hSelf);
        if (!hSelf)
            return;
        for (const DWORD pid : pids)
            InstallProcessHook(hSelf, pid);
    }

    void Shutdown(bool wakeProcesses) noexcept
    {
        const ULONGLONG t0 = GetTickCount64();

        // Воркеры держат код этого модуля: остановить и дождаться до снятия хуков.
        // Их ожидания remote-потоков прерываются g_injectAbortEvent; 5 с — потолок на
        // снимки Toolhelp и COM-вызовы PLM.
        g_injectAbort.store(true, std::memory_order_release);
        if (g_injectAbortEvent)
            SetEvent(g_injectAbortEvent);
        std::vector<HANDLE> workers;
        {
            GlassLockGuard lock(g_mx);
            for (auto& [workerPid, hThread] : g_injectWorkers)
            {
                (void)workerPid;
                workers.push_back(hThread);
            }
            g_injectWorkers.clear();
            g_pendingHookPids.clear();
            g_pendingShowHwnds.clear();
        }
        for (size_t i = 0; i < workers.size(); i += MAXIMUM_WAIT_OBJECTS)
        {
            const DWORD n = static_cast<DWORD>(
                (std::min)(workers.size() - i, static_cast<size_t>(MAXIMUM_WAIT_OBJECTS)));
            (void)WaitForMultipleObjects(n, workers.data() + i, TRUE, 5000);
        }
        for (const HANDLE hThread : workers)
            CloseHandle(hThread);

        std::vector<DWORD> wakePids;
        std::vector<HWINEVENTHOOK> hooks;
        {
            GlassLockGuard lock(g_mx);
            for (auto& [key, th] : g_hooks)
            {
                (void)key;
                if (th.pid)
                    wakePids.push_back(th.pid);
                if (th.hook)
                    hooks.push_back(th.hook);
                if (th.uncloakHook)
                    hooks.push_back(th.uncloakHook);
                if (th.locationHook)
                    hooks.push_back(th.locationHook);
            }
            g_hooks.clear();
            g_bootstrappedPids.clear();
        }
        // HR19: UnhookWinEvent(INCONTEXT) → deferred FreeLibrary в remote CW host;
        // без pump на remote ShellHost держит GlassCompat до случайного WM_NULL.
        for (const HWINEVENTHOOK hook : hooks)
            UnhookWinEvent(hook);
        if (wakeProcesses)
        {
            for (const DWORD pid : wakePids)
            {
                WakeRemoteCwProcess(pid);
                PostWmNullToTrackedHwnds(pid);
            }
            if (!hooks.empty())
                Sleep(200);
        }
    }

    void FinishTaskStop() noexcept
    {
        // Balance only debugging enabled by this host. Do not create threads in
        // other processes, set remote unload flags, or force FreeLibrary here.
        std::vector<std::wstring> debugPackages;
        {
            GlassLockGuard lock(g_mx);
            debugPackages.assign(g_sehPlmDebugPkgs.begin(), g_sehPlmDebugPkgs.end());
            g_sehPlmDebugPkgs.clear();
            g_remoteLoadPids.clear();
            g_remoteGuiTids.clear();
            g_remoteCwHwnds.clear();
            g_attachExistingPosted.clear();
        }
        if (!debugPackages.empty())
        {
            const HRESULT init=CoInitializeEx(nullptr,COINIT_MULTITHREADED);
            if (IPackageDebugSettings* settings=CreatePackageDebugSettings())
            {
                for (const auto& package : debugPackages)
                    (void)settings->DisableDebugging(package.c_str());
                settings->Release();
            }
            if (SUCCEEDED(init))
                CoUninitialize();
        }
        CloseCwForceEvents();
    }

    // В прогоне 4 после Stop у части процессов оставалась ровно одна чужая ссылка на
    // GlassCompat (loader-ref инжектора). Наш поток к этому моменту уже вышел
    // (FreeLibraryAndExitThread), снять ссылку изнутри некому → модуль висит до конца
    // жизни процесса: msedgewebview2 13912 и DllHost 21396/27684/6852/2872.
    // Снимок берётся сразу после Stop, чтобы заведомо не зацепить процессы, которые
    // инжектятся ПОСЛЕ остановки (у свежего инжекта сначала появляется только compat).
    void CollectCompatCandidates(std::vector<DWORD>& out) noexcept
    {
        out.clear();
        const DWORD self = GetCurrentProcessId();
        HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == INVALID_HANDLE_VALUE)
            return;
        PROCESSENTRY32W pe{};
        pe.dwSize = sizeof(pe);
        if (Process32FirstW(snap, &pe))
        {
            do
            {
                const DWORD pid = pe.th32ProcessID;
                if (pid == 0 || pid == self)
                    continue;
                if ((Shared::ModuleRef::RemoteMask(pid) & 1u) == 0)
                    continue;
                out.push_back(pid);
            } while (Process32NextW(snap, &pe));
        }
        CloseHandle(snap);
    }

    // Добивание остатка снаружи: остался РОВНО compat (core/wnd/explorer/taskbar/ui уже
    // выгружены ⇒ наш shutdown завершён).
    //
    // R6 (H96): «слепое» CreateRemoteThread(FreeLibrary) по чужим процессам — источник
    // use-after-unmap. R7 (H97): raw FreeLibrary по умолчанию ВЫКЛЮЧЕН совсем.
    //
    // Почему: после нашего FLAET в таких процессах остаётся ровно одна OS-ссылка — это
    // user32, который держит INCONTEXT-hook DLL и указатель на GlassCompat_WinEventProc.
    // Снять такую ссылку снаружи нельзя: FreeLibrary просто размапит модуль, а user32
    // продолжит звать наш код. Итог — дамп `Яндекс Музыка.exe.35444`: AV 0xC0000005
    // записью по 0x8 внутри уже выгруженного GlassCompat (RVA 0xBB10B), стек вызова —
    // user32!… 6 копий адреса в стеке потока. Причём в этом процессе наш shutdown
    // выполнялся штатно (лог 6: attach 11:31:17 → ExecuteShutdown 11:33:21 →
    // freeself rc=2 expected_rc_after=1), т.е. виноват не «лишний refcount», а именно
    // принудительное FreeLibrary.
    //
    // Порядок сейчас: (1) graceful shutdown в процессе; (2) «пинок» его окон/потоков —
    // процесс сам обработает снятие хука и ОС выгрузит DLL; (3) короткое ожидание;
    // (4) если не ушёл — оставляем (лучше остаток, чем AV).

    // Невредные сообщения во все окна и все потоки процесса: поток с очередью обработает
    // отложенное снятие INCONTEXT-хука, после чего ОС сама снимет ссылку и выгрузит DLL.
    void NudgeProcessThreadsUl(DWORD pid) noexcept
    {
        struct NudgeCtx
        {
            DWORD pid;
            unsigned posted;
        } ctx{ pid, 0 };

        (void)EnumWindows(
            [](HWND hwnd, LPARAM lp) -> BOOL
            {
                auto* c = reinterpret_cast<NudgeCtx*>(lp);
                DWORD wpid = 0;
                (void)GetWindowThreadProcessId(hwnd, &wpid);
                if (wpid == c->pid && PostMessageW(hwnd, WM_NULL, 0, 0))
                    ++c->posted;
                return TRUE;
            },
            reinterpret_cast<LPARAM>(&ctx));

        HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
        if (snap == INVALID_HANDLE_VALUE)
            return;
        THREADENTRY32 te{};
        te.dwSize = sizeof(te);
        if (Thread32First(snap, &te))
        {
            do
            {
                if (te.th32OwnerProcessID != pid)
                    continue;
                if (PostThreadMessageW(te.th32ThreadID, WM_NULL, 0, 0))
                    ++ctx.posted;
            } while (Thread32Next(snap, &te));
        }
        CloseHandle(snap);
    }

    unsigned SweepCompatLeftoversOnce(
        const std::vector<DWORD>& candidates,
        const std::unordered_set<DWORD>& alivePids,
        unsigned& outTried,
        unsigned& outGraceful,
        unsigned& outDenied) noexcept
    {
        unsigned unloaded = 0;
        // R8: ожидание внутри хоста сокращено с 3 с до 0.6 с.
        constexpr ULONGLONG kWaitMs = 600;

        for (const DWORD pid : candidates)
        {
            const unsigned before = Shared::ModuleRef::RemoteMask(pid);
            if (before != 1u)
                continue;
            // Процесс ещё живёт по карте инжекта (Alive) — значит его shutdown мог не
            // начаться; снаружи не трогаем, это работа path=1/2, а не sweep.
            if (alivePids.count(pid) != 0)
                continue;
            ++outTried;

            (void)TryRemoteRequestShutdown(pid);
            if ((Shared::ModuleRef::RemoteMask(pid) & 1u) == 0)
            {
                ++unloaded;
                continue;
            }

            const ULONGLONG tick0 = GetTickCount64();
            while ((Shared::ModuleRef::RemoteMask(pid) & 1u) != 0
                && GetTickCount64() - tick0 < kWaitMs)
            {
                NudgeProcessThreadsUl(pid);
                Sleep(200);
            }
            if ((Shared::ModuleRef::RemoteMask(pid) & 1u) == 0)
            {
                ++outGraceful;
                ++unloaded;
            }
            else
            {
                ++outDenied;
            }
        }
        return unloaded;
    }

    void ForceUnloadResiduals() noexcept
    {
        std::vector<DWORD> sweepCandidates;
        CollectCompatCandidates(sweepCandidates);
        // После HostShutdown + Unhook: сначала ждём штатный path=1 по StopEvent,
        // затем backup RequestShutdown (не FreeLibrary). Лог: SEH без loop_exit при
        // немедленном remote thread — даём Stop ~2с.
        std::vector<DWORD> pids;
        {
            GlassLockGuard lock(g_mx);
            pids.assign(g_remoteLoadPids.begin(), g_remoteLoadPids.end());
            g_remoteLoadPids.clear();
            g_bootstrappedPids.clear();
            // g_remoteGuiTids / force events — до конца ForceUnload.
        }

        // H-R1 (log 561350 @71733): ForceUnload будил только ShellHost из
        // g_remoteLoadPids; живой SEH с WinEvent-inject residual не попадал в список
        // → GlassCompat оставался до ручного FreeLibrary.
        {
            HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snap != INVALID_HANDLE_VALUE)
            {
                PROCESSENTRY32W pe{};
                pe.dwSize = sizeof(pe);
                if (Process32FirstW(snap, &pe))
                {
                    do
                    {
                        if (!IsCoreWindowHostExe(pe.szExeFile)
                            && _wcsicmp(pe.szExeFile, L"explorer.exe") != 0
                            && _wcsicmp(pe.szExeFile, L"WidgetService.exe") != 0
                            && _wcsicmp(pe.szExeFile, L"Widgets.exe") != 0)
                            continue;
                        const DWORD pid = pe.th32ProcessID;
                        if (!ModuleLoadedInProcess(pid, L"GlassCompat.dll"))
                            continue;
                        bool dup = false;
                        for (const DWORD known : pids)
                        {
                            if (known == pid)
                            {
                                dup = true;
                                break;
                            }
                        }
                        if (!dup)
                            pids.push_back(pid);
                    } while (Process32NextW(snap, &pe));
                }
                CloseHandle(snap);
            }
        }

        // ShellHost/SEH/Start/Search: UICompat Restore. Explorer — НЕ UICompat_Shutdown:
        // CreateRemoteThread + XAML dump AV в Explorer (Windows.UI.Xaml.dll).
        // PLM-frozen: remote shutdown ждёт до 20s → thaw+probe; не schedulable — skip
        // (restore остаётся на path=1 StopEvent; ниже ForceUnload всё равно Resume).
        for (const DWORD pid : pids)
        {
            wchar_t exe[MAX_PATH]{};
            DWORD n = MAX_PATH;
            HANDLE hp = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
            if (hp)
            {
                (void)QueryFullProcessImageNameW(hp, 0, exe, &n);
                CloseHandle(hp);
            }
            const wchar_t* base = wcsrchr(exe, L'\\');
            base = base ? base + 1 : exe;
            if (_wcsicmp(base, L"explorer.exe") == 0)
            {
                continue;
            }
            if (!ModuleBaseInProcess(pid, L"UICompat.dll"))
            {
                continue;
            }
            if (IsPlmFreezableCwHostExe(base))
            {
                (void)TrySehPlmWake(pid);
                if (!IsRemoteProcessSchedulable(pid))
                {
                    continue;
                }
            }
            // Wake до Shutdown: иначе idle ShellHost не доставляет WM_GLASS_UI_XAML_SHUTDOWN.
            WakeRemoteCwProcess(pid);
            PostWmNullToTrackedHwnds(pid);
            TryRemoteUICompatShutdown(pid);
        }

        // HR14: сигнал; SEH в job freeze не исполнит без thaw.
        // HR18: PLM Resume перед unload.
        // HR18b: НЕ Suspend в конце — лог stillLoaded:true + suspend заморозил FreeSelf.
        for (const DWORD pid : pids)
        {
            (void)TrySehPlmWake(pid);
            const bool flagOk = SignalRemoteUnload(pid);
            WakeRemoteCwProcess(pid);
            PostWmNullToTrackedHwnds(pid);
            wchar_t base[MAX_PATH]{};
            const bool hasBase = QueryProcessExeBase(pid, base, MAX_PATH);
            DebugLog(
                DBG_IMPORTANT,
                L"[GlassCompat][CWInject] stop signal pid=%u exe=%s schedulable=%d flag=%d guiTid=%u",
                static_cast<unsigned>(pid), hasBase ? base : L"?",
                IsRemoteProcessSchedulable(pid) ? 1 : 0, flagOk ? 1 : 0,
                ResolveLiveGuiTid(pid));
        }

        // Сразу RequestShutdown (не ждать 4s soft-only): idle ShellHost/explorer
        // не качают очередь — soft Signal без CRT давал полный wait1 (~31s).
        for (const DWORD pid : pids)
        {
            if (!ModuleLoadedInProcess(pid, L"GlassCompat.dll"))
                continue;
            (void)TryRemoteRequestShutdown(pid);
        }

        // Добивка soft wake, пока residual.
        // Полный EnumThread каждый тик на explorer слишком дорог — редко.
        // OS-pin budget короче: Module32 обычно очищается сам через несколько секунд.
        // ShellHost-only residual: restore+FreeSelf быстрые — урезанный wait1.
        bool onlyShellHost = !pids.empty();
        for (const DWORD pid : pids)
        {
            wchar_t base[MAX_PATH]{};
            if (!QueryProcessExeBase(pid, base, MAX_PATH) || !IsShellHostExe(base))
            {
                onlyShellHost = false;
                break;
            }
        }
        const int kWait1Max = onlyShellHost ? 20 : 40;
        for (int i = 0; i < kWait1Max; ++i)
        {
            bool anyLoaded = false;
            bool anyLiveGui = false;
            for (const DWORD pid : pids)
            {
                if (!ModuleLoadedInProcess(pid, L"GlassCompat.dll"))
                    continue;
                anyLoaded = true;

                const DWORD guiTid = ResolveLiveGuiTid(pid);
                if (guiTid > 1u)
                    anyLiveGui = true;

                // Дешёвый wake всегда; полный EnumThread — раз в 10 тиков.
                PostWmNullToTrackedHwnds(pid);
                WakeRemoteCwProcess(pid);
                if ((i % 10) == 0)
                {
                    wchar_t base[MAX_PATH]{};
                    if (QueryProcessExeBase(pid, base, MAX_PATH) && IsPlmFreezableCwHostExe(base))
                        (void)TrySehPlmWake(pid);
                }
                if (guiTid > 1u && (i % 10) == 9)
                    SignalRemoteUnload(pid);
                else if (guiTid == 0 && (i % 10) == 0)
                    PostWmNullAllThreads(pid);
            }
            if (!anyLoaded)
                break;
            // Только OS-pin (все GuiTid=0): не жечь полный budget.
            const int osPinBreak = onlyShellHost ? 9 : 19;
            if (!anyLiveGui && i >= osPinBreak)
                break;
            Sleep(50);
        }

        for (const DWORD pid : pids)
        {
            if (!ModuleLoadedInProcess(pid, L"GlassCompat.dll"))
                continue;
            (void)TrySehPlmWake(pid);
            SignalRemoteUnload(pid);
            WakeRemoteCwProcess(pid);
            PostWmNullToTrackedHwnds(pid);
        }

        const int kWait2Max = onlyShellHost ? 10 : 20;
        for (int i = 0; i < kWait2Max; ++i)
        {
            bool anyLoaded = false;
            for (const DWORD pid : pids)
            {
                if (ModuleLoadedInProcess(pid, L"GlassCompat.dll"))
                {
                    anyLoaded = true;
                    break;
                }
            }
            if (!anyLoaded)
                break;
            if ((i % 10) == 0)
            {
                for (const DWORD pid : pids)
                {
                    wchar_t base[MAX_PATH]{};
                    if (QueryProcessExeBase(pid, base, MAX_PATH) && IsPlmFreezableCwHostExe(base))
                        (void)TrySehPlmWake(pid);
                }
            }
            Sleep(50);
        }

        for (const DWORD pid : pids)
        {
            const bool still = ModuleLoadedInProcess(pid, L"GlassCompat.dll");
            // DisableDebugging только после снятия DLL. Если residual — оставить
            // EnableDebugging (не freeze с модулем внутри); PLM сам притормозит позже.
            if (!still)
                TrySehPlmRest(pid, false);
            else
            {
                wchar_t base[MAX_PATH]{};
                DebugLog(
                    DBG_WARNING,
                    L"[GlassCompat][CWInject] stop residual pid=%u exe=%s — GlassCompat still loaded (watcher/RequestShutdown queued for next thaw)",
                    static_cast<unsigned>(pid),
                    QueryProcessExeBase(pid, base, MAX_PATH) ? base : L"?");
            }
        }

        {
            // Alive-слоты карты инжекта: их не трогаем (shutdown ещё/ещё не начался).
            std::unordered_set<DWORD> alivePids;
            std::vector<Shared::InjectProcessMap::Slot> slots(
                Shared::InjectProcessMap::kSlotCount);
            DWORD slotCount = 0;
            if (Shared::InjectProcessMap::TryReadSlots(
                    slots.data(), static_cast<DWORD>(slots.size()), &slotCount))
            {
                for (DWORD i = 0; i < slotCount; ++i)
                {
                    if (slots[i].state == Shared::InjectProcessMap::State::Alive)
                        alivePids.insert(slots[i].pid);
                }
            }
            unsigned tried = 0;
            unsigned graceful = 0;
            unsigned denied = 0;
            (void)SweepCompatLeftoversOnce(
                sweepCandidates, alivePids, tried, graceful, denied);
        }

        CloseCwForceEvents();
        {
            GlassLockGuard lock(g_mx);
            g_remoteGuiTids.clear();
            g_remoteCwHwnds.clear();
            g_attachExistingPosted.clear();
            // Не clear g_sehPlmDebugPkgs: deferred EnableDebugging нужен для следующего Rest.
        }
    }
}
