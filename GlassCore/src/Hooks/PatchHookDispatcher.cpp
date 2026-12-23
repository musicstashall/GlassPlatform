#include "CorePch.h"

#include <Hooks/PatchHookDispatcher.h>
#include <Hooks/RootGdiHooks.h>
#include <Hooks/CustomHooks.h>

namespace GlassCore::PatchHookDispatcher
{
    size_t EnableSession(HWND hwnd, GlassShared::GlassPatchSessionKind session,
                         const std::vector<PatchHooks::ResolvedHook>& hooks) noexcept
    {
        if (!hwnd || hooks.empty())
            return 0;
        size_t enabled = 0;
        for (const auto& h : hooks)
        {
            if (!h.module)
                continue;
            const bool ok = h.custom ? CustomHooks::EnableCustomHook(h.module, h.ohk, true)
                                     : Root::EnableRootHook(h.module, h.ohk, true);
            if (ok)
                ++enabled;
        }
        if (enabled != 0)
            PatchHooks::RegisterActiveSession(hwnd, session, hooks);
        return enabled;
    }

    void DisableSession(HWND hwnd, GlassShared::GlassPatchSessionKind session,
                        const std::vector<PatchHooks::ResolvedHook>& hooks) noexcept
    {
        if (!hwnd)
            return;
        for (auto it = hooks.rbegin(); it != hooks.rend(); ++it)
        {
            if (it->module)
            {
                if (it->custom)
                    CustomHooks::EnableCustomHook(it->module, it->ohk, false);
                else
                    Root::EnableRootHook(it->module, it->ohk, false);
            }
        }
        PatchHooks::UnregisterActiveSession(hwnd, session);
    }
}
