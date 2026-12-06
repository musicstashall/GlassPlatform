// GlassCore/src/Subsystems/RootEvents.cpp
//
// Root-эффекты (InjectionMode::Full):
//   OnRootDwmBackdropApply        — DWM backdrop: один раз из WndCompat Attach (Root_Attach / ExplorerRoot::Attach).
//   OnRootSwcaBackdrop* / ApplyRootSwcaBackdrop — SWCA для обычных root: Attach, WM_SHOWWINDOW, WM_NCACTIVATE, WM_DWMCOLORIZATIONCHANGED;
//   Win11 shell-проводник (CabinetWClass/ExploreWClass) + SWCA: IAT DwmSetWindowAttribute блокирует SYSTEMBACKDROP_TYPE;
//   ApplyRootSwcaBackdrop — единая SWCA-ветка (DWMSBT_NONE только для EffectType=1 «По умолчанию»).
//   OnRootDwmColorizationChanged  — WM_DWMCOLORIZATIONCHANGED: OpenGlass sync + переприменение RootBackdropMode
//   (Off → OnRootDetach, DWM → OnRootDwmBackdropApply, SWCA → ApplyRootSwcaBackdrop) без reload GlassCompat.
//   Shell_TrayWnd / Shell_SecondaryTrayWnd — всегда SWCA из Tray\; RootBackdropMode на трей не распространяется.
//   OnRootDetach                  — cleanup (Root_DetachAll).

#include "CorePch.h"
#include <dwmapi.h>

#pragma comment(lib, "dwmapi.lib")
#include <WinApiUtils.h>
#include <Subsystems/Settings.h>
#include <Subsystems/EffectHelper.h>
#include <Helpers/DwmGlassOpacity.h>
#include <Helpers/RegHelper.h>
#include <OpenGlassDwmPolicy.h>
#include <Subsystems/Settings.h>
#include <SystemHelper.h>
#include <InjectionMode.h>
#include <DebugLog.h>
#include <RootBackdropPolicy.h>
#include <RootPolicyQuery.h>
#include <RootSwcaRegistryQuery.h>
#include <Helpers/BorderDisplayHelper.h>
#include <Helpers/SwcaBackdrop.h>
#include <Helpers/ThemeHelper.h>
#include <ProcessBlockList.h>
#include <GlassBackdropMark.h>
#include <GlassMessages.h>
#include <Hooks/ExplorerFrame.h>
#include <Hooks/ScrollBarTheme.h>
#include <Hooks/Tab.h>
#include <Hooks/TaskbarHooks.h>
#include <Subsystems/RootSwcaGradient.h>
#include <Subsystems/ThemePaintRegistry.h>
#include <Subsystems/TextGlowClientRegistry.h>
#include <Module/ModuleHandler.h>

#include <atomic>
#include <mutex>
#include <unordered_map>

namespace
{
    constexpr wchar_t kDwmKeyPath[] = L"Software\\Microsoft\\Windows\\DWM";
    // Win10 (<22000): маркер того, что платформа включала DwmEnableBlurBehindWindow(TRUE)
    // (DWM-режим), чтобы при переходе DWM → SWCA гарантированно снять blur-behind даже при
    // wasAlreadyApplied == true.
    constexpr wchar_t kWin10DwmBlurAppliedProp[] = L"GlassPlatform.Win10DwmBlurApplied";

    // =========================================================================
    // Win10 (<22000) Taskbar 1px border overlay (Shell_TrayWnd / Shell_SecondaryTrayWnd).
    // На Windows 10 отсутствует DWMWA_BORDER_COLOR, а клиентскую область Shell_TrayWnd
    // перекрывают дочерние окна (Start, ReBarWindow32, TrayNotifyWnd).
    // Тонкое owned layered-окно (1px вдоль внутренней кромки панели задач) рисует
    // произвольный ARGB-бордюр поверх любого типа бэкдропа, автоматически следует
    // Z-order владельца (topmost и скрытие за fullscreen) и полностью прозрачно для мыши.
    // =========================================================================
    constexpr wchar_t   kWin10TrayBorderClass[]    = L"GlassWin10TrayBorderOverlay";
    constexpr UINT_PTR  kWin10TrayBorderSubclassId = 0x47544231u; // 'GTB1'

    struct Win10TrayBorderState
    {
        HWND  overlay          = nullptr;
        bool  subclassed       = false;
        bool  colorUseNone     = false;
        bool  colorUseDefault  = true;
        bool  darkMode         = false;
        DWORD borderColorArgb  = 0;
        RECT  lastOverlayRect  {};
        DWORD lastRenderedArgb = 0;
        bool  lastVisible      = false;
    };

    std::mutex g_win10TrayBorderMutex;
    std::unordered_map<HWND, Win10TrayBorderState> g_win10TrayBorders;

    [[nodiscard]] UINT GetWin10TrayBorderDetachMsg() noexcept
    {
        static UINT msg = RegisterWindowMessageW(L"GlassCore.Win10TrayBorder.Detach");
        return msg;
    }

    [[nodiscard]] bool EnsureWin10TrayBorderClass() noexcept
    {
        static std::atomic<bool> s_registered{ false };
        if (s_registered.load(std::memory_order_acquire))
            return true;

        WNDCLASSEXW wc{};
        wc.cbSize        = sizeof(wc);
        wc.lpfnWndProc   = DefWindowProcW; // user32!DefWindowProcW никогда не выгружается с DLL
        wc.hInstance     = GetModuleHandleW(nullptr);
        wc.lpszClassName = kWin10TrayBorderClass;

        if (RegisterClassExW(&wc) || GetLastError() == ERROR_CLASS_ALREADY_EXISTS)
        {
            s_registered.store(true, std::memory_order_release);
            return true;
        }
        return false;
    }

    [[nodiscard]] bool ComputeWin10TrayBorderRect(HWND hTray, RECT& outRect) noexcept
    {
        if (!hTray || !IsWindow(hTray) || !IsWindowVisible(hTray))
            return false;

        BOOL cloaked = FALSE;
        if (SUCCEEDED(DwmGetWindowAttribute(hTray, DWMWA_CLOAKED, &cloaked, sizeof(cloaked))) && cloaked)
            return false;

        RECT tr{};
        if (!GetWindowRect(hTray, &tr))
            return false;

        const LONG tw = tr.right - tr.left;
        const LONG th = tr.bottom - tr.top;
        if (tw <= 0 || th <= 0)
            return false;

        HMONITOR hMon = MonitorFromWindow(hTray, MONITOR_DEFAULTTONEAREST);
        MONITORINFO mi{};
        mi.cbSize = sizeof(mi);
        if (!GetMonitorInfoW(hMon, &mi))
            return false;

        RECT inter{};
        if (!IntersectRect(&inter, &tr, &mi.rcMonitor))
            return false;

        if (tw >= th)
        {
            const LONG trayMidY = tr.top + th / 2;
            const LONG monMidY  = mi.rcMonitor.top + (mi.rcMonitor.bottom - mi.rcMonitor.top) / 2;
            if (trayMidY >= monMidY)
                outRect = { tr.left, tr.top, tr.right, tr.top + 1 };
            else
                outRect = { tr.left, tr.bottom - 1, tr.right, tr.bottom };
        }
        else
        {
            const LONG trayMidX = tr.left + tw / 2;
            const LONG monMidX  = mi.rcMonitor.left + (mi.rcMonitor.right - mi.rcMonitor.left) / 2;
            if (trayMidX >= monMidX)
                outRect = { tr.left, tr.top, tr.left + 1, tr.bottom };
            else
                outRect = { tr.right - 1, tr.top, tr.right, tr.bottom };
        }

        const LONG bw = outRect.right - outRect.left;
        const LONG bh = outRect.bottom - outRect.top;
        return bw > 0 && bh > 0 && bw <= 16384 && bh <= 16384;
    }

    void SyncWin10TrayBorderOverlayOnGuiThread(HWND hTray, bool forceRepaint) noexcept
    {
        if (Shared::SystemHelper::g_buildNumber >= 22000 || !hTray || !IsWindow(hTray))
            return;

        if (GetWindowThreadProcessId(hTray, nullptr) != GetCurrentThreadId())
            return;

        Win10TrayBorderState state{};
        {
            std::lock_guard lock(g_win10TrayBorderMutex);
            auto it = g_win10TrayBorders.find(hTray);
            if (it == g_win10TrayBorders.end())
                return;
            state = it->second;
        }

        auto saveState = [&](const Win10TrayBorderState& updated) noexcept {
            std::lock_guard lock(g_win10TrayBorderMutex);
            auto it = g_win10TrayBorders.find(hTray);
            if (it != g_win10TrayBorders.end())
                it->second = updated;
        };

        auto hideOverlay = [&]() noexcept {
            if (state.overlay && IsWindow(state.overlay))
                ShowWindow(state.overlay, SW_HIDE);
            state.lastVisible = false;
            saveState(state);
        };

        if (state.colorUseNone)
        {
            hideOverlay();
            return;
        }

        const DWORD argb = state.colorUseDefault
            ? Shared::BorderDisplayHelper::ResolveImmersiveStartFlyoutBorderArgb(state.darkMode)
            : state.borderColorArgb;

        const uint32_t a = (argb >> 24) & 0xFFu;
        if (a == 0u)
        {
            hideOverlay();
            return;
        }

        RECT br{};
        if (!ComputeWin10TrayBorderRect(hTray, br))
        {
            hideOverlay();
            return;
        }

        const int bw = static_cast<int>(br.right - br.left);
        const int bh = static_cast<int>(br.bottom - br.top);

        if (!state.overlay || !IsWindow(state.overlay))
        {
            if (!EnsureWin10TrayBorderClass())
                return;

            state.overlay = CreateWindowExW(
                WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW,
                kWin10TrayBorderClass,
                L"",
                WS_POPUP,
                br.left, br.top, bw, bh,
                hTray, // owner = Shell_*TrayWnd: наследует topmost и Z-order при fullscreen
                nullptr,
                GetModuleHandleW(nullptr),
                nullptr);
            if (!state.overlay)
                return;
            saveState(state);
            forceRepaint = true;
        }

        if (!forceRepaint && state.lastVisible
            && EqualRect(&state.lastOverlayRect, &br)
            && state.lastRenderedArgb == argb
            && IsWindowVisible(state.overlay))
        {
            return;
        }

        HDC hdcScreen = GetDC(nullptr);
        if (!hdcScreen)
            return;

        HDC hdcMem = CreateCompatibleDC(hdcScreen);
        if (hdcMem)
        {
            BITMAPINFO bmi{};
            bmi.bmiHeader.biSize        = sizeof(BITMAPINFOHEADER);
            bmi.bmiHeader.biWidth       = bw;
            bmi.bmiHeader.biHeight      = -bh;
            bmi.bmiHeader.biPlanes      = 1;
            bmi.bmiHeader.biBitCount    = 32;
            bmi.bmiHeader.biCompression = BI_RGB;

            void* bits = nullptr;
            HBITMAP hbmp = CreateDIBSection(hdcScreen, &bmi, DIB_RGB_COLORS, &bits, nullptr, 0);
            if (hbmp && bits)
            {
                const uint32_t r = (((argb >> 16) & 0xFFu) * a + 127u) / 255u;
                const uint32_t g = (((argb >> 8)  & 0xFFu) * a + 127u) / 255u;
                const uint32_t b = ((argb         & 0xFFu) * a + 127u) / 255u;
                const uint32_t pmBgra = (a << 24) | (r << 16) | (g << 8) | b;

                auto* px = static_cast<uint32_t*>(bits);
                const size_t count = static_cast<size_t>(bw) * static_cast<size_t>(bh);
                for (size_t i = 0; i < count; ++i)
                    px[i] = pmBgra;

                HGDIOBJ oldBmp = SelectObject(hdcMem, hbmp);
                POINT ptDst{ br.left, br.top };
                POINT ptSrc{ 0, 0 };
                SIZE  sz{ bw, bh };
                BLENDFUNCTION bf{};
                bf.BlendOp             = AC_SRC_OVER;
                bf.SourceConstantAlpha = 255;
                bf.AlphaFormat         = AC_SRC_ALPHA;

                if (UpdateLayeredWindow(
                        state.overlay, hdcScreen, &ptDst, &sz, hdcMem, &ptSrc, 0, &bf, ULW_ALPHA))
                {
                    SetWindowPos(
                        state.overlay,
                        nullptr,
                        0, 0, 0, 0,
                        SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOOWNERZORDER | SWP_NOACTIVATE | SWP_SHOWWINDOW);
                    state.lastOverlayRect  = br;
                    state.lastRenderedArgb = argb;
                    state.lastVisible      = true;
                    saveState(state);

                    DebugLog(
                        DBG_IMPORTANT,
                        L"[GlassCore][Root] Win10 Tray border overlay hwnd=0x%p overlay=0x%p rect=(%ld,%ld,%ld,%ld) argb=0x%08X",
                        hTray,
                        state.overlay,
                        br.left, br.top, br.right, br.bottom,
                        argb);
                }

                SelectObject(hdcMem, oldBmp);
                DeleteObject(hbmp);
            }
            DeleteDC(hdcMem);
        }
        ReleaseDC(nullptr, hdcScreen);
    }

