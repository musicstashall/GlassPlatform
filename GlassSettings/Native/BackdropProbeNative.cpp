#include <Windows.h>
#include <dwmapi.h>
#include <Helpers/SwcaBackdrop.h>
#include <Helpers/SystemHelper.h>

#include <cstddef>

#pragma comment(lib, "dwmapi.lib")
#pragma comment(lib, "advapi32.lib")

// Бэкдроп окна GlassSettings: зонд состояния (Debug) и Win10-путь акрила.
// План: GlassSettings/docs/win10-glasssettings-backdrop-plan.md.
//
// Зонд (Э0) одной строкой отвечает, ПОЧЕМУ окно без материала: отказ контроллера,
// accent policy чужого владельца, политика ОС (прозрачность, Battery Saver, RDP) или
// состояние Fallback. Зонд только читает состояние.
//
// Win10-путь (Э1-AC2): на сборках < 22000 WinAppSDK 2.1.3 не включает host backdrop на HWND —
// окно после Activate остаётся с `accent=nopolicy` и акрила нет. Поэтому accent policy ставит
// сама GlassSettings тем же кодом платформы (Shared::SwcaBackdrop — обрезка 0x200, 1px-толчок
// на 18363, dedup по тинту/состоянию), но с СОБСТВЕННЫМ материалом окна GS: ET и тинт приходят
// из C# (Win10BackdropProfile), а не из Root\Active|Inactive. Иначе окно настроек красится
// политикой обоев: слабый тинт (kDefaultLightGradientArgb 0x9EDDDDDD) и ET чужого окна, из-за
// чего и «слабое размытие», и отсутствие реакции на смену WindowBackdrop.
// WinUI-контроллер на Win10 не создаётся (материал он не рисует, а в Fallback заливает окно).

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

    /// Win10 (< 22000): поставить окну GS материал по профилю окна (ET 3/4 + тинт ABGR).
    /// Вызывать на UI-потоке окна: 1px-толчок внутри Shared::SwcaBackdrop требует поток-владелец.
    /// true — accent policy выставлена, false — не Win10/окно не подошло.
    __declspec(dllexport) BOOL WINAPI GlassSettings_ApplyWin10WindowBackdrop(
        HWND hwnd, BOOL darkMode, int effectType, unsigned long tintAbgr) noexcept
    {
        if (!hwnd || !::IsWindow(hwnd))
            return FALSE;
        if (Shared::SystemHelper::g_buildNumber >= 22000)
            return FALSE;

        // Профиль окна GS — только материалы Win10: 3 (blur), 4 (классический акрил),
        // 5 (современный акрил; на Win10 SwcaBackdrop снимает MODERN_ACRYLIC_RECIPE).
        // Остальное (Win11 Mica, None) свелось бы к другому эффекту или к пустому окну.
        if (effectType != 3 && effectType != 4 && effectType != 5)
            return FALSE;

        try
        {
            const bool dark = darkMode != FALSE;
            Shared::SwcaBackdrop::SetImmersiveDarkMode(hwnd, dark ? TRUE : FALSE);
            Shared::SwcaBackdrop::SetWindowBackdrop(
                hwnd,
                /*dropShadow=*/FALSE,
                static_cast<DWORD>(tintAbgr),
                effectType);
        }
        catch (...)
        {
            return FALSE;
        }

        // Единственная проверка, которая не зависит от GetWindowCompositionAttribute
        // (на 18363 он отвечает ERROR_INVALID_PARAMETER даже когда accent уже стоит):
        // SwcaBackdrop помечает окно property при переходе в Win10-акрил.
        // Для ET3 (блюр) маркера нет — возвращаем TRUE по факту вызова.
        if (effectType == 4 || effectType == 5)
            return Shared::SwcaBackdrop::IsWin10AcrylicPrimed(hwnd) ? TRUE : FALSE;

        return TRUE;
    }

    /// Win10: «эталонное» применение акрила БЕЗ обвязки платформы (без blur-rect 0x200,
    /// без 1px-толчка, без анимации и dedup) — только SetWindowCompositionAttribute.
    /// <para>
    /// Нужно для одного вопроса: рисует ли DWM материал на этом окне вообще. Если с эталоном
    /// акрил виден, а с обычным путём нет — виновата обвязка (blur-rect/толчок), а не ОС;
    /// если не виден и с эталоном — материал не композитится (RDP/GPU/политика), и крутить
    /// альфу и слои бессмысленно.
    /// </para>
    __declspec(dllexport) BOOL WINAPI GlassSettings_ApplyWin10RawAccent(
        HWND hwnd, int accentState, unsigned long tintAbgr) noexcept
    {
        if (!hwnd || !::IsWindow(hwnd))
            return FALSE;
        if (Shared::SystemHelper::g_buildNumber >= 22000)
            return FALSE;

        using FnSWCA = BOOL(WINAPI*)(HWND, WINDOWCOMPOSITIONATTRIBUTEDATA_PROBE*);
        HMODULE user32 = ::GetModuleHandleW(L"user32.dll");
        auto swca = user32
            ? reinterpret_cast<FnSWCA>(::GetProcAddress(user32, "SetWindowCompositionAttribute"))
            : nullptr;
        if (!swca)
            return FALSE;

        if (((tintAbgr >> 24) & 0xFFu) == 0u)
            tintAbgr |= 0x01000000u; // CAccentAcrylicBlurBehind с alpha==0 полностью прозрачен

        ACCENT_POLICY_PROBE accent{};
        accent.AccentState = static_cast<DWORD>(accentState);
        accent.AccentFlags = 0;
        accent.GradientColor = tintAbgr;
        WINDOWCOMPOSITIONATTRIBUTEDATA_PROBE data{};
        data.Attribute = kAttrAccentPolicy;
        data.Data = &accent;
        data.SizeOfData = sizeof(accent);
        return swca(hwnd, &data) ? TRUE : FALSE;
    }

    /// Win10 (< 22000): снять SWCA-акрил окна (перед передачей окна WinUI-контроллеру или
    /// при выключении материала): ACCENT_DISABLED + сброс области обрезки accent.
    __declspec(dllexport) void WINAPI GlassSettings_ClearWin10WindowBackdrop(HWND hwnd) noexcept
    {
        if (!hwnd || !::IsWindow(hwnd))
            return;
        if (Shared::SystemHelper::g_buildNumber >= 22000)
            return;

        try
        {
            Shared::SwcaBackdrop::SetWindowBackdrop(hwnd, FALSE, 0, 0);
            Shared::SwcaBackdrop::SyncWin10AccentBlurRect(hwnd, /*reset=*/true);
        }
        catch (...)
        {
        }
    }
}
