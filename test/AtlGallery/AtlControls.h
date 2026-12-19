#pragma once

#include "pch.h"

// Вспомогательная информация о созданном (или пропущенном) контроле для Class Inspector.
struct ControlMeta
{
    HWND         hwnd = nullptr;
    std::wstring expectedClass;
    std::wstring category;
    std::wstring notes;
};

// Проверка, зарегистрирован ли базовый класс окна (глобально или в текущем модуле).
[[nodiscard]] inline bool IsWin32ClassRegistered(LPCWSTR className) noexcept
{
    if (!className || !*className)
        return false;

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    if (::GetClassInfoExW(nullptr, className, &wc) != FALSE)
        return true;

    return ::GetClassInfoExW(::GetModuleHandleW(nullptr), className, &wc) != FALSE;
}

// Безопасное создание контрола на базе CWindowImpl с регистрацией метаданных.
template <typename TCtrl>
[[nodiscard]] HWND CreateAtlControlSafe(
    TCtrl& ctrl,
    HWND parent,
    RECT rc,
    LPCWSTR text,
    DWORD style,
    DWORD exStyle,
    UINT id,
    LPCWSTR baseClass,
    std::wstring_view category,
    std::wstring_view notes,
    std::vector<ControlMeta>& metaOut)
{
    if (baseClass && !IsWin32ClassRegistered(baseClass))
    {
        ControlMeta skipped{};
        skipped.expectedClass = baseClass;
        skipped.category = L"Skipped";
        skipped.notes = std::wstring(L"Base class not registered: ") + baseClass;
        metaOut.push_back(std::move(skipped));
        return nullptr;
    }

    HWND hwnd = ctrl.Create(
        parent,
        rc,
        text,
        style,
        exStyle,
        ATL::_U_MENUorID(id));

    if (!hwnd)
    {
        const DWORD err = ::GetLastError();
        wchar_t buf[128]{};
        swprintf_s(buf, L"Create failed (GLE=%lu) [%.*s]",
            err, static_cast<int>(notes.size()), notes.data());

        ControlMeta failed{};
        failed.expectedClass = baseClass ? baseClass : L"ATL:<hex>";
        failed.category = L"Failed";
        failed.notes = buf;
        metaOut.push_back(std::move(failed));
        return nullptr;
    }

    ControlMeta entry{};
    entry.hwnd = hwnd;
    entry.expectedClass = baseClass ? baseClass : L"(custom ATL)";
    entry.category = category;
    entry.notes = notes;
    metaOut.push_back(std::move(entry));
    return hwnd;
}

// Масштабирование логических пикселей (96 DPI) под текущий DPI окна.
[[nodiscard]] inline int ScaleDpi(int px, UINT dpi) noexcept
{
    return ::MulDiv(px, static_cast<int>(dpi), 96);
}

// ---------------------------------------------------------------------------
// Стандартные суперклассы ATL:<BaseClass>
//
// Важно: в MSVC ATL (atlwin.h) вызов DECLARE_WND_SUPERCLASS(nullptr, Base)
// генерирует имя класса вида "ATL:<hex>" (адрес WndProc), а НЕ "ATL:<Base>".
// Поэтому для стабильных имён задаём явный строковый литерал "ATL:<Base>".
// ---------------------------------------------------------------------------

class CAtlButton : public ATL::CWindowImpl<CAtlButton>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:BUTTON", L"BUTTON")

    BEGIN_MSG_MAP(CAtlButton)
    END_MSG_MAP()
};

// Единый класс для ATL:STATIC; при m_customPaint == true перехватывает WM_PAINT
// (тест сценария, когда caller — EXE приложения, а не user32/comctl32).
class CAtlStatic : public ATL::CWindowImpl<CAtlStatic>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:STATIC", L"STATIC")

    void SetCustomPaint(bool enabled) noexcept
    {
        m_customPaint = enabled;
    }

    BEGIN_MSG_MAP(CAtlStatic)
        MESSAGE_HANDLER(WM_PAINT, OnPaint)
    END_MSG_MAP()

