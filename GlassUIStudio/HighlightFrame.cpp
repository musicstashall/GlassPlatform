#include "HighlightFrame.h"

#include <dwmapi.h>

#include <algorithm>
#include <cstring>
#include <cstdio>
#include <cwchar>
#include <string>

#pragma comment(lib, "dwmapi.lib")
#pragma comment(lib, "gdi32.lib")

namespace
{
    constexpr wchar_t kClassName[] = L"GlassUIStudio.HighlightFrame";
    constexpr UINT_PTR kFadeTimer = 1;
    constexpr UINT_PTR kFlashTimer = 2;
    constexpr int kBorderPx = 3;      // логические px; масштабируются по DPI
    constexpr int kTintAlpha = 0;     // interior stays fully transparent (optional tint disabled)

    [[nodiscard]] int ScaleByDpi(int value, UINT dpi) noexcept
    {
        return MulDiv(value, static_cast<int>(dpi), 96);
    }
}

bool HighlightFrame::Create(HINSTANCE instance)
{
    m_instance = instance;

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = &HighlightFrame::WndProc;
    wc.hInstance = instance;
    wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
    wc.hbrBackground = nullptr;
    wc.lpszClassName = kClassName;
    if (!RegisterClassExW(&wc) && GetLastError() != ERROR_CLASS_ALREADY_EXISTS)
        return false;

    m_hwnd = CreateWindowExW(
        WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE |
            WS_EX_TRANSPARENT | WS_EX_LAYERED,
        kClassName, L"", WS_POPUP,
        0, 0, 0, 0, nullptr, nullptr, instance, this);
    return m_hwnd != nullptr;
}

void HighlightFrame::Destroy() noexcept
{
    if (m_hwnd)
    {
        KillTimer(m_hwnd, kFadeTimer);
        KillTimer(m_hwnd, kFlashTimer);
        DestroyWindow(m_hwnd);
        m_hwnd = nullptr;
    }
    m_visible = false;
    m_target = nullptr;
}

LRESULT CALLBACK HighlightFrame::WndProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam)
{
    HighlightFrame* self = nullptr;
    if (msg == WM_NCCREATE)
    {
        auto* cs = reinterpret_cast<CREATESTRUCTW*>(lParam);
        self = static_cast<HighlightFrame*>(cs->lpCreateParams);
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(self));
        self->m_hwnd = hwnd;
    }
    else
    {
        self = reinterpret_cast<HighlightFrame*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    }
    if (self)
        return self->HandleMessage(msg, wParam, lParam);
    return DefWindowProcW(hwnd, msg, wParam, lParam);
}

LRESULT HighlightFrame::HandleMessage(UINT msg, WPARAM wParam, LPARAM lParam)
{
    switch (msg)
    {
    case WM_NCHITTEST:
        return HTTRANSPARENT;
    case WM_MOUSEACTIVATE:
        return MA_NOACTIVATE;
    case WM_ERASEBKGND:
        return 1;
    case WM_TIMER:
        if (wParam == kFadeTimer)
        {
            m_alpha = std::min(255, m_alpha + 48);
            Render();
            if (m_alpha >= 255)
            {
                m_fading = false;
                KillTimer(m_hwnd, kFadeTimer);
            }
            return 0;
        }
        if (wParam == kFlashTimer)
        {
            m_flashPhase = !m_flashPhase;
            Render();
            if (--m_flashTicks <= 0)
            {
                m_flashPhase = false;
                KillTimer(m_hwnd, kFlashTimer);
                Render();
            }
            return 0;
        }
        break;
    case WM_DPICHANGED:
        Render();
        return 0;
    case WM_DESTROY:
        return 0;
    default:
        break;
    }
    return DefWindowProcW(m_hwnd, msg, wParam, lParam);
}

bool HighlightFrame::QueryRect(HWND target, RECT& out) noexcept
{
    if (!target || !IsWindow(target))
        return false;

    // Top-level: расширенная рамка DWM (без тени); дочерние — GetWindowRect.
    if (GetAncestor(target, GA_ROOT) == target)
    {
        RECT frame{};
        if (SUCCEEDED(DwmGetWindowAttribute(
                target, DWMWA_EXTENDED_FRAME_BOUNDS, &frame, sizeof(frame))))
        {
            out = frame;
            return true;
        }
    }
    return GetWindowRect(target, &out) != 0;
}

void HighlightFrame::SetState(State state) noexcept
{
    if (m_state == state)
        return;
    m_state = state;
    if (m_visible)
        Render();
}

void HighlightFrame::SetAlwaysOnTop(bool alwaysOnTop) noexcept
{
    m_alwaysOnTop = alwaysOnTop;
    if (m_visible && m_target)
        PositionTo(m_target);
}

