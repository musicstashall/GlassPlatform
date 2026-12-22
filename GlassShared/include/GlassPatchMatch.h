#pragma once

#include <windows.h>

#include <GlassPatch.h>

#include <string_view>

// Единая семантика сопоставления правила *.glasspatch с окном (этап 3):
// раньше копии в WndCompat (GlassPatchRegistry), GlassCore (PatchHooks) и
// студии расходились — popup определялся по-разному, нормализация класса
// была только в WndCompat, студийный RuleMatches игнорировал prefix/popup.
// Процессная часть (exe/arch/product/version/sha) остаётся у вызывающих:
// источники ProcessInfo разные. Здесь — только правило↔окно + score.
//
// Все строки фактов — lowercase (Lower у вызывающего при сборе).
namespace GlassShared
{
    struct GlassPatchMatchFacts
    {
        std::wstring_view rawClassLower;        // GetClassNameW(hwnd), lowercase
        std::wstring_view normalizedClassLower; // нормализованный класс; пусто — нормализации нет
        std::wstring_view parentClassLower;     // класс родителя; валиден при hasParent
        bool hasParent = false;
        UINT style = 0;
        bool isPopup = false;
    };

    // Popup/top-level окно: не WS_CHILD и (есть владелец, или не свой GA_ROOT,
    // или меню-окно #32768/tooltips). Единое определение для обоих модулей
    // (в GlassCore раньше считалось только GA_ROOT != hwnd).
    [[nodiscard]] inline bool GlassPatchIsPopupWindow(HWND hwnd) noexcept
    {
        if (!hwnd)
            return false;
        const auto style = static_cast<UINT>(GetWindowLongPtrW(hwnd, GWL_STYLE));
        if ((style & WS_CHILD) != 0)
            return false;
        wchar_t cls[128]{};
        GetClassNameW(hwnd, cls, _countof(cls));
        return GetWindow(hwnd, GW_OWNER) != nullptr || GetAncestor(hwnd, GA_ROOT) != hwnd ||
               _wcsicmp(cls, L"#32768") == 0 || _wcsicmp(cls, L"tooltips_class32") == 0;
    }

    [[nodiscard]] inline bool GlassPatchClassMatches(
        GlassPatchClassMatch mode, std::wstring_view ruleClassLower,
        std::wstring_view valueLower) noexcept
    {
        if (valueLower.size() < ruleClassLower.size())
            return false;
        return mode == GlassPatchClassMatch::Exact
                   ? valueLower == ruleClassLower
                   : valueLower.substr(0, ruleClassLower.size()) == ruleClassLower;
    }

    // Условия правила по окну: класс (raw или нормализованный), родитель,
    // popup (если задан), styleMask (если задан). ruleParentLower пуст —
    // условия родителя нет.
    [[nodiscard]] inline bool GlassPatchWindowMatches(
        GlassPatchClassMatch classMatch, std::wstring_view ruleClassLower,
        std::wstring_view ruleParentLower, bool hasPopup, bool popup,
        bool hasMask, UINT styleMask, const GlassPatchMatchFacts& f) noexcept
    {
        const bool classOk = GlassPatchClassMatches(classMatch, ruleClassLower, f.rawClassLower) ||
                             (!f.normalizedClassLower.empty() &&
                              GlassPatchClassMatches(classMatch, ruleClassLower, f.normalizedClassLower));
        if (!classOk)
            return false;
        if (!ruleParentLower.empty())
        {
            if (!f.hasParent || ruleParentLower != f.parentClassLower)
                return false;
        }
        if (hasPopup && f.isPopup != popup)
            return false;
        if (hasMask && (f.style & styleMask) != styleMask)
            return false;
        return true;
    }

    // Единая формула приоритета правила. temp — временное/превью-правило
    // (+300); exact-класс дороже prefix; уточняющие условия дороже.
    [[nodiscard]] inline int GlassPatchRuleScore(
        bool global, bool temp, bool prefix, bool hasParent, bool hasPopup, bool hasMask,
        bool hasArch, bool hasProduct, bool hasVersion, bool hasSha) noexcept
    {
        int score = global ? 0 : 1000;
        if (temp)
            score += 300;
        score += prefix ? 40 : 100;
        if (hasParent)
            score += 10;
        if (hasPopup)
            score += 10;
        if (hasMask)
            score += 5;
        if (hasArch)
            score += 2;
        if (hasProduct)
            score += 2;
        if (hasVersion)
            score += 2;
        if (hasSha)
            score += 4;
        return score;
    }
}
