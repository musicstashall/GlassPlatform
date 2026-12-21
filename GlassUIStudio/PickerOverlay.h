#pragma once

#include <windows.h>

#include <functional>
#include <string>

// ─────────────────────────────────────────────────────────────────────────────
//  PickerOverlay — плавающее окно-прицел выбора цели (вместо fullscreen-
//  оверлея): маленький topmost-виджет WS_EX_NOACTIVATE, который НЕ отнимает
//  фокус — открытое контекстное меню чужого приложения остаётся открытым.
//
//  Элементы виджета:
//   • верхняя полоса-гриппер — перетаскивание виджета по рабочему столу;
//   • прицел (нижняя часть) — клик выбирает окно под точкой захвата.
//
//  Клики перехватываются общим WH_MOUSE_LL хуком (MouseIntercept): событие
//  поглощается и не доходит до системы — фокус и меню не сбиваются.
//  Отмена: Esc (горячая клавиша главного окна) или ПКМ по виджету.
// ─────────────────────────────────────────────────────────────────────────────
namespace PickerOverlay
{
    using PickedCallback = std::function<void(DWORD pid, std::wstring exePath)>;

    // Показать виджет у курсора. notify — окно для синхронных статусов
    // (StudioMsg::WM_STUDIO_STATUS). callback вызывается с GUI-потока:
    // путь пуст = отмена. false — pick уже активен.
    bool Start(HINSTANCE instance, HWND notify, PickedCallback callback);

    // Отмена активного pick (Esc / ПКМ).
    void Cancel();
}
