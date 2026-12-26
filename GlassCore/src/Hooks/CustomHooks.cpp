#include "CorePch.h"

#include <Hooks/CustomHooks.h>
#include <Hooks/PatchHooks.h>
#include <Subsystems/PaintDispatcher.h>
#include <Core/Intercept/HookDispatcher.h>

#include <array>
#include <string_view>
#include <unordered_map>

#include <DebugLog.h>
#include <WinApiUtils.h>

using namespace std::literals;

// IAT-хуки для API видов Other/Custom без слотов в RootGdiHooks:
// DrawThemeText, TabbedTextOutW/A. Своя таблица зависимостей поверх
// HookDispatcher (тот же механизм, что RootGdiHooks); включение только
// по сессиям патча (PatchHookDispatcher -> PatchProvider).
namespace GlassCore::CustomHooks
{
    namespace
    {
        int WINAPI Custom_MyDrawThemeText(HTHEME hTheme, HDC hdc, int iPartId, int iStateId,
                                          LPCWSTR pszText, int cchText,
                                          DWORD iTextFlags, DWORD iTextFlagsEx, LPRECT prcText);
        int WINAPI Custom_MyTabbedTextOutW(HDC hdc, int lX, int lY, LPCWSTR lpString,
                                           int cchString, int nTabCount,
                                           const int* lpnTabStopPositions, int nBaseLine);
        int WINAPI Custom_MyTabbedTextOutA(HDC hdc, int lX, int lY, LPCSTR lpString,
                                          int cchString, int nTabCount,
                                          const int* lpnTabStopPositions, int nBaseLine);

        inline const Hooks::HookDispatcherDependency<OHK_CUSTOM_COUNT, 3> g_customHookDep{{
            std::tuple{ std::array{ "uxtheme.dll"sv, "ext-ms-win-uxtheme-themes-l1-1-0.dll"sv, ""sv },
                "DrawThemeText", reinterpret_cast<PVOID>(Custom_MyDrawThemeText) },
            std::tuple{ std::array{ "gdi32.dll"sv, "ext-ms-win-gdi-desktop-l1-1-0.dll"sv, ""sv },
                "TabbedTextOutW", reinterpret_cast<PVOID>(Custom_MyTabbedTextOutW) },
            std::tuple{ std::array{ "gdi32.dll"sv, "ext-ms-win-gdi-desktop-l1-1-0.dll"sv, ""sv },
                "TabbedTextOutA", reinterpret_cast<PVOID>(Custom_MyTabbedTextOutA) },
        }};

        using CustomDispatcher = Hooks::HookDispatcher<OHK_CUSTOM_COUNT, 3>;

        wil::srwlock g_customLock;
        std::unordered_map<void*, CustomDispatcher> g_customMap;

        template <size_t idx, typename T>
        [[nodiscard]] T GetCustomOrg(HMODULE callerMod) noexcept
        {
            if (!callerMod)
                return nullptr;
            auto lock = g_customLock.lock_shared();
            auto it = g_customMap.find(static_cast<void*>(callerMod));
            if (it != g_customMap.end())
                return it->second.template GetOrg<idx, T>();
            return nullptr;
        }

        HMODULE CallerModule() noexcept
        {
            void* ret = _ReturnAddress();
            HMODULE mod = nullptr;
            if (ret && GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, reinterpret_cast<LPCWSTR>(ret), &mod))
                return mod;
            return nullptr;
        }

        // Окно-хост текущей paint-сессии (fallback — окно по DC).
        HWND HostHwnd(HDC hdc) noexcept
        {
            HWND host = GlassCore::PaintDispatcher::GetPaintSessionHostHwnd();
            if (!host)
                host = WindowFromDC(hdc);
            return host;
        }

        void FillOpaque(HDC hdc, const RECT* rect,
                        GlassShared::GlassPatchOpaqueFill fill) noexcept
        {
            if (!rect)
                return;
            if (fill == GlassShared::GlassPatchOpaqueFill::Blackness)
            {
                PatBlt(hdc, rect->left, rect->top, rect->right - rect->left,
                       rect->bottom - rect->top, BLACKNESS);
            }
            else if (fill == GlassShared::GlassPatchOpaqueFill::Highlight)
            {
                HBRUSH brush = Shared::WinApiUtils::CreateSolidColorBrushWithAlpha(
                    GetSysColor(COLOR_HIGHLIGHT) & 0xFFFFFF, 255);
                if (brush)
                {
                    FillRect(hdc, rect, brush);
                    DeleteObject(brush);
                }
            }
        }

