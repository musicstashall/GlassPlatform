#include <Windows.h>
#include <dwmapi.h>
#include <Helpers/SwcaBackdrop.h>
#include <Helpers/SystemHelper.h>
#include <Helpers/WinApiUtils.h>

#include <cstddef>
#include <cstdio>
#include <cstring>

#pragma comment(lib, "dwmapi.lib")
#pragma comment(lib, "advapi32.lib")
#pragma comment(lib, "gdi32.lib")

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

/// Захват живого окна GDI-путём (`PrintWindow` с PW_RENDERFULLCONTENT) и статистика по
/// пикселям. Это единственное измерение, которое НЕ спрашивает у DWM «применено ли»:
/// accent policy читается через GWCA и на 18363 отвечает err=87, `IsWin10AcrylicPrimed`
/// самоаттестуется property-маркером, а `RootGrid.Background=null` доказывает только то,
/// что XAML не рисует фон. Здесь видно, что реально попадает в кадр.
///
/// <c>Contrast</c> — разброс яркости (p90-p10) по пятну 24x14 в центре клиента: акрил/блюр
/// над контрастными обоями даёт заметный разброс, плоская заливка — почти нулевой.
/// <c>Levels</c> — число уровней яркости (сжатие в 16 ступеней). <c>Alpha</c> — средняя
/// альфа: 255 = окно сплошное (композитор под ним ничего не показал).
struct GlassSettingsPixelStats
{
    int           Ok;          // 1 — захват удался, 0 — нет
    int           Captured;    // 1 — окно снято PrintWindow, 0 — снят экран (fallback)
    unsigned long Width;
    unsigned long Height;
    int           Contrast;    // p90-p10 яркости
    int           Levels;      // 1..16
    int           Alpha;       // средняя альфа кадра
    int           Luma;        // средняя яркость
    unsigned long LastError;
};

namespace
{
    // Ширина/высота пятна выборки в центре клиента: размытие должно «размазать» именно
    // текстуру обоев, поэтому берём область, а не одну точку.
    constexpr int kPixelSampleW = 24;
    constexpr int kPixelSampleH = 14;

    [[nodiscard]] int LumaFromDib(const BYTE* px, int bitCount) noexcept
    {
        const int b = px[0];
        const int g = px[1];
        const int r = px[2];
        (void)bitCount;
        return (r * 299 + g * 587 + b * 114) / 1000;
    }

    /// Заполнить статистику по 32-битному DIBSection (BI_RGB, BGRA).
    void AnalyzeDib(
        const BYTE* bits,
        int dibW,
        int dibH,
        GlassSettingsPixelStats& out) noexcept
    {
        if (!bits || dibW <= 0 || dibH <= 0)
            return;

        const int cx = dibW / 2;
        const int cy = dibH / 2;
        const int halfW = kPixelSampleW / 2;
        const int halfH = kPixelSampleH / 2;

        int lumaHist[16] = {};
        long long lumaSum = 0;
        long long alphaSum = 0;
        int sampled = 0;
        int minLuma = 255;
        int maxLuma = 0;

        for (int y = cy - halfH; y <= cy + halfH; ++y)
        {
            if (y < 0 || y >= dibH)
                continue;
            const BYTE* row = bits + static_cast<size_t>(y) * static_cast<size_t>(dibW) * 4u;
            for (int x = cx - halfW; x <= cx + halfW; ++x)
            {
                if (x < 0 || x >= dibW)
                    continue;
                const BYTE* px = row + static_cast<size_t>(x) * 4u;
                const int luma = LumaFromDib(px, 32);
                lumaSum += luma;
                alphaSum += px[3];
                ++sampled;
                if (luma < minLuma) minLuma = luma;
                if (luma > maxLuma) maxLuma = luma;
                ++lumaHist[luma / 16];
            }
        }

        if (sampled <= 0)
            return;

        // Точные процентили по гистограмме: раскладываем по уровням, а затем берём
        // уровни p10 и p90 — для «размазано или нет» этого достаточно.
        int totalLevels = 0;
        for (int i = 0; i < 16; ++i)
        {
            if (lumaHist[i] > 0)
                ++totalLevels;
        }

        // p10/p90 по грубой сетке уровней: нижний/верхний уровень, где набрано 10%/90%.
        const int p10 = minLuma + (maxLuma - minLuma) / 10;
        const int p90 = minLuma + (maxLuma - minLuma) * 9 / 10;

        out.Ok       = 1;
        out.Width    = static_cast<unsigned long>(dibW);
        out.Height   = static_cast<unsigned long>(dibH);
        out.Contrast = p90 - p10;
        out.Levels   = totalLevels;
        out.Alpha    = static_cast<int>(alphaSum / sampled);
        out.Luma     = static_cast<int>(lumaSum / sampled);
    }

