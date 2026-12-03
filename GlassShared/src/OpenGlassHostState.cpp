#include "SharedPch.h"
#include <OpenGlassHostState.h>
#include <OpenGlassDwmPolicy.h>
#include <TaskSchedulerCom.h>
#include <GlassPlatformTask.h>

#include <TlHelp32.h>
#include <wil/com.h>

namespace Shared::OpenGlassHostState
{
    namespace
    {
        constexpr wchar_t kOgHostTaskNameCurrent[] = L"OpenGlass Host";
        constexpr wchar_t kOgHostTaskNameLegacy[] = L"OpenGlass Legacy Host";

        /// Как GlassPlatformTask: без CoInitializeSecurity; Uninit только при S_OK.
        struct ComInitGuard
        {
            HRESULT hr = E_FAIL;
            bool needUninit = false;

            ComInitGuard() noexcept
            {
                hr = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
                if (hr == S_OK)
                    needUninit = true;
                else if (hr == S_FALSE || hr == RPC_E_CHANGED_MODE)
                    hr = S_OK;
            }

            ~ComInitGuard() noexcept
            {
                if (needUninit)
                    CoUninitialize();
            }
        };

        [[nodiscard]] bool OpenOgHostTaskByExactName(
            GlassShared::TaskSchedulerCom& ts,
            const wchar_t* taskName,
            wil::com_ptr<IRegisteredTask>& out) noexcept
        {
            if (!taskName)
                return false;
            out.reset();
            if (ts.GetRegisteredTask(L"\\", taskName, out))
                return true;
            return ts.FindTaskByNameRecursive(taskName, out, nullptr);
        }

        [[nodiscard]] bool OpenOgHostTask(
            GlassShared::TaskSchedulerCom& ts,
            wil::com_ptr<IRegisteredTask>& out) noexcept
        {
            if (OpenOgHostTaskByExactName(ts, kOgHostTaskNameCurrent, out))
                return true;
            return OpenOgHostTaskByExactName(ts, kOgHostTaskNameLegacy, out);
        }

        [[nodiscard]] bool TaskExistsViaSchtasks(const wchar_t* taskName) noexcept
        {
            if (!taskName || !*taskName)
                return false;

            if (taskName[0] != L'\\')
            {
                const std::wstring prefixed = std::wstring(L"\\") + taskName;
                if (GlassShared::RunSchtasksOnTask(prefixed.c_str(), L"/Query"))
                    return true;
            }
            else if (GlassShared::RunSchtasksOnTask(taskName, L"/Query"))
            {
                return true;
            }

            return GlassShared::RunSchtasksOnTask(taskName, L"/Query");
        }

        [[nodiscard]] bool LegacyHostTaskExistsViaSchtasks() noexcept
        {
            if (TaskExistsViaSchtasks(kOgHostTaskNameCurrent))
                return true;
            return TaskExistsViaSchtasks(kOgHostTaskNameLegacy);
        }

        [[nodiscard]] HostUiState QueryTaskUiState() noexcept
        {
            ComInitGuard com;
            if (FAILED(com.hr))
                return HostUiState::NoTask;

            GlassShared::TaskSchedulerCom ts;
            if (!ts.Connect())
                return HostUiState::NoTask;

            wil::com_ptr<IRegisteredTask> task;
            if (!OpenOgHostTask(ts, task))
                return HostUiState::NoTask;

            bool enabled = false;
            (void)GlassShared::TaskSchedulerCom::GetTaskSchedulerEnabled(task.get(), &enabled);

            TASK_STATE st = TASK_STATE_UNKNOWN;
            (void)task->get_State(&st);

            // Running важнее режима задачи: отключённую, но работающую задачу можно остановить.
            if (st == TASK_STATE_RUNNING)
                return HostUiState::Running;
            if (!enabled)
                return HostUiState::Disabled;
            return HostUiState::Ready;
        }

        [[nodiscard]] StartMode QueryServiceMode() noexcept
        {
            SC_HANDLE scm = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT);
            if (!scm)
                return StartMode::None;

            SC_HANDLE svc = OpenServiceW(scm, kOpenGlassHostServiceName, SERVICE_QUERY_CONFIG);
            CloseServiceHandle(scm);
            if (!svc)
                return StartMode::None;

            DWORD startType = SERVICE_DEMAND_START;
            DWORD configBytes = 0;
            (void)QueryServiceConfigW(svc, nullptr, 0, &configBytes);
            if (configBytes != 0)
            {
                auto* cfg = static_cast<QUERY_SERVICE_CONFIGW*>(
                    HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, configBytes));
                if (cfg && QueryServiceConfigW(svc, cfg, configBytes, &configBytes))
                    startType = cfg->dwStartType;
                if (cfg)
                    HeapFree(GetProcessHeap(), 0, cfg);
            }

