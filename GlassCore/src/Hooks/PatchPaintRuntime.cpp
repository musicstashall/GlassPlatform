#include "CorePch.h"

#include <Hooks/PatchPaintRuntime.h>

#include <Hooks/PatchHooks.h>
#include <Hooks/RootGdiHooks.h>

#include <mutex>
#include <unordered_map>
#include <vector>

// Реализация: см. PatchPaintRuntime.h. Все публичные функции noexcept:
// рантайм не вправе ронять целевой процесс при проблемах с патчем/хуками.
namespace GlassCore::PatchPaintRuntime
{
    namespace
    {
        std::mutex g_lock;
        std::unordered_map<HWND, std::vector<PatchHooks::ResolvedHook>> g_applied;

        void ReleaseLocked(HWND hwnd) noexcept
        {
            const auto it = g_applied.find(hwnd);
            if (it != g_applied.end())
            {
                for (const auto& h : it->second)
                    GlassCore::Root::EnableRootHook(h.module, h.ohk, false);
                g_applied.erase(it);
            }
            PatchHooks::UnregisterActive(hwnd);
        }
    }

    bool ApplyForHwnd(HWND hwnd) noexcept
    {
        if (!hwnd || !IsWindow(hwnd))
            return false;
        try
        {
            std::lock_guard lock(g_lock);
            ReleaseLocked(hwnd);

            std::vector<PatchHooks::ResolvedHook> resolved;
            if (!PatchHooks::ResolveHooks(hwnd, resolved) || resolved.empty())
            {
                PatchHooks::UnregisterActive(hwnd);
                return false;
            }

            for (const auto& h : resolved)
                GlassCore::Root::EnableRootHook(h.module, h.ohk, true);
            PatchHooks::RegisterActive(hwnd, resolved);
            g_applied[hwnd] = resolved;
            return true;
        }
        catch (...)
        {
            return false;
        }
    }

    void ReleaseForHwnd(HWND hwnd) noexcept
    {
        if (!hwnd)
            return;
        try
        {
            std::lock_guard lock(g_lock);
            ReleaseLocked(hwnd);
        }
        catch (...)
        {
        }
    }

    void ReleaseAll() noexcept
    {
        try
        {
            std::vector<HWND> keys;
            {
                std::lock_guard lock(g_lock);
                keys.reserve(g_applied.size());
                for (const auto& [hwnd, hooks] : g_applied)
                    keys.push_back(hwnd);
            }
            for (HWND hwnd : keys)
                ReleaseForHwnd(hwnd);
        }
        catch (...)
        {
        }
    }
}