    LRESULT CALLBACK Win10TrayBorderSubclassProc(
        HWND hWnd, UINT uMsg, WPARAM wParam, LPARAM lParam,
        UINT_PTR uIdSubclass, DWORD_PTR /*dwRefData*/) noexcept
    {
        if (uMsg == GetWin10TrayBorderDetachMsg() || uMsg == WM_NCDESTROY)
        {
            HWND overlay = nullptr;
            {
                std::lock_guard lock(g_win10TrayBorderMutex);
                auto it = g_win10TrayBorders.find(hWnd);
                if (it != g_win10TrayBorders.end())
                {
                    overlay = it->second.overlay;
                    g_win10TrayBorders.erase(it);
                }
            }
            if (overlay && IsWindow(overlay))
                DestroyWindow(overlay);
            RemoveWindowSubclass(hWnd, Win10TrayBorderSubclassProc, uIdSubclass);
            if (uMsg != WM_NCDESTROY)
                return 0;
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        const LRESULT res = DefSubclassProc(hWnd, uMsg, wParam, lParam);

        switch (uMsg)
        {
        case WM_WINDOWPOSCHANGED:
        case WM_SIZE:
        case WM_MOVE:
        case WM_SHOWWINDOW:
        case WM_DISPLAYCHANGE:
        case WM_DPICHANGED:
            SyncWin10TrayBorderOverlayOnGuiThread(hWnd, false);
            break;
        default:
            break;
        }

        return res;
    }

    void UpdateWin10TrayBorderOverlay(
        HWND hTray,
        const GlassCore::Settings::BorderContext& border,
        bool darkMode) noexcept
    {
        if (Shared::SystemHelper::g_buildNumber >= 22000 || !hTray || !IsWindow(hTray))
            return;

        if (GetWindowThreadProcessId(hTray, nullptr) != GetCurrentThreadId())
            return;

        bool needSubclass = false;
        {
            std::lock_guard lock(g_win10TrayBorderMutex);
            auto& st = g_win10TrayBorders[hTray];
            st.colorUseNone    = border.colorUseNone;
            st.colorUseDefault = border.colorUseDefault;
            st.darkMode        = darkMode;
            st.borderColorArgb = border.color;
            if (!st.subclassed)
            {
                st.subclassed = true;
                needSubclass  = true;
            }
        }

        if (needSubclass)
        {
            if (!SetWindowSubclass(hTray, Win10TrayBorderSubclassProc, kWin10TrayBorderSubclassId, 0))
            {
                std::lock_guard lock(g_win10TrayBorderMutex);
                auto it = g_win10TrayBorders.find(hTray);
                if (it != g_win10TrayBorders.end())
                    it->second.subclassed = false;
            }
        }

        SyncWin10TrayBorderOverlayOnGuiThread(hTray, false);
    }

    void DestroyWin10TrayBorderOverlay(HWND hTray) noexcept
    {
        if (Shared::SystemHelper::g_buildNumber >= 22000 || !hTray)
            return;

        const bool sameThread = IsWindow(hTray)
            && (GetWindowThreadProcessId(hTray, nullptr) == GetCurrentThreadId());

        if (sameThread)
        {
            HWND overlay = nullptr;
            bool wasSubclassed = false;
            {
                std::lock_guard lock(g_win10TrayBorderMutex);
                auto it = g_win10TrayBorders.find(hTray);
                if (it != g_win10TrayBorders.end())
                {
                    overlay       = it->second.overlay;
                    wasSubclassed = it->second.subclassed;
                    g_win10TrayBorders.erase(it);
                }
            }
            if (overlay && IsWindow(overlay))
                DestroyWindow(overlay);
            if (wasSubclassed)
                RemoveWindowSubclass(hTray, Win10TrayBorderSubclassProc, kWin10TrayBorderSubclassId);
            return;
        }

        if (IsWindow(hTray))
        {
            DWORD_PTR res = 0;
            (void)SendMessageTimeoutW(
                hTray, GetWin10TrayBorderDetachMsg(), 0, 0, SMTO_ABORTIFHUNG, 500, &res);
        }

        // Fallback на случай, если поток трея не ответил на SendMessageTimeoutW.
        HWND overlay = nullptr;
        {
            std::lock_guard lock(g_win10TrayBorderMutex);
            auto it = g_win10TrayBorders.find(hTray);
            if (it != g_win10TrayBorders.end())
            {
                overlay = it->second.overlay;
                g_win10TrayBorders.erase(it);
            }
        }
        if (overlay && IsWindow(overlay))
        {
            ShowWindowAsync(overlay, SW_HIDE);
            PostMessageW(overlay, WM_CLOSE, 0, 0);
        }
    }

    // BWM-совместимые дефолты ARGB (как DropDown)
    constexpr DWORD kLightGradientDefault = 0x9EDDDDDD;
    constexpr DWORD kDarkGradientDefault  = 0x412B2B2B;

    struct SwcaApplySignature
    {
        bool  active                 = false;
        bool  darkMode               = false;
        DWORD effectType             = 0;
        DWORD gradientArgb           = 0;
        DWORD rootBackdropMode           = 0;
        DWORD borderCorner           = 0;
        DWORD borderColor            = 0;
        bool  borderColorUseDefault  = false;
        bool  borderColorUseNone     = false;
    };

    std::mutex g_swcaApplyCacheMutex;
    std::unordered_map<HWND, SwcaApplySignature> g_swcaApplyCache;

    thread_local const wchar_t* g_nextSwcaApplyReason = L"UNSPECIFIED";

    [[nodiscard]] bool SwcaSignaturesEqual(const SwcaApplySignature& a, const SwcaApplySignature& b) noexcept
    {
        return a.active == b.active
            && a.darkMode == b.darkMode
            && a.effectType == b.effectType
            && a.gradientArgb == b.gradientArgb
            && a.rootBackdropMode == b.rootBackdropMode
            && a.borderCorner == b.borderCorner
            && a.borderColor == b.borderColor
            && a.borderColorUseDefault == b.borderColorUseDefault
            && a.borderColorUseNone == b.borderColorUseNone;
    }

    [[nodiscard]] const wchar_t* ConsumeSwcaApplyReason() noexcept
    {
        const wchar_t* r = g_nextSwcaApplyReason ? g_nextSwcaApplyReason : L"UNSPECIFIED";
        g_nextSwcaApplyReason = L"UNSPECIFIED";
        return r;
    }

    [[nodiscard]] bool TryGetDwmDword(const wchar_t* valueName, DWORD& out) noexcept
    {
        DWORD type = 0, data = 0, size = sizeof(data);
        if (RegGetValueW(HKEY_CURRENT_USER, kDwmKeyPath, valueName,
                         RRF_RT_REG_DWORD, &type, &data, &size) == ERROR_SUCCESS)
        { out = data; return true; }
        if (RegGetValueW(HKEY_LOCAL_MACHINE, kDwmKeyPath, valueName,
                         RRF_RT_REG_DWORD, &type, &data, &size) == ERROR_SUCCESS)
        { out = data; return true; }
        return false;
    }

    void TrySetDwmDword(const wchar_t* valueName, DWORD value) noexcept
    {
        HKEY hk = nullptr;
        if (RegCreateKeyExW(HKEY_CURRENT_USER, kDwmKeyPath, 0, nullptr,
                            0, KEY_WRITE, nullptr, &hk, nullptr) == ERROR_SUCCESS)
        {
            RegSetValueExW(hk, valueName, 0, REG_DWORD,
                           reinterpret_cast<const BYTE*>(&value), sizeof(value));
            RegCloseKey(hk);
        }
    }

    [[nodiscard]] std::uint32_t AlphaByteFromPercent(std::uint32_t percent0_100) noexcept
    {
        if (percent0_100 > 100) percent0_100 = 100;
        return (percent0_100 * 255u + 50u) / 100u;
    }

    [[nodiscard]] std::uint32_t PercentFromAlphaByte(std::uint32_t alpha0_255) noexcept
    {
        if (alpha0_255 > 255) alpha0_255 = 255;
        return (alpha0_255 * 100u + 127u) / 255u;
    }

    /// Градиент root SWCA: Root\Active | Root\Inactive (Inactive → Root\ parent), см. RootSwcaRegistryQuery.
    [[nodiscard]] DWORD ReadRootSwcaGradientColor(bool active) noexcept
    {
        const bool darkMode = Shared::ThemeHelper::ResolveEffectiveDarkMode();
        return Shared::RootSwcaRegistryQuery::ReadRootGradientArgb(darkMode, active);
    }

    /// Синхронизация цвета/альфы градиента с параметрами OpenGlass в DWM-ветке реестра.
    /// Если значения изменились, возвращает true (нужна рассылка WM_DWMCOLORIZATIONCHANGED).
    [[nodiscard]] bool SyncOpenGlassFromRootGradients() noexcept
    {
        // Host OpenGlassDwmPolicy владеет DWM composition keys при active OG pipeline (Vista + Win7).
        // В режимах SWCA (2) и Off (0) OpenGlass не используется: перезапись HKCU\...\DWM\ColorizationColor
        // в SWCA-режиме конфликтует с авто-акцентом обоев Windows 10 и вызывает шквал
        // WM_DWMCOLORIZATIONCOLORCHANGED / ImmersiveColorSet / WM_THEMECHANGED.
        if (Shared::OpenGlassDwmPolicy::IsOpenGlassBackdropPipelineActive()
            || Shared::OpenGlassDwmPolicy::IsPolicyColorWriteActive()
            || Shared::RootPolicyQuery::ReadRootBackdropMode() != GlassCore::Settings::kRootBackdropModeDwm)
            return false;

        const DWORD activeArgb   = ReadRootSwcaGradientColor(true);
        const DWORD inactiveArgb = ReadRootSwcaGradientColor(false);

        // ARGB → BGR (OpenGlass ColorizationColor* = 0x00BBGGRR)
        auto argbToBgr = [](DWORD argb) -> DWORD {
            const BYTE r = static_cast<BYTE>((argb >> 16) & 0xFF);
            const BYTE g = static_cast<BYTE>((argb >> 8) & 0xFF);
            const BYTE b = static_cast<BYTE>(argb & 0xFF);
            return RGB(r, g, b);
        };

        const DWORD activeColor   = argbToBgr(activeArgb);
        const DWORD inactiveColor = argbToBgr(inactiveArgb);
        const DWORD activeAlpha   = PercentFromAlphaByte((activeArgb >> 24) & 0xFF);
        const DWORD inactiveAlpha = PercentFromAlphaByte((inactiveArgb >> 24) & 0xFF);

        bool changed = false;
        DWORD cur = 0;

        const bool hasColorOverride = TryGetDwmDword(L"ColorizationColorOverride", cur);
        const wchar_t* const activeColorKey = hasColorOverride
            ? L"ColorizationColorOverride"
            : L"ColorizationColor";

        if (hasColorOverride)
        {
            if (TryGetDwmDword(activeColorKey, cur) && cur != activeColor)
            {
                TrySetDwmDword(activeColorKey, activeColor);
                changed = true;
            }
        }
        else if (!TryGetDwmDword(activeColorKey, cur) || cur != activeColor)
        {
            TrySetDwmDword(activeColorKey, activeColor);
            changed = true;
        }

        if (TryGetDwmDword(L"ColorizationColorInactive", cur) && cur != inactiveColor)
        {
            TrySetDwmDword(L"ColorizationColorInactive", inactiveColor);
            changed = true;
        }

        if (TryGetDwmDword(L"GlassOpacity", cur) && cur != activeAlpha)
        {
            TrySetDwmDword(L"GlassOpacity", activeAlpha);
            changed = true;
        }

        if (TryGetDwmDword(L"GlassOpacityInactive", cur) && cur != inactiveAlpha)
        {
            TrySetDwmDword(L"GlassOpacityInactive", inactiveAlpha);
            changed = true;
        }

        return changed;
    }
} // namespace

namespace GlassCore::Root
{
    namespace Detail
    {
        std::atomic<Shared::InjectionMode> g_injectionMode{ Shared::InjectionMode::PopupOnly };
        void (WINAPI* g_trackedRootsBackdropApplier)() noexcept = nullptr;
        bool (WINAPI* g_queryRootIsAttached)(HWND) noexcept = nullptr;
        void (WINAPI* g_requestRootAttach)(HWND) noexcept = nullptr;
    }

    void RegisterTrackedRootsBackdropApplier(void (WINAPI* fn)() noexcept) noexcept
    {
        Detail::g_trackedRootsBackdropApplier = fn;
    }

    void RegisterRootIsAttachedQuery(bool (WINAPI* fn)(HWND) noexcept) noexcept
    {
        Detail::g_queryRootIsAttached = fn;
    }

