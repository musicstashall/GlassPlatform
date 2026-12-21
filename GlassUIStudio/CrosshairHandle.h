#pragma once

#include <windows.h>

// ─────────────────────────────────────────────────────────────────────────────
//  CrosshairHandle — ручка прицела: маленькое no-activate layered-окно с
//  глифом прицела. Клик по ручке перехватывается общим WH_MOUSE_LL хуком
//  (MouseIntercept) и поглощается — фокус чужих окон и открытое контекстное
//  меню не сбиваются.
//
//  События публикуются в владельца (главное окно) собственными сообщениями
//  процесса GlassUIStudio:
//    WM_STUDIO_CROSSHAIR_GRAB   — ЛКМ по ручке (взвод live-pick, режим drag:
//                                бросок на отпускание кнопки)
//    WM_STUDIO_CROSSHAIR_DROP   — отпускание ЛКМ (drag-режим) либо следующий
//                                клик (click-режим, взведённый горячей клавишей)
//    WM_STUDIO_STATUS           — lParam = LPCWSTR (копируется синхронно)
//
//  Выход из режима прицела: Esc / Ctrl+Alt+Esc (главное окно) → CancelLive.
// ─────────────────────────────────────────────────────────────────────────────
namespace StudioMsg
{
    inline constexpr UINT WM_STUDIO_CROSSHAIR_GRAB = WM_APP + 1;
    inline constexpr UINT WM_STUDIO_CROSSHAIR_DROP = WM_APP + 2;
    // Обновить статусную строку: lParam = LPCWSTR (копируется синхронно).
    inline constexpr UINT WM_STUDIO_STATUS = WM_APP + 3;
}

class CrosshairHandle
{
public:
    // owner — окно, получающее StudioMsg-* сообщения.
    [[nodiscard]] bool Create(HINSTANCE instance, HWND owner);
    void Destroy() noexcept;

    // Показать/скрыть ручку (парковка справа от главного окна).
    void ShowParked(POINT at) noexcept;
    void Hide() noexcept;

    [[nodiscard]] HWND Hwnd() const noexcept { return m_hwnd; }
    [[nodiscard]] bool Visible() const noexcept { return m_visible; }

    // Состояние live-pick от владельца: active — режим взведён,
    // held — захват начат с ручки (drag: бросок по отпусканию).
    void SetLiveState(bool active, bool held) noexcept;

    // Визуальное состояние «взведён».
    void SetArmedVisual(bool armed) noexcept;

private:
    static LRESULT CALLBACK WndProc(HWND, UINT, WPARAM, LPARAM);
    LRESULT HandleMessage(UINT msg, WPARAM wParam, LPARAM lParam);
    void Paint(HDC dc);

    // Обработчик WH_MOUSE_LL (вызывается на GUI-потоке).
    bool HandleIntercept(UINT msg, POINT pt);

    HWND m_hwnd = nullptr;
    HWND m_owner = nullptr;
    HINSTANCE m_instance = nullptr;
    bool m_visible = false;
    bool m_armed = false;
    bool m_liveActive = false;
    bool m_liveHeld = false;
    bool m_grabPending = false;   // DOWN поглощён, ждём UP → DROP (drag)
    bool m_swallowUp = false;     // поглотить парный UP после click-DROP
};
