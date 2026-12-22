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
        GlassShared::GlassPatchHookRole role = GlassShared::GlassPatchHookRole::Text;
        GlassShared::GlassPatchBackgroundMode mode = GlassShared::GlassPatchBackgroundMode::OpaqueBlack;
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

    void RegisterActive(HWND hwnd, const std::vector<ResolvedHook>& hooks) noexcept;
    void UnregisterActive(HWND hwnd) noexcept;

    [[nodiscard]] bool IsActive(HWND hwnd, size_t ohk) noexcept;
    [[nodiscard]] bool GetActiveMode(
        HWND hwnd, size_t ohk, GlassShared::GlassPatchBackgroundMode& mode) noexcept;
    [[nodiscard]] bool GetActiveBackgroundMode(
        HWND hwnd, GlassShared::GlassPatchBackgroundMode& mode) noexcept;
    // Дешёвый гейт фазы 6: один shared-lock + поиск по ohk; аллокаций нет.
    [[nodiscard]] bool GetActiveHookInfo(HWND hwnd, size_t ohk, HookRuntimeInfo& out) noexcept;
}
