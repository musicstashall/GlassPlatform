#include "SharedPch.h"

#include <ForceUnloadGlassModules.h>
#include <InjectProcessMap.h>

#include <TlHelp32.h>

#include <cwchar>

namespace Shared::ForceUnloadGlassModules
{
    namespace
    {
        // Все инжект-модули платформы: force обязан пытаться снять каждый.
        // Исторически здесь были только WndCompat/GlassCore/GlassCompat —
        // TaskbarCompat/ExplorerCompat/UICompat remote FreeLibrary вообще
        // не трогал, а «успех» ставился по трём модулям при живом TaskbarCompat
        // в explorer (полевой лог: модуль остался после стопа платформы).
        // GlassCompat (координатор) — последним; проходы повторяются, поэтому
        // порядок внутри пасса некритичен. Успех — только по физическому
        // отсутствию всех модулей (allGone ниже).
        constexpr const wchar_t* kGlassModules[] = {
            L"WndCompat.dll",
            L"GlassCore.dll",
            L"TaskbarCompat.dll",
            L"ExplorerCompat.dll",
            L"UICompat.dll",
            L"GlassCompat.dll",
        };

        [[nodiscard]] DWORD ReadHostPidMapping(const wchar_t* mapName) noexcept
        {
            HANDLE hMap = OpenFileMappingW(FILE_MAP_READ, FALSE, mapName);
            if (!hMap)
                return 0;
            DWORD hostPid = 0;
            if (void* view = MapViewOfFile(hMap, FILE_MAP_READ, 0, 0, sizeof(DWORD)))
            {
                hostPid = *static_cast<const DWORD*>(view);
                UnmapViewOfFile(view);
            }
            CloseHandle(hMap);
            return hostPid;
        }

        [[nodiscard]] bool IsGlassPlatformHostPid(DWORD pid) noexcept
        {
            if (pid == 0)
                return false;
            return pid == ReadHostPidMapping(L"Local\\GlassHostPid.x64")
                || pid == ReadHostPidMapping(L"Local\\GlassHostPid.x86");
        }

        [[nodiscard]] HMODULE FindModuleBase(DWORD pid, const wchar_t* moduleFile) noexcept
        {
            HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, pid);
            if (snap == INVALID_HANDLE_VALUE)
                return nullptr;

            MODULEENTRY32W me{};
            me.dwSize = sizeof(me);
            HMODULE found = nullptr;
            if (Module32FirstW(snap, &me))
            {
                do
                {
                    if (_wcsicmp(me.szModule, moduleFile) == 0)
                    {
                        found = me.hModule;
                        break;
                    }
                } while (Module32NextW(snap, &me));
            }
            CloseHandle(snap);
            return found;
        }

        enum class RemoteFreeOutcome
        {
            Failed,
            // Поток завершился, FreeLibrary вернул TRUE: refcount уменьшен
            // (модуль может остаться загруженным при чужих ссылках).
            Decremented,
            // Поток не завершился за бюджет (loader lock / suspended): он
            // выполнит FreeLibrary позже по захваченному адресу. Прогрессом
            // НЕ считаем и слоты по нему не чистим.
            TimedOut,
        };

        [[nodiscard]] RemoteFreeOutcome RemoteFreeLibrary(HANDLE hProcess, HMODULE hMod) noexcept
        {
            if (!hProcess || !hMod)
                return RemoteFreeOutcome::Failed;

            const HMODULE hKernel = GetModuleHandleW(L"kernel32.dll");
            if (!hKernel)
                return RemoteFreeOutcome::Failed;
            const auto pFreeLibrary = reinterpret_cast<LPTHREAD_START_ROUTINE>(
                GetProcAddress(hKernel, "FreeLibrary"));
            if (!pFreeLibrary)
                return RemoteFreeOutcome::Failed;

            HANDLE hThread = CreateRemoteThread(
                hProcess,
                nullptr,
                0,
                pFreeLibrary,
                hMod,
                0,
                nullptr);
            if (!hThread)
                return RemoteFreeOutcome::Failed;

            const DWORD wait = WaitForSingleObject(hThread, 1500);
            if (wait != WAIT_OBJECT_0)
            {
                CloseHandle(hThread);
                return RemoteFreeOutcome::TimedOut;
            }

            DWORD exitCode = 0;
            (void)GetExitCodeThread(hThread, &exitCode);
            CloseHandle(hThread);
            // Exit code remote-потока = BOOL-результат FreeLibrary.
            return exitCode != 0 ? RemoteFreeOutcome::Decremented : RemoteFreeOutcome::Failed;
        }

        // Suspended-процесс (UWP/AppContainer заморожен ОС, процесс под
        // отладчиком): remote-поток не запустится, пока процесс не резюмирован.
        // Best-effort NtResumeProcess (ntdll) перед remote-потоками; на
        // обычном процессе это no-op. Разрешение — PROCESS_SUSPEND_RESUME
        // в маске OpenProcess вызывающего.
        void ResumeProcessBestEffort(HANDLE hProcess) noexcept
        {
            if (!hProcess)
                return;
            using NtResumeProcessFn = LONG(NTAPI*)(HANDLE);
            const HMODULE hNtdll = GetModuleHandleW(L"ntdll.dll");
            if (!hNtdll)
                return;
            const auto pNtResumeProcess = reinterpret_cast<NtResumeProcessFn>(
                GetProcAddress(hNtdll, "NtResumeProcess"));
            if (pNtResumeProcess)
                (void)pNtResumeProcess(hProcess);
        }

