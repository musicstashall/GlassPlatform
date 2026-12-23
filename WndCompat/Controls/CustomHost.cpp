#include "WndPch.h"
#include "CustomHost.h"
#include <WndCompat.h>
#include <GlassControlKind.h>
#include <GlassBackdropMark.h>
#include "Tracker/WinEventHandler.h"

#include <mutex>
#include <vector>

namespace
{
    std::vector<HWND> g_customWindows;
    std::mutex g_customMutex;
}

namespace WndCompat
{
    void Custom_Attach(HWND hWnd)
    {
        if (!IsWindow(hWnd) || WinEventHook_GetMode() != Shared::InjectionMode::Full)
            return; // PopupOnly: Custom только для popup (D8)
        GlassShared::GlassMarkWindow(hWnd, GlassShared::GlassControlKind::Custom);
        {
            std::lock_guard lock(g_customMutex);
            if (std::find(g_customWindows.begin(), g_customWindows.end(), hWnd) != g_customWindows.end())
                return;
            g_customWindows.push_back(hWnd);
        }
        if (GlassShared::GlassIsBackdropAllowedForHwnd(hWnd))
            WndCompat::RegisterThemedChromeClientWithGlassCore(hWnd);
        DebugLog(L"[WndCompat][Custom] Custom_Attach: hwnd=0x%p", hWnd);
    }

    void Custom_Detach(HWND hWnd)
    {
        std::lock_guard lock(g_customMutex);
        g_customWindows.erase(std::remove(g_customWindows.begin(), g_customWindows.end(), hWnd),
                              g_customWindows.end());
    }

    bool Custom_IsTracked(HWND hWnd) noexcept
    {
        std::lock_guard lock(g_customMutex);
        return std::find(g_customWindows.begin(), g_customWindows.end(), hWnd) != g_customWindows.end();
    }
}