COLORREF HighlightFrame::BorderColor() const noexcept
{
    switch (m_state)
    {
    case State::Green:  return RGB(60, 180, 75);
    case State::Blue:   return RGB(60, 140, 255);
    case State::Violet: return RGB(165, 95, 225);
    case State::Grey:   return RGB(150, 150, 150);
    case State::Red:    return RGB(220, 60, 60);
    case State::Amber:
    default:            return RGB(255, 176, 0);
    }
}

void HighlightFrame::PositionTo(HWND target) noexcept
{
    RECT rect{};
    if (!QueryRect(target, rect))
    {
        Hide();
        return;
    }
    const int width = std::max(1L, rect.right - rect.left);
    const int height = std::max(1L, rect.bottom - rect.top);
    const bool resized = (width != m_width || height != m_height);

    m_target = target;
    m_width = width;
    m_height = height;

    SetWindowPos(
        m_hwnd, nullptr, rect.left, rect.top, width, height,
        SWP_NOACTIVATE | SWP_NOZORDER);

    // Z-порядок как в AutoIt _SetFrameOrder: topmost-цель (или popup/tooltip)
    // требует topmost-рамки; иначе рамка ставится сразу над корнем цели, но
    // ниже окон, которые уже находятся выше него.
    HWND root = GetAncestor(target, GA_ROOT);
    if (!root)
        root = target;
    wchar_t rootClass[128]{};
    GetClassNameW(root, rootClass, 128);
    const auto rootExStyle = static_cast<DWORD>(GetWindowLongPtrW(root, GWL_EXSTYLE));
    const bool targetTopmost = (rootExStyle & WS_EX_TOPMOST) != 0 ||
                               _wcsicmp(rootClass, L"#32768") == 0 ||
                               _wcsicmp(rootClass, L"tooltips_class32") == 0;
    HWND insertAfter = HWND_TOP;
    if (m_alwaysOnTop || targetTopmost)
    {
        insertAfter = HWND_TOPMOST;
    }
    else
    {
        const HWND above = GetWindow(root, GW_HWNDPREV);
        if (above && (GetWindowLongPtrW(above, GWL_EXSTYLE) & WS_EX_TOPMOST) == 0)
            insertAfter = above;
    }
    SetWindowPos(
        m_hwnd, insertAfter, 0, 0, 0, 0,
        SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);

    if (!m_visible)
    {
        ShowWindow(m_hwnd, SW_SHOWNOACTIVATE);
        m_visible = true;
        BeginFade();
    }
    else if (resized)
    {
        Render();
    }
}

void HighlightFrame::MoveTo(HWND target)
{
    if (!m_hwnd)
        return;
    if (!target || !IsWindow(target) || IsIconic(target))
    {
        Hide();
        return;
    }
    PositionTo(target);
}

void HighlightFrame::Hide() noexcept
{
    if (!m_hwnd || !m_visible)
        return;
    ShowWindow(m_hwnd, SW_HIDE);
    m_visible = false;
    m_target = nullptr;
    m_fading = false;
    KillTimer(m_hwnd, kFadeTimer);
}

void HighlightFrame::BeginFade() noexcept
{
    m_alpha = 0;
    m_fading = true;
    SetTimer(m_hwnd, kFadeTimer, 20, nullptr);
    Render();
}

void HighlightFrame::Flash() noexcept
{
    if (!m_hwnd || !m_visible)
        return;
    m_flashTicks = 6;
    m_flashPhase = true;
    SetTimer(m_hwnd, kFlashTimer, 60, nullptr);
    Render();
}

