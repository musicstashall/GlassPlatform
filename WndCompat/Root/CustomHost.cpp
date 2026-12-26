#include "WndPch.h"
#include "CustomHost.h"
#include <WndCompat.h>
#include <GlassControlKind.h>
#include <GlassBackdropMark.h>

namespace WndCompat
{
    void CustomRoot_Attach(HWND hRoot)
    {
        if (!IsWindow(hRoot))
            return;
        GlassShared::GlassMarkWindow(hRoot, GlassShared::GlassControlKind::Custom);
        if (GlassShared::GlassIsBackdropAllowedForHwnd(hRoot))
            WndCompat::RegisterThemedChromeClientWithGlassCore(hRoot);
        DebugLog(L"[WndCompat][Custom] CustomRoot_Attach: hwnd=0x%p", hRoot);
    }
}
