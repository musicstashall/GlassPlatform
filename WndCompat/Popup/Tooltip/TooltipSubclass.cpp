#include "WndPch.h"
#include "GlassSync.h"
#include "WndCompat.h"

#include "TooltipSubclass.h"
#include "DelphiHintPaint.h"
#include <GlassMessages.h>
#include <TooltipEventProvider.h>
#include <RegHelper.h>
#include <Helpers/SwcaBackdrop.h>
#include <Helpers/SystemHelper.h>
#include <CommCtrl.h>
#include <dwmapi.h>
#include <Tracker/WinEventHandler.h>

#include <algorithm>
#include <mutex>
#include <vector>

#pragma comment(lib, "dwmapi.lib")

namespace
{
    GlassMutex g_tooltipMutex;
    std::vector<HWND> g_tooltipWindows;

    // dwRefData сабкласса: окно подсказки VCL (THintWindow). Его рисует код EXE,
    // а не comctl32: стирание, рамку и WM_PAINT сначала получает GlassCore.
    constexpr DWORD_PTR kVclHintWindow = 1;

    [[nodiscard]] bool Tooltip_IsStandardAttachable(HWND hWnd) noexcept
    {
        WCHAR cn[256]{};
        const int nc = GetClassNameW(hWnd, cn, static_cast<int>(std::size(cn)));
        if (nc <= 0)
            return false;

        // MicrosoftWindowsTooltip (WinUI/оболочка) часто без классической visual theme на HWND.
        const bool isMsChrome = (_wcsicmp(cn, L"MicrosoftWindowsTooltip") == 0);
        if (!isMsChrome && !GetWindowTheme(hWnd))
            return false;

        const LONG st = static_cast<LONG>(GetWindowLongPtrW(hWnd, GWL_STYLE));
        if ((st & TTS_BALLOON) == TTS_BALLOON)
            return false;
        return true;
    }

    void Tooltip_RemoveFromList(HWND hWnd)
    {
        GlassLockGuard lock(g_tooltipMutex);
        g_tooltipWindows.erase(
            std::remove(g_tooltipWindows.begin(), g_tooltipWindows.end(), hWnd),
            g_tooltipWindows.end());
    }

    [[nodiscard]] bool Tooltip_IsTrackedInternal(HWND hWnd)
    {
        GlassLockGuard lock(g_tooltipMutex);
        return std::find(g_tooltipWindows.begin(), g_tooltipWindows.end(), hWnd) != g_tooltipWindows.end();
    }

