#pragma once

#include <windows.h>

// ─────────────────────────────────────────────────────────────────────────────
//  HighlightFrame — рамка подсветки вокруг исследуемого элемента в целевом
//  приложении. Одно layered-окно (WS_EX_TRANSPARENT — кликпрозрачно),
//  битмап 32-bpp premultiplied BGRA собирается GDI (без GDI+): прозрачный
//  интерьер, опциональная заливка, рамка 3px в цвете состояния, угловой
//  тег «Class · WxH». Появление — fade-in (SourceConstantAlpha 0→255).
// ─────────────────────────────────────────────────────────────────────────────
class HighlightFrame
{
public:
    // Цвета состояний — паритет бейджей дерева.
    enum class State
    {
        Amber,   // неклассифицирован
        Green,   // известный класс
        Blue,    // классифицирован патчем
        Violet,  // есть записанный путь отрисовки
        Grey,    // контейнер / игнорируется
        Red,     // ошибка
    };

    [[nodiscard]] bool Create(HINSTANCE instance);
    void Destroy() noexcept;

    // Показать/переместить рамку на элемент target; скрыть, если target == nullptr
    // или окно недоступно (minimized/cloaked — просто скрыть, вызов отмечает статус).
    void MoveTo(HWND target);

    void Hide() noexcept;
    [[nodiscard]] bool Visible() const noexcept { return m_visible; }
    [[nodiscard]] HWND Target() const noexcept { return m_target; }

    void SetState(State state) noexcept;
    [[nodiscard]] State CurrentState() const noexcept { return m_state; }

    // Z-порядок: над владельцем элемента (по умолчанию, как в BWM) или
    // всегда поверх (для перекрытых элементов).
    void SetAlwaysOnTop(bool alwaysOnTop) noexcept;
    [[nodiscard]] bool AlwaysOnTop() const noexcept { return m_alwaysOnTop; }

    // Вспышка при фиксации (бросок прицела): короткая двойная рамка.
    void Flash() noexcept;

private:
    static LRESULT CALLBACK WndProc(HWND, UINT, WPARAM, LPARAM);
    LRESULT HandleMessage(UINT msg, WPARAM wParam, LPARAM lParam);

    void PositionTo(HWND target) noexcept;
    void Render() noexcept;
    void BeginFade() noexcept;
    [[nodiscard]] COLORREF BorderColor() const noexcept;
    [[nodiscard]] static bool QueryRect(HWND target, RECT& out) noexcept;

    HWND m_hwnd = nullptr;
    HWND m_target = nullptr;
    int m_width = 0;
    int m_height = 0;
    int m_alpha = 255;        // текущая альфа fade-in
    bool m_visible = false;
    bool m_fading = false;
    bool m_alwaysOnTop = false;
    bool m_flashPhase = false;
    int m_flashTicks = 0;
    State m_state = State::Amber;
    UINT_PTR m_timer = 0;
    HINSTANCE m_instance = nullptr;
};
