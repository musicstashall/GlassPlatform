#pragma once
#include <windows.h>

namespace WndCompat
{
    inline constexpr UINT kTooltipSubclassId = 1;

    // TOOLTIPS_CLASSW: как в BWM — попытка аттача на любом WinEvent (кроме destroy).
    void Tooltip_AttachIfNeeded(HWND hWnd);

    // THintWindow: без проверки темы/баллуна.
    void Tooltip_AttachHintWindow(HWND hWnd);

    // Фактическая запись подключения: окно в реестре Tooltip-хоста.
    [[nodiscard]] bool Tooltip_IsTracked(HWND hWnd);

    void Tooltip_Detach(HWND hWnd);
    void Tooltip_DetachAll();
    bool Tooltip_ForceDetachSubclass(HWND hWnd) noexcept;

    void Tooltip_BroadcastThemeChanged(HWND exceptHwnd);
}