private:
    bool m_customPaint = false;

    LRESULT OnPaint(UINT, WPARAM, LPARAM, BOOL& bHandled)
    {
        if (!m_customPaint)
        {
            bHandled = FALSE;
            return 0;
        }

        PAINTSTRUCT ps{};
        HDC hdc = ::BeginPaint(m_hWnd, &ps);
        auto endPaint = wil::scope_exit([&] { ::EndPaint(m_hWnd, &ps); });

        RECT rc{};
        ::GetClientRect(m_hWnd, &rc);

        wil::unique_hbrush bg{ ::CreateSolidBrush(RGB(232, 240, 254)) };
        if (bg)
            ::FillRect(hdc, &rc, bg.get());

        ::SetBkMode(hdc, TRANSPARENT);
        ::SetTextColor(hdc, RGB(24, 56, 128));

        HFONT font = reinterpret_cast<HFONT>(::SendMessageW(m_hWnd, WM_GETFONT, 0, 0));
        HGDIOBJ oldFont = font ? ::SelectObject(hdc, font) : nullptr;
        auto restoreFont = wil::scope_exit([&] {
            if (oldFont)
                ::SelectObject(hdc, oldFont);
        });

        wchar_t text[256]{};
        ::GetWindowTextW(m_hWnd, text, static_cast<int>(std::size(text)));
        ::DrawTextW(hdc, text, -1, &rc, DT_SINGLELINE | DT_VCENTER | DT_CENTER | DT_END_ELLIPSIS);
        return 0;
    }
};

class CAtlEdit : public ATL::CWindowImpl<CAtlEdit>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:EDIT", L"EDIT")

    BEGIN_MSG_MAP(CAtlEdit)
    END_MSG_MAP()
};

// Единый класс для дочернего ATL:LISTBOX и всплывающего WS_POPUP ATL:LISTBOX
// (аналог popup-сценария из Windows Style Builder).
class CAtlListBox : public ATL::CWindowImpl<CAtlListBox>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:LISTBOX", L"LISTBOX")

    void ConfigureAsPopup(std::function<void(int)> onSelect)
    {
        m_isPopup = true;
        m_onSelect = std::move(onSelect);
    }

    BEGIN_MSG_MAP(CAtlListBox)
        MESSAGE_HANDLER(WM_KILLFOCUS, OnKillFocus)
        MESSAGE_HANDLER(WM_KEYDOWN, OnKeyDown)
        MESSAGE_HANDLER(WM_LBUTTONUP, OnLButtonUp)
    END_MSG_MAP()

private:
    bool m_isPopup = false;
    std::function<void(int)> m_onSelect;

    LRESULT OnKillFocus(UINT, WPARAM, LPARAM, BOOL& bHandled)
    {
        if (!m_isPopup)
        {
            bHandled = FALSE;
            return 0;
        }
        ::ShowWindow(m_hWnd, SW_HIDE);
        return 0;
    }

    LRESULT OnKeyDown(UINT, WPARAM wParam, LPARAM, BOOL& bHandled)
    {
        if (!m_isPopup)
        {
            bHandled = FALSE;
            return 0;
        }
        if (wParam == VK_ESCAPE)
        {
            ::ShowWindow(m_hWnd, SW_HIDE);
            return 0;
        }
        if (wParam == VK_RETURN)
        {
            const int sel = static_cast<int>(::SendMessageW(m_hWnd, LB_GETCURSEL, 0, 0));
            ::ShowWindow(m_hWnd, SW_HIDE);
            if (m_onSelect)
                m_onSelect(sel);
            return 0;
        }
        bHandled = FALSE;
        return 0;
    }

    LRESULT OnLButtonUp(UINT msg, WPARAM wParam, LPARAM lParam, BOOL& bHandled)
    {
        if (!m_isPopup)
        {
            bHandled = FALSE;
            return 0;
        }
        const LRESULT res = ::CallWindowProcW(m_pfnSuperWindowProc, m_hWnd, msg, wParam, lParam);
        if (IsWindow())
        {
            const int sel = static_cast<int>(::SendMessageW(m_hWnd, LB_GETCURSEL, 0, 0));
            if (sel != LB_ERR)
            {
                ::ShowWindow(m_hWnd, SW_HIDE);
                if (m_onSelect)
                    m_onSelect(sel);
            }
        }
        bHandled = TRUE;
        return res;
    }
};

