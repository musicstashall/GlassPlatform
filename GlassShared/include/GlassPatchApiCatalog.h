#pragma once

#include <string>
#include <string_view>
#include <vector>

// GlassPatchApiCatalog — единый источник истины по API патчей (схема
// glasspatch/2, раздел 6.1 плана). Каталог описывает, какое API можно
// перехватить патчем: сессия по умолчанию, вид (заливка фона / текст),
// допустимые режимы заливки и допустимые поля условий. Кисти и цветовые
// функции (CreateSolidBrush, GetSysColor и т. п.) сюда не входят —
// это галерея зонда, а не эффекты патча.
namespace GlassShared
{
    enum class GlassPatchSessionKind { Paint, PostPaint, GetDC, CompatDC };
    enum class GlassPatchApiKind { Fill, Text };

    // Маска допустимых полей GlassPatchHookConditions для API.
    enum GlassPatchConditionFields : unsigned
    {
        CondNone = 0,
        CondFlags = 1u << 0,     // requireFlag / forbidFlag
        CondTheme = 1u << 1,     // themePart / themeState
        CondOpaqueFill = 1u << 2,
        CondClip = 1u << 3,      // clipOffset
        CondGlyph = 1u << 4,     // glyphIndexUseWindowText
    };

    struct GlassPatchHookSpec
    {
        std::wstring api;                 // "user32!FillRect" и т. п.
        GlassPatchSessionKind defaultSession;
        GlassPatchApiKind kind;
        bool supportsBlack;               // Fill only
        bool supportsOpaqueBrush;         // Fill only
        unsigned conditionFields;         // GlassPatchConditionFields
    };

    inline const std::vector<GlassPatchHookSpec>& GlassPatchHookCatalog()
    {
        static const std::vector<GlassPatchHookSpec> kCatalog = {
            // Заливка фона. Режимы: black / opaqueBrush.
            { L"user32!FillRect", GlassPatchSessionKind::Paint, GlassPatchApiKind::Fill,
              true, true, CondNone },
            { L"gdi32!PatBlt", GlassPatchSessionKind::Paint, GlassPatchApiKind::Fill,
              true, false, CondNone },
            { L"uxtheme!DrawThemeBackground", GlassPatchSessionKind::Paint, GlassPatchApiKind::Fill,
              true, true, CondTheme },
            { L"msimg32!GradientFill", GlassPatchSessionKind::Paint, GlassPatchApiKind::Fill,
              true, false, CondNone },
            // Текст: режим не задаётся, текст рисуется с альфой по умолчанию.
            { L"user32!DrawTextW", GlassPatchSessionKind::GetDC, GlassPatchApiKind::Text,
              false, false, CondFlags | CondOpaqueFill },
            { L"user32!DrawTextA", GlassPatchSessionKind::GetDC, GlassPatchApiKind::Text,
              false, false, CondFlags | CondOpaqueFill },
            { L"user32!DrawTextExW", GlassPatchSessionKind::GetDC, GlassPatchApiKind::Text,
              false, false, CondFlags | CondOpaqueFill },
            { L"user32!DrawTextExA", GlassPatchSessionKind::GetDC, GlassPatchApiKind::Text,
              false, false, CondFlags | CondOpaqueFill },
            { L"uxtheme!DrawThemeText", GlassPatchSessionKind::GetDC, GlassPatchApiKind::Text,
              false, false, CondFlags | CondTheme },
            { L"uxtheme!DrawThemeTextEx", GlassPatchSessionKind::GetDC, GlassPatchApiKind::Text,
              false, false, CondFlags | CondTheme },
            { L"gdi32!TextOutW", GlassPatchSessionKind::GetDC, GlassPatchApiKind::Text,
              false, false, CondOpaqueFill },
            { L"gdi32!TextOutA", GlassPatchSessionKind::GetDC, GlassPatchApiKind::Text,
              false, false, CondOpaqueFill },
            { L"gdi32!ExtTextOutW", GlassPatchSessionKind::GetDC, GlassPatchApiKind::Text,
              false, false, CondFlags | CondOpaqueFill | CondClip | CondGlyph },
            { L"gdi32!ExtTextOutA", GlassPatchSessionKind::GetDC, GlassPatchApiKind::Text,
              false, false, CondFlags | CondOpaqueFill | CondClip | CondGlyph },
            { L"gdi32!TabbedTextOutW", GlassPatchSessionKind::GetDC, GlassPatchApiKind::Text,
              false, false, CondFlags | CondOpaqueFill },
            { L"gdi32!TabbedTextOutA", GlassPatchSessionKind::GetDC, GlassPatchApiKind::Text,
              false, false, CondFlags | CondOpaqueFill },
        };
        return kCatalog;
    }

    inline const GlassPatchHookSpec* GlassPatchFindHookSpec(std::wstring_view api) noexcept
    {
        for (const auto& spec : GlassPatchHookCatalog())
        {
            if (spec.api.size() == api.size() &&
                _wcsnicmp(spec.api.data(), api.data(), api.size()) == 0)
            {
                return &spec;
            }
        }
        return nullptr;
    }

    inline const char* GlassPatchSessionName(GlassPatchSessionKind session) noexcept
    {
        switch (session)
        {
        case GlassPatchSessionKind::Paint: return "paint";
        case GlassPatchSessionKind::PostPaint: return "postpaint";
        case GlassPatchSessionKind::GetDC: return "getdc";
        case GlassPatchSessionKind::CompatDC: return "compatdc";
        }
        return "paint";
    }

    inline bool GlassPatchParseSessionName(std::wstring_view name,
                                           GlassPatchSessionKind& out) noexcept
    {
        if (name.size() == 5 && _wcsnicmp(name.data(), L"paint", 5) == 0)
        {
            out = GlassPatchSessionKind::Paint;
            return true;
        }
        if (name.size() == 9 && _wcsnicmp(name.data(), L"postpaint", 9) == 0)
        {
            out = GlassPatchSessionKind::PostPaint;
            return true;
        }
        if (name.size() == 5 && _wcsnicmp(name.data(), L"getdc", 5) == 0)
        {
            out = GlassPatchSessionKind::GetDC;
            return true;
        }
        if (name.size() == 8 && _wcsnicmp(name.data(), L"compatdc", 8) == 0)
        {
            out = GlassPatchSessionKind::CompatDC;
            return true;
        }
        return false;
    }
}