    void RegisterRootAttachRequest(void (WINAPI* fn)(HWND) noexcept) noexcept
    {
        Detail::g_requestRootAttach = fn;
    }

    void RequestRootAttachForHwnd(HWND hWnd) noexcept
    {
        const auto fn = Detail::g_requestRootAttach;
        if (fn && hWnd)
            fn(hWnd);
    }

    bool IsFullInjectionMode() noexcept
    {
        return Detail::g_injectionMode.load(std::memory_order_relaxed) == Shared::InjectionMode::Full;
    }

    /// NoBackdrop + InjectionMode Full (не в GlassShared: static lib — отдельная копия на DLL).
    [[nodiscard]] bool IsRootGlassVisualsAllowed() noexcept
    {
        return IsFullInjectionMode()
            && Shared::RootPolicyQuery::IsRootGlassRenderingEnabled();
    }

    namespace
    {
        [[nodiscard]] bool ClearGlassOwnedWin10DwmBlur(HWND hRoot) noexcept
        {
            if (Shared::SystemHelper::g_buildNumber >= 22000
                || !hRoot
                || !IsWindow(hRoot)
                || GetPropW(hRoot, kWin10DwmBlurAppliedProp) == nullptr)
            {
                return false;
            }

            // При применении root backdrop Glass включил DWM_BB_ENABLE. На detach снимаем только
            // этот отслеживаемый эффект, не сбрасывая margins и NC-атрибуты OpenGlass.
            DWM_BLURBEHIND blur{};
            blur.dwFlags = DWM_BB_ENABLE;
            blur.fEnable = FALSE;
            const HRESULT hr = DwmEnableBlurBehindWindow(hRoot, &blur);
            const bool cleared = SUCCEEDED(hr);
            if (cleared)
            {
                RemovePropW(hRoot, kWin10DwmBlurAppliedProp);
                (void)RedrawWindow(
                    hRoot,
                    nullptr,
                    nullptr,
                    RDW_INVALIDATE | RDW_ERASE | RDW_ALLCHILDREN);
            }

            DebugLog(
                DBG_IMPORTANT,
                L"[GlassCore][Root] DwmBlurBehind teardown hwnd=0x%p hr=0x%08X markerCleared=%u",
                hRoot,
                hr,
                cleared ? 1u : 0u);
            return cleared;
        }

        void RelinquishGlassRootToOpenGlass(HWND hRoot) noexcept
        {
            // Останавливаем Glass-таймер и убираем только локальные SWCA animation/blur-rect
            // props/cache. Эти cleanup-функции не сбрасывают DWM/SWCA состояние OpenGlass.
            Shared::SwcaBackdrop::CancelSwcaTintAnimation(hRoot);
            Shared::SwcaBackdrop::ClearWin10AccentBlurRectCache(hRoot);
            RemoveRootSwcaApplyCacheEntry(hRoot);
            if (!Shared::RootBackdropPolicy::DidGlassApplyRootBackdrop(hRoot))
                return;

            // Сбрасываем только tracking Glass; эта функция не меняет состояние DWM/SWCA.
            Shared::RootBackdropPolicy::NotifyGlassClearedRootBackdrop(hRoot);
            DebugLog(
                DBG_IMPORTANT,
                L"[GlassCore][Root] relinquish Win10 Explorer root to OpenGlass; cleared Glass tracking hwnd=0x%p",
                hRoot);
        }

        [[nodiscard]] bool IsShellTrayWindowClass(HWND hRoot) noexcept
        {
            wchar_t cls[256]{};
            if (GetClassNameW(hRoot, cls, _countof(cls)) <= 0)
                return false;
            return _wcsicmp(cls, L"Shell_TrayWnd") == 0 || _wcsicmp(cls, L"Shell_SecondaryTrayWnd") == 0;
        }

        /// Внутренние top-level проводника с Root_Attach, но без root-backdrop (CtrlNotifySink и т.п.).
        [[nodiscard]] bool IsExplorerAuxiliaryRootClass(HWND hRoot) noexcept
        {
            wchar_t cls[256]{};
            if (GetClassNameW(hRoot, cls, _countof(cls)) <= 0)
                return false;
            static constexpr const wchar_t* kAux[] = {
                L"CtrlNotifySink",
                L"NamespaceTreeControl",
                L"DUIViewWndClassName",
                L"Shell Preview Extension Host",
                L"TITLE_BAR_SCAFFOLDING_WINDOW_CLASS",
            };
            for (const wchar_t* aux : kAux)
            {
                if (_wcsicmp(cls, aux) == 0)
                    return true;
            }
            return false;
        }

        [[nodiscard]] bool ShouldApplyColorizationPerRoot(HWND hRoot) noexcept
        {
            if (!hRoot || !IsWindow(hRoot))
                return false;
            if (GetAncestor(hRoot, GA_ROOT) != hRoot)
                return false;
            if (IsShellTrayWindowClass(hRoot))
                return true;
            if (Shared::RootBackdropPolicy::IsFileExplorerShellRootHwnd(hRoot))
                return true;
            if (IsExplorerAuxiliaryRootClass(hRoot))
                return false;
            if (Shared::RootBackdropPolicy::DidGlassApplyRootBackdrop(hRoot))
                return true;
            if (Detail::g_queryRootIsAttached && Detail::g_queryRootIsAttached(hRoot))
                return true;
            return false;
        }

        /// Визуально активно ли окно (его root — foreground) — состояние для per-state параметров Root.
        /// Pivot live-scope (вкладка «Активное»/«Неактивное», из которой пришла правка) здесь НЕ
        /// участвует: он говорит лишь о том, какой ключ изменили, а состояние резолвится по каждому
        /// окну отдельно — иначе неактивные окна получают цвет активного и держат его до активации.
        [[nodiscard]] bool ResolveRootVisuallyActiveForColorization(HWND hRoot) noexcept
        {
            const HWND fg = GetForegroundWindow();
            if (!fg)
                return false;
            const HWND rWnd = GetAncestor(hRoot, GA_ROOT);
            const HWND rFg = GetAncestor(fg, GA_ROOT);
            return rWnd && rWnd == rFg;
        }

        /// Стандартный guard для root callbacks: Full mode + не layered (кроме tray).
        /// hRoot == nullptr — process-wide dispatch (WM_GLASS_DWMCOLORIZATION_DISPATCH), не skip.
        [[nodiscard]] bool ShouldSkipRoot(HWND hRoot) noexcept
        {
            if (!IsFullInjectionMode())
                return true;
            if (!hRoot)
                return false;
            const bool isTray = IsShellTrayWindowClass(hRoot);
            if (!isTray && (GetWindowLongW(hRoot, GWL_EXSTYLE) & WS_EX_LAYERED))
                return true;
            return false;
        }

        /// После SWCA на Shell_*Tray* ApplyEffect может сбросить Fill — перечитать Tray\ и переутвердить TAP.
        void ReloadTaskbarXamlPatchesAfterSwcaApply() noexcept
        {
            const HMODULE hTb = GetModuleHandleW(L"TaskbarCompat.dll");
            if (!hTb)
                return;
            using ReloadFn = void(WINAPI*)() noexcept;
            const auto pfn = reinterpret_cast<ReloadFn>(
                GetProcAddress(hTb, "TaskbarCompat_ReloadSettingsAndReapply"));
            if (pfn)
                pfn();
        }

#ifndef DWMWA_CAPTION_COLOR
#define DWMWA_CAPTION_COLOR 35
#endif

        /// FileBrows HookManager::SetWindowBlur — только DWM-часть до SWCA (без их SetWindowCompositionAttribute).
        /// Возвращает true, если включили BlurBehind и его нельзя сбрасывать перед ApplyBackdropEffect.
        [[nodiscard]] bool ApplyFileExplorerShellRootBackdropPrepBeforeSwca(
            HWND hRoot,
            const GlassCore::Settings::WindowBackdropEffectContext& regBackdrop,
            unsigned long build) noexcept
        {
            if (!Shared::RootBackdropPolicy::IsFileExplorerShellRootHwnd(hRoot))
                return false;

            const DWORD et = regBackdrop.effectType;

            if (build >= 22500)
            {
                // FileBrows SetWindowBlur (>=22500): сначала DwmEnableBlurBehindWindow(TRUE), затем SWCA.
                if (et >= 1)
                {
                    (void)Shared::WinApiUtils::EnableBlurBehindWindow(hRoot, true, false, nullptr);
                    return true;
                }
            }
            // Win11 22000–22499: DWMWA_CAPTION_COLOR после SWCA — в ApplyRootSwcaBackdrop (порядок как FileBrows StartAero → caption).

            return false;
        }

