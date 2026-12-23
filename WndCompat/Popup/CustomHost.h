#pragma once
#include "WndPch.h"
#include <GlassControlKind.h>

namespace WndCompat
{
    // Custom-хост для popup с ролью Other и видом Custom (D8, этап 4).
    // Реализуется и в режиме PopupOnly: popup помечается kind=Custom и
    // регистрируется как themed-chrome клиент; отрисовку обеспечивает
    // GlassCore::PatchProvider по патчу.
    void CustomPopup_Attach(HWND hWnd);
    void CustomPopup_Detach(HWND hWnd);
    [[nodiscard]] bool CustomPopup_IsTracked(HWND hWnd) noexcept;
}