        [[nodiscard]] bool TargetNeedsX86Agent(DWORD pid) noexcept
        {
#if defined(_WIN64)
            return IsWow64ProcessPid(pid);
#else
            (void)pid;
            return false;
#endif
        }

        void ClearInjectMapsForPid(DWORD pid) noexcept
        {
            (void)InjectProcessMap::TryClearPidFromMapping(
                InjectProcessMap::kMappingNameX64, pid);
            (void)InjectProcessMap::TryClearPidFromMapping(
                InjectProcessMap::kMappingNameX86, pid);
            (void)InjectProcessMap::TryClearPidFromMapping(
                InjectProcessMap::kMappingNameLegacy, pid);
        }
    }

    bool IsWow64ProcessPid(DWORD pid) noexcept
    {
        if (pid == 0)
            return false;

        HANDLE hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
        if (!hProc)
            return false;

        BOOL wow = FALSE;
        const BOOL ok = IsWow64Process(hProc, &wow);
        CloseHandle(hProc);
        return ok != FALSE && wow != FALSE;
    }

    ForceUnloadResult ForceUnload(DWORD pid) noexcept
    {
        if (pid == 0 || pid == GetCurrentProcessId())
            return ForceUnloadResult::Failed;

        if (IsGlassPlatformHostPid(pid))
            return ForceUnloadResult::BlockedHost;

        if (TargetNeedsX86Agent(pid))
            return ForceUnloadResult::NeedsX86Agent;

        // Гейт против слепой выгрузки во время shutdown: FreeLibrary по
        // чужому PID снимает образ, пока потоки ещё исполняют его код —
        // дамп ShellExperienceHost.exe 17.11.2026 (c0000005 в
        // WndCompat!std::thread::join под уже выгруженным WndCompat).
        //   None (0)      — shutdown не начинался: штатный unlock, разрешён;
        //   CompatDone(7) — ExecuteShutdown завершился целиком: остаток, разрешён;
        //   CompatKept(8) — shutdown завершён, но модули удержаны
        //                   LoadLibrary-ссылками: явный force разрешён
        //                   (Unlocker-стиль; успех — только по allGone ниже);
        //   1..6          — shutdown в процессе: выгрузка откладывается.
        std::uint32_t phase = Shared::InjectProcessMap::ShutdownPhaseNone;
        (void)Shared::InjectProcessMap::TryGetShutdownPhase(pid, phase);
        if (phase != Shared::InjectProcessMap::ShutdownPhaseNone &&
            phase != Shared::InjectProcessMap::ShutdownPhaseCompatDone &&
            phase != Shared::InjectProcessMap::ShutdownPhaseCompatKept)
        {
            return ForceUnloadResult::ShutdownInProgress;
        }

        HANDLE hProcess = OpenProcess(
            PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION | PROCESS_VM_OPERATION |
                PROCESS_VM_WRITE | PROCESS_VM_READ | PROCESS_DUP_HANDLE |
                PROCESS_SUSPEND_RESUME,
            FALSE,
            pid);
        if (!hProcess)
            return ForceUnloadResult::Failed;

        ResumeProcessBestEffort(hProcess);

        bool anyDecremented = false;
        bool anyTimedOut = false;
        // Пассы с запасом: на каждую накопленную IXDE LoadLibrary-ссылку
        // хоста нужен отдельный decrement; цикл останавливается сам при
        // отсутствии прогресса (freedThisPass == false).
        for (int pass = 0; pass < 8; ++pass)
        {
            bool freedThisPass = false;
            for (const wchar_t* name : kGlassModules)
            {
                const HMODULE hMod = FindModuleBase(pid, name);
                if (!hMod)
                    continue;
                const RemoteFreeOutcome outcome = RemoteFreeLibrary(hProcess, hMod);
                if (outcome == RemoteFreeOutcome::Decremented)
                {
                    anyDecremented = true;
                    freedThisPass = true;
                }
                else if (outcome == RemoteFreeOutcome::TimedOut)
                {
                    anyTimedOut = true;
                }
            }
            if (!freedThisPass)
                break;
            Sleep(30);
        }

        CloseHandle(hProcess);

        if (anyTimedOut)
        {
            wchar_t ods[256]{};
            swprintf_s(
                ods,
                L"[GlassShared][ForceUnload] remote FreeLibrary timeout pid=%u (loader lock / suspended?)\n",
                static_cast<unsigned>(pid));
            OutputDebugStringW(ods);
        }

        // Верификация перед успехом: модулей физически нет в процессе.
        // Раньше Ok+очистка слотов ставились по факту завершения потока,
        // хотя FreeLibrary мог вернуть FALSE (refcount держит хост) —
        // слот чистился при живом модуле. Теперь слоты чистим только
        // когда rescan пуст; иначе Failed и слоты остаются (Residual
        // маркер в GlassSettings строится по скану модулей).
        bool allGone = true;
        for (const wchar_t* name : kGlassModules)
        {
            if (FindModuleBase(pid, name) != nullptr)
            {
                allGone = false;
                break;
            }
        }

        if (allGone && anyDecremented)
        {
            ClearInjectMapsForPid(pid);
            return ForceUnloadResult::Ok;
        }

        return ForceUnloadResult::Failed;
    }
}