class CAtlComboBox : public ATL::CWindowImpl<CAtlComboBox>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:COMBOBOX", L"COMBOBOX")

    BEGIN_MSG_MAP(CAtlComboBox)
    END_MSG_MAP()
};

class CAtlScrollBar : public ATL::CWindowImpl<CAtlScrollBar>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:SCROLLBAR", L"SCROLLBAR")

    BEGIN_MSG_MAP(CAtlScrollBar)
    END_MSG_MAP()
};

// ---------------------------------------------------------------------------
// RichEdit суперклассы
// ---------------------------------------------------------------------------

class CAtlRichEdit20W : public ATL::CWindowImpl<CAtlRichEdit20W>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:RichEdit20W", L"RichEdit20W")

    BEGIN_MSG_MAP(CAtlRichEdit20W)
    END_MSG_MAP()
};

class CAtlRichEdit50W : public ATL::CWindowImpl<CAtlRichEdit50W>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:RICHEDIT50W", L"RICHEDIT50W")

    BEGIN_MSG_MAP(CAtlRichEdit50W)
    END_MSG_MAP()
};

// ---------------------------------------------------------------------------
// Суперклассы Common Controls (comctl32.dll v6)
// ---------------------------------------------------------------------------

class CAtlListView : public ATL::CWindowImpl<CAtlListView>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:SysListView32", L"SysListView32")

    BEGIN_MSG_MAP(CAtlListView)
    END_MSG_MAP()
};

class CAtlTreeView : public ATL::CWindowImpl<CAtlTreeView>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:SysTreeView32", L"SysTreeView32")

    BEGIN_MSG_MAP(CAtlTreeView)
    END_MSG_MAP()
};

class CAtlTabControl : public ATL::CWindowImpl<CAtlTabControl>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:SysTabControl32", L"SysTabControl32")

    BEGIN_MSG_MAP(CAtlTabControl)
    END_MSG_MAP()
};

class CAtlHeader : public ATL::CWindowImpl<CAtlHeader>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:SysHeader32", L"SysHeader32")

    BEGIN_MSG_MAP(CAtlHeader)
    END_MSG_MAP()
};

class CAtlProgressBar : public ATL::CWindowImpl<CAtlProgressBar>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:msctls_progress32", L"msctls_progress32")

    BEGIN_MSG_MAP(CAtlProgressBar)
    END_MSG_MAP()
};

class CAtlStatusBar : public ATL::CWindowImpl<CAtlStatusBar>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:msctls_statusbar32", L"msctls_statusbar32")

    BEGIN_MSG_MAP(CAtlStatusBar)
    END_MSG_MAP()
};

class CAtlTrackBar : public ATL::CWindowImpl<CAtlTrackBar>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:msctls_trackbar32", L"msctls_trackbar32")

    BEGIN_MSG_MAP(CAtlTrackBar)
    END_MSG_MAP()
};

class CAtlUpDown : public ATL::CWindowImpl<CAtlUpDown>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:msctls_updown32", L"msctls_updown32")

    BEGIN_MSG_MAP(CAtlUpDown)
    END_MSG_MAP()
};

class CAtlDateTimePicker : public ATL::CWindowImpl<CAtlDateTimePicker>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:SysDateTimePick32", L"SysDateTimePick32")

    BEGIN_MSG_MAP(CAtlDateTimePicker)
    END_MSG_MAP()
};

class CAtlMonthCal : public ATL::CWindowImpl<CAtlMonthCal>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:SysMonthCal32", L"SysMonthCal32")

    BEGIN_MSG_MAP(CAtlMonthCal)
    END_MSG_MAP()
};

class CAtlReBar : public ATL::CWindowImpl<CAtlReBar>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:ReBarWindow32", L"ReBarWindow32")

    BEGIN_MSG_MAP(CAtlReBar)
    END_MSG_MAP()
};

