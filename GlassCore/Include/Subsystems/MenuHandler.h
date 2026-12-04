// GlassCore/Include/Subsystems/MenuHandler.h
//
// FIX (Bug 2): добавлен SetBorderContext — позволяет OnPopupSized
// синхронизировать Settings::BorderContext (с DWMWCP_ROUND) в MenuHandler,
// чтобы ImmersiveHooks::MyDwmSetWindowAttribute видел правильный cornerType
// когда перехватывает вызов shell32.

#pragma once
#include <MenuEventProvider.h>
#include <Subsystems/Settings.h>

namespace GlassCore::Menu
{
    class MenuHandler
    {
    public:
        static void Prepare();
        static void Startup();
        static void Shutdown();

        static void SetContext(const WndCompat::Menu::MenuContext& ctx);
        static const WndCompat::Menu::MenuContext& GetContext();

        // FIX: обновляет только поле border внутри s_context,
        // используя значения из Settings::BorderContext, прочитанные
        // в OnPopupSized. Нужно для корректной работы перехватчика
        // ImmersiveHooks::MyDwmSetWindowAttribute.
        static void SetBorderContext(const Settings::BorderContext& border);

        static void SetDarkMode(bool dark);
        static void SetUseUxTheme(bool value);

        static void SetUxHooksEnabled(bool enabled);
        static bool IsUxHooksEnabled();

        // Popup-hwnd «стеклянных» сессий меню (Immersive/TraverseLog). НЕСКОЛЬКО
        // слотов: одновременно живут главный попап и его подменю — LogViewer-6:
        // однослотовая переменная перезаписывалась при открытии подменю, главный
        // попап терял маршрутизацию ховеров (partId=14 stateId=2/1 → silent-
        // passthrough → непрозрачная кисть темы на всех пунктах). Ставятся в
        // OnAttachHooks, снимаются в OnDetachHooks (точная сверка hwnd). Нужны
        // MyDrawThemeBackground, чтобы маршрутизировать перерисовку пунктов
        // (ховер приходит ВНЕ bracket'ов WM_PAINT/WM_PRINT — explorer перерисовывает
        // rect'ы пунктов напрямую) по WindowFromDC, не по флагу сессии.
        static void AddGlassMenuPopupHwnd(HWND hwnd);
        static void RemoveGlassMenuPopupHwnd(HWND hwnd);
        static bool IsGlassMenuPopupHwnd(HWND hwnd);

    private:
        static WndCompat::Menu::MenuContext s_context;
        static bool s_uxhooksEnabled;
        static constexpr int kGlassMenuPopupSlots = 8;
        static HWND s_glassMenuPopupHwnds[kGlassMenuPopupSlots];
        static int s_glassMenuPopupCount;
    };
}