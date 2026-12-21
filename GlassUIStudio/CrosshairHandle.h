#pragma once

#include <windows.h>

// ─────────────────────────────────────────────────────────────────────────────
//  CrosshairHandle — ручка прицела: маленькое no-activate layered-окно с
//  глифом прицела. Захват ЛКМ взводит режим прицела (SetCapture → системная
//  смена курсора на drag-crosshair), отпускание — бросок.
//
//  События публикуются в владельца (главное окно) собственными сообщениями
//  процесса GlassUIStudio (не WM_APP платформы — Studio отдельный процесс):
//    WM_STUDIO_CROSSHAIR_GRAB   — ЛКМ по прицелу (захват, взвод pick-режима)
//    WM_STUDIO_CROSSHAIR_DROP   — отпускание ЛКМ (бросок элемента под курсором)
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

    // Визуальное состояние «взведён» (ручка участвует в drag).
    void SetArmedVisual(bool armed) noexcept;

private:
    static LRESULT CALLBACK WndProc(HWND, UINT, WPARAM, LPARAM);
    LRESULT HandleMessage(UINT msg, WPARAM wParam, LPARAM lParam);
    void Paint(HDC dc);

    HWND m_hwnd = nullptr;
    HWND m_owner = nullptr;
    HINSTANCE m_instance = nullptr;
    bool m_visible = false;
    bool m_armed = false;
};