void HighlightFrame::Render() noexcept
{
    if (!m_hwnd || m_width <= 0 || m_height <= 0)
        return;

    const UINT dpi = GetDpiForWindow(m_hwnd);
    const int border = std::max(2, ScaleByDpi(kBorderPx, dpi ? dpi : 96));

    // ── 32-bpp premultiplied BGRA DIB ────────────────────────────────────────
    BITMAPINFO bmi{};
    bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bmi.bmiHeader.biWidth = m_width;
    bmi.bmiHeader.biHeight = -m_height; // верхне-левая система
    bmi.bmiHeader.biPlanes = 1;
    bmi.bmiHeader.biBitCount = 32;
    bmi.bmiHeader.biCompression = BI_RGB;

    void* bits = nullptr;
    HBITMAP dib = CreateDIBSection(nullptr, &bmi, DIB_RGB_COLORS, &bits, nullptr, 0);
    if (!dib || !bits)
        return;
    auto freeDib = [&]() noexcept { DeleteObject(dib); };

    auto* px = static_cast<unsigned char*>(bits);
    const size_t stride = static_cast<size_t>(m_width) * 4;
    std::memset(px, 0, stride * static_cast<size_t>(m_height));

    const COLORREF borderRgb = m_flashPhase ? RGB(255, 255, 255) : BorderColor();
    const unsigned br = GetRValue(borderRgb);
    const unsigned bg = GetGValue(borderRgb);
    const unsigned bb = GetBValue(borderRgb);

    auto putPixel = [&](int x, int y, unsigned r, unsigned g, unsigned b, unsigned a) noexcept
    {
        unsigned char* p = px + static_cast<size_t>(y) * stride + static_cast<size_t>(x) * 4;
        p[0] = static_cast<unsigned char>(b); // BGRA
        p[1] = static_cast<unsigned char>(g);
        p[2] = static_cast<unsigned char>(r);
        p[3] = static_cast<unsigned char>(a);
    };

    // Заливка интерьора (прозрачная, лёгкий чёрный тинт — только альфа).
    for (int y = border; y < m_height - border; ++y)
    {
        for (int x = border; x < m_width - border; ++x)
            putPixel(x, y, 0, 0, 0, kTintAlpha);
    }
    // Рамка (непрозрачная, premult = сам цвет).
    const int effBorder = m_flashPhase ? border * 2 : border;
    for (int y = 0; y < m_height; ++y)
    {
        for (int x = 0; x < m_width; ++x)
        {
            if (x < effBorder || y < effBorder ||
                x >= m_width - effBorder || y >= m_height - effBorder)
            {
                putPixel(x, y, br, bg, bb, 255);
            }
        }
    }

    // ── Угловой тег: GDI-текст в тот же DIB, затем альфа-постпроход ─────────
    {
        HDC dc = CreateCompatibleDC(nullptr);
        if (dc)
        {
            HGDIOBJ oldBmp = SelectObject(dc, dib);
            HFONT font = CreateFontW(
                -ScaleByDpi(12, dpi ? dpi : 96), 0, 0, 0, FW_BOLD, FALSE, FALSE, FALSE,
                DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS,
                NONANTIALIASED_QUALITY, DEFAULT_PITCH, L"Segoe UI");
            HGDIOBJ oldFont = SelectObject(dc, font ? static_cast<HGDIOBJ>(font) : GetStockObject(DEFAULT_GUI_FONT));
            SetBkMode(dc, TRANSPARENT);
            SetTextColor(dc, RGB(255, 255, 255));

            wchar_t tag[160]{};
            wchar_t cls[96]{};
            if (m_target)
                GetClassNameW(m_target, cls, 96);
            swprintf_s(
                tag, L"%s · %d×%d",
                cls[0] ? cls : L"?", m_width, m_height);
            TextOutW(dc, effBorder + ScaleByDpi(4, dpi ? dpi : 96),
                     effBorder + ScaleByDpi(3, dpi ? dpi : 96), tag, static_cast<int>(wcslen(tag)));

            SelectObject(dc, oldFont);
            if (font)
                DeleteObject(font);
            SelectObject(dc, oldBmp);
            DeleteDC(dc);
        }
    }

    // GDI пишет альфу 0: любые немаскированные пиксели текста → непрозрачные.
    for (int y = 0; y < m_height; ++y)
    {
        unsigned char* row = px + static_cast<size_t>(y) * stride;
        for (int x = 0; x < m_width; ++x)
        {
            unsigned char* p = row + static_cast<size_t>(x) * 4;
            if (p[3] == 0 && (p[0] | p[1] | p[2]) != 0)
                p[3] = (std::max)({ p[0], p[1], p[2] });
        }
    }

    // ── Публикация через UpdateLayeredWindow ────────────────────────────────
    POINT ptDst{ 0, 0 };
    if (m_target)
    {
        RECT rect{};
        if (QueryRect(m_target, rect))
        {
            ptDst.x = rect.left;
            ptDst.y = rect.top;
        }
    }
    SIZE size{ m_width, m_height };
    POINT ptSrc{ 0, 0 };
    BLENDFUNCTION blend{};
    blend.BlendOp = AC_SRC_OVER;
    blend.SourceConstantAlpha = static_cast<BYTE>(m_alpha);
    blend.AlphaFormat = AC_SRC_ALPHA;

    HDC dc = CreateCompatibleDC(nullptr);
    if (dc)
    {
        HGDIOBJ old = SelectObject(dc, dib);
        UpdateLayeredWindow(
            m_hwnd, nullptr, &ptDst, &size, dc, &ptSrc, 0, &blend, ULW_ALPHA);
        SelectObject(dc, old);
        DeleteDC(dc);
    }

    freeDib();
}