class CAtlToolBar : public ATL::CWindowImpl<CAtlToolBar>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:ToolbarWindow32", L"ToolbarWindow32")

    BEGIN_MSG_MAP(CAtlToolBar)
    END_MSG_MAP()
};

class CAtlComboBoxEx : public ATL::CWindowImpl<CAtlComboBoxEx>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:ComboBoxEx32", L"ComboBoxEx32")

    BEGIN_MSG_MAP(CAtlComboBoxEx)
    END_MSG_MAP()
};

class CAtlSysLink : public ATL::CWindowImpl<CAtlSysLink>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:SysLink", L"SysLink")

    BEGIN_MSG_MAP(CAtlSysLink)
    END_MSG_MAP()
};

class CAtlAnimate : public ATL::CWindowImpl<CAtlAnimate>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:SysAnimate32", L"SysAnimate32")

    BEGIN_MSG_MAP(CAtlAnimate)
    END_MSG_MAP()
};

class CAtlHotKey : public ATL::CWindowImpl<CAtlHotKey>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:msctls_hotkey32", L"msctls_hotkey32")

    BEGIN_MSG_MAP(CAtlHotKey)
    END_MSG_MAP()
};

class CAtlIPAddress : public ATL::CWindowImpl<CAtlIPAddress>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:SysIPAddress32", L"SysIPAddress32")

    BEGIN_MSG_MAP(CAtlIPAddress)
    END_MSG_MAP()
};

class CAtlTooltipPopup : public ATL::CWindowImpl<
    CAtlTooltipPopup,
    ATL::CWindow,
    ATL::CWinTraits<WS_POPUP | TTS_ALWAYSTIP | TTS_NOPREFIX, WS_EX_TOPMOST>>
{
public:
    DECLARE_WND_SUPERCLASS(L"ATL:tooltips_class32", L"tooltips_class32")

    BEGIN_MSG_MAP(CAtlTooltipPopup)
    END_MSG_MAP()
};

// ---------------------------------------------------------------------------
// Особые случаи ATL: ATL:<hex>, нестандартное имя ATL:*, суперкласс без ATL:
// ---------------------------------------------------------------------------

// Показывает поведение DECLARE_WND_SUPERCLASS(nullptr, L"BUTTON") — класс ATL:<hex>.
class CAtlHexButton : public ATL::CWindowImpl<CAtlHexButton>
{
public:
    DECLARE_WND_SUPERCLASS(nullptr, L"BUTTON")

    BEGIN_MSG_MAP(CAtlHexButton)
    END_MSG_MAP()
};

// Переименованный суперкласс EDIT без префикса ATL:.
class CAtlNamedSuperEdit : public ATL::CWindowImpl<CAtlNamedSuperEdit>
{
public:
    DECLARE_WND_SUPERCLASS(L"AtlGalleryNamedEdit", L"EDIT")

    BEGIN_MSG_MAP(CAtlNamedSuperEdit)
    END_MSG_MAP()
};

// Контейнер-страница и вложенный контейнер класса ATL:<hex>.
// Проксирует уведомления и отрисовку owner-draw в обработчик родительского окна.
class CAtlHexContainer : public ATL::CWindowImpl<CAtlHexContainer>
{
public:
    DECLARE_WND_CLASS_EX(nullptr, CS_HREDRAW | CS_VREDRAW, COLOR_WINDOW)

    void SetNotifySink(HWND sink) noexcept
    {
        m_notifySink = sink;
    }

    BEGIN_MSG_MAP(CAtlHexContainer)
        MESSAGE_HANDLER(WM_ERASEBKGND, OnEraseBkgnd)
        MESSAGE_HANDLER(WM_CTLCOLORSTATIC, OnCtlColorStaticOrBtn)
        MESSAGE_HANDLER(WM_CTLCOLORBTN, OnCtlColorStaticOrBtn)
        MESSAGE_HANDLER(WM_COMMAND, ForwardToSink)
        MESSAGE_HANDLER(WM_NOTIFY, ForwardToSink)
        MESSAGE_HANDLER(WM_HSCROLL, ForwardToSink)
        MESSAGE_HANDLER(WM_VSCROLL, ForwardToSink)
        MESSAGE_HANDLER(WM_DRAWITEM, ForwardToSink)
        MESSAGE_HANDLER(WM_MEASUREITEM, ForwardToSink)
    END_MSG_MAP()

private:
    HWND m_notifySink = nullptr;

