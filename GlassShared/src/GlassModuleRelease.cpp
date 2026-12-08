#include "SharedPch.h"

#include <GlassModuleRelease.h>
#include <GlassStop.h>
#include <InjectProcessMap.h>
#include <vector>

namespace Shared::GlassModuleRelease
{
    namespace
    {
        bool IsExplorerExeName(const wchar_t* exe) noexcept
        {
            return exe && _wcsicmp(exe, L"explorer.exe") == 0;
        }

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

        [[nodiscard]] bool IsPlatformHostPid(DWORD pid) noexcept
        {
            if (pid == 0)
                return false;
            return pid == ReadHostPidMapping(L"Local\\GlassHostPid.x64")
                || pid == ReadHostPidMapping(L"Local\\GlassHostPid.x86");
        }

        [[nodiscard]] bool ProcessAlive(DWORD pid) noexcept
        {
            HANDLE process = OpenProcess(SYNCHRONIZE, FALSE, pid);
            if (!process)
                return false;
            const DWORD wait = WaitForSingleObject(process, 0);
            CloseHandle(process);
            return wait == WAIT_TIMEOUT;
        }

        struct ProcessGuard
        {
            HANDLE handle = nullptr;
            ~ProcessGuard() { if (handle) CloseHandle(handle); }
        };

        /// Сверка образа: PID мог быть переиспользован между сканом и действием.
        /// Дескриптор держится до конца действия, поэтому повторное использование
        /// невозможно внутри одного вызова.
        [[nodiscard]] bool OpenMatchingProcess(DWORD pid, const wchar_t* expected, ProcessGuard& guard) noexcept
        {
            if (!pid || !expected || !*expected)
                return false;
            guard.handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE | PROCESS_TERMINATE,
                FALSE, pid);
            if (!guard.handle)
            {
                guard.handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, FALSE, pid);
                if (!guard.handle)
                    return false;
            }
            wchar_t path[32768]{};
            DWORD length = static_cast<DWORD>(std::size(path));
            const bool alive = WaitForSingleObject(guard.handle, 0) == WAIT_TIMEOUT;
            if (!alive || !QueryFullProcessImageNameW(guard.handle, 0, path, &length))
                return false;
            const wchar_t* name = wcsrchr(path, L'\\');
            return _wcsicmp(name ? name + 1 : path, expected) == 0;
        }

        BOOL CALLBACK PostCloseForProcess(HWND hwnd, LPARAM param)
        {
            DWORD windowPid = 0;
            GetWindowThreadProcessId(hwnd, &windowPid);
            if (windowPid == static_cast<DWORD>(param))
                PostMessageW(hwnd, WM_CLOSE, 0, 0);
            return TRUE;
        }

        void CloseProcessWindows(DWORD pid) noexcept
        {
            EnumWindows(PostCloseForProcess, static_cast<LPARAM>(pid));
        }

        BOOL CALLBACK PostCloseExplorerFileWindows(HWND hwnd, LPARAM param)
        {
            DWORD pid = 0;
            GetWindowThreadProcessId(hwnd, &pid);
            if (pid != static_cast<DWORD>(param))
                return TRUE;
            wchar_t cls[80]{};
            if (GetClassNameW(hwnd, cls, static_cast<int>(std::size(cls))) &&
                (_wcsicmp(cls, L"CabinetWClass") == 0 || _wcsicmp(cls, L"ExploreWClass") == 0))
                PostMessageW(hwnd, WM_CLOSE, 0, 0);
            return TRUE;
        }
    }

    bool IsProtectedTarget(DWORD pid, const wchar_t* exe) noexcept
    {
        if (pid == 0 || pid == GetCurrentProcessId())
            return true;
        if (!exe || !exe[0])
            return true;
        static const wchar_t* const kBlocked[] = {
            L"System", L"Registry", L"smss.exe", L"csrss.exe", L"wininit.exe",
            L"services.exe", L"lsass.exe", L"winlogon.exe", L"dwm.exe",
            L"fontdrvhost.exe", L"Memory Compression", L"Secure System",
            L"GlassSetup.exe", L"unins000.exe", L"GlassUnins.exe",
        };
        for (const wchar_t* name : kBlocked)
            if (_wcsicmp(exe, name) == 0)
                return true;
        // Хост платформы (rundll32 + GlassCompat) нельзя ни выгружать
        // принудительно, ни убивать: это сорвёт остановку/восстановление.
        return IsPlatformHostPid(pid);
    }

    bool RequestCooperativeUnload(DWORD pid) noexcept
    {
        if (pid == 0 || pid == GetCurrentProcessId())
            return false;
        const bool requested = Shared::InjectProcessMap::SignalUnloadRequest(pid);
        (void)Shared::GlassStop::WakeProcessQueues(pid);
        return requested;
    }

    StageResult StopProcessGracefully(DWORD pid, const wchar_t* exe) noexcept
    {
        if (pid == 0 || pid == GetCurrentProcessId())
            return StageResult::NotStarted;
        if (IsProtectedTarget(pid, exe))
            return StageResult::NotStarted;
        if (IsExplorerExeName(exe))
            return StageResult::ExplorerSoft;

        ProcessGuard process;
        if (!OpenMatchingProcess(pid, exe, process))
            return StageResult::NotStarted;
        if (!ProcessAlive(pid))
            return StageResult::NotStarted;

        CloseProcessWindows(pid);
        const ULONGLONG start = GetTickCount64();
        while (GetTickCount64() - start < kGracefulExitMs)
        {
            if (!ProcessAlive(pid))
                return StageResult::GracefulExit;
            Sleep(100);
        }

        // Процесс не отреагировал на WM_CLOSE (завис/нет окна) — завершаем.
        if (TerminateProcess(process.handle, 1))
        {
            WaitForSingleObject(process.handle, kGracefulExitMs);
            return StageResult::Terminated;
        }
        return StageResult::Failed;
    }

    StageResult ReleaseHolder(DWORD pid, const wchar_t* exe) noexcept
    {
        if (pid == 0 || pid == GetCurrentProcessId())
            return StageResult::NotStarted;
        if (IsProtectedTarget(pid, exe))
            return StageResult::NotStarted;
        if (IsExplorerExeName(exe))
        {
            // explorer.exe никогда не завершается: мягкий запрос выгрузки и
            // закрытие окон файлового менеджера — ровно как в GlassSettings.
            ProcessGuard process;
            if (!OpenMatchingProcess(pid, exe, process))
                return StageResult::NotStarted;
            (void)RequestCooperativeUnload(pid);
            EnumWindows(PostCloseExplorerFileWindows, static_cast<LPARAM>(pid));
            Sleep(kSoftUnloadWaitMs);
            return StageResult::ExplorerSoft;
        }
        return StopProcessGracefully(pid, exe);
    }

    void ReleaseHolders(
        const std::vector<ProcessTarget>& targets,
        std::vector<StageResult>& results,
        const std::atomic_bool* cancelRequested) noexcept
    {
        results.clear();
        results.reserve(targets.size());
        for (const auto& target : targets)
        {
            if (cancelRequested && cancelRequested->load(std::memory_order_acquire))
            {
                results.push_back(StageResult::NotStarted);
                continue;
            }
            results.push_back(ReleaseHolder(target.pid, target.exe.c_str()));
        }
    }
}