    // Вызывается строго на потоке-владельце hWnd ПОСЛЕ RemoveWindowSubclass:
    // синхронные WM_NCCALCSIZE/WM_THEMECHANGED/TTM_UPDATE идут напрямую в штатный
    // обработчик без реентера в TooltipSubclassProc и без кросс-поточных блокировок.
    // Если провайдер GlassCore уже очищен (поздний доезд WM_GLASS_DETACH_TOOLTIP после
    // таймаута ожидания), WndCompat выполняет полный сброс через GlassShared самостоятельно.
    void RestoreDetachedTooltipWindow(HWND hWnd, bool vclHint) noexcept
    {
        if (!hWnd || !IsWindow(hWnd))
            return;

        const WndCompat::Tooltip::TooltipEventProvider* const p = WndCompat::Tooltip::GetTooltipEventProvider();
        const bool shutdown = WndCompat::IsShuttingDown();
        bool restoredViaCore = false;

        if (p && p->OnTooltipSubclassDetached)
        {
            p->OnTooltipSubclassDetached(hWnd, static_cast<BOOL>(shutdown));
            restoredViaCore = true;
        }
        else
        {
            Shared::SwcaBackdrop::SetImmersiveDarkMode(hWnd, FALSE);
            Shared::SwcaBackdrop::SetWindowBackdrop(hWnd, FALSE, 0, 0);
            Shared::SwcaBackdrop::ClearWin10AccentBlurRectCache(hWnd);

            if (Shared::SystemHelper::g_buildNumber >= 22000)
            {
                const DWM_WINDOW_CORNER_PREFERENCE corner = DWMWCP_DEFAULT;
                (void)DwmSetWindowAttribute(
                    hWnd, DWMWA_WINDOW_CORNER_PREFERENCE, &corner, sizeof(corner));
                const COLORREF defBorder = DWMWA_COLOR_DEFAULT;
                (void)DwmSetWindowAttribute(
                    hWnd, DWMWA_BORDER_COLOR, &defBorder, sizeof(defBorder));
            }

            SetWindowPos(hWnd, nullptr, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER |
                SWP_NOOWNERZORDER | SWP_DRAWFRAME | SWP_NOACTIVATE);

            if (!vclHint)
            {
                SendMessageW(hWnd, WM_THEMECHANGED, 0, 0);
                SendMessageW(hWnd, TTM_UPDATE, 0, 0);
            }

            InvalidateRect(hWnd, nullptr, TRUE);
        }

        if (!vclHint && IsWindowVisible(hWnd))
        {
            HWND shadow = GetWindow(hWnd, GW_HWNDNEXT);
            WCHAR cn[32]{};
            if (shadow && GetClassNameW(shadow, cn, static_cast<int>(std::size(cn))) > 0
                && _wcsicmp(cn, L"SysShadow") == 0
                && !IsWindowVisible(shadow))
            {
                ShowWindow(shadow, SW_SHOWNA);
            }
        }

        DebugLog(DBG_IMPORTANT,
            L"[WndCompat][Tooltip] RestoreDetachedTooltipWindow: hwnd=0x%p vclHint=%d viaCore=%d shutdown=%d",
            hWnd, vclHint ? 1 : 0, restoredViaCore ? 1 : 0, shutdown ? 1 : 0);
    }

    LRESULT CALLBACK TooltipSubclassProc(
        HWND hWnd, UINT uMsg, WPARAM wParam, LPARAM lParam,
        UINT_PTR uIdSubclass, DWORD_PTR dwRefData)
    {
        (void)uIdSubclass;
        // WM_GLASS_DETACH_TOOLTIP и WM_NCDESTROY обрабатываются до шлюза IsShuttingDown:
        // ExecuteShutdownCore выставляет g_shuttingDown=true до Tooltip_DetachAll.
        const WndCompat::Tooltip::TooltipEventProvider* const p = WndCompat::Tooltip::GetTooltipEventProvider();
        const bool vclHint = (dwRefData == kVclHintWindow);

        if (uMsg == WndCompat::WM_GLASS_DETACH_TOOLTIP)
        {
            WndCompat::UnregisterTextGlowClientWithGlassCore(hWnd);
            Tooltip_RemoveFromList(hWnd);
            RemoveWindowSubclass(hWnd, TooltipSubclassProc, WndCompat::kTooltipSubclassId);
            RestoreDetachedTooltipWindow(hWnd, vclHint);
            if (wParam != 0)
                WndCompat::WinEventHook_SignalDetachComplete();
            return 0;
        }

        if (uMsg == WM_NCDESTROY)
        {
            WndCompat::UnregisterTextGlowClientWithGlassCore(hWnd);
            Tooltip_RemoveFromList(hWnd);
            RemoveWindowSubclass(hWnd, TooltipSubclassProc, WndCompat::kTooltipSubclassId);
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        if (WndCompat::IsShuttingDown())
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);

        if (uMsg == WM_WINDOWPOSCHANGED)
        {
            const WINDOWPOS& wp = *reinterpret_cast<WINDOWPOS*>(lParam);
            if (wp.flags & SWP_SHOWWINDOW)
            {
                LRESULT const r = DefSubclassProc(hWnd, uMsg, wParam, lParam);

                const bool disabled = p && p->IsTooltipCustomizationDisabled && p->IsTooltipCustomizationDisabled();
                if (!disabled && Shared::RegHelper::Get<DWORD>({ L"Tooltip" }, L"NoSystemDropShadow", 0) != 0)
                {
                    HWND shadow = GetWindow(hWnd, GW_HWNDNEXT);
                    WCHAR cn[32]{};
                    if (shadow && GetClassNameW(shadow, cn, static_cast<int>(std::size(cn)))
                        && _wcsicmp(cn, L"SysShadow") == 0)
                    {
                        ShowWindow(shadow, SW_HIDE);
                    }
                }

                return r;
            }
        }

        // Стирание и рамку окна подсказки VCL рисует GlassCore (прозрачная база):
        // родные обработчики VCL залили бы клиент цветом подсказки и обвели окно.
        if (vclHint && (uMsg == WM_ERASEBKGND || uMsg == WM_NCPAINT))
        {
            LRESULT answered{};
            if (WndCompat::TryHandleDelphiHintPaint(hWnd, uMsg, wParam, lParam, answered))
                return answered;
        }

        if (uMsg == WM_PAINT || uMsg == WM_PRINTCLIENT)
        {
            // WM_PAINT окна подсказки VCL идёт внутри сессии GlassCore; иначе и для
            // прочих тултипов — родной обработчик.
            const auto paint = [&]() -> LRESULT
            {
                LRESULT painted{};
                if (vclHint && WndCompat::TryHandleDelphiHintPaint(hWnd, uMsg, wParam, lParam, painted))
                    return painted;
                return DefSubclassProc(hWnd, uMsg, wParam, lParam);
            };

            bool broadcast = false;
            if (p && p->OnTooltipPaintSessionBegin && p->OnTooltipPaintSessionEnd)
            {
                broadcast = p->OnTooltipPaintSessionBegin(hWnd);
                LRESULT const r = paint();
                p->OnTooltipPaintSessionEnd(hWnd);
                if (broadcast)
                    WndCompat::Tooltip_BroadcastThemeChanged(hWnd);
                return r;
            }

            return paint();
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }
}

namespace WndCompat
{
    void Tooltip_BroadcastThemeChanged(HWND exceptHwnd)
    {
        std::vector<HWND> copy;
        {
            GlassLockGuard lock(g_tooltipMutex);
            copy = g_tooltipWindows;
        }

        for (HWND h : copy)
        {
            if (!h || h == exceptHwnd || !IsWindow(h))
                continue;
            PostMessageW(h, WM_THEMECHANGED, 0, 0);
            PostMessageW(h, TTM_UPDATE, 0, 0);
        }
    }

