#pragma once
#include "WndPch.h"
#include <GlassControlKind.h>

namespace WndCompat
{
    // Custom-хост для контролов с ролью Other и видом Custom (D8, этап 4).
    // Без субкласса: окно помечается kind=Custom и регистрируется как
    // themed-chrome клиент; отрисовку обеспечивает GlassCore::PatchProvider
    // по патчу (сессионные IAT-хуки). В режиме PopupOnly Custom для
    // контролов не подключается (только popup — Popup/CustomHost.cpp).
    void Custom_Attach(HWND hWnd);
    void Custom_Detach(HWND hWnd);
    [[nodiscard]] bool Custom_IsTracked(HWND hWnd) noexcept;
}