        /// Общая логика SWCA применения backdrop для root-окон.
        bool ApplyRootSwcaBackdrop(HWND hRoot, bool active) noexcept
        {
            if (!hRoot || !IsWindow(hRoot))
                return false;
            if (Shared::RootBackdropPolicy::IsHwndBackdropExempt(hRoot))
                return false;

            const wchar_t* const applyReason = ConsumeSwcaApplyReason();

            if (Shared::RootBackdropPolicy::ShouldPreserveWin10ExplorerChromeForOpenGlass(hRoot))
            {
                RelinquishGlassRootToOpenGlass(hRoot);
                DebugLog(
                    DBG_IMPORTANT,
                    L"[GlassCore][Root] SWCA skip: OpenGlass owns Win10 Explorer chrome hwnd=0x%p reason=%s",
                    hRoot,
                    applyReason);
                return false;
            }

            // ── Панель задач: отдельная ветка реестра \Tray ──────────────────────
            if (IsShellTrayWindowClass(hRoot))
            {
                // Live-переключение BorderDrawMode: SWCA IAT вкл. только на DWM-пути.
                GlassCore::Hooks::TaskbarHooks::SyncHooksForTrayPaintPath();

                const bool registryDark = Shared::ThemeHelper::IsRegistryDarkModeFromColorWindow();
                const bool effectiveDark = Shared::ThemeHelper::ResolveEffectiveDarkMode();
                GlassCore::Settings::WindowBackdropEffectContext trayBackdrop{};
                GlassCore::Settings::QueryTrayBackdropEffectContext(registryDark, trayBackdrop);
                GlassCore::Settings::BorderContext trayBorder{};
                GlassCore::Settings::QueryTrayBorderContext(registryDark, trayBorder);

                // Как у popup (DropDown::ApplyEffect / ветка SWCA root): перед SWCA снимаем blur/extend
                // (только на Win11; на Win10 Shell_*TrayWnd не трогаем DwmExtendFrame/BlurBehind — паритет TranslucentTB).
                if (Shared::SystemHelper::g_buildNumber >= 22000)
                {
                    (void)Shared::WinApiUtils::ExtendFrameIntoEntireClientArea(hRoot, false);
                    (void)Shared::WinApiUtils::EnableBlurBehindWindow(hRoot, false);
                }

                DebugLog(
                    DBG_IMPORTANT,
                    L"[GlassCore][Root] Tray border color=0x%08X useNone=%u useDefault=%u cornerType=%u hwnd=0x%p",
                    trayBorder.color,
                    trayBorder.colorUseNone ? 1u : 0u,
                    trayBorder.colorUseDefault ? 1u : 0u,
                    static_cast<unsigned>(trayBorder.cornerType),
                    hRoot);

                GlassCore::Settings::ApplyEffect(hRoot, effectiveDark, trayBackdrop, trayBorder);
                if (Shared::SystemHelper::g_buildNumber < 22000)
                {
                    UpdateWin10TrayBorderOverlay(hRoot, trayBorder, effectiveDark);
                }
                (void)DwmFlush();

                const bool foregroundMatchLog = [&]() noexcept -> bool {
                    const HWND fg = GetForegroundWindow();
                    if (!fg)
                        return false;
                    const HWND rWnd = GetAncestor(hRoot, GA_ROOT);
                    const HWND rFg  = GetAncestor(fg, GA_ROOT);
                    return rWnd && rWnd == rFg;
                }();

                DebugLog(DBG_IMPORTANT,
                    L"[GlassCore][Root] Tray SWCA %s hwnd=0x%p effectType=%u",
                    foregroundMatchLog ? L"foregroundMatch" : L"noForegroundMatch",
                    hRoot,
                    trayBackdrop.effectType);

                Shared::RootBackdropPolicy::NotifyGlassAppliedRootBackdrop(hRoot);
                ReloadTaskbarXamlPatchesAfterSwcaApply();
                return true;
            }

            const bool darkMode = Shared::ThemeHelper::ResolveEffectiveDarkMode();

            GlassCore::Settings::WindowBackdropEffectContext backdrop{};
            GlassCore::Settings::QueryRootBackdropEffectContext(darkMode, active, backdrop);
            // gradientColor в Query для Root не задаётся (popups-only); SWCA-тинт — ReadRootSwcaGradientColor(active|inactive).

            GlassCore::Settings::BorderContext border{};
            GlassCore::Settings::QueryRootBorderContext(darkMode, active, border);

            const bool explorerShellRoot =
                Shared::RootBackdropPolicy::IsFileExplorerShellRootHwnd(hRoot);

            SwcaApplySignature sig{};
            sig.active = active;
            sig.darkMode = darkMode;
            sig.effectType = backdrop.effectType;
            sig.rootBackdropMode = backdrop.rootBackdropMode;
            sig.borderCorner = static_cast<DWORD>(border.cornerType);
            sig.borderColor = border.color;
            sig.borderColorUseDefault = border.colorUseDefault;
            sig.borderColorUseNone = border.colorUseNone;

            const DWORD rootGradientArgb = ReadRootSwcaGradientColor(active);
            sig.gradientArgb = rootGradientArgb;

            {
                std::lock_guard lock(g_swcaApplyCacheMutex);
                const auto it = g_swcaApplyCache.find(hRoot);
                if (it != g_swcaApplyCache.end() && SwcaSignaturesEqual(it->second, sig))
                {
                    DebugLog(DBG_IMPORTANT,
                        L"[GlassCore][Root] SWCA skip (cache) reason=%s %s hwnd=0x%p effType=%u gradient=0x%08X",
                        applyReason,
                        active ? L"active" : L"inactive",
                        hRoot,
                        backdrop.effectType,
                        rootGradientArgb);
                    return false;
                }
            }

            // Для режима "По умолчанию" (EffectType=1) повторяем политику донора:
            // не сбрасываем системный backdrop/caption на каждом NCPAINT, чтобы не терять
            // нативный полупрозрачный фрейм и его плавный active/inactive переход.
            if (explorerShellRoot
                && Shared::SystemHelper::g_buildNumber >= 22000
                && backdrop.effectType == 1)
            {
                const DWM_SYSTEMBACKDROP_TYPE noneType = DWMSBT_NONE;
                (void)DwmSetWindowAttribute(hRoot, DWMWA_SYSTEMBACKDROP_TYPE, &noneType, sizeof(noneType));
                constexpr DWORD kDwmwaCaptionImmersiveCompat = 1029u;
                DWORD zero = 0;
                (void)DwmSetWindowAttribute(hRoot, kDwmwaCaptionImmersiveCompat, &zero, sizeof(zero));
            }

            // Win10 (<22000):
            // 1) Не вызываем DwmExtendFrameIntoClientArea({-1,-1,-1,-1}): без OpenGlass/DWMBlurGlass
            //    на Win10 18363 DWM-фрейм непрозрачный, и его расширение заливает всю клиентскую
            //    область сплошным цветом заголовка поверх SWCA.
            // 2) Для обычных Win32-окон (!explorerShellRoot) на первом ATTACH (!wasAlreadyApplied)
            //    DwmExtendFrameIntoClientArea({0,0,0,0}) и DwmEnableBlurBehindWindow(FALSE) перед SWCA
            //    необходимы, чтобы dwm.exe перестроил NC-заголовок под стекло (как в bc1fd66 и
            //    GlassSettings/Native/WindowBackdropNative.cpp). Для Проводника (UIRibbon) {0,0,0,0}
            //    не вызываем, чтобы не сбить его верхний margin и системные кнопки.
            // 3) На повторных REAPPLY/NCACTIVATE (wasAlreadyApplied) не сбрасываем DWM-фрейм и
            //    DwmEnableBlurBehindWindow(FALSE), кроме явного выхода из DWM-режима (hadWin10DwmBlur)
            //    или сброса эффекта (effectType == 0).
            const bool isWin10 = Shared::SystemHelper::g_buildNumber < 22000;
            const bool wasAlreadyApplied = Shared::RootBackdropPolicy::DidGlassApplyRootBackdrop(hRoot);

            if (!isWin10)
            {
                (void)Shared::WinApiUtils::ExtendFrameIntoEntireClientArea(hRoot, false);

                const bool keepExplorerBlur = explorerShellRoot
                    && ApplyFileExplorerShellRootBackdropPrepBeforeSwca(
                        hRoot, backdrop, Shared::SystemHelper::g_buildNumber);

                if (!keepExplorerBlur)
                    (void)Shared::WinApiUtils::EnableBlurBehindWindow(hRoot, false);
            }
            else
            {
                const bool hadWin10DwmBlur = (GetPropW(hRoot, kWin10DwmBlurAppliedProp) != nullptr);
                if (hadWin10DwmBlur)
                    RemovePropW(hRoot, kWin10DwmBlurAppliedProp);

                if (!explorerShellRoot && (!wasAlreadyApplied || hadWin10DwmBlur || backdrop.effectType == 0u))
                    (void)Shared::WinApiUtils::ExtendFrameIntoEntireClientArea(hRoot, false);

                const bool skipWin10BlurReset =
                    !hadWin10DwmBlur
                    && (wasAlreadyApplied
                        || (backdrop.effectType >= 4u
                            && Shared::SwcaBackdrop::IsWin10AcrylicPrimed(hRoot)));
                if (!skipWin10BlurReset)
                    (void)Shared::WinApiUtils::EnableBlurBehindWindow(hRoot, false);
            }

            // Root SWCA: DWM colorization / COLOR_WINDOW и GlassOpacity (active|inactive). Без MergeGlassOpacityIntoArgb —
            // альфа уже в ReadRootSwcaGradientColor(active).
            backdrop.gradientColor = rootGradientArgb;

            // SWCA-тинт (Win11 ET 4/5, Win10 ET 2, 3 и 4): анимация active↔inactive.
            // Не tint-часть применяем сразу (border/extend/caption), тинт стартует с текущего
            // значения из WCA_ACCENT_POLICY и интерполируется на потоке-владельце окна.
            // Включение и длительность — Root\StateTintAnimation[Duration] (GlassSettings).
            bool swcaTintAnimation = false;
            const DWORD swcaTintBuild = Shared::SystemHelper::g_buildNumber;
            const bool swcaTintAnimatable =
                (swcaTintBuild >= 22000
                    && (backdrop.effectType == 4u || backdrop.effectType == 5u)
                    && Shared::SwcaBackdrop::IsWin11AcrylicTitlebarEligible(hRoot))
                || (swcaTintBuild < 22000
                    && (backdrop.effectType == 2u
                        || backdrop.effectType == 3u
                        || backdrop.effectType == 4u));
            if (swcaTintAnimatable)
            {
                // ACCENT_POLICY.dwGradientColor — ABGR; rootGradientArgb — ARGB.
                auto swapRedBlue = [](DWORD c) noexcept -> DWORD {
                    return (c & 0xFF00FF00u)
                        | ((c & 0x00FF0000u) >> 16)
                        | ((c & 0x000000FFu) << 16);
                };
                const DWORD targetTintAbgr = swapRedBlue(rootGradientArgb);
                DWORD currentTintAbgr = 0;
                const bool gotCurrent =
                    Shared::SwcaBackdrop::TryGetSwcaAccentTint(hRoot, currentTintAbgr);
                bool prepared = false;
                if (gotCurrent && currentTintAbgr != targetTintAbgr)
                {
                    prepared = Shared::SwcaBackdrop::PrepareSwcaTintAnimation(
                        hRoot, currentTintAbgr, targetTintAbgr,
                        static_cast<int>(backdrop.effectType));
                }

                const bool perStateTint =
                    Shared::RootSwcaRegistryQuery::UsesPerWindowStateRootParams();
                const auto separateFlag = Shared::RegHelper::TryGet<DWORD>(
                    { L"Root" }, L"SeparateActiveInactive", 0);
                const DWORD tintActiveArgb = ReadRootSwcaGradientColor(true);
                const DWORD tintInactiveArgb = ReadRootSwcaGradientColor(false);

                DebugLog(
                    DBG_IMPORTANT,
                    L"[GlassShared][SwcaBackdrop] SWCA tint probe hwnd=0x%p reason=%s active=%d got=%d "
                    L"current=0x%08X target=0x%08X prepared=%d separate=%d flag=%d "
                    L"tintActive=0x%08X tintInactive=0x%08X",
                    hRoot,
                    applyReason,
                    active ? 1 : 0,
                    gotCurrent ? 1 : 0,
                    currentTintAbgr,
                    targetTintAbgr,
                    prepared ? 1 : 0,
                    perStateTint ? 1 : 0,
                    separateFlag.has_value()
                        ? static_cast<int>(separateFlag.value())
                        : -1,
                    tintActiveArgb,
                    tintInactiveArgb);

                if (prepared)
                {
                    swcaTintAnimation = true;
                    // ApplyBackdropEffect сам конвертирует ARGB→ABGR, поэтому возвращаем ARGB.
                    backdrop.gradientColor = swapRedBlue(currentTintAbgr);
                }
                else
                {
                    // Если ранее была подготовлена/запущена анимация, а окно быстро вернулось
                    // в исходное состояние (current == target) до прихода WM_GLASS_SWCA_TINT_ANIM,
                    // отменяем её, чтобы запоздалый таймер не увёл тинт в старую цель.
                    Shared::SwcaBackdrop::CancelSwcaTintAnimation(hRoot);
                }
            }

            if (!isWin10)
                GlassCore::EffectHelper::EnableWindowDarkMode(hRoot, darkMode);

            GlassCore::Settings::WindowBackdropEffectContext mappedBackdrop = backdrop;

            // effectType уже engine-нативный (0-8), маппинг не нужен.
            // На Win10 ApplyBackdropEffect сам вызывает EnableWindowDarkMode один раз (без дублей).
            GlassCore::Settings::ApplyBackdropEffect(hRoot, darkMode, mappedBackdrop);

            // FileBrows SetWindowBlur Win11 22000–22499: после SWCA — DWMWA_CAPTION_COLOR
            // (донор: effType 0/1 с StartAero; у нас UI-типы 1–4, Mica — kRootEngineEffectMica).
            if (explorerShellRoot
                && Shared::SystemHelper::g_buildNumber >= 22000
                && Shared::SystemHelper::g_buildNumber < 22500
                && backdrop.effectType >= 1
                && backdrop.effectType != GlassCore::Settings::kRootEngineEffectMica
                // Win11 SWCA acrylic (ET 4/5): caption уже DWMWA_COLOR_NONE, иначе
                // непрозрачный цвет заголовка перекрывает акрил.
                && !Shared::SwcaBackdrop::IsWin11AcrylicTitlebarApplied(hRoot))
            {
                const COLORREF cr = RGB(
                    static_cast<BYTE>((rootGradientArgb >> 16) & 0xFF),
                    static_cast<BYTE>((rootGradientArgb >> 8) & 0xFF),
                    static_cast<BYTE>(rootGradientArgb & 0xFF));
                (void)DwmSetWindowAttribute(hRoot, DWMWA_CAPTION_COLOR, &cr, sizeof(cr));
            }

            // Win11 «Панель управления» (CabinetWClass без вызова DwmExtendFrameIntoClientArea из explorerframe):
            // IAT хук не сработал → маркер отсутствует → принудительно задаём full-frame margins.
            // Обычный проводник уже получил {-1,-1,-1,-1} через IAT хук в ExplorerFrameHooks.
            if (explorerShellRoot && Shared::SystemHelper::g_buildNumber >= 22000
                && !GlassCore::ExplorerFrameControl::DidExplorerIATExtendApply(hRoot))
            {
                (void)Shared::WinApiUtils::ExtendFrameIntoEntireClientArea(hRoot, true);
            }

            if (swcaTintAnimation)
            {
                if (!PostMessageW(hRoot, WndCompat::WM_GLASS_SWCA_TINT_ANIM, 0, 0))
                    Shared::SwcaBackdrop::CancelSwcaTintAnimation(hRoot);
            }

            if (!isWin10)
                GlassCore::Settings::ApplyBorderEffect(hRoot, darkMode, border);
            DwmTransitionOwnedWindow(hRoot, DWMTRANSITION_OWNEDWINDOW_REPOSITION);

            DebugLog(DBG_IMPORTANT,
                L"[GlassCore][Root] SWCA reason=%s %s hwnd=0x%p gradientARGB=0x%08X "
                L"A=%u R=%u G=%u B=%u effType=%u",
                applyReason,
                active ? L"active" : L"inactive",
                hRoot,
                rootGradientArgb,
                (rootGradientArgb >> 24) & 0xFFu,
                (rootGradientArgb >> 16) & 0xFFu,
                (rootGradientArgb >> 8) & 0xFFu,
                rootGradientArgb & 0xFFu,
                backdrop.effectType);

            {
                std::lock_guard lock(g_swcaApplyCacheMutex);
                g_swcaApplyCache[hRoot] = sig;
            }

            Shared::RootBackdropPolicy::NotifyGlassAppliedRootBackdrop(hRoot);

            if (explorerShellRoot)
                (void)DwmFlush();
            return true;
        }
    } // namespace

    DWORD ReadRootSwcaGradientArgb(bool visuallyActive) noexcept
    {
        return ReadRootSwcaGradientColor(visuallyActive);
    }

