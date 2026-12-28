#include "SharedPch.h"
#include "GlassSync.h"
#include <GlassHostRegistry.h>

#include <shared_mutex>
#include <unordered_map>

namespace Shared::GlassHostRegistry
{
    namespace
    {
        GlassRWMutex g_mutex;
        std::unordered_map<HWND, std::uint32_t> g_flagsByHwnd;
    }

    void Remove(HWND hWnd) noexcept
    {
        if (!hWnd)
            return;
        GlassUniqueLock lock(g_mutex);
        (void)g_flagsByHwnd.erase(hWnd);
    }

    bool IsSubtreeGlassDisabled(HWND hTopLevel) noexcept
    {
        if (!hTopLevel)
            return false;
        GlassSharedLock lock(g_mutex);
        const auto it = g_flagsByHwnd.find(hTopLevel);
        if (it == g_flagsByHwnd.end())
            return false;
        return (it->second & kSubtreeGlassDisabled) != 0;
    }

    void MarkSubtreeGlassDisabled(HWND hTopLevel) noexcept
    {
        if (!hTopLevel)
            return;
        GlassUniqueLock lock(g_mutex);
        g_flagsByHwnd[hTopLevel] |= kSubtreeGlassDisabled;
    }
}
