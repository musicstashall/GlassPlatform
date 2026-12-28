#include "WndPch.h"
#include "GlassSync.h"
#include "CustomHost.h"
#include <WndCompat.h>
#include <GlassControlKind.h>
#include <GlassBackdropMark.h>

#include <mutex>
#include <vector>

namespace
{
    std::vector<HWND> g_customPopupWindows;
    GlassMutex g_customPopupMutex;
}

namespace WndCompat
{
    void CustomPopup_Attach(HWND hWnd)
    {
        if (!IsWindow(hWnd))
            return;
        GlassShared::GlassMarkWindow(hWnd, GlassShared::GlassControlKind::Custom);
        {
            GlassLockGuard lock(g_customPopupMutex);
            if (std::find(g_customPopupWindows.begin(), g_customPopupWindows.end(), hWnd) != g_customPopupWindows.end())
                return;
            g_customPopupWindows.push_back(hWnd);
        }
        if (GlassShared::GlassIsBackdropAllowedForHwnd(hWnd))
            WndCompat::RegisterThemedChromeClientWithGlassCore(hWnd);
        DebugLog(L"[WndCompat][Custom] CustomPopup_Attach: hwnd=0x%p", hWnd);
    }

    void CustomPopup_Detach(HWND hWnd)
    {
        GlassLockGuard lock(g_customPopupMutex);
        g_customPopupWindows.erase(std::remove(g_customPopupWindows.begin(), g_customPopupWindows.end(), hWnd),
                                   g_customPopupWindows.end());
    }

    bool CustomPopup_IsTracked(HWND hWnd) noexcept
    {
        GlassLockGuard lock(g_customPopupMutex);
        return std::find(g_customPopupWindows.begin(), g_customPopupWindows.end(), hWnd) != g_customPopupWindows.end();
    }
}