    LRESULT OnEraseBkgnd(UINT, WPARAM wParam, LPARAM, BOOL&)
    {
        HDC hdc = reinterpret_cast<HDC>(wParam);
        RECT rc{};
        ::GetClientRect(m_hWnd, &rc);
        ::FillRect(hdc, &rc, ::GetSysColorBrush(COLOR_WINDOW));
        return 1;
    }

    LRESULT OnCtlColorStaticOrBtn(UINT, WPARAM wParam, LPARAM, BOOL&)
    {
        HDC hdc = reinterpret_cast<HDC>(wParam);
        ::SetBkMode(hdc, TRANSPARENT);
        ::SetTextColor(hdc, ::GetSysColor(COLOR_WINDOWTEXT));
        return reinterpret_cast<LRESULT>(::GetSysColorBrush(COLOR_WINDOW));
    }

    LRESULT ForwardToSink(UINT msg, WPARAM wParam, LPARAM lParam, BOOL& bHandled)
    {
        if (m_notifySink && ::IsWindow(m_notifySink))
            return ::SendMessageW(m_notifySink, msg, wParam, lParam);
        bHandled = FALSE;
        return 0;
    }
};

// Кастомная поверхность ATL:<hex>, проверяющая все 3 канала отрисовки:
// BeginPaint, GetDC/ReleaseDC и CreateCompatibleDC + BitBlt.
class CAtlHexCanvas : public ATL::CWindowImpl<CAtlHexCanvas>
{
public:
    DECLARE_WND_CLASS_EX(nullptr, CS_HREDRAW | CS_VREDRAW, -1)

    void SetUseDoubleBuffer(bool enabled) noexcept
    {
        m_useDoubleBuffer = enabled;
        if (IsWindow())
            ::InvalidateRect(m_hWnd, nullptr, FALSE);
    }

    void PaintViaGetDC()
    {
        if (!IsWindow())
            return;
        ++m_getDcCount;
        HDC hdc = ::GetDC(m_hWnd);
        if (!hdc)
            return;
        auto releaseDc = wil::scope_exit([&] { ::ReleaseDC(m_hWnd, hdc); });

        RECT rc{};
        ::GetClientRect(m_hWnd, &rc);
        DrawContent(hdc, rc, L"Channel: GetDC / ReleaseDC");
    }

    void PaintViaCompatDC()
    {
        if (!IsWindow())
            return;
        ++m_compatDcCount;
        HDC hdc = ::GetDC(m_hWnd);
        if (!hdc)
            return;
        auto releaseDc = wil::scope_exit([&] { ::ReleaseDC(m_hWnd, hdc); });

        RECT rc{};
        ::GetClientRect(m_hWnd, &rc);
        RenderBuffered(hdc, rc, L"Channel: CreateCompatibleDC + BitBlt");
    }

    BEGIN_MSG_MAP(CAtlHexCanvas)
        MESSAGE_HANDLER(WM_ERASEBKGND, OnEraseBkgnd)
        MESSAGE_HANDLER(WM_PAINT, OnPaint)
    END_MSG_MAP()

private:
    bool m_useDoubleBuffer = false;
    int  m_getDcCount = 0;
    int  m_compatDcCount = 0;

    LRESULT OnEraseBkgnd(UINT, WPARAM, LPARAM, BOOL&)
    {
        return 1;
    }

