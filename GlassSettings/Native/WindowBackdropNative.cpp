#include <Windows.h>
#include <Helpers/SwcaBackdrop.h>
#include <Helpers/SystemHelper.h>
#include <Helpers/WinApiUtils.h>

#pragma comment(lib, "advapi32.lib")

#ifdef _M_IX86
#pragma comment(linker, "/EXPORT:GlassSettings_ReadWin10BackdropPolicyV1=_GlassSettings_ReadWin10BackdropPolicyV1@4")
#pragma comment(linker, "/EXPORT:GlassSettings_WriteWin10WindowBackdropV1=_GlassSettings_WriteWin10WindowBackdropV1@20")
#pragma comment(linker, "/EXPORT:GlassSettings_CommitWin10WindowBackdropV1=_GlassSettings_CommitWin10WindowBackdropV1@8")
#pragma comment(linker, "/EXPORT:GlassSettings_SyncWin10WindowBackdropGeometryV1=_GlassSettings_SyncWin10WindowBackdropGeometryV1@8")
#pragma comment(linker, "/EXPORT:GlassSettings_AnimateWin10WindowTintV1=_GlassSettings_AnimateWin10WindowTintV1@20")
#pragma comment(linker, "/EXPORT:GlassSettings_CancelWin10WindowTintAnimationV1=_GlassSettings_CancelWin10WindowTintAnimationV1@8")
#pragma comment(linker, "/EXPORT:GlassSettings_HandleWin10BackdropMessageV1=_GlassSettings_HandleWin10BackdropMessageV1@12")
#endif

static_assert(sizeof(Shared::SwcaBackdrop::WindowBackdropWriteResult) == 8 * sizeof(DWORD));

namespace
{
    [[nodiscard]] int ReadTransparencyEnabled() noexcept
    {
        HKEY key = nullptr;
        if (::RegOpenKeyExW(
                HKEY_CURRENT_USER,
                L"Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize",
                0,
                KEY_QUERY_VALUE,
                &key) != ERROR_SUCCESS)
        {
            return -1;
        }

        DWORD value = 1;
        DWORD type = REG_DWORD;
        DWORD bytes = sizeof(value);
        const LSTATUS status = ::RegQueryValueExW(
            key,
            L"EnableTransparency",
            nullptr,
            &type,
            reinterpret_cast<LPBYTE>(&value),
            &bytes);
        ::RegCloseKey(key);

        if (status != ERROR_SUCCESS || type != REG_DWORD || bytes != sizeof(value))
            return -1;
        return value != 0 ? 1 : 0;
    }

    [[nodiscard]] bool ValidateWindowOwner(HWND hwnd) noexcept
    {
        if (!hwnd || !::IsWindow(hwnd))
        {
            ::SetLastError(ERROR_INVALID_WINDOW_HANDLE);
            return false;
        }

        DWORD ownerPid = 0;
        if (::GetWindowThreadProcessId(hwnd, &ownerPid) != ::GetCurrentThreadId()
            || ownerPid != ::GetCurrentProcessId())
        {
            ::SetLastError(ERROR_ACCESS_DENIED);
            return false;
        }
        return true;
    }
}

