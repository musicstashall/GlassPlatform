#include "CrosshairHandle.h"

namespace
{
    constexpr wchar_t kClassName[] = L"GlassUIStudio.CrosshairHandle";
    constexpr int kSize = 48;
}

bool CrosshairHandle::Create(HINSTANCE instance, HWND owner)
{
    m_instance = instance;
    m_owner = owner;

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = &CrosshairHandle::WndProc;
    wc.hInstance = instance;
    wc.hCursor = LoadCursorW(nullptr, IDC_CROSS);
    wc.hbrBackground = CreateSolidBrush(RGB(32, 32, 36));
    wc.lpszClassName = kClassName;
    if (!RegisterClassExW(&wc) && GetLastError() != ERROR_CLASS_ALREADY_EXISTS)
        return false;

    m_hwnd = CreateWindowExW(
        WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
        kClassName, L"", WS_POPUP,
        0, 0, kSize, kSize, owner, nullptr, instance, this);
    return m_hwnd != nullptr;
}

void CrosshairHandle::Destroy() noexcept
{
    if (m_hwnd)
    {
        DestroyWindow(m_hwnd);
        m_hwnd = nullptr;
    }
}

void CrosshairHandle::ShowParked(POINT at) noexcept
{
    if (!m_hwnd)
        return;
    SetWindowPos(
        m_hwnd, HWND_TOPMOST, at.x, at.y, kSize, kSize,
        SWP_NOACTIVATE | SWP_SHOWWINDOW);
    m_visible = true;
}

void CrosshairHandle::Hide() noexcept
{
    if (!m_hwnd || !m_visible)
        return;
    ShowWindow(m_hwnd, SW_HIDE);
    m_visible = false;
}

void CrosshairHandle::SetArmedVisual(bool armed) noexcept
{
    if (m_armed == armed)
        return;
    m_armed = armed;
    if (m_hwnd)
        InvalidateRect(m_hwnd, nullptr, TRUE);
}

LRESULT CALLBACK CrosshairHandle::WndProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam)
{
    CrosshairHandle* self = nullptr;
    if (msg == WM_NCCREATE)
    {
        auto* cs = reinterpret_cast<CREATESTRUCTW*>(lParam);
        self = static_cast<CrosshairHandle*>(cs->lpCreateParams);
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(self));
        self->m_hwnd = hwnd;
    }
    else
    {
        self = reinterpret_cast<CrosshairHandle*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    }
    if (self)
        return self->HandleMessage(msg, wParam, lParam);
    return DefWindowProcW(hwnd, msg, wParam, lParam);
}

LRESULT CrosshairHandle::HandleMessage(UINT msg, WPARAM wParam, LPARAM lParam)
{
    switch (msg)
    {
    case WM_LBUTTONDOWN:
    {
        // Захват: при захвате WM_SETCURSOR идёт сюда → drag-crosshair
        // отображается системно поверх любого приложения.
        SetCapture(m_hwnd);
        SetArmedVisual(true);
        if (m_owner)
            PostMessageW(m_owner, StudioMsg::WM_STUDIO_CROSSHAIR_GRAB, 0, 0);
        return 0;
    }
    case WM_LBUTTONUP:
    {
        if (GetCapture() == m_hwnd)
            ReleaseCapture();
        SetArmedVisual(false);
        if (m_owner)
            PostMessageW(m_owner, StudioMsg::WM_STUDIO_CROSSHAIR_DROP, 0, 0);
        return 0;
    }
    case WM_CAPTURECHANGED:
    {
        // Потеря захвата (Escape и т.п.) — снять взвод.
        SetArmedVisual(false);
        return 0;
    }
    case WM_SETCURSOR:
        SetCursor(LoadCursorW(nullptr, IDC_CROSS));
        return TRUE;
    case WM_PAINT:
    {
        PAINTSTRUCT ps{};
        HDC dc = BeginPaint(m_hwnd, &ps);
        Paint(dc);
        EndPaint(m_hwnd, &ps);
        return 0;
    }
    case WM_ERASEBKGND:
        return 1;
    default:
        break;
    }
    return DefWindowProcW(m_hwnd, msg, wParam, lParam);
}

void CrosshairHandle::Paint(HDC dc)
{
    RECT rc{};
    GetClientRect(m_hwnd, &rc);

    // Фон: тёмная плашка (взведённая — синяя).
    HBRUSH bg = CreateSolidBrush(m_armed ? RGB(40, 70, 120) : RGB(32, 32, 36));
    if (bg)
    {
        FillRect(dc, &rc, bg);
        DeleteObject(bg);
    }

    // Глиф прицела: круг + перекрестие.
    const int cx = (rc.right - rc.left) / 2;
    const int cy = (rc.bottom - rc.top) / 2;
    const int r = 12;
    const COLORREF color = m_armed ? RGB(120, 190, 255) : RGB(220, 220, 220);

    HPEN pen = CreatePen(PS_SOLID, 2, color);
    HGDIOBJ oldPen = SelectObject(dc, pen);
    HGDIOBJ oldBrush = SelectObject(dc, GetStockObject(HOLLOW_BRUSH));
    Ellipse(dc, cx - r, cy - r, cx + r, cy + r);
    MoveToEx(dc, cx - r - 4, cy, nullptr);
    LineTo(dc, cx + r + 4, cy);
    MoveToEx(dc, cx, cy - r - 4, nullptr);
    LineTo(dc, cx, cy + r + 4);
    SelectObject(dc, oldBrush);
    SelectObject(dc, oldPen);
    DeleteObject(pen);
}