    void Tooltip_AttachIfNeeded(HWND hWnd)
    {
        if (!IsWindow(hWnd) || WndCompat::IsShuttingDown())
            return;

        const WndCompat::Tooltip::TooltipEventProvider* const p = WndCompat::Tooltip::GetTooltipEventProvider();
        if (!p || !p->IsTooltipIatReady || !p->IsTooltipIatReady())
            return;
        if (p->IsTooltipCustomizationDisabled && p->IsTooltipCustomizationDisabled())
            return;
        if (!Tooltip_IsStandardAttachable(hWnd))
            return;

        {
            GlassLockGuard lock(g_tooltipMutex);
            if (std::find(g_tooltipWindows.begin(), g_tooltipWindows.end(), hWnd) != g_tooltipWindows.end())
                return;
        }

        if (!SetWindowSubclass(hWnd, TooltipSubclassProc, kTooltipSubclassId, 0))
            return;

        {
            GlassLockGuard lock(g_tooltipMutex);
            g_tooltipWindows.push_back(hWnd);
        }

        WndCompat::RegisterTextGlowPopupClientWithGlassCore(hWnd, 0);

        if (p->OnTooltipSubclassAttached)
            p->OnTooltipSubclassAttached(hWnd);
    }

    void Tooltip_AttachHintWindow(HWND hWnd)
    {
        if (!IsWindow(hWnd) || WndCompat::IsShuttingDown())
            return;

        const WndCompat::Tooltip::TooltipEventProvider* const p = WndCompat::Tooltip::GetTooltipEventProvider();
        if (!p || !p->IsTooltipIatReady || !p->IsTooltipIatReady())
            return;
        if (p->IsTooltipCustomizationDisabled && p->IsTooltipCustomizationDisabled())
            return;

        {
            GlassLockGuard lock(g_tooltipMutex);
            if (std::find(g_tooltipWindows.begin(), g_tooltipWindows.end(), hWnd) != g_tooltipWindows.end())
                return;
        }

        if (!SetWindowSubclass(hWnd, TooltipSubclassProc, kTooltipSubclassId, kVclHintWindow))
            return;

        {
            GlassLockGuard lock(g_tooltipMutex);
            g_tooltipWindows.push_back(hWnd);
        }

        WndCompat::RegisterTextGlowPopupClientWithGlassCore(hWnd, 0);

        if (p->OnTooltipSubclassAttached)
            p->OnTooltipSubclassAttached(hWnd);
    }