extern "C"
{
    struct GlassSettingsWin10BackdropPolicy
    {
        int HighContrast;
        int TransparencyEnabled;
        int RemoteSession;
        int BatterySaver;
    };

    __declspec(dllexport) BOOL WINAPI GlassSettings_ReadWin10BackdropPolicyV1(
        GlassSettingsWin10BackdropPolicy* out) noexcept
    {
        if (!out)
        {
            ::SetLastError(ERROR_INVALID_PARAMETER);
            return FALSE;
        }

        *out = {};
        out->HighContrast = -1;
        out->TransparencyEnabled = ReadTransparencyEnabled();
        out->RemoteSession = ::GetSystemMetrics(SM_REMOTESESSION) != 0 ? 1 : 0;
        out->BatterySaver = -1;

        HIGHCONTRASTW highContrast{};
        highContrast.cbSize = sizeof(highContrast);
        if (::SystemParametersInfoW(SPI_GETHIGHCONTRAST, sizeof(highContrast), &highContrast, 0))
            out->HighContrast = (highContrast.dwFlags & HCF_HIGHCONTRASTON) != 0 ? 1 : 0;

        SYSTEM_POWER_STATUS power{};
        if (::GetSystemPowerStatus(&power))
            out->BatterySaver = power.SystemStatusFlag != 0 ? 1 : 0;

        ::SetLastError(ERROR_SUCCESS);
        return TRUE;
    }

    __declspec(dllexport) void WINAPI GlassSettings_WriteWin10WindowBackdropV1(
        HWND hwnd,
        BOOL darkMode,
        int effectType,
        DWORD tintAbgr,
        Shared::SwcaBackdrop::WindowBackdropWriteResult* out) noexcept
    {
        if (!out)
            return;
        *out = {};

        const auto build = Shared::SystemHelper::g_buildNumber;
        if (build < 17763 || build >= 22000)
        {
            out->SetError = ERROR_NOT_SUPPORTED;
            return;
        }
        if (effectType != 0 && effectType != 3 && effectType != 4)
        {
            out->SetError = ERROR_INVALID_PARAMETER;
            return;
        }
        if (!ValidateWindowOwner(hwnd))
        {
            out->SetError = ::GetLastError();
            return;
        }

        // Любая синхронная запись SWCA отменяет активную интерполяцию тинта
        // и при необходимости восстанавливает исходную высоту окна (h - 1 -> h).
        Shared::SwcaBackdrop::CancelSwcaTintAnimation(hwnd);

        (void)Shared::WinApiUtils::EnableBlurBehindWindow(hwnd, false);
        (void)Shared::WinApiUtils::ExtendFrameIntoEntireClientArea(hwnd, false);
        if (effectType == 3 || effectType == 4)
            Shared::SwcaBackdrop::SetImmersiveDarkMode(hwnd, darkMode);
        Shared::SwcaBackdrop::SetWindowBackdrop(
            hwnd,
            FALSE,
            tintAbgr,
            effectType,
            false,
            false,
            out);
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_CommitWin10WindowBackdropV1(
        HWND hwnd,
        BOOL flush) noexcept
    {
        const auto build = Shared::SystemHelper::g_buildNumber;
        if (build < 17763 || build >= 22000)
        {
            ::SetLastError(ERROR_NOT_SUPPORTED);
            return FALSE;
        }
        if (!ValidateWindowOwner(hwnd))
            return FALSE;

        ::SetLastError(ERROR_SUCCESS);
        return Shared::SwcaBackdrop::CommitWin10WindowBackdrop(hwnd, flush != FALSE)
            ? TRUE
            : FALSE;
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_SyncWin10WindowBackdropGeometryV1(
        HWND hwnd,
        int phase) noexcept
    {
        const auto build = Shared::SystemHelper::g_buildNumber;
        if (build < 17763 || build >= 22000)
        {
            ::SetLastError(ERROR_NOT_SUPPORTED);
            return FALSE;
        }
        if (!ValidateWindowOwner(hwnd))
            return FALSE;

        switch (phase)
        {
        case 0: // WM_WINDOWPOSCHANGED
            Shared::SwcaBackdrop::SyncWin10AccentBlurRect(
                hwnd, /*reset=*/false, /*force=*/false, /*log=*/false);
            break;
        case 1: // WM_ENTERSIZEMOVE
            Shared::SwcaBackdrop::SetWin10SizeMoveActive(hwnd, true);
            break;
        case 2: // WM_EXITSIZEMOVE
            Shared::SwcaBackdrop::SetWin10SizeMoveActive(hwnd, false);
            break;
        default:
            ::SetLastError(ERROR_INVALID_PARAMETER);
            return FALSE;
        }

        ::SetLastError(ERROR_SUCCESS);
        return TRUE;
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_AnimateWin10WindowTintV1(
        HWND hwnd,
        BOOL darkMode,
        int effectType,
        DWORD tintAbgr,
        UINT durationMs) noexcept
    {
        const auto build = Shared::SystemHelper::g_buildNumber;
        if (build < 17763 || build >= 22000)
        {
            ::SetLastError(ERROR_NOT_SUPPORTED);
            return FALSE;
        }
        if (effectType != 3 && effectType != 4)
        {
            ::SetLastError(ERROR_INVALID_PARAMETER);
            return FALSE;
        }
        if (!ValidateWindowOwner(hwnd))
            return FALSE;

        Shared::SwcaBackdrop::SetImmersiveDarkMode(hwnd, darkMode);
        const bool started = Shared::SwcaBackdrop::StartHostSwcaTintAnimation(
            hwnd,
            tintAbgr,
            effectType,
            durationMs);
        ::SetLastError(ERROR_SUCCESS);
        return started ? TRUE : FALSE;
    }

    __declspec(dllexport) void WINAPI GlassSettings_CancelWin10WindowTintAnimationV1(
        HWND hwnd,
        BOOL clearCache) noexcept
    {
        const auto build = Shared::SystemHelper::g_buildNumber;
        if (build < 17763 || build >= 22000)
            return;
        if (!ValidateWindowOwner(hwnd))
            return;

        Shared::SwcaBackdrop::CancelSwcaTintAnimation(hwnd);
        if (clearCache != FALSE)
            Shared::SwcaBackdrop::ClearWin10AccentBlurRectCache(hwnd);
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_HandleWin10BackdropMessageV1(
        HWND hwnd,
        UINT msg,
        WPARAM wParam) noexcept
    {
        const auto build = Shared::SystemHelper::g_buildNumber;
        if (build < 17763 || build >= 22000)
            return FALSE;
        if (!ValidateWindowOwner(hwnd))
            return FALSE;

        if ((msg == WM_WINDOWPOSCHANGED || msg == WM_SIZE)
            && Shared::SwcaBackdrop::IsWin10AcrylicKickActive(hwnd))
        {
            Shared::SwcaBackdrop::NotifyWin10AcrylicKickSuppressed();
            return TRUE;
        }

        if (msg == WM_TIMER && wParam == Shared::SwcaBackdrop::kSwcaTintTimerId)
        {
            if (!Shared::SwcaBackdrop::TickSwcaTintAnimation(hwnd))
                (void)::KillTimer(hwnd, Shared::SwcaBackdrop::kSwcaTintTimerId);
            return TRUE;
        }

        if (msg == WM_NCDESTROY)
        {
            Shared::SwcaBackdrop::CancelSwcaTintAnimation(hwnd);
            Shared::SwcaBackdrop::ClearWin10AccentBlurRectCache(hwnd);
            return FALSE;
        }

        return FALSE;
    }
}