            CloseServiceHandle(svc);

            switch (startType)
            {
            case SERVICE_DISABLED:
                return StartMode::Disabled;
            case SERVICE_AUTO_START:
            case SERVICE_BOOT_START:
            case SERVICE_SYSTEM_START:
                return StartMode::Auto;
            default:
                return StartMode::Manual;
            }
        }

        [[nodiscard]] GlassShared::TaskStartMode ToTaskStartMode(StartMode mode) noexcept
        {
            switch (mode)
            {
            case StartMode::Auto:
                return GlassShared::TaskStartMode::Auto;
            case StartMode::Manual:
                return GlassShared::TaskStartMode::Manual;
            case StartMode::Disabled:
                return GlassShared::TaskStartMode::Disabled;
            default:
                return GlassShared::TaskStartMode::Unknown;
            }
        }

        [[nodiscard]] StartMode FromTaskStartMode(GlassShared::TaskStartMode mode) noexcept
        {
            switch (mode)
            {
            case GlassShared::TaskStartMode::Auto:
                return StartMode::Auto;
            case GlassShared::TaskStartMode::Manual:
                return StartMode::Manual;
            case GlassShared::TaskStartMode::Disabled:
                return StartMode::Disabled;
            default:
                return StartMode::None;
            }
        }

        /// Режим первой найденной legacy-задачи (текущее имя, затем старое).
        [[nodiscard]] StartMode QueryLegacyTaskModeImpl() noexcept
        {
            ComInitGuard com;
            if (FAILED(com.hr))
                return StartMode::None;

            GlassShared::TaskSchedulerCom ts;
            if (!ts.Connect())
                return StartMode::None;

            wil::com_ptr<IRegisteredTask> task;
            if (!OpenOgHostTask(ts, task))
                return StartMode::None;

            return FromTaskStartMode(GlassShared::QueryTaskStartMode(task.get()));
        }

        /// Применить режим ко всем существующим legacy-задачам (текущее и старое имя).
        [[nodiscard]] bool SetLegacyTaskModeImpl(StartMode mode) noexcept
        {
            const GlassShared::TaskStartMode want = ToTaskStartMode(mode);
            if (want == GlassShared::TaskStartMode::Unknown)
                return false;

            ComInitGuard com;
            if (FAILED(com.hr))
                return false;

            GlassShared::TaskSchedulerCom ts;
            if (!ts.Connect())
                return false;

            bool any = false;
            bool allOk = true;
            for (const wchar_t* name : { kOgHostTaskNameCurrent, kOgHostTaskNameLegacy })
            {
                wil::com_ptr<IRegisteredTask> task;
                if (!OpenOgHostTaskByExactName(ts, name, task) || !task)
                    continue;

                any = true;
                if (!GlassShared::SetTaskStartMode(ts.Service(), task.get(), want))
                    allOk = false;
            }

            return any && allOk;
        }

        [[nodiscard]] bool QueryServiceInstalledScm() noexcept
        {
            SC_HANDLE scm = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT);
            if (!scm)
                return false;
            SC_HANDLE svc = OpenServiceW(scm, kOpenGlassHostServiceName, SERVICE_QUERY_STATUS);
            const bool exists = svc != nullptr;
            if (svc)
                CloseServiceHandle(svc);
            CloseServiceHandle(scm);
            return exists;
        }

        [[nodiscard]] HostUiState QueryServiceUiState() noexcept
        {
            SC_HANDLE scm = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT);
            if (!scm)
                return HostUiState::NoTask;

            SC_HANDLE svc = OpenServiceW(
                scm,
                kOpenGlassHostServiceName,
                SERVICE_QUERY_STATUS | SERVICE_QUERY_CONFIG);
            CloseServiceHandle(scm);
            if (!svc)
                return HostUiState::NoTask;

            DWORD startType = SERVICE_DEMAND_START;
            DWORD configBytes = 0;
            (void)QueryServiceConfigW(svc, nullptr, 0, &configBytes);
            if (configBytes != 0)
            {
                auto* cfg = static_cast<QUERY_SERVICE_CONFIGW*>(
                    HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, configBytes));
                if (cfg && QueryServiceConfigW(svc, cfg, configBytes, &configBytes))
                    startType = cfg->dwStartType;
                if (cfg)
                    HeapFree(GetProcessHeap(), 0, cfg);
            }

            SERVICE_STATUS_PROCESS status{};
            status.dwServiceType = SERVICE_WIN32_OWN_PROCESS;
            DWORD bytesNeeded = 0;
            const BOOL ok = QueryServiceStatusEx(
                svc,
                SC_STATUS_PROCESS_INFO,
                reinterpret_cast<LPBYTE>(&status),
                sizeof(status),
                &bytesNeeded);
            CloseServiceHandle(svc);

            if (!ok)
                return HostUiState::NoTask;

            switch (status.dwCurrentState)
            {
            case SERVICE_RUNNING:
                return HostUiState::Running;
            case SERVICE_START_PENDING:
                return HostUiState::Ready;
            case SERVICE_STOPPED:
                return startType == SERVICE_DISABLED ? HostUiState::Disabled : HostUiState::Ready;
            case SERVICE_STOP_PENDING:
                return HostUiState::Ready;
            default:
                return HostUiState::Ready;
            }
        }

        [[nodiscard]] bool IsProcessNamedRunning(const wchar_t* exeName) noexcept
        {
            if (!exeName || !*exeName)
                return false;

            HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snap == INVALID_HANDLE_VALUE)
                return false;

            PROCESSENTRY32W pe{};
            pe.dwSize = sizeof(pe);
            bool found = false;
            if (Process32FirstW(snap, &pe))
            {
                do
                {
                    if (_wcsicmp(pe.szExeFile, exeName) == 0)
                    {
                        found = true;
                        break;
                    }
                } while (!found && Process32NextW(snap, &pe));
            }
            CloseHandle(snap);
            return found;
        }
    } // namespace

    constexpr DWORD kCacheTtlMs = 1500;

    struct OrchestrationCache
    {
        HostUiState state = HostUiState::NoTask;
        ULONGLONG timeMs = 0;
    };

    std::atomic<OrchestrationCache> g_orchestrationCache{};

    struct ModeCache
    {
        StartMode mode = StartMode::None;
        ULONGLONG timeMs = 0;
    };

    std::atomic<ModeCache> g_modeCache{};
    std::atomic<ULONGLONG> g_legacyTaskCacheTimeMs{ 0 };
    std::atomic<bool> g_legacyTaskCacheValue{ false };

    void InvalidateCache() noexcept
    {
        // Срок кэша сбрасывается, последнее состояние остаётся.
        // Иначе UI на старте Glass читает NoTask и на кадр гасит кнопку OpenGlass.
        auto cached = g_orchestrationCache.load(std::memory_order_acquire);
        cached.timeMs = 0;
        g_orchestrationCache.store(cached, std::memory_order_release);
        auto cachedMode = g_modeCache.load(std::memory_order_acquire);
        cachedMode.timeMs = 0;
        g_modeCache.store(cachedMode, std::memory_order_release);
        g_legacyTaskCacheTimeMs.store(0, std::memory_order_release);
        ::GlassShared::GlassPlatformTask::InvalidateGlassAutorunTaskCache();
    }

    bool LegacyHostTaskExists() noexcept
    {
        const auto now = GetTickCount64();
        const auto cachedTime = g_legacyTaskCacheTimeMs.load(std::memory_order_acquire);
        if (cachedTime != 0 && now - cachedTime < kCacheTtlMs)
            return g_legacyTaskCacheValue.load(std::memory_order_acquire);

        // Холодный обход дерева с UI держит прокрутку. Кэш не обновляем:
        // фоновый watcher дочитает задачу сам.
        if (GlassShared::IsSchedulerUiThread())
            return g_legacyTaskCacheValue.load(std::memory_order_acquire);

        bool result = false;
        ComInitGuard com;
        if (SUCCEEDED(com.hr))
        {
            GlassShared::TaskSchedulerCom ts;
            if (ts.Connect())
            {
                wil::com_ptr<IRegisteredTask> task;
                if (OpenOgHostTask(ts, task))
                    result = true;
            }
        }

        if (!result)
            result = LegacyHostTaskExistsViaSchtasks();

        g_legacyTaskCacheValue.store(result, std::memory_order_release);
        g_legacyTaskCacheTimeMs.store(now, std::memory_order_release);
        return result;
    }

    bool ServiceInstalled() noexcept
    {
        return QueryServiceInstalledScm();
    }

    bool OrchestrationInstalled() noexcept
    {
        // Служба отвечает на вопрос без обхода всех папок планировщика.
        if (ServiceInstalled())
            return true;
        return LegacyHostTaskExists();
    }

    bool IsServiceRunning() noexcept
    {
        return QueryServiceUiState() == HostUiState::Running;
    }

    StartMode QueryLegacyTaskMode() noexcept
    {
        return QueryLegacyTaskModeImpl();
    }

    bool SetLegacyTaskMode(StartMode mode) noexcept
    {
        const bool ok = SetLegacyTaskModeImpl(mode);
        InvalidateCache();
        return ok;
    }

    StartMode QueryOrchestrationMode() noexcept
    {
        const auto now = GetTickCount64();
        auto cached = g_modeCache.load(std::memory_order_acquire);
        if (cached.timeMs != 0 && now - cached.timeMs < kCacheTtlMs)
            return cached.mode;

        // Службу спрашиваем на любом потоке: дешёвый SCM-вызов (как в QueryOrchestrationUiState).
        const StartMode svc = QueryServiceMode();
        if (svc != StartMode::None)
        {
            g_modeCache.store({ svc, now }, std::memory_order_release);
            return svc;
        }

        // Холодный обход дерева планировщика (COM) с UI держит прокрутку — только фон.
        if (GlassShared::IsSchedulerUiThread())
            return cached.mode;

        const StartMode result = QueryLegacyTaskModeImpl();
        g_modeCache.store({ result, now }, std::memory_order_release);
        return result;
    }

    bool SetOrchestrationMode(StartMode mode) noexcept
    {
        if (mode == StartMode::None)
            return false;

        bool ok = false;
        if (ServiceInstalled())
        {
            SC_HANDLE scm = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT);
            if (scm)
            {
                SC_HANDLE svc = OpenServiceW(
                    scm,
                    kOpenGlassHostServiceName,
                    SERVICE_CHANGE_CONFIG);
                CloseServiceHandle(scm);
                if (svc)
                {
                    const DWORD startType = mode == StartMode::Auto
                        ? SERVICE_AUTO_START
                        : mode == StartMode::Manual
                            ? SERVICE_DEMAND_START
                            : SERVICE_DISABLED;
                    ok = ChangeServiceConfigW(
                        svc,
                        SERVICE_NO_CHANGE,
                        startType,
                        SERVICE_NO_CHANGE,
                        nullptr,
                        nullptr,
                        nullptr,
                        nullptr,
                        nullptr,
                        nullptr,
                        nullptr) != FALSE;
                    CloseServiceHandle(svc);
                }
            }
        }
        else
        {
            ok = SetLegacyTaskModeImpl(mode);
        }

        InvalidateCache();
        return ok;
    }

    bool IsHostProcessRunning() noexcept
    {
        return IsProcessNamedRunning(kOpenGlassHostExeName);
    }

    HostUiState QueryHostUiState() noexcept
    {
        return QueryOrchestrationUiState();
    }

    HostUiState QueryOrchestrationUiState() noexcept
    {
        const auto now = GetTickCount64();
        auto cached = g_orchestrationCache.load(std::memory_order_acquire);
        if (cached.timeMs != 0 && now - cached.timeMs < kCacheTtlMs)
            return cached.state;

        // Службу спрашиваем на любом потоке: это дешёвый SCM-вызов. Без него UI-поток
        // (App: NoteUiThread) читал пустой кэш и не видел установку через службу —
        // Setup/Unins создают сервис OpenGlassHost, а строки Home/Systems показывали
        // «Нет задачи» до первого фонового опроса.
        const HostUiState svc = QueryServiceUiState();
        // Service-first, just like start/stop: a leftover legacy task must not
        // override SCM state or produce a different result on UI/worker threads.
        if (svc != HostUiState::NoTask)
        {
            g_orchestrationCache.store({ svc, now }, std::memory_order_release);
            return svc;
        }

        // Холодный обход дерева планировщика (COM) с UI держит прокрутку — только фон.
        if (GlassShared::IsSchedulerUiThread())
        {
            return cached.state;
        }

        const HostUiState result = QueryTaskUiState();

        g_orchestrationCache.store({ result, now }, std::memory_order_release);
        return result;
    }

    OpenGlassBackend QueryActiveBackend() noexcept
    {
        if (IsServiceRunning() || (ServiceInstalled() && QueryServiceUiState() != HostUiState::NoTask))
        {
            if (IsServiceRunning() || IsHostProcessRunning())
                return OpenGlassBackend::Service;
        }

        if (QueryTaskUiState() == HostUiState::Running)
            return OpenGlassBackend::Task;

        if (ServiceInstalled())
            return OpenGlassBackend::Service;
        if (LegacyHostTaskExists())
            return OpenGlassBackend::Task;

        return OpenGlassBackend::None;
    }

    bool IsPipelineAffectingBorders() noexcept
    {
        return OpenGlassDwmPolicy::IsOpenGlassNotificationWindowPresent();
    }
}
