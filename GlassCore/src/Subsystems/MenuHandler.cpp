// GlassCore/src/Subsystems/MenuHandler.cpp
#include "CorePch.h"
#include <Subsystems/MenuHandler.h>

namespace GlassCore::Menu
{
    WndCompat::Menu::MenuContext MenuHandler::s_context{};
    bool MenuHandler::s_uxhooksEnabled = false;
    HWND MenuHandler::s_glassMenuPopupHwnds[MenuHandler::kGlassMenuPopupSlots] = {};
    int MenuHandler::s_glassMenuPopupCount = 0;

    void MenuHandler::Prepare()
    {
        DebugLog(L"[GlassCore][MenuHandler] Prepare");
    }

    void MenuHandler::Startup()
    {
        DebugLog(L"[GlassCore][MenuHandler] Startup");
    }

    void MenuHandler::Shutdown()
    {
        DebugLog(L"[GlassCore][MenuHandler] Shutdown");
    }

    void MenuHandler::SetContext(const WndCompat::Menu::MenuContext& ctx)
    {
        s_context = ctx;
    }

    const WndCompat::Menu::MenuContext& MenuHandler::GetContext()
    {
        return s_context;
    }

    // -------------------------------------------------------------------------
    void MenuHandler::SetBorderContext(const Settings::BorderContext& border)
    {
        s_context.border.cornerType = border.cornerType;
        s_context.border.colorUseNone = border.colorUseNone;
        s_context.border.colorUseDefault = border.colorUseDefault;
        // color — ARGB 0xAARRGGBB (как BWM g_menuContext.border.color).
        s_context.border.color = border.color;
    }

    void MenuHandler::SetDarkMode(bool dark)
    {
        s_context.useDarkMode = dark;
    }

    void MenuHandler::SetUseUxTheme(bool value)
    {
        s_context.useUxTheme = value;
    }

    void MenuHandler::SetUxHooksEnabled(bool enabled)
    {
        // Счётчик вложенности скобок: OnOwnerDrawEnd (WM_DRAWITEM) может прийти
        // вложенным SendMessage'ом внутрь bracket'а WM_PAINT попапа и преждевременно
        // погасить uxhooks посреди отрисовки — внешний флаг не должен отменяться.
        // Разрядённый false зажимается на 0 (семантика прежних парных вызовов).
        static int depth = 0;
        if (enabled)
            ++depth;
        else if (depth > 0)
            --depth;
        s_uxhooksEnabled = depth > 0;
    }

    bool MenuHandler::IsUxHooksEnabled()
    {
        return s_uxhooksEnabled;
    }

    void MenuHandler::AddGlassMenuPopupHwnd(HWND hwnd)
    {
        if (!hwnd)
            return;
        for (int i = 0; i < s_glassMenuPopupCount; ++i)
        {
            if (s_glassMenuPopupHwnds[i] == hwnd)
                return; // повторный attach — уже в реестре
        }
        if (s_glassMenuPopupCount < kGlassMenuPopupSlots)
            s_glassMenuPopupHwnds[s_glassMenuPopupCount++] = hwnd;
        else
            s_glassMenuPopupHwnds[0] = hwnd; // переполнение: заменяем старейший
    }

    void MenuHandler::RemoveGlassMenuPopupHwnd(HWND hwnd)
    {
        for (int i = 0; i < s_glassMenuPopupCount; ++i)
        {
            if (s_glassMenuPopupHwnds[i] == hwnd)
            {
                s_glassMenuPopupHwnds[i] = s_glassMenuPopupHwnds[--s_glassMenuPopupCount];
                return;
            }
        }
    }

    bool MenuHandler::IsGlassMenuPopupHwnd(HWND hwnd)
    {
        if (!hwnd)
            return false;
        for (int i = 0; i < s_glassMenuPopupCount; ++i)
        {
            if (s_glassMenuPopupHwnds[i] == hwnd)
                return true;
        }
        return false;
    }
}