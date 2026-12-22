#pragma once
#include <windows.h>

namespace WndCompat
{
    inline constexpr UINT kKbxLabelSubclassId = 2;

    // Фактическая запись подключения: окно в реестре KbxLabel-хоста.
    [[nodiscard]] bool KbxLabel_IsTracked(HWND hWnd);

    void KbxLabel_Attach(HWND hWnd);
    void KbxLabel_Detach(HWND hWnd);
    void KbxLabel_DetachAll();
    bool KbxLabel_ForceDetachSubclass(HWND hWnd) noexcept;
}
