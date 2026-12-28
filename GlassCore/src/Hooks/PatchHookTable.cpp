#include "CorePch.h"

#include <Hooks/PatchHookTable.h>
#include <Hooks/RootGdiHooks.h>
#include <Hooks/CustomHooks.h>

#include <atomic>
#include <array>

namespace GlassCore::PatchHookTable
{
    namespace
    {
        struct Entry
        {
            std::wstring_view api;
            PatchHookSlot slot;
            GlassShared::GlassPatchApiKind kind;
        };

        // Единый источник истины — GlassPatchApiCatalog (GlassShared).
        // Здесь только отображение поддерживаемых платформой API на
        // OHK-слоты RootGdiHooks; ANSI-варианты намеренно не входят
        // (IAT-зависимости RootGdiHooks W-only, см. заголовок).
        inline constexpr std::array<Entry, 13> kTable{{
            { L"user32!FillRect", { false, Root::OHK_FILLRECT }, GlassShared::GlassPatchApiKind::Fill },
            { L"gdi32!PatBlt", { false, Root::OHK_PATBLT }, GlassShared::GlassPatchApiKind::Fill },
            { L"gdi32!ExtTextOutW", { false, Root::OHK_EXTTEXTOUT }, GlassShared::GlassPatchApiKind::Text },
            { L"user32!DrawTextW", { false, Root::OHK_DRAWTEXT }, GlassShared::GlassPatchApiKind::Text },
            { L"user32!DrawTextExW", { false, Root::OHK_DRAWTEXTEX }, GlassShared::GlassPatchApiKind::Text },
            { L"gdi32!TextOutW", { false, Root::OHK_TEXTOUT }, GlassShared::GlassPatchApiKind::Text },
            // GradientFill живёт в msimg32; gdi32! — алиас на тот же слот.
            { L"msimg32!GradientFill", { false, Root::OHK_GRADIENTFILL }, GlassShared::GlassPatchApiKind::Fill },
            { L"gdi32!GradientFill", { false, Root::OHK_GRADIENTFILL }, GlassShared::GlassPatchApiKind::Fill },
            { L"uxtheme!DrawThemeTextEx", { false, Root::OHK_DELPHI_DRAWTHEMETEXTEX }, GlassShared::GlassPatchApiKind::Text },
            { L"uxtheme!DrawThemeBackground", { false, Root::OHK_DELPHI_GRID_THEME }, GlassShared::GlassPatchApiKind::Fill },
            // Custom (Other/Custom): собственная таблица CustomHooks.
            { L"uxtheme!DrawThemeText", { true, CustomHooks::OHK_CUSTOM_DRAWTTHEMETEXT }, GlassShared::GlassPatchApiKind::Text },
            { L"gdi32!TabbedTextOutW", { true, CustomHooks::OHK_CUSTOM_TABBEDTEXT_OUT_W }, GlassShared::GlassPatchApiKind::Text },
            { L"gdi32!TabbedTextOutA", { true, CustomHooks::OHK_CUSTOM_TABBEDTEXT_OUT_A }, GlassShared::GlassPatchApiKind::Text },
        }};

        std::atomic<bool> g_built{ false };

        bool CiEquals(std::wstring_view a, std::wstring_view b) noexcept
        {
            return a.size() == b.size() &&
                   (a.empty() || _wcsnicmp(a.data(), b.data(), a.size()) == 0);
        }
    } // namespace

    void Build()
    {
        // Таблица статична (константные отображение каталога -> слоты);
        // флаг фиксирует, что PatchProvider::Startup её осмотрел один раз.
        g_built.store(true, std::memory_order_release);
    }

    bool Lookup(std::wstring_view api, PatchHookSlot& slot, GlassShared::GlassPatchApiKind& kind)
    {
        for (const auto& e : kTable)
        {
            if (CiEquals(api, e.api))
            {
                slot = e.slot;
                kind = e.kind;
                return true;
            }
        }
        return false;
    }
}