    LRESULT OnPaint(UINT, WPARAM, LPARAM, BOOL&)
    {
        PAINTSTRUCT ps{};
        HDC hdc = ::BeginPaint(m_hWnd, &ps);
        auto endPaint = wil::scope_exit([&] { ::EndPaint(m_hWnd, &ps); });

        RECT rc{};
        ::GetClientRect(m_hWnd, &rc);
        if (m_useDoubleBuffer)
            RenderBuffered(hdc, rc, L"Channel: BeginPaint (double-buffered CompatDC)");
        else
            DrawContent(hdc, rc, L"Channel: BeginPaint (direct DC)");
        return 0;
    }

    void RenderBuffered(HDC targetDc, const RECT& rc, LPCWSTR label)
    {
        const int w = rc.right - rc.left;
        const int h = rc.bottom - rc.top;
        if (w <= 0 || h <= 0)
            return;

        HDC memDc = ::CreateCompatibleDC(targetDc);
        if (!memDc)
        {
            DrawContent(targetDc, rc, label);
            return;
        }
        auto deleteDc = wil::scope_exit([&] { ::DeleteDC(memDc); });

        wil::unique_hbitmap bmp{ ::CreateCompatibleBitmap(targetDc, w, h) };
        if (!bmp)
        {
            DrawContent(targetDc, rc, label);
            return;
        }
        HGDIOBJ oldBmp = ::SelectObject(memDc, bmp.get());
        auto restoreBmp = wil::scope_exit([&] { ::SelectObject(memDc, oldBmp); });

        RECT localRc{ 0, 0, w, h };
        DrawContent(memDc, localRc, label);
        ::BitBlt(targetDc, rc.left, rc.top, w, h, memDc, 0, 0, SRCCOPY);
    }

    void DrawContent(HDC hdc, const RECT& rc, LPCWSTR channelLabel)
    {
        wil::unique_hbrush bg{ ::CreateSolidBrush(RGB(246, 248, 252)) };
        if (bg)
            ::FillRect(hdc, &rc, bg.get());

        wil::unique_hpen borderPen{ ::CreatePen(PS_SOLID, 1, RGB(120, 140, 180)) };
        HGDIOBJ oldPen = borderPen ? ::SelectObject(hdc, borderPen.get()) : nullptr;
        HGDIOBJ oldBrush = ::SelectObject(hdc, ::GetStockObject(NULL_BRUSH));
        auto restoreGdi = wil::scope_exit([&] {
            ::SelectObject(hdc, oldBrush);
            if (oldPen)
                ::SelectObject(hdc, oldPen);
        });
        ::Rectangle(hdc, rc.left, rc.top, rc.right, rc.bottom);

        const UINT dpi = ::GetDpiForWindow(m_hWnd);
        const int pad = ScaleDpi(10, dpi);

        // Тест DrawThemeBackground.
        RECT themeRc{ rc.left + pad, rc.top + pad, rc.right - pad, rc.top + ScaleDpi(42, dpi) };
        HTHEME hTheme = ::OpenThemeData(m_hWnd, L"Button");
        if (hTheme)
        {
            auto closeTheme = wil::scope_exit([&] { ::CloseThemeData(hTheme); });
            ::DrawThemeBackground(hTheme, hdc, BP_PUSHBUTTON, PBS_HOT, &themeRc, nullptr);
        }
        else
        {
            ::DrawFrameControl(hdc, &themeRc, DFC_BUTTON, DFCS_BUTTONPUSH);
        }

        HFONT font = reinterpret_cast<HFONT>(::SendMessageW(m_hWnd, WM_GETFONT, 0, 0));
        HGDIOBJ oldFont = font ? ::SelectObject(hdc, font) : nullptr;
        auto restoreFont = wil::scope_exit([&] {
            if (oldFont)
                ::SelectObject(hdc, oldFont);
        });

        // Тест DrawTextW.
        ::SetBkMode(hdc, TRANSPARENT);
        ::SetTextColor(hdc, RGB(20, 30, 50));
        ::DrawTextW(hdc, L"DrawThemeBackground(BP_PUSHBUTTON) + DrawTextW", -1,
            &themeRc, DT_SINGLELINE | DT_CENTER | DT_VCENTER | DT_END_ELLIPSIS);

        // Тест ExtTextOutW с ETO_OPAQUE.
        RECT etoRc{ rc.left + pad, themeRc.bottom + ScaleDpi(8, dpi), rc.right - pad, themeRc.bottom + ScaleDpi(34, dpi) };
        const COLORREF oldBk = ::SetBkColor(hdc, RGB(224, 236, 255));
        const UINT oldMode = ::SetBkMode(hdc, OPAQUE);
        wchar_t line1[128]{};
        swprintf_s(line1, L"ExtTextOutW(ETO_OPAQUE) | %s", channelLabel);
        ::ExtTextOutW(hdc, etoRc.left + ScaleDpi(6, dpi), etoRc.top + ScaleDpi(4, dpi),
            ETO_OPAQUE | ETO_CLIPPED, &etoRc, line1, static_cast<UINT>(wcslen(line1)), nullptr);
        ::SetBkColor(hdc, oldBk);
        ::SetBkMode(hdc, oldMode);

        // Нижняя строка состояния с реальным именем класса и счётчиками каналов.
        wchar_t cls[128]{};
        ::GetClassNameW(m_hWnd, cls, static_cast<int>(std::size(cls)));
        wchar_t line2[256]{};
        swprintf_s(line2, L"Runtime class: %s | GetDC=%d | CompatDC=%d",
            cls, m_getDcCount, m_compatDcCount);
        RECT infoRc{ rc.left + pad, etoRc.bottom + ScaleDpi(6, dpi), rc.right - pad, rc.bottom - pad };
        ::SetBkMode(hdc, TRANSPARENT);
        ::SetTextColor(hdc, RGB(70, 80, 100));
        ::DrawTextW(hdc, line2, -1, &infoRc, DT_WORDBREAK);
    }
};