    bool Tooltip_IsTracked(HWND hWnd)
    {
        return Tooltip_IsTrackedInternal(hWnd);
    }

    void Tooltip_Detach(HWND hWnd)
    {
        if (!IsWindow(hWnd) || !Tooltip_IsTrackedInternal(hWnd))
            return;

        DWORD_PTR result = 0;
        const DWORD wndTid = GetWindowThreadProcessId(hWnd, nullptr);
        if (wndTid == GetCurrentThreadId())
        {
            SendMessageW(hWnd, WM_GLASS_DETACH_TOOLTIP, 0, 0);
        }
        else
        {
            SendMessageTimeoutW(
                hWnd, WM_GLASS_DETACH_TOOLTIP, 0, 0,
                SMTO_ABORTIFHUNG, 1000, &result);
        }
    }

    void Tooltip_DetachAll()
    {
        std::vector<HWND> copy;
        {
            GlassLockGuard lock(g_tooltipMutex);
            copy.swap(g_tooltipWindows);
        }

        const DWORD selfTid = GetCurrentThreadId();
        unsigned sameOk = 0;
        unsigned crossPosted = 0;
        unsigned postFailed = 0;

        for (HWND h : copy)
        {
            if (!h || !IsWindow(h))
                continue;

            if (GetWindowThreadProcessId(h, nullptr) == selfTid)
            {
                DWORD_PTR refData = 0;
                const bool hadSubclass =
                    GetWindowSubclass(h, TooltipSubclassProc, kTooltipSubclassId, &refData) != FALSE;
                WndCompat::UnregisterTextGlowClientWithGlassCore(h);
                if (hadSubclass)
                    RemoveWindowSubclass(h, TooltipSubclassProc, kTooltipSubclassId);
                RestoreDetachedTooltipWindow(h, refData == kVclHintWindow);
                ++sameOk;
            }
            else
            {
                WinEventHook_RegisterPendingDetach();
                const BOOL posted = PostMessageW(h, WM_GLASS_DETACH_TOOLTIP, 1, 0);
                if (!posted)
                {
                    WinEventHook_SignalDetachComplete();
                    ++postFailed;
                    DebugLog(DBG_IMPORTANT,
                        L"[WndCompat][Tooltip] Tooltip_DetachAll: PostMessageW FAILED for 0x%p", h);
                }
                else
                {
                    ++crossPosted;
                }
            }
        }

        DebugLog(DBG_IMPORTANT,
            L"[WndCompat][Tooltip] Tooltip_DetachAll: отслеживалось %zu hwnd, поток=%u, "
            L"sameOk=%u crossPosted=%u postFailed=%u",
            copy.size(), static_cast<unsigned>(selfTid), sameOk, crossPosted, postFailed);
    }

    bool Tooltip_ForceDetachSubclass(HWND hWnd) noexcept
    {
        if (!hWnd || !IsWindow(hWnd))
            return false;
        if (GetWindowThreadProcessId(hWnd, nullptr) != GetCurrentThreadId())
            return false;

        DWORD_PTR refData = 0;
        if (!GetWindowSubclass(hWnd, TooltipSubclassProc, kTooltipSubclassId, &refData))
            return false;

        WndCompat::UnregisterTextGlowClientWithGlassCore(hWnd);
        Tooltip_RemoveFromList(hWnd);
        if (!RemoveWindowSubclass(hWnd, TooltipSubclassProc, kTooltipSubclassId))
            return false;

        RestoreDetachedTooltipWindow(hWnd, refData == kVclHintWindow);
        return true;
    }
}