    int WINAPI Custom_MyDrawThemeText(HTHEME hTheme, HDC hdc, int iPartId, int iStateId,
                                      LPCWSTR pszText, int cchText,
                                      DWORD iTextFlags, DWORD iTextFlagsEx, LPRECT prcText)
    {
        auto orig = GetCustomOrg<OHK_CUSTOM_DRAWTTHEMETEXT, decltype(&DrawThemeText)>(CallerModule());
        if (!orig)
            return 0;
        HWND host = HostHwnd(hdc);
        GlassCore::PatchHooks::HookRuntimeInfo info;
        if (host && GlassCore::PatchHooks::IsActive(host, OHK_CUSTOM_DRAWTTHEMETEXT) &&
            GlassCore::PatchHooks::GetActiveHookInfo(host, OHK_CUSTOM_DRAWTTHEMETEXT, info))
        {
            const auto& cond = info.conditions;
            if ((iTextFlags & cond.forbidFlag) == 0 &&
                (iTextFlags & cond.requireFlag) == cond.requireFlag && prcText)
                FillOpaque(hdc, prcText, cond.opaqueFill);
        }
        return orig(hTheme, hdc, iPartId, iStateId, pszText, cchText,
                    iTextFlags, iTextFlagsEx, prcText);
    }

    int WINAPI Custom_MyTabbedTextOutW(HDC hdc, int lX, int lY, LPCWSTR lpString,
                                       int cchString, int nTabCount,
                                       const int* lpnTabStopPositions, int nBaseLine)
    {
        auto orig = GetCustomOrg<OHK_CUSTOM_TABBEDTEXT_OUT_W, decltype(&TabbedTextOutW)>(CallerModule());
        if (!orig)
            return 0;
        HWND host = HostHwnd(hdc);
        GlassCore::PatchHooks::HookRuntimeInfo info;
        if (host && GlassCore::PatchHooks::IsActive(host, OHK_CUSTOM_TABBEDTEXT_OUT_W) &&
            GlassCore::PatchHooks::GetActiveHookInfo(host, OHK_CUSTOM_TABBEDTEXT_OUT_W, info))
        {
            const auto& cond = info.conditions;
            if (GetBkMode(hdc) == OPAQUE)
            {
                RECT rect{ lX, lY, lX + 4096, lY + 32 };
                FillOpaque(hdc, &rect, cond.opaqueFill);
            }
        }
        return orig(hdc, lX, lY, lpString, cchString, nTabCount, lpnTabStopPositions, nBaseLine);
    }

    int WINAPI Custom_MyTabbedTextOutA(HDC hdc, int lX, int lY, LPCSTR lpString,
                                       int cchString, int nTabCount,
                                       const int* lpnTabStopPositions, int nBaseLine)
    {
        auto orig = GetCustomOrg<OHK_CUSTOM_TABBEDTEXT_OUT_A, decltype(&TabbedTextOutA)>(CallerModule());
        if (!orig)
            return 0;
        HWND host = HostHwnd(hdc);
        GlassCore::PatchHooks::HookRuntimeInfo info;
        if (host && GlassCore::PatchHooks::IsActive(host, OHK_CUSTOM_TABBEDTEXT_OUT_A) &&
            GlassCore::PatchHooks::GetActiveHookInfo(host, OHK_CUSTOM_TABBEDTEXT_OUT_A, info))
        {
            const auto& cond = info.conditions;
            if (GetBkMode(hdc) == OPAQUE)
            {
                RECT rect{ lX, lY, lX + 4096, lY + 32 };
                FillOpaque(hdc, &rect, cond.opaqueFill);
            }
        }
        return orig(hdc, lX, lY, lpString, cchString, nTabCount, lpnTabStopPositions, nBaseLine);
    }
    } // namespace

    bool EnableCustomHook(void* baseAddress, size_t index, bool enable) noexcept
    {
        if (!baseAddress || index >= OHK_CUSTOM_COUNT)
            return false;
        auto lock = g_customLock.lock_exclusive();
        auto it = g_customMap.find(baseAddress);
        if (it == g_customMap.end())
        {
            auto [ins, ok] = g_customMap.emplace(
                std::piecewise_construct,
                std::forward_as_tuple(baseAddress),
                std::forward_as_tuple(g_customHookDep, baseAddress));
            if (!ok)
                return false;
            it = ins;
        }
        return it->second.EnableHook(index, enable);
    }
}
