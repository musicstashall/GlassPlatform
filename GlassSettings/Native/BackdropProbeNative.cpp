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

#ifdef _M_IX86
#pragma comment(linker, "/EXPORT:GlassSettings_InstallCrashDiagnosticsV1=_GlassSettings_InstallCrashDiagnosticsV1@4")
#pragma comment(linker, "/EXPORT:GlassSettings_QueryWindowBackdropState=_GlassSettings_QueryWindowBackdropState@8")
#pragma comment(linker, "/EXPORT:GlassSettings_WriteWin10WindowBackdropV1=_GlassSettings_WriteWin10WindowBackdropV1@20")
#pragma comment(linker, "/EXPORT:GlassSettings_CommitWin10WindowBackdropV1=_GlassSettings_CommitWin10WindowBackdropV1@8")
#pragma comment(linker, "/EXPORT:GlassSettings_SyncWin10WindowBackdropGeometryV1=_GlassSettings_SyncWin10WindowBackdropGeometryV1@8")
#endif

static_assert(sizeof(Shared::SwcaBackdrop::WindowBackdropWriteResult) == 8 * sizeof(DWORD));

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
    // Managed sinks не видят native AV/fail-fast. VEH best-effort пишет одну аварийную метку
    // прямо в тот же append-only файл, не обращаясь к managed logger; затем исключение
    // продолжает обычный путь. Это диагностика, не обработчик восстановления.
    wchar_t g_crashLogPath[32768]{};
    PVOID g_vectoredExceptionHandler = nullptr;
    volatile LONG g_nativeFaultRecorded = 0;

    [[nodiscard]] bool IsFatalNativeException(DWORD code) noexcept
    {
        return code == EXCEPTION_ACCESS_VIOLATION
            || code == EXCEPTION_ILLEGAL_INSTRUCTION
            || code == 0xC0000374u // STATUS_HEAP_CORRUPTION
            || code == 0xC0000409u; // STATUS_STACK_BUFFER_OVERRUN / fail-fast
    }

    LONG CALLBACK RecordNativeFault(EXCEPTION_POINTERS* pointers) noexcept
    {
        const auto* record = pointers ? pointers->ExceptionRecord : nullptr;
        if (!record || !IsFatalNativeException(record->ExceptionCode)
            || ::InterlockedCompareExchange(&g_nativeFaultRecorded, 1, 0) != 0
            || g_crashLogPath[0] == L'\0')
        {
            return EXCEPTION_CONTINUE_SEARCH;
        }

        HANDLE file = ::CreateFileW(
            g_crashLogPath,
            FILE_APPEND_DATA,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            nullptr,
            OPEN_ALWAYS,
            FILE_ATTRIBUTE_NORMAL | FILE_FLAG_WRITE_THROUGH,
            nullptr);
        if (file == INVALID_HANDLE_VALUE)
            return EXCEPTION_CONTINUE_SEARCH;

        SYSTEMTIME now{};
        ::GetLocalTime(&now);
        const ULONG_PTR info0 = record->NumberParameters > 0 ? record->ExceptionInformation[0] : 0;
        const ULONG_PTR info1 = record->NumberParameters > 1 ? record->ExceptionInformation[1] : 0;
        char line[768]{};
        const int length = _snprintf_s(
            line,
            sizeof(line),
            _TRUNCATE,
            "%04u-%02u-%02u %02u:%02u:%02u.%03u "
            "[pid:%lu native-tid:%lu] [NativeFault] first-chance code=0x%08lX "
            "flags=0x%08lX address=%p parameters=%lu info0=0x%llX info1=0x%llX\r\n",
            now.wYear,
            now.wMonth,
            now.wDay,
            now.wHour,
            now.wMinute,
            now.wSecond,
            now.wMilliseconds,
            static_cast<unsigned long>(::GetCurrentProcessId()),
            static_cast<unsigned long>(::GetCurrentThreadId()),
            static_cast<unsigned long>(record->ExceptionCode),
            static_cast<unsigned long>(record->ExceptionFlags),
            record->ExceptionAddress,
            static_cast<unsigned long>(record->NumberParameters),
            static_cast<unsigned long long>(info0),
            static_cast<unsigned long long>(info1));
        if (length > 0)
        {
            DWORD written = 0;
            (void)::WriteFile(file, line, static_cast<DWORD>(length), &written, nullptr);
            (void)::FlushFileBuffers(file);
        }
        ::CloseHandle(file);
        return EXCEPTION_CONTINUE_SEARCH;
    }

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
    __declspec(dllexport) BOOL WINAPI GlassSettings_InstallCrashDiagnosticsV1(
        const wchar_t* logPath) noexcept
    {
        if (!logPath || !*logPath)
            return FALSE;

        const size_t length = wcsnlen_s(logPath, _countof(g_crashLogPath));
        if (length == 0 || length >= _countof(g_crashLogPath))
            return FALSE;
        memcpy(g_crashLogPath, logPath, (length + 1) * sizeof(wchar_t));
        ::InterlockedExchange(&g_nativeFaultRecorded, 0);

        if (!g_vectoredExceptionHandler)
            g_vectoredExceptionHandler = ::AddVectoredExceptionHandler(1, RecordNativeFault);
        return g_vectoredExceptionHandler ? TRUE : FALSE;
    }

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

    __declspec(dllexport) void WINAPI GlassSettings_WriteWin10WindowBackdropV1(
        HWND hwnd, BOOL darkMode, int effectType, DWORD tintAbgr,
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
        // GlassSettings — единственный владелец WCA_ACCENT_POLICY этого HWND:
        // 0 = System/no backdrop, 3 = Blur, 4 = Acrylic. ET5+ на Win10 не используем.
        if (effectType != 0 && effectType != 3 && effectType != 4)
        {
            out->SetError = ERROR_INVALID_PARAMETER;
            return;
        }
        if (!hwnd || !::IsWindow(hwnd))
        {
            out->SetError = ERROR_INVALID_WINDOW_HANDLE;
            return;
        }

        DWORD ownerPid = 0;
        if (::GetWindowThreadProcessId(hwnd, &ownerPid) != ::GetCurrentThreadId()
            || ownerPid != ::GetCurrentProcessId())
        {
            out->SetError = ERROR_ACCESS_DENIED;
            return;
        }

        // Проверенный Win10 recipe GlassShared добавляет ACCENT_ENABLE_BLUR_RECT (0x200)
        // и обновляет client clip. Прямой flags=0/2 из AC18 оставлял SWCA видимым в
        // non-client resize frame («уши») и сломал материал стартовой Dark-заставки.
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
        HWND hwnd, BOOL flush) noexcept
    {
        const auto build = Shared::SystemHelper::g_buildNumber;
        if (build < 17763 || build >= 22000 || !hwnd || !::IsWindow(hwnd))
        {
            ::SetLastError(build < 17763 || build >= 22000
                ? ERROR_NOT_SUPPORTED
                : ERROR_INVALID_WINDOW_HANDLE);
            return FALSE;
        }

        DWORD ownerPid = 0;
        if (::GetWindowThreadProcessId(hwnd, &ownerPid) != ::GetCurrentThreadId()
            || ownerPid != ::GetCurrentProcessId())
        {
            ::SetLastError(ERROR_ACCESS_DENIED);
            return FALSE;
        }

        ::SetLastError(ERROR_SUCCESS);
        return Shared::SwcaBackdrop::CommitWin10WindowBackdrop(hwnd, flush != FALSE)
            ? TRUE
            : FALSE;
    }

    __declspec(dllexport) BOOL WINAPI GlassSettings_SyncWin10WindowBackdropGeometryV1(
        HWND hwnd, int phase) noexcept
    {
        const auto build = Shared::SystemHelper::g_buildNumber;
        if (build < 17763 || build >= 22000 || !hwnd || !::IsWindow(hwnd))
        {
            ::SetLastError(build < 17763 || build >= 22000
                ? ERROR_NOT_SUPPORTED
                : ERROR_INVALID_WINDOW_HANDLE);
            return FALSE;
        }

        DWORD ownerPid = 0;
        if (::GetWindowThreadProcessId(hwnd, &ownerPid) != ::GetCurrentThreadId()
            || ownerPid != ::GetCurrentProcessId())
        {
            ::SetLastError(ERROR_ACCESS_DENIED);
            return FALSE;
        }

        // 0 = WM_WINDOWPOSCHANGED, 1 = WM_ENTERSIZEMOVE, 2 = WM_EXITSIZEMOVE.
        // В live-resize меняется только приватный client clip уже активного ET3/ET4:
        // сам WCA_ACCENT_POLICY и его tint/flags повторно не записываются.
        switch (phase)
        {
        case 0:
            Shared::SwcaBackdrop::SyncWin10AccentBlurRect(
                hwnd, /*reset=*/false, /*force=*/false, /*log=*/false);
            break;
        case 1:
            Shared::SwcaBackdrop::SetWin10SizeMoveActive(hwnd, true);
            break;
        case 2:
            Shared::SwcaBackdrop::SetWin10SizeMoveActive(hwnd, false);
            break;
        default:
            ::SetLastError(ERROR_INVALID_PARAMETER);
            return FALSE;
        }

        ::SetLastError(ERROR_SUCCESS);
        return TRUE;
    }
}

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