    void SetInjectionMode(DWORD mode) noexcept
    {
        const Shared::InjectionMode previous =
            Detail::g_injectionMode.load(std::memory_order_relaxed);
        const auto next = static_cast<Shared::InjectionMode>(mode);
        Detail::g_injectionMode.store(next, std::memory_order_relaxed);
        // GlassCompat вызывает GlassCore_SetInjectionMode ПОСЛЕ LoadLibrary(GlassCore), т.е. после DllMain →
        // Engine::Initialize → ExplorerFrameControl::Startup. К тому моменту IsFullInjectionMode() ещё был PopupOnly,
        // g_bgHooksEnabled остался false. Пересчитать флаг фоновых IAT-хуков проводника сразу после режима.
        GlassCore::ExplorerFrameControl::SyncExplorerFrameBackdropHookFromRegistry();
        if (IsFullInjectionMode())
        {
            GlassCore::ModuleHandler::ScanFullScopedModules(true);
        }
        else if (previous == Shared::InjectionMode::Full)
        {
            // Live AttachList downgrade: снять Full- и backdrop-scoped IAT (как при NoBackdrop OFF).
            GlassCore::ModuleHandler::ScanFullScopedModules(false);
            GlassCore::ModuleHandler::ScanBackdropScopedModules(false);
        }
    }

    void OnRootDwmBackdropApplyImpl(HWND hRoot, bool visuallyActive) noexcept
    {
        if (ShouldSkipRoot(hRoot))
            return;
        if (Shared::RootBackdropPolicy::IsHwndBackdropExempt(hRoot))
            return;
        const bool preserveOpenGlassChrome =
            Shared::RootBackdropPolicy::ShouldPreserveWin10ExplorerChromeForOpenGlass(hRoot);
        if (preserveOpenGlassChrome)
        {
            RelinquishGlassRootToOpenGlass(hRoot);
            DebugLog(
                DBG_IMPORTANT,
                L"[GlassCore][Root] preserve OpenGlass chrome; continue DWM root backdrop apply hwnd=0x%p",
                hRoot);
        }

        const bool darkMode = Shared::ThemeHelper::ResolveEffectiveDarkMode();

        if (IsShellTrayWindowClass(hRoot))
        {
            ApplyRootSwcaBackdrop(hRoot, visuallyActive);
            return;
        }

        GlassCore::Settings::WindowBackdropEffectContext backdrop{};
        GlassCore::Settings::QueryRootBackdropEffectContext(darkMode, visuallyActive, backdrop);

        if (backdrop.rootBackdropMode != GlassCore::Settings::kRootBackdropModeDwm)
            return; // SWCA — обрабатывается в OnRootSwcaBackdropActiveApply

        GlassCore::Settings::BorderContext border{};
        GlassCore::Settings::QueryRootBorderContext(darkMode, visuallyActive, border);

        GlassCore::EffectHelper::EnableWindowDarkMode(hRoot, darkMode);

        const bool win11ExplorerShell =
            Shared::RootBackdropPolicy::IsFileExplorerShellRootHwnd(hRoot)
            && Shared::SystemHelper::g_buildNumber >= 22000;

        if (!win11ExplorerShell)
        {
            // Сбрасываем SWCA и оба DWM-эффекта перед применением нового
            GlassCore::EffectHelper::SetWindowBackdrop(hRoot, FALSE, 0, GlassCore::EffectHelper::EffectType::None);
            (void)Shared::WinApiUtils::EnableBlurBehindWindow(hRoot, false);
            (void)Shared::WinApiUtils::ExtendFrameIntoEntireClientArea(hRoot, false);

            const HRESULT hr = Shared::WinApiUtils::EnableBlurBehindWindow(hRoot, true);
            if (Shared::SystemHelper::g_buildNumber < 22000 && SUCCEEDED(hr))
            {
                SetPropW(hRoot, kWin10DwmBlurAppliedProp, reinterpret_cast<HANDLE>(1));
            }
            DebugLog(DBG_IMPORTANT,
                L"[GlassCore][Root] DwmBlurBehind hwnd=0x%p hr=0x%08X", hRoot, hr);
        }
        else
        {
            DebugLog(DBG_IMPORTANT,
                L"[GlassCore][Root] DwmBackdrop Win11 explorer shell: skip blur/SBT reset on attach hwnd=0x%p",
                hRoot);
        }

        // Паритет SWCA-ветки: IAT explorerframe часто не ставится (см. EnableHooksOnModule FAILED) —
        // без ExtendFrame OG-glass на Cabinet/Explore не появляется до WM_NCACTIVATE.
        if (win11ExplorerShell
            && !GlassCore::ExplorerFrameControl::DidExplorerIATExtendApply(hRoot))
        {
            (void)Shared::WinApiUtils::ExtendFrameIntoEntireClientArea(hRoot, true);
        }

        GlassCore::Settings::ApplyBorderEffect(hRoot, darkMode, border);
        DwmTransitionOwnedWindow(hRoot, DWMTRANSITION_OWNEDWINDOW_REPOSITION);

        Shared::RootBackdropPolicy::NotifyGlassAppliedRootBackdrop(hRoot);
    }

    void OnRootDwmBackdropApply(HWND hRoot)
    {
        const bool visuallyActive = ResolveRootVisuallyActiveForColorization(hRoot);
        OnRootDwmBackdropApplyImpl(hRoot, visuallyActive);
    }

    void OnRootSwcaBackdropActiveApply(HWND hRoot)
    {
        if (ShouldSkipRoot(hRoot))
            return;
        ApplyRootSwcaBackdrop(hRoot, /*active=*/true);
    }

    void OnRootSwcaBackdropInactiveApply(HWND hRoot)
    {
        if (ShouldSkipRoot(hRoot))
            return;
        ApplyRootSwcaBackdrop(hRoot, /*active=*/false);
    }

    void ApplyRootSwcaCaptionColorTransition(HWND hRoot, bool active) noexcept
    {
        if (ShouldSkipRoot(hRoot))
            return;
        if (Shared::RootBackdropPolicy::IsHwndBackdropExempt(hRoot))
            return;
        if (!Shared::RootBackdropPolicy::IsFileExplorerShellRootHwnd(hRoot))
            return;
        if (Shared::RootBackdropPolicy::ShouldPreserveWin10ExplorerChromeForOpenGlass(hRoot))
        {
            RelinquishGlassRootToOpenGlass(hRoot);
            return;
        }

        const bool darkMode = Shared::ThemeHelper::ResolveEffectiveDarkMode();

        GlassCore::Settings::WindowBackdropEffectContext backdrop{};
        GlassCore::Settings::QueryRootBackdropEffectContext(darkMode, active, backdrop);

        if (backdrop.rootBackdropMode != GlassCore::Settings::kRootBackdropModeSwca)
            return;

        GlassCore::Settings::BorderContext border{};
        GlassCore::Settings::QueryRootBorderContext(darkMode, active, border);

        const DWORD rootGradientArgb = ReadRootSwcaGradientColor(active);

        SwcaApplySignature sig{};
        sig.active = active;
        sig.darkMode = darkMode;
        sig.effectType = backdrop.effectType;
        sig.rootBackdropMode = backdrop.rootBackdropMode;
        sig.borderCorner = static_cast<DWORD>(border.cornerType);
        sig.borderColor = border.color;
        sig.borderColorUseDefault = border.colorUseDefault;
        sig.borderColorUseNone = border.colorUseNone;
        sig.gradientArgb = rootGradientArgb;

        {
            std::lock_guard lock(g_swcaApplyCacheMutex);
            const auto it = g_swcaApplyCache.find(hRoot);
            if (it != g_swcaApplyCache.end() && SwcaSignaturesEqual(it->second, sig))
            {
                DebugLog(DBG_IMPORTANT,
                    L"[GlassCore][Root] SWCA CAPTION_COLOR skip (cache) %s hwnd=0x%p effType=%u gradient=0x%08X",
                    active ? L"active" : L"inactive",
                    hRoot,
                    backdrop.effectType,
                    rootGradientArgb);
                return;
            }
        }

        backdrop.gradientColor = rootGradientArgb;

        GlassCore::EffectHelper::EnableWindowDarkMode(hRoot, darkMode);
        GlassCore::Settings::WindowBackdropEffectContext mappedBackdrop = backdrop;
        GlassCore::Settings::ApplyBackdropEffect(hRoot, darkMode, mappedBackdrop, /*skipNcRendering=*/true);
        GlassCore::Settings::ApplyBorderEffect(hRoot, darkMode, border);

        DebugLog(DBG_IMPORTANT,
            L"[GlassCore][Root] SWCA CAPTION_COLOR light %s hwnd=0x%p gradientARGB=0x%08X effType=%u",
            active ? L"active" : L"inactive",
            hRoot,
            rootGradientArgb,
            backdrop.effectType);

        {
            std::lock_guard lock(g_swcaApplyCacheMutex);
            g_swcaApplyCache[hRoot] = sig;
        }

        Shared::RootBackdropPolicy::NotifyGlassAppliedRootBackdrop(hRoot);
    }

    void ApplyRootBorderOnNcActivateChange(HWND hRoot, bool isActive) noexcept
    {
        if (ShouldSkipRoot(hRoot))
            return;
        if (Shared::RootBackdropPolicy::IsHwndBackdropExempt(hRoot))
            return;
        if (IsExplorerAuxiliaryRootHwnd(hRoot))
            return;
        if (IsShellTrayWindowClass(hRoot))
            return;
        if (!Shared::RootBackdropPolicy::DidGlassApplyRootBackdrop(hRoot))
            return;
        if (Shared::RootBackdropPolicy::ShouldPreserveWin10ExplorerChromeForOpenGlass(hRoot))
        {
            RelinquishGlassRootToOpenGlass(hRoot);
            return;
        }
        if (!Shared::RootPolicyQuery::IsRootGlassRenderingEnabled())
            return;

        const bool darkMode = Shared::ThemeHelper::ResolveEffectiveDarkMode();
        const bool explorerShell =
            Shared::SystemHelper::g_buildNumber >= 22000
            && Shared::RootBackdropPolicy::IsFileExplorerShellRootHwnd(hRoot);

        // Не-explorer (и Win10 CabinetWClass): на Win11 ET 1–5 — полный reapply на NC;
        // на Win10 все ET 1–8 идут через SWCA, и RootSubclass::WM_NCACTIVATE уже применил SWCA
        // до Finalize, поэтому кэш не сбрасываем (без двойного SWCA на одном NCACTIVATE).
        if (!explorerShell)
        {
            GlassCore::Settings::WindowBackdropEffectContext backdrop{};
            GlassCore::Settings::QueryRootBackdropEffectContext(darkMode, isActive, backdrop);

            const bool isSwcaEffect = (Shared::SystemHelper::g_buildNumber < 22000)
                ? (backdrop.effectType >= 1u && backdrop.effectType <= 8u)
                : GlassCore::Settings::IsRootSwcaEngineEffectType(backdrop.effectType);

            if (backdrop.rootBackdropMode == GlassCore::Settings::kRootBackdropModeSwca
                && isSwcaEffect)
            {
                if (Shared::SystemHelper::g_buildNumber >= 22000)
                    RemoveRootSwcaApplyCacheEntry(hRoot);
                SetNextRootSwcaApplyReason(L"NCACTIVATE");
                if (isActive)
                    OnRootSwcaBackdropActiveApply(hRoot);
                else
                    OnRootSwcaBackdropInactiveApply(hRoot);
                return;
            }
        }

        GlassCore::Settings::BorderContext border{};
        GlassCore::Settings::QueryRootBorderContext(darkMode, isActive, border);
        GlassCore::Settings::ApplyBorderEffect(hRoot, darkMode, border);

        DebugLog(DBG_IMPORTANT,
            L"[GlassCore][Root] NC border hwnd=0x%p active=%u color=0x%08X useDefault=%u useNone=%u corner=%u",
            hRoot,
            isActive ? 1u : 0u,
            border.color,
            border.colorUseDefault ? 1u : 0u,
            border.colorUseNone ? 1u : 0u,
            static_cast<unsigned>(border.cornerType));
    }

    void SetNextRootSwcaApplyReason(const wchar_t* reason) noexcept
    {
        g_nextSwcaApplyReason = (reason && reason[0]) ? reason : L"UNSPECIFIED";
    }

    void ClearRootSwcaApplyCache() noexcept
    {
        std::lock_guard lock(g_swcaApplyCacheMutex);
        g_swcaApplyCache.clear();
    }

    void RemoveRootSwcaApplyCacheEntry(HWND hRoot) noexcept
    {
        if (!hRoot)
            return;
        std::lock_guard lock(g_swcaApplyCacheMutex);
        (void)g_swcaApplyCache.erase(hRoot);
    }

    bool ApplyRootBackdropPolicyForHwnd(HWND hRoot, bool isActive) noexcept;
    void ApplyRootLiveCompositionForHwnd(HWND hRoot, bool isActive) noexcept;
    void ReapplyOpenRootBackdrops() noexcept;

    namespace
    {
        std::atomic<uint32_t> s_reappliedColorizationWaveId{ 0 };

