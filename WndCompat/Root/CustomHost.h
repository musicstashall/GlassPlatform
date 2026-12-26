#pragma once
#include "WndPch.h"
#include <GlassControlKind.h>

namespace WndCompat
{
    // Custom-хост для корневых окон с ролью Other и видом Custom (D8, этап 4).
    // Вызывается из Root_Attach только в режиме Full: окно помечается
    // kind=Custom и регистрируется как themed-chrome клиент; отрисовку
    // обеспечивает GlassCore::PatchProvider по патчу.
    void CustomRoot_Attach(HWND hRoot);
}
