#include <Windows.h>

#include <GlassPlatformTask.h>
#include <GlassStop.h>
#include <OpenGlassHostState.h>
#include <TaskSchedulerCom.h>
#include <TrayXamlPolicyMap.h>

#include <oleauto.h>
#include <wil/com.h>

#include <chrono>
#include <string>
#include <thread>

#pragma comment(lib, "oleaut32.lib")

extern "C" BOOL WINAPI GlassSettings_StartOpenGlassService() noexcept;
extern "C" BOOL WINAPI GlassSettings_StopOpenGlassService() noexcept;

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
            hr = ::CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
            if (hr == S_OK)
                needUninit = true;
            else if (hr == S_FALSE || hr == RPC_E_CHANGED_MODE)
                hr = S_OK;
        }

        ~ComInitGuard() noexcept
        {
            if (needUninit)
                ::CoUninitialize();
        }
    };

    [[nodiscard]] bool OpenOgHostTaskByExactName(
        GlassShared::TaskSchedulerCom& ts,
        const wchar_t* taskName,
        wil::com_ptr<IRegisteredTask>& out,
        std::wstring* pathOut) noexcept
    {
        if (!taskName)
            return false;
        out.reset();
        if (pathOut)
            pathOut->clear();

        if (ts.GetRegisteredTask(L"\\", taskName, out))
        {
            if (pathOut && out)
            {
                BSTR p = nullptr;
                if (SUCCEEDED(out->get_Path(&p)) && p)
                {
                    *pathOut = p;
                    ::SysFreeString(p);
                }
            }
            return true;
        }

        return ts.FindTaskByNameRecursive(taskName, out, pathOut);
    }

    [[nodiscard]] bool OpenOgHostTask(
        GlassShared::TaskSchedulerCom& ts,
        wil::com_ptr<IRegisteredTask>& out,
        std::wstring* pathOut) noexcept
    {
        if (OpenOgHostTaskByExactName(ts, kOgHostTaskNameCurrent, out, pathOut))
            return true;
        return OpenOgHostTaskByExactName(ts, kOgHostTaskNameLegacy, out, pathOut);
    }

    [[nodiscard]] bool QueryOpenGlassRunningCom() noexcept
    {
        return Shared::OpenGlassHostState::QueryOrchestrationUiState()
            == Shared::OpenGlassHostState::HostUiState::Running;
    }

    [[nodiscard]] bool WaitForOpenGlassState(bool shouldRun, DWORD timeoutMs) noexcept
    {
        constexpr DWORD step = 300;
        DWORD elapsed = 0;
        while (elapsed <= timeoutMs)
        {
            if (QueryOpenGlassRunningCom() == shouldRun)
                return true;
            std::this_thread::sleep_for(std::chrono::milliseconds(step));
            elapsed += step;
        }
        return false;
    }

    [[nodiscard]] int QueryOpenGlassHostUiStateNative() noexcept
    {
        const auto st = Shared::OpenGlassHostState::QueryOrchestrationUiState();
        return static_cast<int>(st);
    }

    [[nodiscard]] bool TryStartOpenGlassHostNoWaitInternal() noexcept
    {
        if (Shared::OpenGlassHostState::IsServiceRunning()
            || Shared::OpenGlassHostState::ServiceInstalled())
        {
            return GlassSettings_StartOpenGlassService() != FALSE;
        }

        ComInitGuard com;
        if (FAILED(com.hr))
            return false;
        GlassShared::TaskSchedulerCom ts;
        if (!ts.Connect())
            return false;
        wil::com_ptr<IRegisteredTask> task;
        if (!OpenOgHostTask(ts, task, nullptr))
            return false;

        bool enabled = true;
        (void)GlassShared::TaskSchedulerCom::GetTaskSchedulerEnabled(task.get(), &enabled);
        // «Отключена»: задача не запускается. Молча включать её больше нельзя —
        // режим меняется только явно через меню («Авто» / «Вручную»).
        if (!enabled)
            return false;

        return GlassShared::TaskSchedulerCom::RunTask(task.get());
    }
}

