#include "WndPch.h"
#include "GlassSync.h"
#include "WndCompat.h"

#include "KbxLabelSubclass.h"
#include <GlassMessages.h>
#include <TooltipEventProvider.h>
#include <Helpers/SwcaBackdrop.h>
#include <Helpers/SystemHelper.h>
#include <dwmapi.h>
#include <Tracker/WinEventHandler.h>

#include <algorithm>
#include <mutex>
#include <vector>

#pragma comment(lib, "dwmapi.lib")

namespace
{
    GlassMutex g_kbxMutex;
    std::vector<HWND> g_kbxWindows;

    void KbxLabel_RemoveFromList(HWND hWnd)
    {
        GlassLockGuard lock(g_kbxMutex);
        g_kbxWindows.erase(
            std::remove(g_kbxWindows.begin(), g_kbxWindows.end(), hWnd),
            g_kbxWindows.end());
    }

    [[nodiscard]] bool KbxLabel_IsTrackedInternal(HWND hWnd)
    {
        GlassLockGuard lock(g_kbxMutex);
        return std::find(g_kbxWindows.begin(), g_kbxWindows.end(), hWnd) != g_kbxWindows.end();
    }

    // Вызывается строго на потоке-владельце hWnd ПОСЛЕ RemoveWindowSubclass.
    void RestoreDetachedKbxLabelWindow(HWND hWnd) noexcept
    {
        if (!hWnd || !IsWindow(hWnd))
            return;

        const WndCompat::Tooltip::TooltipEventProvider* const p = WndCompat::Tooltip::GetTooltipEventProvider();
        const bool shutdown = WndCompat::IsShuttingDown();
        bool restoredViaCore = false;

        if (p && p->OnKbxLabelSubclassDetached)
        {
            p->OnKbxLabelSubclassDetached(hWnd, static_cast<BOOL>(shutdown));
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

            InvalidateRect(hWnd, nullptr, TRUE);
        }

        DebugLog(DBG_IMPORTANT,
            L"[WndCompat][KbxLabel] RestoreDetachedKbxLabelWindow: hwnd=0x%p viaCore=%d shutdown=%d",
            hWnd, restoredViaCore ? 1 : 0, shutdown ? 1 : 0);
    }

    LRESULT CALLBACK KbxLabelSubclassProc(
        HWND hWnd, UINT uMsg, WPARAM wParam, LPARAM lParam,
        UINT_PTR uIdSubclass, DWORD_PTR dwRefData)
    {
        (void)uIdSubclass;
        (void)dwRefData;
        const WndCompat::Tooltip::TooltipEventProvider* const p = WndCompat::Tooltip::GetTooltipEventProvider();

        if (uMsg == WndCompat::WM_GLASS_DETACH_KBXLABEL)
        {
            WndCompat::UnregisterTextGlowClientWithGlassCore(hWnd);
            KbxLabel_RemoveFromList(hWnd);
            RemoveWindowSubclass(hWnd, KbxLabelSubclassProc, WndCompat::kKbxLabelSubclassId);
            RestoreDetachedKbxLabelWindow(hWnd);
            if (wParam != 0)
                WndCompat::WinEventHook_SignalDetachComplete();
            return 0;
        }

        if (uMsg == WM_NCDESTROY)
        {
            WndCompat::UnregisterTextGlowClientWithGlassCore(hWnd);
            KbxLabel_RemoveFromList(hWnd);
            RemoveWindowSubclass(hWnd, KbxLabelSubclassProc, WndCompat::kKbxLabelSubclassId);
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        if (WndCompat::IsShuttingDown())
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);

        if (uMsg == WM_PAINT)
        {
            if (p && p->OnKbxLabelPaintSessionBegin && p->OnKbxLabelPaintSessionEnd)
            {
                p->OnKbxLabelPaintSessionBegin(hWnd);
                LRESULT const r = DefSubclassProc(hWnd, uMsg, wParam, lParam);
                p->OnKbxLabelPaintSessionEnd(hWnd);
                return r;
            }
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }
}

namespace WndCompat
{
    void KbxLabel_Attach(HWND hWnd)
    {
        if (!IsWindow(hWnd) || WndCompat::IsShuttingDown())
            return;

        const WndCompat::Tooltip::TooltipEventProvider* const p = WndCompat::Tooltip::GetTooltipEventProvider();
        if (!p || !p->IsTooltipIatReady || !p->IsTooltipIatReady())
            return;
        if (p->IsTooltipCustomizationDisabled && p->IsTooltipCustomizationDisabled())
            return;

        {
            GlassLockGuard lock(g_kbxMutex);
            if (std::find(g_kbxWindows.begin(), g_kbxWindows.end(), hWnd) != g_kbxWindows.end())
                return;
        }

        if (!SetWindowSubclass(hWnd, KbxLabelSubclassProc, kKbxLabelSubclassId, 0))
            return;

        {
            GlassLockGuard lock(g_kbxMutex);
            g_kbxWindows.push_back(hWnd);
        }

        WndCompat::RegisterTextGlowPopupClientWithGlassCore(hWnd, 0);

        if (p->OnKbxLabelSubclassAttached)
            p->OnKbxLabelSubclassAttached(hWnd);
    }

