#include <Windows.h>
#include <dwmapi.h>

#include <cstddef>

#pragma comment(lib, "dwmapi.lib")
#pragma comment(lib, "advapi32.lib")

// Зонд состояния бэкдропа окна GlassSettings (Debug-диагностика, план
// GlassSettings/docs/win10-glasssettings-backdrop-plan.md, Э0).
//
// Задача — одной строкой ответить, ПОЧЕМУ окно без материала: отказ контроллера,
// accent policy чужого владельца (WinUI/FrameworkUdk), политика ОС (прозрачность,
// Battery Saver, RDP) или окно в состоянии Fallback. Здесь только чтение состояния,
// никаких изменений accent policy: применяет материал исключительно WinAppSDK.

extern "C"
{
    struct GlassSettingsBackdropProbe
    {
        unsigned long BuildNumber;
        int           HasAccentPolicy;
        unsigned long AccentState;
        unsigned long AccentFlags;
        unsigned long GradientAbgr;
        int           NoRedirectionBitmap;
        unsigned long Style;
        unsigned long ExStyle;
        int           DwmCloaked;
        int           HighContrast;
        int           TransparencyEnabled;
        int           RemoteSession;
        int           OnAcPower;
        int           BatterySaver;
        int           WindowVisible;
        int           ForegroundWindow;
        unsigned long LastError;   // GetLastError после неудачного GWCA
    };
}

namespace
{
    struct OSVERSIONINFOW_PROBE
    {
        DWORD dwOSVersionInfoSize;
        DWORD dwMajorVersion;
        DWORD dwMinorVersion;
        DWORD dwBuildNumber;
        DWORD dwPlatformId;
        wchar_t szCSDVersion[128];
    };

    using FnRtlGetVersion = LONG(WINAPI*)(OSVERSIONINFOW_PROBE*);

    struct ACCENT_POLICY_PROBE
    {
        DWORD AccentState;
        DWORD AccentFlags;
        DWORD GradientColor;
        DWORD AnimationId;
    };

    struct WINDOWCOMPOSITIONATTRIBUTEDATA_PROBE
    {
        DWORD  Attribute;
        PVOID  Data;
        SIZE_T SizeOfData;
    };

    // GetWindowCompositionAttribute возвращает состояние, поэтому подпись — Get*,
    // хотя signature layout тот же, что у Set*.
    using FnGetWindowCompositionAttribute =
        BOOL(WINAPI*)(HWND, WINDOWCOMPOSITIONATTRIBUTEDATA_PROBE*);

    constexpr DWORD kAttrAccentPolicy = 19;

    [[nodiscard]] DWORD ReadBuildNumber() noexcept
    {
        // RtlGetVersion вместо VerifyVersionInfo: не зависит от manifest и не врёт под
        // compatibility shims. Собственный layout вместо winternl.h/PRTL_OSVERSIONINFOW,
        // чтобы файл собирался без дополнительных включений.
        if (HMODULE ntdll = ::GetModuleHandleW(L"ntdll.dll"))
        {
            if (auto fn = reinterpret_cast<FnRtlGetVersion>(
                    ::GetProcAddress(ntdll, "RtlGetVersion")))
            {
                OSVERSIONINFOW_PROBE info{};
                info.dwOSVersionInfoSize = sizeof(info);
                if (fn(&info) == 0)
                    return info.dwBuildNumber;
            }
        }
        return 0;
    }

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
        DWORD type  = REG_DWORD;
        DWORD bytes = sizeof(value);
        const LSTATUS status =
            ::RegQueryValueExW(key, L"EnableTransparency", nullptr, &type,
                               reinterpret_cast<LPBYTE>(&value), &bytes);
        ::RegCloseKey(key);

        if (status != ERROR_SUCCESS || type != REG_DWORD || bytes != sizeof(value))
            return -1;
        return value != 0 ? 1 : 0;
    }
}

extern "C"
{
    __declspec(dllexport) BOOL WINAPI GlassSettings_QueryWindowBackdropState(
        HWND hwnd,
        GlassSettingsBackdropProbe* out) noexcept
    {
        if (!out)
            return FALSE;

        *out = GlassSettingsBackdropProbe{};
        out->BuildNumber = ReadBuildNumber();
        out->HighContrast = -1;
        out->TransparencyEnabled = -1;
        out->RemoteSession = ::GetSystemMetrics(SM_REMOTESESSION) != 0 ? 1 : 0;
        out->OnAcPower = -1;
        out->BatterySaver = -1;

        SYSTEM_POWER_STATUS power{};
        if (::GetSystemPowerStatus(&power))
        {
            // ACLineStatus: 0 — батарея, 1 — сеть, 255 — неизвестно.
            if (power.ACLineStatus == 0 || power.ACLineStatus == 1)
                out->OnAcPower = power.ACLineStatus;
            // SystemStatusFlag == 1 — включён «Экономия заряда».
            out->BatterySaver = power.SystemStatusFlag != 0 ? 1 : 0;
        }

        HIGHCONTRASTW highContrast{};
        highContrast.cbSize = sizeof(highContrast);
        if (::SystemParametersInfoW(SPI_GETHIGHCONTRAST, sizeof(highContrast), &highContrast, 0))
            out->HighContrast = (highContrast.dwFlags & HCF_HIGHCONTRASTON) != 0 ? 1 : 0;

        out->TransparencyEnabled = ReadTransparencyEnabled();

        if (!hwnd || !::IsWindow(hwnd))
            return TRUE;

        out->WindowVisible = ::IsWindowVisible(hwnd) ? 1 : 0;
        out->ForegroundWindow = (::GetForegroundWindow() == hwnd) ? 1 : 0;
        out->Style = static_cast<unsigned long>(::GetWindowLongPtrW(hwnd, GWL_STYLE));
        out->ExStyle = static_cast<unsigned long>(::GetWindowLongPtrW(hwnd, GWL_EXSTYLE));
        out->NoRedirectionBitmap = (out->ExStyle & WS_EX_NOREDIRECTIONBITMAP) != 0 ? 1 : 0;

        DWORD cloaked = 0;
        if (SUCCEEDED(::DwmGetWindowAttribute(hwnd, 14 /*DWMWA_CLOAKED*/, &cloaked, sizeof(cloaked))))
            out->DwmCloaked = static_cast<int>(cloaked);
        else
            out->DwmCloaked = -1;

        HMODULE user32 = ::GetModuleHandleW(L"user32.dll");
        auto gwca = user32
            ? reinterpret_cast<FnGetWindowCompositionAttribute>(
                  ::GetProcAddress(user32, "GetWindowCompositionAttribute"))
            : nullptr;
        if (!gwca)
        {
            out->LastError = ERROR_PROC_NOT_FOUND;
            return TRUE;
        }

        ACCENT_POLICY_PROBE accent{};
        WINDOWCOMPOSITIONATTRIBUTEDATA_PROBE query{};
        query.Attribute = kAttrAccentPolicy;
        query.Data = &accent;
        query.SizeOfData = sizeof(accent);
        ::SetLastError(ERROR_SUCCESS);
        if (gwca(hwnd, &query))
        {
            out->HasAccentPolicy = 1;
            out->AccentState = accent.AccentState;
            out->AccentFlags = accent.AccentFlags;
            out->GradientAbgr = accent.GradientColor;
        }
        else
        {
            out->HasAccentPolicy = 0;
            out->LastError = ::GetLastError();
        }

        return TRUE;
    }
}
