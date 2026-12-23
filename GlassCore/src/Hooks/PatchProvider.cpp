#include "CorePch.h"

#include <Hooks/PatchProvider.h>
#include <Hooks/PatchHookDispatcher.h>
#include <Hooks/PatchHookTable.h>
#include <Hooks/PatchHooks.h>
#include <Hooks/ApiProbe.h>
#include <Subsystems/PaintDispatcher.h>

#include <vector>

namespace GlassCore::PatchProvider
{
    namespace
    {
        struct SessionFrame
        {
            HWND hwnd = nullptr;
            GlassShared::GlassPatchSessionKind session = GlassShared::GlassPatchSessionKind::Paint;
            std::vector<PatchHooks::ResolvedHook> hooks;
            size_t enabled = 0;
        };

        // Стек сессий текущего потока (GUI-поток владельца окна), LIFO —
        // зеркало стека DC в PaintDispatcher.
        thread_local std::vector<SessionFrame> g_stack;

        void BeginSession(HWND hwnd, GlassShared::GlassPatchSessionKind session) noexcept
        {
            if (!hwnd || !IsWindow(hwnd))
                return;
            // Во время зонда (D7) патчевые IAT-хуки не включаем: отрисовка
            // исследуемого элемента не должна меняться сбором трассы.
            if (GlassCore::ApiProbe::IsActive())
                return;
            std::vector<PatchHooks::ResolvedHook> hooks;
            if (!PatchHooks::ResolveHooksForSession(hwnd, session, hooks) || hooks.empty())
                return;
            SessionFrame frame;
            frame.hwnd = hwnd;
            frame.session = session;
            frame.hooks = std::move(hooks);
            frame.enabled = PatchHookDispatcher::EnableSession(
                frame.hwnd, frame.session, frame.hooks);
            if (frame.enabled == 0)
                return;
            g_stack.push_back(std::move(frame));
        }

        // Снять верхнюю сессию только если она соответствует ожидаемой
        // (BeginPaint вернул NULL: диспетчер вызывает onEnd компенсаторно).
        void EndSession(HWND hwnd, GlassShared::GlassPatchSessionKind session) noexcept
        {
            if (g_stack.empty())
                return;
            SessionFrame& top = g_stack.back();
            if (top.hwnd != hwnd || top.session != session)
                return;
            PatchHookDispatcher::DisableSession(top.hwnd, top.session, top.hooks);
            g_stack.pop_back();
        }

        void OnBeginPaint(HWND hwnd, HMODULE /*callerModule*/) noexcept
        {
            BeginSession(hwnd, GlassShared::GlassPatchSessionKind::Paint);
        }

        void OnEndPaint(HWND hwnd, HMODULE /*callerModule*/) noexcept
        {
            // postpaint-хуки живут внутри paint-сессии: снимаем их вместе
            // с paint, если PostPaint не успел... на практике postpaint
            // включается в onAfterBeginPaint после BeginSession(Paint),
            // поэтому порядок стека: [Paint, PostPaint] — EndSession(Paint)
            // снимает только вершину; сначала снимаем PostPaint, если он
            // на вершине.
            if (!g_stack.empty() && g_stack.back().session == GlassShared::GlassPatchSessionKind::PostPaint &&
                g_stack.back().hwnd == hwnd)
                EndSession(hwnd, GlassShared::GlassPatchSessionKind::PostPaint);
            EndSession(hwnd, GlassShared::GlassPatchSessionKind::Paint);
        }

        bool OnAfterBeginPaint(HWND hwnd, HDC /*hdc*/, LPPAINTSTRUCT /*ps*/,
                               HMODULE /*callerModule*/) noexcept
        {
            BeginSession(hwnd, GlassShared::GlassPatchSessionKind::PostPaint);
            return false; // фон патч не очищает сам — только IAT-хуки сессии
        }

        void OnGetDC(HWND hwnd, HMODULE /*callerModule*/) noexcept
        {
            BeginSession(hwnd, GlassShared::GlassPatchSessionKind::GetDC);
        }

        void OnReleaseDC(HWND hwnd, HMODULE /*callerModule*/) noexcept
        {
            EndSession(hwnd, GlassShared::GlassPatchSessionKind::GetDC);
        }

        void OnCreateCompatDC(HWND hwnd, HMODULE /*callerModule*/) noexcept
        {
            BeginSession(hwnd, GlassShared::GlassPatchSessionKind::CompatDC);
        }

        void OnDeleteDC(HWND hwnd, HMODULE /*callerModule*/) noexcept
        {
            EndSession(hwnd, GlassShared::GlassPatchSessionKind::CompatDC);
        }
    } // namespace

    void Startup() noexcept
    {
        PatchHookTable::Build();
        GlassCore::PaintDispatcher::RegisterPaintProvider({ OnBeginPaint, OnEndPaint });
        GlassCore::PaintDispatcher::RegisterPostPaintProvider({ OnAfterBeginPaint });
        GlassCore::PaintDispatcher::RegisterGetDCProvider({ OnGetDC, OnReleaseDC });
        GlassCore::PaintDispatcher::RegisterCompatDCProvider({ OnCreateCompatDC, OnDeleteDC });
        DebugLog(DBG_IMPORTANT, L"[GlassCore][Patch][Provider] Startup: провайдеры сессий зарегистрированы");
    }

    void Shutdown() noexcept
    {
        // Снять все включённые в этом потоке сессии LIFO.
        while (!g_stack.empty())
        {
            SessionFrame frame = std::move(g_stack.back());
            g_stack.pop_back();
            PatchHookDispatcher::DisableSession(frame.hwnd, frame.session, frame.hooks);
        }
    }
}
