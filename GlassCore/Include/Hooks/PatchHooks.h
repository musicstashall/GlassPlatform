#pragma once
#include <windows.h>

#include <GlassPatch.h>
#include <Hooks/RootGdiHooks.h>

#include <string>
#include <vector>

// Патчевые хуки GlassCore (IAT-only): включённые *.glasspatch (включая
// temp.* в Enabled) сопоставляются с HWND; выбранные в патче API/режимы/
// caller-модули превращаются в IAT-слоты Root-хуков и активные режимы для
// тел Root_My*. Готовых классовых профилей нет.
namespace GlassCore::PatchHooks
{
    struct ResolvedHook
    {
        void* module = nullptr;
        size_t ohk = 0;
        bool paint = true;
        bool dc = true;
        GlassShared::GlassPatchSessionKind session = GlassShared::GlassPatchSessionKind::Paint;
        bool custom = false; // слот CustomHooks (DrawThemeText, TabbedTextOut*)
        GlassShared::GlassPatchApiKind kind = GlassShared::GlassPatchApiKind::Text;
        GlassShared::GlassPatchFillMode mode = GlassShared::GlassPatchFillMode::Black;
        std::wstring api;
        bool alphaText = false;
        GlassShared::GlassPatchHookConditions conditions;
    };

    struct HookRuntimeInfo
    {
        bool alphaText = false;
        GlassShared::GlassPatchHookConditions conditions;
    };

    [[nodiscard]] bool ResolveHooks(HWND hwnd, std::vector<ResolvedHook>& out) noexcept;

    // Только хуки одной сессии (PatchProvider, этап 4).
    [[nodiscard]] bool ResolveHooksForSession(HWND hwnd, GlassShared::GlassPatchSessionKind session,
                                              std::vector<ResolvedHook>& out) noexcept;

    // Активное состояние по сессиям: сессии независимы, одна не сносит
    // другую (paint/postpaint/getdc/compatdc).
    void RegisterActiveSession(HWND hwnd, GlassShared::GlassPatchSessionKind session,
                               const std::vector<ResolvedHook>& hooks) noexcept;
    void UnregisterActiveSession(HWND hwnd, GlassShared::GlassPatchSessionKind session) noexcept;

    [[nodiscard]] bool IsActive(HWND hwnd, size_t ohk) noexcept;
    [[nodiscard]] bool GetActiveMode(
        HWND hwnd, size_t ohk, GlassShared::GlassPatchFillMode& mode) noexcept;
    [[nodiscard]] bool GetActiveBackgroundMode(
        HWND hwnd, GlassShared::GlassPatchFillMode& mode) noexcept;
    // Дешёвый гейт фазы 6: один shared-lock + поиск по ohk; аллокаций нет.
    [[nodiscard]] bool GetActiveHookInfo(HWND hwnd, size_t ohk, HookRuntimeInfo& out) noexcept;
}