// Нестандартный именованный класс ATL:* (не hex и не из белого списка Win32-суперклассов).
class CAtlCustomNamedClass : public ATL::CWindowImpl<CAtlCustomNamedClass>
{
public:
    DECLARE_WND_CLASS_EX(L"ATL:CustomCanvas", CS_HREDRAW | CS_VREDRAW, COLOR_WINDOW)

    BEGIN_MSG_MAP(CAtlCustomNamedClass)
        MESSAGE_HANDLER(WM_PAINT, OnPaint)
    END_MSG_MAP()

private:
    LRESULT OnPaint(UINT, WPARAM, LPARAM, BOOL&)
    {
        PAINTSTRUCT ps{};
        HDC hdc = ::BeginPaint(m_hWnd, &ps);
        auto endPaint = wil::scope_exit([&] { ::EndPaint(m_hWnd, &ps); });

        RECT rc{};
        ::GetClientRect(m_hWnd, &rc);
        wil::unique_hbrush bg{ ::CreateSolidBrush(RGB(255, 246, 232)) };
        if (bg)
            ::FillRect(hdc, &rc, bg.get());

        wil::unique_hpen pen{ ::CreatePen(PS_DASH, 1, RGB(180, 120, 40)) };
        HGDIOBJ oldPen = pen ? ::SelectObject(hdc, pen.get()) : nullptr;
        HGDIOBJ oldBrush = ::SelectObject(hdc, ::GetStockObject(NULL_BRUSH));
        auto restoreGdi = wil::scope_exit([&] {
            ::SelectObject(hdc, oldBrush);
            if (oldPen)
                ::SelectObject(hdc, oldPen);
        });
        ::Rectangle(hdc, rc.left, rc.top, rc.right, rc.bottom);

        HFONT font = reinterpret_cast<HFONT>(::SendMessageW(m_hWnd, WM_GETFONT, 0, 0));
        HGDIOBJ oldFont = font ? ::SelectObject(hdc, font) : nullptr;
        auto restoreFont = wil::scope_exit([&] {
            if (oldFont)
                ::SelectObject(hdc, oldFont);
        });

        ::SetBkMode(hdc, TRANSPARENT);
        ::SetTextColor(hdc, RGB(120, 70, 10));
        ::DrawTextW(hdc, L"ATL:CustomCanvas (non-hex, non-Win32 ATL class)", -1, &rc,
            DT_CENTER | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);
        return 0;
    }
};