    bool KbxLabel_IsTracked(HWND hWnd)
    {
        return KbxLabel_IsTrackedInternal(hWnd);
    }

    void KbxLabel_Detach(HWND hWnd)
    {
        if (!IsWindow(hWnd) || !KbxLabel_IsTrackedInternal(hWnd))
            return;

        DWORD_PTR result = 0;
        if (GetWindowThreadProcessId(hWnd, nullptr) == GetCurrentThreadId())
            SendMessageW(hWnd, WM_GLASS_DETACH_KBXLABEL, 0, 0);
        else
            SendMessageTimeoutW(
                hWnd, WM_GLASS_DETACH_KBXLABEL, 0, 0,
                SMTO_ABORTIFHUNG, 1000, &result);
    }

    void KbxLabel_DetachAll()
    {
        std::vector<HWND> copy;
        {
            GlassLockGuard lock(g_kbxMutex);
            copy.swap(g_kbxWindows);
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
                    GetWindowSubclass(h, KbxLabelSubclassProc, kKbxLabelSubclassId, &refData) != FALSE;
                WndCompat::UnregisterTextGlowClientWithGlassCore(h);
                if (hadSubclass)
                    RemoveWindowSubclass(h, KbxLabelSubclassProc, kKbxLabelSubclassId);
                RestoreDetachedKbxLabelWindow(h);
                ++sameOk;
            }
            else
            {
                WinEventHook_RegisterPendingDetach();
                const BOOL posted = PostMessageW(h, WM_GLASS_DETACH_KBXLABEL, 1, 0);
                if (!posted)
                {
                    WinEventHook_SignalDetachComplete();
                    ++postFailed;
                    DebugLog(DBG_IMPORTANT,
                        L"[WndCompat][KbxLabel] KbxLabel_DetachAll: PostMessageW FAILED for 0x%p", h);
                }
                else
                {
                    ++crossPosted;
                }
            }
        }

        DebugLog(DBG_IMPORTANT,
            L"[WndCompat][KbxLabel] KbxLabel_DetachAll: отслеживалось %zu hwnd, поток=%u, "
            L"sameOk=%u crossPosted=%u postFailed=%u",
            copy.size(), static_cast<unsigned>(selfTid), sameOk, crossPosted, postFailed);
    }

    bool KbxLabel_ForceDetachSubclass(HWND hWnd) noexcept
    {
        if (!hWnd || !IsWindow(hWnd))
            return false;
        if (GetWindowThreadProcessId(hWnd, nullptr) != GetCurrentThreadId())
            return false;

        DWORD_PTR refData = 0;
        if (!GetWindowSubclass(hWnd, KbxLabelSubclassProc, kKbxLabelSubclassId, &refData))
            return false;

        WndCompat::UnregisterTextGlowClientWithGlassCore(hWnd);
        KbxLabel_RemoveFromList(hWnd);
        if (!RemoveWindowSubclass(hWnd, KbxLabelSubclassProc, kKbxLabelSubclassId))
            return false;

        RestoreDetachedKbxLabelWindow(hWnd);
        return true;
    }
}