extern "C"
{
    __declspec(dllexport) void WINAPI GlassSettings_NoteUiThread() noexcept
    {
        GlassShared::NoteSchedulerUiThread();
    }

    __declspec(dllexport) int WINAPI GlassSettings_QueryOpenGlassHostUiState() noexcept
    {
        return QueryOpenGlassHostUiStateNative();
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_LegacyHostTaskExists() noexcept
    {
        return Shared::OpenGlassHostState::OrchestrationInstalled() ? TRUE : FALSE;
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_TryStartOpenGlassHostNoWait() noexcept
    {
        return TryStartOpenGlassHostNoWaitInternal() ? TRUE : FALSE;
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_TryLaunchOpenGlassStartup() noexcept
    {
        if (!TryStartOpenGlassHostNoWaitInternal())
            return FALSE;
        return WaitForOpenGlassState(true, 7000) ? TRUE : FALSE;
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_TryLaunchOpenGlassShutdown() noexcept
    {
        if (Shared::OpenGlassHostState::ServiceInstalled())
        {
            return GlassSettings_StopOpenGlassService() != FALSE;
        }

        ComInitGuard com;
        if (FAILED(com.hr))
            return FALSE;
        GlassShared::TaskSchedulerCom ts;
        if (!ts.Connect())
            return FALSE;
        wil::com_ptr<IRegisteredTask> task;
        if (!OpenOgHostTask(ts, task, nullptr))
            return FALSE;

        if (!GlassShared::TaskSchedulerCom::StopTask(task.get()))
            return FALSE;
        return WaitForOpenGlassState(false, 7000) ? TRUE : FALSE;
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_RemoveLegacyHostTaskCompletely() noexcept
    {
        ComInitGuard com;
        if (FAILED(com.hr))
            return FALSE;
        GlassShared::TaskSchedulerCom ts;
        if (!ts.Connect())
            return FALSE;

        wil::com_ptr<IRegisteredTask> task;
        std::wstring path;
        if (!OpenOgHostTask(ts, task, &path))
            return FALSE;

        (void)GlassShared::TaskSchedulerCom::StopTask(task.get());
        task.reset();

        bool delOk = false;
        if (!path.empty())
            delOk = ts.DeleteTaskByFullPath(path.c_str());
        else
        {
            delOk = ts.DeleteTaskByFullPath(kOgHostTaskNameCurrent)
                || ts.DeleteTaskByFullPath(kOgHostTaskNameLegacy);
        }
        return delOk ? TRUE : FALSE;
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_TryGetOpenGlassServiceBinPath(
        wchar_t* buffer,
        DWORD cchBuffer) noexcept
    {
        if (!buffer || cchBuffer == 0)
            return FALSE;

        buffer[0] = L'\0';

        SC_HANDLE scm = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT);
        if (!scm)
            return FALSE;

        SC_HANDLE svc = OpenServiceW(
            scm,
            Shared::OpenGlassHostState::kOpenGlassHostServiceName,
            SERVICE_QUERY_CONFIG);
        CloseServiceHandle(scm);
        if (!svc)
            return FALSE;

        DWORD configBytes = 0;
        (void)QueryServiceConfigW(svc, nullptr, 0, &configBytes);
        if (configBytes == 0)
        {
            CloseServiceHandle(svc);
            return FALSE;
        }

        auto* cfg = static_cast<QUERY_SERVICE_CONFIGW*>(
            HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, configBytes));
        if (!cfg)
        {
            CloseServiceHandle(svc);
            return FALSE;
        }

        BOOL ok = FALSE;
        if (QueryServiceConfigW(svc, cfg, configBytes, &configBytes) && cfg->lpBinaryPathName)
        {
            if (wcsncpy_s(buffer, cchBuffer, cfg->lpBinaryPathName, _TRUNCATE) == 0)
                ok = TRUE;
        }

        HeapFree(GetProcessHeap(), 0, cfg);
        CloseServiceHandle(svc);
        return ok;
    }

    __declspec(dllexport) void WINAPI GlassSettings_InvalidateOGCache() noexcept
    {
        Shared::OpenGlassHostState::InvalidateCache();
    }

    namespace
    {
        [[nodiscard]] GlassShared::GlassPlatformTask::PlatformArch ToPlatformArch(int arch) noexcept
        {
            return arch == static_cast<int>(GlassShared::GlassPlatformTask::PlatformArch::X86)
                ? GlassShared::GlassPlatformTask::PlatformArch::X86
                : GlassShared::GlassPlatformTask::PlatformArch::X64;
        }
    }

    __declspec(dllexport) int WINAPI GlassSettings_QueryGlassAutorunUiState() noexcept
    {
        return static_cast<int>(GlassShared::GlassPlatformTask::QueryGlassAutorunUiState());
    }

    __declspec(dllexport) int WINAPI GlassSettings_QueryGlassAutorunUiStateForArch(int arch) noexcept
    {
        return static_cast<int>(GlassShared::GlassPlatformTask::QueryGlassAutorunUiState(ToPlatformArch(arch)));
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_GlassAutorunTaskExists() noexcept
    {
        return GlassShared::GlassPlatformTask::GlassAutorunTaskExists() ? TRUE : FALSE;
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_GlassAutorunTaskExistsForArch(int arch) noexcept
    {
        return GlassShared::GlassPlatformTask::GlassAutorunTaskExists(ToPlatformArch(arch)) ? TRUE : FALSE;
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_SignalPlatformStop() noexcept
    {
        return GlassShared::GlassPlatformTask::SignalPlatformStop() ? TRUE : FALSE;
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_SignalPlatformStopForArch(int arch) noexcept
    {
        return GlassShared::GlassPlatformTask::SignalPlatformStop(ToPlatformArch(arch)) ? TRUE : FALSE;
    }

    // R11/этап 1: единый механизм остановки для управляемого кода.
    // arch: 0 = x86, 1 = x64 (как GlassPlatformArch); reason: Shared::GlassStop::Reason.
    // gracefulMs/hostGoneMs: 0 → значения по умолчанию из Options (поле не переопределяется).
    // flags: bit0 allowTaskStop, bit1 wakeResiduals. allowForceUnload намеренно отсутствует (R6/R7).
    __declspec(dllexport) int WINAPI GlassSettings_RequestPlatformStop(
        int arch, int reason, DWORD gracefulMs, DWORD hostGoneMs, int flags) noexcept
    {
        Shared::GlassStop::Options options{};
        if (reason >= static_cast<int>(Shared::GlassStop::Reason::User)
            && reason <= static_cast<int>(Shared::GlassStop::Reason::HostDead))
        {
            options.reason = static_cast<Shared::GlassStop::Reason>(reason);
        }
        if (gracefulMs != 0)
            options.gracefulMs = gracefulMs;
        if (hostGoneMs != 0)
            options.hostGoneMs = hostGoneMs;
        options.allowTaskStop = (flags & 1) != 0;
        options.wakeResiduals = (flags & 2) != 0;
        const Shared::GlassStop::Result r = Shared::GlassStop::Request(ToPlatformArch(arch), options);
        // Упаковка в int: bit0 hostGone, bit1 hostKilledByTask, остальное — число остатков
        // (насыщается 0x3FFF). Точные цифры всегда есть в логе stop_result.
        int packed = (r.hostGone ? 1 : 0) | (r.hostKilledByTask ? 2 : 0);
        const unsigned residuals = r.residualProcesses > 0x3FFFu ? 0x3FFFu : r.residualProcesses;
        packed |= static_cast<int>(residuals) << 2;
        return packed;
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_WaitForPlatformStopped(DWORD timeoutMs) noexcept
    {
        return GlassShared::GlassPlatformTask::WaitForPlatformStopped(timeoutMs) ? TRUE : FALSE;
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_WaitForPlatformStoppedForArch(int arch, DWORD timeoutMs) noexcept
    {
        return GlassShared::GlassPlatformTask::WaitForPlatformStopped(ToPlatformArch(arch), timeoutMs)
            ? TRUE
            : FALSE;
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_StopOrphanAutorunTaskInstanceForArch(int arch) noexcept
    {
        return GlassShared::GlassPlatformTask::StopOrphanAutorunTaskInstance(ToPlatformArch(arch))
            ? TRUE
            : FALSE;
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_StartPlatform() noexcept
    {
        return GlassShared::GlassPlatformTask::StartPlatform() ? TRUE : FALSE;
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_StartPlatformForArch(int arch) noexcept
    {
        return GlassShared::GlassPlatformTask::StartPlatform(ToPlatformArch(arch)) ? TRUE : FALSE;
    }

    // --- Режим запуска (Авто / Вручную / Отключена): 0=None, 1=Auto, 2=Manual, 3=Disabled ---

    __declspec(dllexport) int WINAPI GlassSettings_QueryGlassAutorunModeForArch(int arch) noexcept
    {
        return static_cast<int>(GlassShared::GlassPlatformTask::QueryGlassAutorunMode(ToPlatformArch(arch)));
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_SetGlassAutorunModeForArch(int arch, int mode) noexcept
    {
        if (mode < static_cast<int>(GlassShared::GlassPlatformTask::AutorunMode::Auto)
            || mode > static_cast<int>(GlassShared::GlassPlatformTask::AutorunMode::Disabled))
        {
            return FALSE;
        }

        return GlassShared::GlassPlatformTask::SetGlassAutorunMode(
                   ToPlatformArch(arch),
                   static_cast<GlassShared::GlassPlatformTask::AutorunMode>(mode))
            ? TRUE
            : FALSE;
    }

    __declspec(dllexport) int WINAPI GlassSettings_QueryOpenGlassOrchestrationMode() noexcept
    {
        return static_cast<int>(Shared::OpenGlassHostState::QueryOrchestrationMode());
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_SetOpenGlassOrchestrationMode(int mode) noexcept
    {
        if (mode < static_cast<int>(Shared::OpenGlassHostState::StartMode::Auto)
            || mode > static_cast<int>(Shared::OpenGlassHostState::StartMode::Disabled))
        {
            return FALSE;
        }

        return Shared::OpenGlassHostState::SetOrchestrationMode(
                   static_cast<Shared::OpenGlassHostState::StartMode>(mode))
            ? TRUE
            : FALSE;
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_SetGlassAutorunTaskSchedulerEnabled(BOOL enable) noexcept
    {
        return GlassShared::GlassPlatformTask::SetGlassAutorunTaskSchedulerEnabled(enable != FALSE)
            ? TRUE
            : FALSE;
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_SetGlassAutorunTaskSchedulerEnabledForArch(
        int arch, BOOL enable) noexcept
    {
        return GlassShared::GlassPlatformTask::SetGlassAutorunTaskSchedulerEnabled(
                   ToPlatformArch(arch), enable != FALSE)
            ? TRUE
            : FALSE;
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_IsAutorunTaskPowerIndependentForArch(int arch) noexcept
    {
        return GlassShared::GlassPlatformTask::IsAutorunTaskPowerIndependent(ToPlatformArch(arch))
            ? TRUE
            : FALSE;
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_ApplyAutorunTaskPowerIndependenceForArch(int arch) noexcept
    {
        return GlassShared::GlassPlatformTask::ApplyAutorunTaskPowerIndependence(ToPlatformArch(arch))
            ? TRUE
            : FALSE;
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_PublishTrayXamlPolicy() noexcept
    {
        return Shared::TrayXamlPolicyMap::TryRepublishFromRegistry() ? TRUE : FALSE;
    }
}