        struct ReapplyPolicyFingerprint
        {
            DWORD rootBackdropMode       = 0xFFFFFFFFu;
            DWORD gradientActiveArgb = 0;
            DWORD gradientInactiveArgb = 0;
            bool  glassEnabled       = false;
        };

        ReapplyPolicyFingerprint s_lastReapplyFingerprint{};
        bool s_hasLastReapplyFingerprint = false;

        [[nodiscard]] ReapplyPolicyFingerprint BuildReapplyPolicyFingerprint() noexcept
        {
            ReapplyPolicyFingerprint fp{};
            fp.rootBackdropMode = Shared::RootPolicyQuery::ReadRootBackdropMode();
            fp.gradientActiveArgb = ReadRootSwcaGradientColor(true);
            fp.gradientInactiveArgb = ReadRootSwcaGradientColor(false);
            fp.glassEnabled = IsRootGlassVisualsAllowed();
            return fp;
        }

        [[nodiscard]] bool ReapplyFingerprintsEqual(
            const ReapplyPolicyFingerprint& a,
            const ReapplyPolicyFingerprint& b) noexcept
        {
            return a.rootBackdropMode == b.rootBackdropMode
                && a.gradientActiveArgb == b.gradientActiveArgb
                && a.gradientInactiveArgb == b.gradientInactiveArgb
                && a.glassEnabled == b.glassEnabled;
        }

        // NONE всегда требует sweep (detach); при ENABLE — пропуск, если снимок политики не менялся.
        [[nodiscard]] bool ShouldSkipReapplySweep(const ReapplyPolicyFingerprint& fp) noexcept
        {
            if (!fp.glassEnabled)
                return false;
            if (!s_hasLastReapplyFingerprint)
                return false;
            return ReapplyFingerprintsEqual(fp, s_lastReapplyFingerprint);
        }

        void RememberReapplyFingerprint(const ReapplyPolicyFingerprint& fp) noexcept
        {
            s_lastReapplyFingerprint = fp;
            s_hasLastReapplyFingerprint = true;
        }

        void ResetReapplyFingerprintState() noexcept
        {
            s_hasLastReapplyFingerprint = false;
        }

        // HWND_BROADCAST: у каждого top-level своя очередь — wave=1 может прийти после wave=6.
        // Только монотонно растущий сгенерированный wave (1..0xFFFF, NotifyDwmColorizationChanged).
        // wave==0 (live PostMessage) и wave>0xFFFF (системный ARGB цвета Windows при смене обоев/акцента)
        // не должны запускать process-wide Reapply и отравлять s_reappliedColorizationWaveId.
        [[nodiscard]] bool TryConsumeReapplyForWave(uint32_t wave) noexcept
        {
            if (wave == 0u || wave > 0xFFFFu)
                return false;

            uint32_t prev = s_reappliedColorizationWaveId.load(std::memory_order_acquire);
            if (wave <= prev)
                return false;

            while (!s_reappliedColorizationWaveId.compare_exchange_weak(
                prev, wave, std::memory_order_acq_rel, std::memory_order_acquire))
            {
                if (wave <= prev)
                    return false;
            }
            return true;
        }
        [[nodiscard]] bool IsExplorerAuxiliaryRootHwndImpl(HWND hRoot) noexcept
        {
            return IsExplorerAuxiliaryRootClass(hRoot);
        }

    } // namespace

#ifndef DWMWA_TEXT_COLOR
#define DWMWA_TEXT_COLOR 36
#endif
#ifndef DWMWA_COLOR_DEFAULT
#define DWMWA_COLOR_DEFAULT 0xFFFFFFFEu
#endif
#ifndef DWMWA_SYSTEMBACKDROP_TYPE
#define DWMWA_SYSTEMBACKDROP_TYPE 38
#endif

    namespace
    {
        [[nodiscard]] bool IsWin11FileExplorerShellRoot(HWND hRoot) noexcept
        {
            return Shared::SystemHelper::g_buildNumber >= 22000
                && Shared::RootBackdropPolicy::IsFileExplorerShellRootHwnd(hRoot);
        }

        [[nodiscard]] bool IsExplorerHostBarBridgeClassName(const wchar_t* cls) noexcept
        {
            if (!cls)
                return false;
            return wcscmp(cls, L"Microsoft.UI.Content.DesktopChildSiteBridge") == 0
                || wcscmp(cls, L"XamlExplorerHostIslandWindow") == 0;
        }

        [[nodiscard]] int MeasureExplorerHostBarBridgeHeight(HWND hRoot) noexcept
        {
            if (!hRoot || !IsWindow(hRoot))
                return 0;

            RECT rcRootClient{};
            if (!GetClientRect(hRoot, &rcRootClient))
                return 0;

            POINT rootClientOrigin{ 0, 0 };
            ClientToScreen(hRoot, &rootClientOrigin);
            const int clientH = rcRootClient.bottom - rcRootClient.top;
            if (clientH <= 0)
                return 0;

            constexpr int kHostBarMaxBandPx = 148;
            const int bandPx = (std::min)(kHostBarMaxBandPx, clientH / 3);

            int bestHeight = 0;
            for (HWND child = GetWindow(hRoot, GW_CHILD); child; child = GetWindow(child, GW_HWNDNEXT))
            {
                wchar_t cls[160]{};
                if (GetClassNameW(child, cls, static_cast<int>(std::size(cls))) <= 0)
                    continue;
                if (!IsExplorerHostBarBridgeClassName(cls))
                    continue;

                RECT rcBridge{};
                if (!GetWindowRect(child, &rcBridge))
                    continue;

                const int offsetY = rcBridge.top - rootClientOrigin.y;
                if (offsetY < 0 || offsetY >= bandPx)
                    continue;

                const int bridgeH = rcBridge.bottom - rcBridge.top;
                if (bridgeH > bestHeight)
                    bestHeight = bridgeH;
            }

            return bestHeight;
        }

        [[nodiscard]] int ResolveExplorerStockCaptionHeight(HWND hRoot) noexcept
        {
            const int captured = GlassCore::ExplorerFrameControl::GetExplorerStockTopMargin(hRoot);
            if (captured > 0)
                return captured;

            const int bridgeH = MeasureExplorerHostBarBridgeHeight(hRoot);
            if (bridgeH > 0)
                return bridgeH;

            return GetSystemMetrics(SM_CYCAPTION)
                + GetSystemMetrics(SM_CYSIZEFRAME)
                + GetSystemMetrics(SM_CXPADDEDBORDER);
        }

        [[nodiscard]] bool ExplorerShellRootIsVisuallyActive(HWND hRoot) noexcept
        {
            const HWND fg = GetForegroundWindow();
            if (!fg)
                return false;
            const HWND rWnd = GetAncestor(hRoot, GA_ROOT);
            const HWND rFg = GetAncestor(fg, GA_ROOT);
            return rWnd && rWnd == rFg;
        }
    } // namespace

    void TriggerExplorerShellChromeRedrawAll() noexcept
    {
        using SyncChromeFn = void(WINAPI*)() noexcept;
        if (const HMODULE hWndCompat = GetModuleHandleW(L"WndCompat.dll"))
        {
            const auto pfnSyncChrome = reinterpret_cast<SyncChromeFn>(
                GetProcAddress(hWndCompat, "WndCompat_SyncExplorerShellChromeRedrawAll"));
            if (pfnSyncChrome)
                pfnSyncChrome();
        }
    }

    void TriggerExplorerShellRootRedrawAll() noexcept
    {
        using SyncRootRedrawFn = void(WINAPI*)() noexcept;
        if (const HMODULE hWndCompat = GetModuleHandleW(L"WndCompat.dll"))
        {
            const auto pfnSyncRootRedraw = reinterpret_cast<SyncRootRedrawFn>(
                GetProcAddress(hWndCompat, "WndCompat_SyncExplorerShellRootRedrawAll"));
            if (pfnSyncRootRedraw)
                pfnSyncRootRedraw();
        }
    }

    void RestoreWin11ExplorerStockFrame(HWND hRoot) noexcept
    {
        if (!hRoot || !IsWindow(hRoot))
            return;
        if (!IsWin11FileExplorerShellRoot(hRoot))
            return;

        GlassCore::Settings::DropEffect(
            GlassCore::Settings::kRootRegistryPart,
            hRoot);
        (void)Shared::WinApiUtils::EnableBlurBehindWindow(hRoot, false);
        GlassCore::ExplorerFrameControl::ClearExplorerIATExtendMarker(hRoot);

        const int capH = ResolveExplorerStockCaptionHeight(hRoot);
        const MARGINS stockMargins{ 0, 0, capH, 0 };
        (void)DwmExtendFrameIntoClientArea(hRoot, &stockMargins);

        const DWM_SYSTEMBACKDROP_TYPE micaBackdrop = DWMSBT_MAINWINDOW;
        (void)DwmSetWindowAttribute(
            hRoot,
            DWMWA_SYSTEMBACKDROP_TYPE,
            &micaBackdrop,
            sizeof(micaBackdrop));

        COLORREF defColor = DWMWA_COLOR_DEFAULT;
        (void)DwmSetWindowAttribute(hRoot, DWMWA_CAPTION_COLOR, &defColor, sizeof(defColor));
        (void)DwmSetWindowAttribute(hRoot, DWMWA_TEXT_COLOR, &defColor, sizeof(defColor));

        const bool darkMode = Shared::ThemeHelper::ResolveEffectiveDarkMode();
        const bool isActive = ExplorerShellRootIsVisuallyActive(hRoot);

        GlassCore::Settings::BorderContext border{};
        GlassCore::Settings::QueryRootBorderContext(darkMode, isActive, border);
        GlassCore::Settings::ApplyBorderEffect(hRoot, darkMode, border);

        GlassCore::EffectHelper::TriggerWindowNCRendering(hRoot);
        DwmTransitionOwnedWindow(hRoot, DWMTRANSITION_OWNEDWINDOW_REPOSITION);
        GlassCore::ExplorerFrameControl::ClearExplorerStockTopMarginMarker(hRoot);

        DebugLog(
            DBG_IMPORTANT,
            L"[GlassCore][Root] Win11 explorer stock restore: hwnd=0x%p stockTopMargin=%d sbt=%u active=%u",
            hRoot,
            capH,
            static_cast<unsigned>(micaBackdrop),
            isActive ? 1u : 0u);
    }

    void ResetReapplyFingerprint() noexcept
    {
        ResetReapplyFingerprintState();
    }

    bool IsExplorerAuxiliaryRootHwnd(HWND hRoot) noexcept
    {
        return IsExplorerAuxiliaryRootHwndImpl(hRoot);
    }

    bool ShouldApplyRootSwcaOnShowWindow(HWND hRoot) noexcept
    {
        if (!hRoot || !IsWindow(hRoot))
            return false;
        if (GetAncestor(hRoot, GA_ROOT) != hRoot)
            return false;
        if (IsExplorerAuxiliaryRootHwnd(hRoot))
            return false;
        if (IsShellTrayWindowClass(hRoot))
            return true;
        return Shared::RootBackdropPolicy::IsFileExplorerShellRootHwnd(hRoot);
    }