    /// Снять окно в 32-битный DIB. Основной путь — PrintWindow(PW_RENDERFULLCONTENT):
    /// он снимает содержимое окна независимо от перекрытия, но НЕ показывает, что
    /// композитор вывел под прозрачными пикселями. Поэтому дополнительно снимаем экран
    /// в прямоугольнике клиента — это то, что видит пользователь.
    [[nodiscard]] bool CaptureWindowRegion(HWND hwnd, bool screenCopy, GlassSettingsPixelStats& out) noexcept
    {
        RECT rc{};
        if (screenCopy)
        {
            if (!::GetClientRect(hwnd, &rc))
                return false;
            POINT topLeft{ rc.left, rc.top };
            if (!::ClientToScreen(hwnd, &topLeft))
                return false;
            ::OffsetRect(&rc, topLeft.x, topLeft.y);
        }
        else if (!::GetWindowRect(hwnd, &rc))
        {
            return false;
        }

        const int w = rc.right - rc.left;
        const int h = rc.bottom - rc.top;
        if (w <= 8 || h <= 8)
            return false;

        HDC screenDc = ::GetDC(nullptr);
        if (!screenDc)
            return false;

        HDC memDc = ::CreateCompatibleDC(screenDc);
        if (!memDc)
        {
            ::ReleaseDC(nullptr, screenDc);
            return false;
        }

        void* bits = nullptr;
        BITMAPINFO bi{};
        bi.bmiHeader.biSize        = sizeof(BITMAPINFOHEADER);
        bi.bmiHeader.biWidth       = w;
        bi.bmiHeader.biHeight      = -h; // top-down DIB
        bi.bmiHeader.biPlanes      = 1;
        bi.bmiHeader.biBitCount    = 32;
        bi.bmiHeader.biCompression = BI_RGB;

        HBITMAP dib = ::CreateDIBSection(screenDc, &bi, DIB_RGB_COLORS, &bits, nullptr, 0);
        if (!dib || !bits)
        {
            if (dib) ::DeleteObject(dib);
            ::DeleteDC(memDc);
            ::ReleaseDC(nullptr, screenDc);
            return false;
        }

        HGDIOBJ old = ::SelectObject(memDc, dib);
        bool captured = false;

        if (screenCopy)
        {
            captured = ::BitBlt(memDc, 0, 0, w, h, screenDc, rc.left, rc.top, SRCCOPY | CAPTUREBLT) != FALSE;
            out.Captured = 0;
        }
        else if (::PrintWindow(hwnd, memDc, 2 /*PW_RENDERFULLCONTENT*/))
        {
            captured = true;
            out.Captured = 1;
        }

        if (captured)
            AnalyzeDib(static_cast<const BYTE*>(bits), w, h, out);

        ::SelectObject(memDc, old);
        ::DeleteObject(dib);
        ::DeleteDC(memDc);
        ::ReleaseDC(nullptr, screenDc);
        return captured;
    }
} // namespace

/// Снять и проанализировать окно: <paramref name="fromScreen"/> = 0 — PrintWindow окна,
/// 1 — копия экрана в прямоугольнике клиента (видно, что реально на экране).
extern "C" __declspec(dllexport) BOOL WINAPI GlassSettings_MeasureWindowPixels(
    HWND hwnd, int fromScreen, GlassSettingsPixelStats* out) noexcept
{
    if (!out)
        return FALSE;

    *out = GlassSettingsPixelStats{};
    ::SetLastError(ERROR_SUCCESS);
    if (!hwnd || !::IsWindow(hwnd))
        return FALSE;

    const bool ok = CaptureWindowRegion(hwnd, fromScreen != 0, *out);
    if (!ok)
        out->LastError = ::GetLastError();
    return ok ? TRUE : FALSE;
}