    void OnRootDwmColorizationChanged(HWND hRoot, WPARAM colorizationWave, LPARAM liveRootScope)
    {
        if (ShouldSkipRoot(hRoot))
            return;

        Shared::RootPolicyQuery::RefreshRootBackdropPolicyCache();

        const uint32_t wave = static_cast<uint32_t>(colorizationWave);

        // Per-root (subclass): лёгкий refresh как ~1408 — без wave guard / fingerprint / Reapply sweep.
        // NONE — только process-wide через dispatch (hRoot == nullptr).
        if (hRoot)
        {
            if (!ShouldApplyColorizationPerRoot(hRoot))
                return;

            if (!IsShellTrayWindowClass(hRoot)
                && !Shared::RootPolicyQuery::IsRootGlassRenderingEnabled())
                return;

            const bool preserveWin10ExplorerChrome =
                Shared::RootBackdropPolicy::ShouldPreserveWin10ExplorerChromeForOpenGlass(hRoot);
            if (preserveWin10ExplorerChrome)
                RelinquishGlassRootToOpenGlass(hRoot);

            // lParam несёт kGlassLiveRootScope* только в нашем PostMessage(..., wParam=0, lParam=scope).
            // В системном WM_DWMCOLORIZATIONCOLORCHANGED (смена обоев/акцента Windows) wParam = ARGB (!= 0),
            // а lParam = fColorBlend (0 или 1) — НЕ kGlassLiveRootScopeActive (1).
            const LPARAM effectiveLiveRootScope = (colorizationWave == 0)
                ? liveRootScope
                : WndCompat::kGlassLiveRootScopeInfer;

            // Внешний системный WM_DWMCOLORIZATIONCOLORCHANGED (смена обоев/акцента Windows):
            // не синхронизируем OpenGlass DWM-ключи из per-root обработчика, чтобы не конфликтовать с Windows.
            const bool isExternalSystemColorization =
                (colorizationWave != 0)
                && (liveRootScope != 0 || wave > 0xFFFFu);

            if (!isExternalSystemColorization)
            {
                [[maybe_unused]] const bool syncedOg = SyncOpenGlassFromRootGradients();
            }

            // Pivot из lParam (kGlassLiveRootScopeActive|Inactive) = вкладка GlassSettings
            // («Активное»/«Неактивное»), из которой пришла правка. Состояние КАЖДОГО окна резолвим
            // заново по foreground: если применить состояние вкладки ко всем окнам, неактивное окно
            // получит тинт/рамку/ET активного и будет держать их до NCACTIVATE — live-reload
            // «не доходит» до неактивных окон, они остаются в прежнем цвете, пока не активируются.
            const bool isActive = ResolveRootVisuallyActiveForColorization(hRoot);
            const bool compositionOnly =
                WndCompat::GlassLiveRootScopeIsCompositionOnly(effectiveLiveRootScope);
            const bool repaintOnly =
                WndCompat::GlassLiveRootScopeIsRepaintOnly(effectiveLiveRootScope);

            // В SWCA-режиме на обычных root-окнах при broadcast WM_DWMCOLORIZATIONCHANGED
            // (как внешнем системном, так и нашем wave>=1) не сбрасываем кэш SWCA принудительно:
            // SwcaApplySignature включает все параметры (active/darkMode/effectType/mode/border/gradient),
            // поэтому при реальном изменении настроек SWCA применится, а при неизменных — пропустится без мерцания.
            const bool preserveSwcaCacheOnBroadcast =
                (colorizationWave != 0)
                && !IsShellTrayWindowClass(hRoot)
                && Shared::RootPolicyQuery::UsesSwcaBackdrop();

            if (!preserveSwcaCacheOnBroadcast)
                RemoveRootSwcaApplyCacheEntry(hRoot);
            SetNextRootSwcaApplyReason(repaintOnly
                ? L"COLORIZATION_REPAINT"
                : (compositionOnly
                    ? L"COLORIZATION_LIVE"
                    : L"COLORIZATION_PER_ROOT"));
            bool backdropApplied = true;
            if (repaintOnly)
            {
                GlassCore::TextGlow::SoftInvalidateTextGlowClientsForRoot(hRoot);
            }
            else if (compositionOnly)
            {
                ApplyRootLiveCompositionForHwnd(hRoot, isActive);
            }
            else
            {
                backdropApplied = ApplyRootBackdropPolicyForHwnd(hRoot, isActive);
            }

            if (!preserveWin10ExplorerChrome
                && !repaintOnly
                && backdropApplied
                && Shared::RootBackdropPolicy::IsFileExplorerShellRootHwnd(hRoot))
            {
                GlassCore::ExplorerFrameControl::SyncExplorerFrameBackdropHookFromRegistry();
            }

            if (!IsShellTrayWindowClass(hRoot) && !repaintOnly && backdropApplied)
            {
                // На Win10 (<22000) в режиме SWCA RDW_FRAME запускает WM_NCPAINT через DefWindowProc,
                // из-за чего DWM перерисовывает заголовок окна в непрозрачный белый дефолт.
                const bool skipWin10SwcaNcFrameRedraw =
                    (Shared::SystemHelper::g_buildNumber < 22000
                        && Shared::RootPolicyQuery::UsesSwcaBackdrop())
                    || preserveWin10ExplorerChrome;
                const UINT rdwFlags = skipWin10SwcaNcFrameRedraw
                    ? RDW_INVALIDATE
                    : (RDW_INVALIDATE | RDW_FRAME);
                RedrawWindow(hRoot, nullptr, nullptr, rdwFlags);
                if (!preserveWin10ExplorerChrome
                    && Shared::RootBackdropPolicy::IsFileExplorerShellRootHwnd(hRoot))
                {
                    (void)DwmFlush();
                }
            }

            DebugLog(DBG_IMPORTANT,
                L"[GlassCore][Root] COLORIZATION_PER_ROOT: hwnd=0x%p wave=%u scope=0x%lX pivot=%ld "
                L"compositionOnly=%u repaintOnly=%u active=%u applied=%u RootBackdropMode=%u",
                hRoot,
                wave,
                effectiveLiveRootScope,
                WndCompat::GlassLiveRootScopePivot(effectiveLiveRootScope),
                compositionOnly ? 1u : 0u,
                repaintOnly ? 1u : 0u,
                isActive ? 1u : 0u,
                backdropApplied ? 1u : 0u,
                Shared::RootPolicyQuery::ReadRootBackdropMode());
            return;
        }

        // Process-wide: WM_GLASS_DWMCOLORIZATION_DISPATCH на g_controlWindow.
        if (!TryConsumeReapplyForWave(wave))
            return;

        [[maybe_unused]] const bool syncedOg = SyncOpenGlassFromRootGradients();
        const ReapplyPolicyFingerprint fp = BuildReapplyPolicyFingerprint();

        if (ShouldSkipReapplySweep(fp))
        {
            DebugLog(DBG_IMPORTANT,
                L"[GlassCore][Root] Reapply skipped (policy unchanged) wave=%u RootBackdropMode=%u",
                wave,
                fp.rootBackdropMode);
            return;
        }

        if (!fp.glassEnabled)
        {
            ReapplyOpenRootBackdrops();
            RememberReapplyFingerprint(fp);
            DebugLog(DBG_IMPORTANT,
                L"[GlassCore][Root] NONE: ReapplyOpenRootBackdrops wave=%u RootBackdropMode=%u (process-wide)",
                wave,
                fp.rootBackdropMode);
            return;
        }

        ReapplyOpenRootBackdrops();
        RememberReapplyFingerprint(fp);
        GlassCore::TabControl::OnRootWmThemeChangedForTabChroma(nullptr);
        GlassCore::ExplorerFrameControl::SyncExplorerFrameBackdropHookFromRegistry();
        DebugLog(DBG_IMPORTANT,
            L"[GlassCore][Root] ENABLE: ReapplyOpenRootBackdrops wave=%u RootBackdropMode=%u (process-wide)",
            wave,
            fp.rootBackdropMode);
    }

    void OnRootDetach(HWND hRoot)
    {
        // Не требовать Full: live AttachList downgrade вызывает DropEffect после SetInjectionMode(non-Full).

        if (Shared::RootBackdropPolicy::IsHwndBackdropExempt(hRoot))
        {
            Shared::RootBackdropPolicy::NotifyGlassClearedRootBackdrop(hRoot);
            return;
        }

        const bool preserveWin10ExplorerChrome =
            Shared::RootBackdropPolicy::ShouldPreserveWin10ExplorerChromeForOpenGlass(hRoot);
        const bool win10ExplorerRoot =
            Shared::SystemHelper::g_buildNumber < 22000
            && Shared::RootBackdropPolicy::IsFileExplorerShellRootHwnd(hRoot);
        if (win10ExplorerRoot)
        {
            // Glass включил Win10 DWM blur для root backdrop. На detach снимаем этот эффект,
            // не трогая настройки nonclient frame, которыми владеет OpenGlass.
            (void)ClearGlassOwnedWin10DwmBlur(hRoot);
        }
        if (preserveWin10ExplorerChrome)
        {
            RelinquishGlassRootToOpenGlass(hRoot);
            return;
        }

        if (IsWin11FileExplorerShellRoot(hRoot)
            && (Shared::RootBackdropPolicy::DidGlassApplyRootBackdrop(hRoot)
                || GlassCore::ExplorerFrameControl::DidExplorerIATExtendApply(hRoot)))
        {
            RestoreWin11ExplorerStockFrame(hRoot);
            Shared::RootBackdropPolicy::NotifyGlassClearedRootBackdrop(hRoot);
            RemoveRootSwcaApplyCacheEntry(hRoot);
            return;
        }

        if (!Shared::RootBackdropPolicy::DidGlassApplyRootBackdrop(hRoot))
            return;

        const bool isTray = IsShellTrayWindowClass(hRoot);

        GlassCore::Settings::DropEffect(
            isTray ? GlassCore::Settings::kTrayRegistryPart : GlassCore::Settings::kRootRegistryPart,
            hRoot);

        // Win11 tray: не снимать BlurBehind/ExtendFrame — лишний «глухой» HWND
        // при уже выставленном SWCA Transparent.
        // Win10 (<22000) Explorer / Tray: SWCA не расширяет DWM margins, а сброс
        // ExtendFrameIntoClientArea({0,0,0,0}) уничтожает расширенный заголовок UIRibbon (кнопки окна).
        if (Shared::SystemHelper::g_buildNumber < 22000)
            RemovePropW(hRoot, kWin10DwmBlurAppliedProp);

        const bool skipFrameReset =
            (isTray && Shared::SystemHelper::g_buildNumber >= 22000)
            || (Shared::SystemHelper::g_buildNumber < 22000
                && (isTray || Shared::RootBackdropPolicy::IsFileExplorerShellRootHwnd(hRoot)));
        if (!skipFrameReset)
        {
            (void)Shared::WinApiUtils::EnableBlurBehindWindow(hRoot, false);
            (void)Shared::WinApiUtils::ExtendFrameIntoEntireClientArea(hRoot, false);
        }

        if (!isTray)
        {
            constexpr DWORD DWMWA_SYSTEMBACKDROP_TYPE_ATTR = 38;
            DWORD backdropType = 0;
            if (SUCCEEDED(DwmGetWindowAttribute(hRoot, DWMWA_SYSTEMBACKDROP_TYPE_ATTR,
                                                 &backdropType, sizeof(backdropType))))
            {
                DwmSetWindowAttribute(hRoot, DWMWA_SYSTEMBACKDROP_TYPE_ATTR,
                                      &backdropType, sizeof(backdropType));
            }
            if (Shared::SystemHelper::g_buildNumber >= 22000
                && Shared::RootBackdropPolicy::IsFileExplorerShellRootHwnd(hRoot))
            {
                RestoreWin11ExplorerStockFrame(hRoot);
            }
            DebugLog(L"[GlassCore][Root] OnRootDetach: hwnd=0x%p backdropType=%u", hRoot, backdropType);
        }
        else
        {
            if (Shared::SystemHelper::g_buildNumber < 22000)
            {
                DestroyWin10TrayBorderOverlay(hRoot);
            }
            DebugLog(L"[GlassCore][Root] OnRootDetach (Tray): hwnd=0x%p", hRoot);
        }

        if (Shared::SystemHelper::g_buildNumber < 22000)
        {
            Shared::SwcaBackdrop::ClearWin10AccentBlurRectCache(hRoot);
        }
        Shared::RootBackdropPolicy::NotifyGlassClearedRootBackdrop(hRoot);
        RemoveRootSwcaApplyCacheEntry(hRoot);

        if (isTray && Shared::SystemHelper::g_buildNumber < 22000 && IsWindow(hRoot))
        {
            // Возврат стокового бэкдропа панели задач Win10 (паритет TranslucentTB).
            PostMessageW(hRoot, WM_DWMCOMPOSITIONCHANGED, 1, 0);
        }
    }

    void ApplyRootLiveCompositionForHwnd(HWND hRoot, bool isActive) noexcept
    {
        if (ShouldSkipRoot(hRoot))
            return;
        if (Shared::RootBackdropPolicy::IsHwndBackdropExempt(hRoot))
            return;
        if (Shared::RootBackdropPolicy::ShouldPreserveWin10ExplorerChromeForOpenGlass(hRoot))
        {
            RelinquishGlassRootToOpenGlass(hRoot);
            return;
        }

        if (IsShellTrayWindowClass(hRoot))
        {
            ApplyRootSwcaBackdrop(hRoot, isActive);
            // Панель задач: тот же толчок композиции на Win10 (см. ветку SWCA ниже).
            if (Shared::SystemHelper::g_buildNumber < 22000)
            {
                Shared::SwcaBackdrop::SyncWin10AccentBlurRect(
                    hRoot, /*reset=*/false, /*force=*/true, /*log=*/false);
            }
            return;
        }

        const bool darkMode = Shared::ThemeHelper::ResolveEffectiveDarkMode();
        GlassCore::Settings::WindowBackdropEffectContext backdrop{};
        GlassCore::Settings::QueryRootBackdropEffectContext(darkMode, isActive, backdrop);

        if (backdrop.rootBackdropMode == GlassCore::Settings::kRootBackdropModeOff)
            return;

        if (backdrop.rootBackdropMode == GlassCore::Settings::kRootBackdropModeDwm)
        {
            GlassCore::Settings::BorderContext border{};
            GlassCore::Settings::QueryRootBorderContext(darkMode, isActive, border);
            GlassCore::Settings::ApplyBorderEffect(hRoot, darkMode, border);
            DebugLog(DBG_IMPORTANT,
                L"[GlassCore][Root] LiveComposition DWM border hwnd=0x%p active=%u color=0x%08X "
                L"useDefault=%u useNone=%u corner=%u",
                hRoot,
                isActive ? 1u : 0u,
                border.color,
                border.colorUseDefault ? 1u : 0u,
                border.colorUseNone ? 1u : 0u,
                static_cast<unsigned>(border.cornerType));
            return;
        }

        if (backdrop.rootBackdropMode == GlassCore::Settings::kRootBackdropModeSwca)
        {
            ApplyRootSwcaBackdrop(hRoot, isActive);
            // Win10 (<22000): udwm отдаёт новый SWCA-тинт в композицию после пересборки accent
            // через DwmpUpdateAccentBlurRect. Активное окно перерисовывается само, а НЕактивное
            // без этого остаётся на прежнем тинте до активации — live-reload «не доходит»
            // до неактивных окон. Для окон без blur-rect prop вызов — no-op.
            if (Shared::SystemHelper::g_buildNumber < 22000)
            {
                Shared::SwcaBackdrop::SyncWin10AccentBlurRect(
                    hRoot, /*reset=*/false, /*force=*/true, /*log=*/false);
            }
        }
    }

    bool ApplyRootBackdropPolicyForHwnd(HWND hRoot, bool isActive) noexcept
    {
        if (ShouldSkipRoot(hRoot))
            return false;
        if (Shared::RootBackdropPolicy::IsHwndBackdropExempt(hRoot))
            return false;

        if (IsShellTrayWindowClass(hRoot))
            return ApplyRootSwcaBackdrop(hRoot, isActive);

        const bool darkMode = Shared::ThemeHelper::ResolveEffectiveDarkMode();
        GlassCore::Settings::WindowBackdropEffectContext backdrop{};
        GlassCore::Settings::QueryRootBackdropEffectContext(darkMode, isActive, backdrop);

        if (backdrop.rootBackdropMode == GlassCore::Settings::kRootBackdropModeOff)
        {
            if (Shared::RootBackdropPolicy::DidGlassApplyRootBackdrop(hRoot))
            {
                OnRootDetach(hRoot);
                return true;
            }
            return false;
        }

        if (backdrop.rootBackdropMode == GlassCore::Settings::kRootBackdropModeDwm)
        {
            OnRootDwmBackdropApplyImpl(hRoot, isActive);
            return true;
        }

        if (backdrop.rootBackdropMode == GlassCore::Settings::kRootBackdropModeSwca)
            return ApplyRootSwcaBackdrop(hRoot, isActive);

        return false;
    }

    void ApplyRootBackdropPolicyTransitionForHwnd(HWND hRoot) noexcept
    {
        if (!hRoot || !IsWindow(hRoot))
            return;
        if (Shared::RootBackdropPolicy::IsHwndBackdropExempt(hRoot))
            return;

        const bool isTray = IsShellTrayWindowClass(hRoot);
        const bool preserveWin10ExplorerChrome =
            Shared::RootBackdropPolicy::ShouldPreserveWin10ExplorerChromeForOpenGlass(hRoot);

        // Tray игнорирует NoBackdrop, но не InjectionMode; root — Full + NoBackdrop.
        const bool allowed = isTray
            ? IsFullInjectionMode()
            : IsRootGlassVisualsAllowed();
        GlassShared::GlassMarkRootBackdropAllowed(hRoot, allowed);

        const bool isActive = [&]() noexcept -> bool {
            const HWND fg = GetForegroundWindow();
            if (!fg)
                return false;
            const HWND rWnd = GetAncestor(hRoot, GA_ROOT);
            const HWND rFg = GetAncestor(fg, GA_ROOT);
            return rWnd && rWnd == rFg;
        }();

        if (!allowed)
        {
            // Сначала teardown: нельзя снимать Glass applied-state marker до очистки DWM blur,
            // даже если nonclient chrome Explorer остаётся под управлением OpenGlass.
            if (preserveWin10ExplorerChrome
                || Shared::RootBackdropPolicy::DidGlassApplyRootBackdrop(hRoot)
                || GetPropW(hRoot, kWin10DwmBlurAppliedProp) != nullptr)
            {
                OnRootDetach(hRoot);
            }
            if (!IsWin11FileExplorerShellRoot(hRoot))
            {
                const UINT rdwFlags =
                    RDW_INVALIDATE | RDW_ERASE | RDW_ALLCHILDREN
                    | (preserveWin10ExplorerChrome ? 0u : RDW_FRAME);
                RedrawWindow(hRoot, nullptr, nullptr, rdwFlags);
            }
            return;
        }

        if (preserveWin10ExplorerChrome)
            RelinquishGlassRootToOpenGlass(hRoot);

        // Apply-path: Full + layered guard.
        if (ShouldSkipRoot(hRoot))
            return;

        ApplyRootBackdropPolicyForHwnd(hRoot, isActive);
        if (!IsWin11FileExplorerShellRoot(hRoot))
        {
            const bool skipWin10SwcaNcFrameRedraw =
                Shared::SystemHelper::g_buildNumber < 22000
                && Shared::RootPolicyQuery::UsesSwcaBackdrop();
            const UINT rdwFlags = (skipWin10SwcaNcFrameRedraw || preserveWin10ExplorerChrome)
                ? (RDW_INVALIDATE | RDW_ERASE | RDW_ALLCHILDREN)
                : (RDW_INVALIDATE | RDW_ERASE | RDW_ALLCHILDREN | RDW_FRAME);
            RedrawWindow(hRoot, nullptr, nullptr, rdwFlags);
        }
    }

    void SyncOpenGlassParameters() noexcept
    {
        if (SyncOpenGlassFromRootGradients())
        {
            DebugLog(DBG_IMPORTANT, L"[GlassCore][Root] OpenGlass sync: значения обновлены");
        }
    }

    void ReapplyOpenRootBackdrops() noexcept
    {
        // LogViewer: локальный GlassCore/WndCompat не участвует в platform-wide sweep.
        if (ProcessBlockList::IsCurrentProcessLogViewerHost())
            return;

        SetNextRootSwcaApplyReason(L"REAPPLY");
        ClearRootSwcaApplyCache();
        Shared::RootPolicyQuery::RefreshRootBackdropPolicyCache();
        SyncOpenGlassParameters();

        GlassCore::ModuleHandler::ScanBackdropScopedModules(
            IsRootGlassVisualsAllowed());
        if (!IsRootGlassVisualsAllowed())
            GlassCore::ScrollBarTheme::ShutdownComctlScrollBarIat();
        if (IsRootGlassVisualsAllowed())
            GlassCore::ExplorerFrameControl::SyncExplorerFrameBackdropHookFromRegistry();

        if (Detail::g_trackedRootsBackdropApplier)
            Detail::g_trackedRootsBackdropApplier();
        else
        {
            using TrackedApplierFn = void(WINAPI*)() noexcept;
            using MarshalFn = void(WINAPI*)(HWND) noexcept;

            TrackedApplierFn pfnApplier = nullptr;
            MarshalFn pfnMarshal = nullptr;
            if (const HMODULE hWndCompat = GetModuleHandleW(L"WndCompat.dll"))
            {
                pfnApplier = reinterpret_cast<TrackedApplierFn>(
                    GetProcAddress(hWndCompat, "WndCompat_ApplyBackdropPolicyToTrackedRoots"));
                pfnMarshal = reinterpret_cast<MarshalFn>(
                    GetProcAddress(hWndCompat, "WndCompat_MarshalApplyRootBackdropReapplyForHwnd"));
            }

            if (pfnApplier)
            {
                pfnApplier();
            }
            else
            {
                const auto hwnds = Shared::RootBackdropPolicy::SnapshotGlassAppliedRootHwnds();
                for (HWND hRoot : hwnds)
                {
                    if (!hRoot || !IsWindow(hRoot))
                        continue;
                    if (pfnMarshal)
                        pfnMarshal(hRoot);
                    else
                        ApplyRootBackdropPolicyTransitionForHwnd(hRoot);
                }
            }
        }

        if (!IsRootGlassVisualsAllowed())
            GlassCore::ExplorerFrameControl::SyncExplorerFrameBackdropHookFromRegistry();

        if (!IsRootGlassVisualsAllowed())
        {
            TriggerExplorerShellChromeRedrawAll();
            TriggerExplorerShellRootRedrawAll();

            using PostRedrawFn = void(WINAPI*)() noexcept;
            if (const HMODULE hEc = GetModuleHandleW(L"ExplorerCompat.dll"))
            {
                const auto pfnPostRedraw = reinterpret_cast<PostRedrawFn>(
                    GetProcAddress(hEc, "ExplorerCompat_PostLiveDisableChromeRedraw"));
                if (pfnPostRedraw)
                    pfnPostRedraw();
            }
        }

        RememberReapplyFingerprint(BuildReapplyPolicyFingerprint());

        const auto appliedRoots = Shared::RootBackdropPolicy::SnapshotGlassAppliedRootHwnds();
        DebugLog(DBG_IMPORTANT,
            L"[GlassCore][Root] ReapplyOpenRootBackdrops: sweep done RootBackdropMode=%u glassAppliedRoots=%zu",
            Shared::RootPolicyQuery::ReadRootBackdropMode(),
            appliedRoots.size());
    }

    void ReapplyTrayRootSwcaAfterTaskbarAccent(HWND hTrayRoot) noexcept
    {
        if (!hTrayRoot || !IsWindow(hTrayRoot))
            return;
        if (!IsFullInjectionMode())
            return;
        if (ShouldSkipRoot(hTrayRoot))
            return;
        if (!IsShellTrayWindowClass(hTrayRoot))
            return;
        if (Shared::RootBackdropPolicy::IsHwndBackdropExempt(hTrayRoot))
            return;
        if (!Shared::RootBackdropPolicy::DidGlassApplyRootBackdrop(hTrayRoot))
            return;

        const bool foregroundMatch = [&]() noexcept -> bool {
            const HWND fg = GetForegroundWindow();
            if (!fg)
                return false;
            const HWND rWnd = GetAncestor(hTrayRoot, GA_ROOT);
            const HWND rFg  = GetAncestor(fg, GA_ROOT);
            return rWnd && rWnd == rFg;
        }();

        ApplyRootSwcaBackdrop(hTrayRoot, foregroundMatch);
    }
}

extern "C" __declspec(dllexport) void WINAPI GlassCore_ReapplyOpenRootBackdrops() noexcept
{
    GlassCore::Root::ReapplyOpenRootBackdrops();
}

extern "C" __declspec(dllexport) void WINAPI GlassCore_ResetReapplyFingerprint() noexcept
{
    GlassCore::Root::ResetReapplyFingerprint();
}

extern "C" __declspec(dllexport) void WINAPI GlassCore_SetNextRootSwcaApplyReason(const wchar_t* reason) noexcept
{
    GlassCore::Root::SetNextRootSwcaApplyReason(reason);
}

extern "C" __declspec(dllexport) void WINAPI GlassCore_SyncExplorerFrameBackdropHookFromRegistry() noexcept
{
    GlassCore::ExplorerFrameControl::SyncExplorerFrameBackdropHookFromRegistry();
}

extern "C" __declspec(dllexport) void WINAPI GlassCore_BeginExplorerShellChromeRestore() noexcept
{
    GlassCore::ExplorerFrameControl::BeginExplorerShellChromeRestore();
}

extern "C" __declspec(dllexport) void WINAPI GlassCore_SetInjectionMode(DWORD mode) noexcept
{
    GlassCore::Root::SetInjectionMode(mode);
}

extern "C" __declspec(dllexport) void WINAPI GlassCore_RegisterTrackedRootsBackdropApplier(
    void (WINAPI* fn)() noexcept) noexcept
{
    GlassCore::Root::RegisterTrackedRootsBackdropApplier(fn);
}

extern "C" __declspec(dllexport) void WINAPI GlassCore_RegisterRootIsAttachedQuery(
    bool (WINAPI* fn)(HWND) noexcept) noexcept
{
    GlassCore::Root::RegisterRootIsAttachedQuery(fn);
}

extern "C" __declspec(dllexport) void WINAPI GlassCore_RegisterRootAttachRequest(
    void (WINAPI* fn)(HWND) noexcept) noexcept
{
    GlassCore::Root::RegisterRootAttachRequest(fn);
}

extern "C" __declspec(dllexport) BOOL WINAPI GlassCore_IsExplorerAuxiliaryRootHwnd(HWND hRoot) noexcept
{
    return GlassCore::Root::IsExplorerAuxiliaryRootHwnd(hRoot) ? TRUE : FALSE;
}

extern "C" __declspec(dllexport) BOOL WINAPI GlassCore_ShouldApplyRootSwcaOnShowWindow(HWND hRoot) noexcept
{
    return GlassCore::Root::ShouldApplyRootSwcaOnShowWindow(hRoot) ? TRUE : FALSE;
}

extern "C" __declspec(dllexport) void WINAPI GlassCore_RemoveRootSwcaApplyCacheEntry(HWND hRoot) noexcept
{
    GlassCore::Root::RemoveRootSwcaApplyCacheEntry(hRoot);
}

extern "C" __declspec(dllexport) void WINAPI GlassCore_ApplyRootBackdropPolicyTransitionForHwnd(
    HWND hRoot) noexcept
{
    GlassCore::Root::ApplyRootBackdropPolicyTransitionForHwnd(hRoot);
}
