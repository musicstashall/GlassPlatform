#include "pch.h"
#include "MainWindow.h"

namespace
{
    [[nodiscard]] bool IsHexSuffixClass(std::wstring_view cls) noexcept
    {
        if (cls.size() <= 4)
            return false;
        if (_wcsnicmp(cls.data(), L"ATL:", 4) != 0)
            return false;
        for (size_t i = 4; i < cls.size(); ++i)
        {
            const wchar_t c = cls[i];
            const bool isHex = (c >= L'0' && c <= L'9')
                || (c >= L'A' && c <= L'F')
                || (c >= L'a' && c <= L'f');
            if (!isHex)
                return false;
        }
        return true;
    }

    [[nodiscard]] std::wstring FormatHex(DWORD value)
    {
        wchar_t buf[16]{};
        swprintf_s(buf, L"0x%08lX", value);
        return buf;
    }

    [[nodiscard]] std::wstring ReadClassName(HWND hwnd)
    {
        wchar_t cls[256]{};
        if (!hwnd || !::GetClassNameW(hwnd, cls, static_cast<int>(std::size(cls))))
            return L"";
        return cls;
    }
}

// ---------------------------------------------------------------------------
// CAtlHexTopLevelWindow
// ---------------------------------------------------------------------------

void CAtlHexTopLevelWindow::InitChildren(HFONT font, UINT dpi)
{
    m_localMeta.clear();
    auto mkRc = [&](int x, int y, int w, int h) -> RECT {
        return { ScaleDpi(x, dpi), ScaleDpi(y, dpi), ScaleDpi(x + w, dpi), ScaleDpi(y + h, dpi) };
    };

    const std::wstring cls = ReadClassName(m_hWnd);
    const std::wstring labelText = L"Standalone top-level class: " + cls;
    CreateAtlControlSafe(m_label, m_hWnd, mkRc(16, 14, 420, 22), labelText.c_str(),
        WS_CHILD | WS_VISIBLE | SS_LEFT | SS_NOPREFIX, 0, 0,
        L"STATIC", L"ATL:<Win32>", L"Hex window label", m_localMeta);

    CreateAtlControlSafe(m_edit, m_hWnd, mkRc(16, 44, 420, 26), L"ATL:EDIT inside ATL:<hex> top-level window",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | ES_AUTOHSCROLL, WS_EX_CLIENTEDGE, 2001,
        L"EDIT", L"ATL:<Win32>", L"Hex window edit", m_localMeta);

    CreateAtlControlSafe(m_canvas, m_hWnd, mkRc(16, 82, 420, 146), L"HexTopCanvas",
        WS_CHILD | WS_VISIBLE, 0, 2002,
        nullptr, L"ATL:<hex>", L"Hex window canvas", m_localMeta);

    CreateAtlControlSafe(m_btnClose, m_hWnd, mkRc(336, 240, 100, 28), L"Close",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON, 0, IDCANCEL,
        L"BUTTON", L"ATL:<Win32>", L"Close button", m_localMeta);

    if (font)
        ApplyFontRecursive(m_hWnd, font);
}

LRESULT CAtlHexTopLevelWindow::OnEraseBkgnd(UINT, WPARAM wParam, LPARAM, BOOL&)
{
    HDC hdc = reinterpret_cast<HDC>(wParam);
    RECT rc{};
    ::GetClientRect(m_hWnd, &rc);
    ::FillRect(hdc, &rc, ::GetSysColorBrush(COLOR_WINDOW));
    return 1;
}

LRESULT CAtlHexTopLevelWindow::OnCtlColor(UINT, WPARAM wParam, LPARAM, BOOL&)
{
    HDC hdc = reinterpret_cast<HDC>(wParam);
    ::SetBkMode(hdc, TRANSPARENT);
    ::SetTextColor(hdc, ::GetSysColor(COLOR_WINDOWTEXT));
    return reinterpret_cast<LRESULT>(::GetSysColorBrush(COLOR_WINDOW));
}

LRESULT CAtlHexTopLevelWindow::OnCloseCmd(WORD, WORD, HWND, BOOL&)
{
    DestroyWindow();
    return 0;
}

LRESULT CAtlHexTopLevelWindow::OnClose(UINT, WPARAM, LPARAM, BOOL&)
{
    DestroyWindow();
    return 0;
}

// ---------------------------------------------------------------------------
// CAtlHexModalDialog
// ---------------------------------------------------------------------------

[[nodiscard]] bool CAtlHexModalDialog::ShowModal(HWND owner, HFONT font, UINT dpi)
{
    m_localMeta.clear();
    m_closed = false;
    m_accepted = false;

    const int dlgW = ScaleDpi(420, dpi);
    const int dlgH = ScaleDpi(176, dpi);
    RECT ownerRc{};
    if (owner && ::GetWindowRect(owner, &ownerRc))
    {
        const int x = ownerRc.left + ((ownerRc.right - ownerRc.left) - dlgW) / 2;
        const int y = ownerRc.top + ((ownerRc.bottom - ownerRc.top) - dlgH) / 2;
        RECT rc{ x, y, x + dlgW, y + dlgH };
        if (!Create(owner, rc, L"ATL:<hex> Modal Dialog"))
            return false;
    }
    else
    {
        RECT rc{ 100, 100, 100 + dlgW, 100 + dlgH };
        if (!Create(nullptr, rc, L"ATL:<hex> Modal Dialog"))
            return false;
    }

    if (owner)
        ::EnableWindow(owner, FALSE);
    auto restoreOwner = wil::scope_exit([&] {
        if (owner && ::IsWindow(owner))
        {
            ::EnableWindow(owner, TRUE);
            ::SetActiveWindow(owner);
        }
    });

    auto mkRc = [&](int x, int y, int w, int h) -> RECT {
        return { ScaleDpi(x, dpi), ScaleDpi(y, dpi), ScaleDpi(x + w, dpi), ScaleDpi(y + h, dpi) };
    };
    const std::wstring msg = L"Modal class: " + ReadClassName(m_hWnd);
    CreateAtlControlSafe(m_label, m_hWnd, mkRc(16, 16, 370, 22), msg.c_str(),
        WS_CHILD | WS_VISIBLE | SS_LEFT | SS_NOPREFIX, 0, 0,
        L"STATIC", L"ATL:<Win32>", L"Modal label", m_localMeta);
    CreateAtlControlSafe(m_edit, m_hWnd, mkRc(16, 46, 370, 26), L"Editable ATL:EDIT inside modal ATL:<hex>",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | ES_AUTOHSCROLL, WS_EX_CLIENTEDGE, 2101,
        L"EDIT", L"ATL:<Win32>", L"Modal edit", m_localMeta);
    CreateAtlControlSafe(m_btnOk, m_hWnd, mkRc(194, 92, 92, 28), L"OK",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_DEFPUSHBUTTON, 0, IDOK,
        L"BUTTON", L"ATL:<Win32>", L"Modal OK", m_localMeta);
    CreateAtlControlSafe(m_btnCancel, m_hWnd, mkRc(294, 92, 92, 28), L"Cancel",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON, 0, IDCANCEL,
        L"BUTTON", L"ATL:<Win32>", L"Modal Cancel", m_localMeta);

    if (font)
        ApplyFontRecursive(m_hWnd, font);

    MSG m{};
    while (!m_closed)
    {
        const BOOL ret = ::GetMessageW(&m, nullptr, 0, 0);
        if (ret == 0)
        {
            // Возвращаем WM_QUIT в главный цикл сообщений.
            ::PostQuitMessage(static_cast<int>(m.wParam));
            break;
        }
        if (ret < 0)
            break;
        if (m.message == WM_KEYDOWN && m.wParam == VK_ESCAPE)
        {
            m_accepted = false;
            m_closed = true;
            break;
        }
        ::TranslateMessage(&m);
        ::DispatchMessageW(&m);
    }

    if (IsWindow())
        DestroyWindow();

    return m_accepted;
}

LRESULT CAtlHexModalDialog::OnEraseBkgnd(UINT, WPARAM wParam, LPARAM, BOOL&)
{
    HDC hdc = reinterpret_cast<HDC>(wParam);
    RECT rc{};
    ::GetClientRect(m_hWnd, &rc);
    ::FillRect(hdc, &rc, ::GetSysColorBrush(COLOR_WINDOW));
    return 1;
}

LRESULT CAtlHexModalDialog::OnCtlColor(UINT, WPARAM wParam, LPARAM, BOOL&)
{
    HDC hdc = reinterpret_cast<HDC>(wParam);
    ::SetBkMode(hdc, TRANSPARENT);
    ::SetTextColor(hdc, ::GetSysColor(COLOR_WINDOWTEXT));
    return reinterpret_cast<LRESULT>(::GetSysColorBrush(COLOR_WINDOW));
}

LRESULT CAtlHexModalDialog::OnOk(WORD, WORD, HWND, BOOL&)
{
    m_accepted = true;
    m_closed = true;
    return 0;
}

LRESULT CAtlHexModalDialog::OnCancel(WORD, WORD, HWND, BOOL&)
{
    m_accepted = false;
    m_closed = true;
    return 0;
}

LRESULT CAtlHexModalDialog::OnClose(UINT, WPARAM, LPARAM, BOOL&)
{
    m_accepted = false;
    m_closed = true;
    return 0;
}

// ---------------------------------------------------------------------------
// CAtlMainWindow
// ---------------------------------------------------------------------------

[[nodiscard]] HWND CAtlMainWindow::GetPageHost(int index) const noexcept
{
    switch (index)
    {
    case 0: return m_pageStandard.host.m_hWnd;
    case 1: return m_pageCommon.host.m_hWnd;
    case 2: return m_pageBars.host.m_hWnd;
    case 3: return m_pageRichEdit.host.m_hWnd;
    case 4: return m_pageEdgeCases.host.m_hWnd;
    case 5: return m_pageNative.host.m_hWnd;
    case 6: return m_pageInspector.host.m_hWnd;
    default: return nullptr;
    }
}

void CAtlMainWindow::RebuildFont()
{
    NONCLIENTMETRICSW ncm{};
    ncm.cbSize = sizeof(ncm);
    LOGFONTW lf{};
    if (::SystemParametersInfoForDpi(SPI_GETNONCLIENTMETRICS, sizeof(ncm), &ncm, 0, m_dpi))
    {
        lf = ncm.lfMessageFont;
    }
    else
    {
        lf.lfHeight = -ScaleDpi(12, m_dpi);
        wcscpy_s(lf.lfFaceName, L"Segoe UI");
    }

    wil::unique_hfont newFont{ ::CreateFontIndirectW(&lf) };
    if (!newFont)
        return;

    m_uiFont = std::move(newFont);
    ApplyFontRecursive(m_hWnd, m_uiFont.get());
}

LRESULT CAtlMainWindow::OnCreate(UINT, WPARAM, LPARAM, BOOL&)
{
    m_dpi = ::GetDpiForWindow(m_hWnd);
    if (m_dpi == 0)
        m_dpi = 96;

    m_mainMenu.reset(::LoadMenuW(::GetModuleHandleW(nullptr), MAKEINTRESOURCEW(IDR_MAINMENU)));
    if (m_mainMenu && ::SetMenu(m_hWnd, m_mainMenu.get()))
    {
        // После успешного SetMenu владением меню управляет окно (во избежание двойного DestroyMenu).
        m_mainMenu.release();
    }

    const int iconSize = ScaleDpi(16, m_dpi);
    m_imageList.reset(CreateGalleryImageList(iconSize, iconSize));

    RECT rcClient{};
    ::GetClientRect(m_hWnd, &rcClient);

    // Главный TabControl (ATL:SysTabControl32).
    RECT rcTab{ ScaleDpi(6, m_dpi), ScaleDpi(6, m_dpi),
                std::max<int>(ScaleDpi(100, m_dpi), rcClient.right - ScaleDpi(6, m_dpi)),
                std::max<int>(ScaleDpi(100, m_dpi), rcClient.bottom - ScaleDpi(30, m_dpi)) };
    HWND hTab = CreateAtlControlSafe(m_mainTab, m_hWnd, rcTab, nullptr,
        WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS | WS_TABSTOP | TCS_TABS, 0, GalleryIds::kMainTab,
        L"SysTabControl32", L"ATL:<Win32>", L"Main navigation tab control", m_meta);

    if (hTab)
    {
        constexpr LPCWSTR tabTitles[kPageCount] = {
            L"Standard",
            L"Common Controls",
            L"Bars & Pickers",
            L"RichEdit & Popups",
            L"ATL:<hex> & Custom",
            L"Native Baseline",
            L"Class Inspector",
        };
        for (int i = 0; i < kPageCount; ++i)
        {
            TCITEMW tci{};
            tci.mask = TCIF_TEXT;
            tci.pszText = const_cast<LPWSTR>(tabTitles[i]);
            ::SendMessageW(hTab, TCM_INSERTITEMW, static_cast<WPARAM>(i), reinterpret_cast<LPARAM>(&tci));
        }
    }

    // Нижняя строка состояния (ATL:msctls_statusbar32).
    RECT rcSb{ 0, 0, rcClient.right, ScaleDpi(24, m_dpi) };
    HWND hSb = CreateAtlControlSafe(m_statusBar, m_hWnd, rcSb, nullptr,
        WS_CHILD | WS_VISIBLE | SBARS_SIZEGRIP, 0, GalleryIds::kMainStatusBar,
        L"msctls_statusbar32", L"ATL:<Win32>", L"Main status bar", m_meta);
    if (hSb)
    {
        int parts[] = { ScaleDpi(460, m_dpi), ScaleDpi(680, m_dpi), -1 };
        ::SendMessageW(hSb, SB_SETPARTS, 3, reinterpret_cast<LPARAM>(parts));
    }

    // Контейнеры-страницы (класс ATL:<hex>!).
    RECT rcPage = rcTab;
    if (hTab)
        TabCtrl_AdjustRect(hTab, FALSE, &rcPage);

    auto createPageHost = [&](CAtlHexContainer& host, LPCWSTR note) {
        CreateAtlControlSafe(host, m_hWnd, rcPage, nullptr,
            WS_CHILD | WS_CLIPCHILDREN | WS_CLIPSIBLINGS, 0, 0,
            nullptr, L"ATL:<hex>", note, m_meta);
    };

    createPageHost(m_pageStandard.host, L"Page 0 container (ATL:<hex>)");
    createPageHost(m_pageCommon.host, L"Page 1 container (ATL:<hex>)");
    createPageHost(m_pageBars.host, L"Page 2 container (ATL:<hex>)");
    createPageHost(m_pageRichEdit.host, L"Page 3 container (ATL:<hex>)");
    createPageHost(m_pageEdgeCases.host, L"Page 4 container (ATL:<hex>)");
    createPageHost(m_pageNative.host, L"Page 5 container (ATL:<hex>)");
    createPageHost(m_pageInspector.host, L"Page 6 container (ATL:<hex>)");

    // Сначала назначаем системный шрифт контейнерам, затем создаём контролы и применяем шрифт всем.
    BuildStandardPage(m_pageStandard, m_hWnd, m_dpi, m_meta);
    BuildCommonControlsPage(m_pageCommon, m_hWnd, m_imageList.get(), m_dpi, m_meta);
    BuildBarsPickersPage(m_pageBars, m_hWnd, m_imageList.get(), m_dpi, m_meta);
    BuildRichEditPopupsPage(m_pageRichEdit, m_hWnd, m_dpi, m_meta);
    BuildEdgeCasesPage(m_pageEdgeCases, m_hWnd, m_dpi, m_meta);
    BuildNativeBaselinePage(m_pageNative, m_hWnd, m_imageList.get(), m_dpi, m_meta);
    BuildInspectorPage(m_pageInspector, m_hWnd, m_dpi, m_meta);

    RebuildFont();

    // Повторно применяем форматирование RichEdit после WM_SETFONT.
    if (m_pageRichEdit.richEdit20.IsWindow())
    {
        CHARFORMAT2W cf{};
        cf.cbSize = sizeof(cf);
        cf.dwMask = CFM_COLOR | CFM_BOLD;
        cf.crTextColor = RGB(20, 60, 140);
        cf.dwEffects = CFE_BOLD;
        m_pageRichEdit.richEdit20.SendMessageW(EM_SETCHARFORMAT, SCF_ALL, reinterpret_cast<LPARAM>(&cf));
    }
    if (m_pageRichEdit.richEdit50.IsWindow())
    {
        CHARFORMAT2W cf{};
        cf.cbSize = sizeof(cf);
        cf.dwMask = CFM_COLOR | CFM_ITALIC;
        cf.crTextColor = RGB(30, 110, 60);
        cf.dwEffects = CFE_ITALIC;
        m_pageRichEdit.richEdit50.SendMessageW(EM_SETCHARFORMAT, SCF_ALL, reinterpret_cast<LPARAM>(&cf));
    }

    EnsureTooltipCreated();
    LayoutMain(rcClient.right, rcClient.bottom);
    SwitchPage(0);
    RefreshInspector();
    SetStatusText(L"Ready. Press F5 to refresh Class Inspector.");
    return 0;
}

void CAtlMainWindow::LayoutMain(int clientW, int clientH) noexcept
{
    int sbH = 0;
    if (m_statusBar.IsWindow())
    {
        m_statusBar.SendMessageW(WM_SIZE, 0, 0);
        RECT sbRc{};
        m_statusBar.GetWindowRect(&sbRc);
        sbH = sbRc.bottom - sbRc.top;

        int parts[] = {
            std::max<int>(ScaleDpi(240, m_dpi), clientW - ScaleDpi(380, m_dpi)),
            std::max<int>(ScaleDpi(380, m_dpi), clientW - ScaleDpi(170, m_dpi)),
            -1
        };
        m_statusBar.SendMessageW(SB_SETPARTS, 3, reinterpret_cast<LPARAM>(parts));
    }

    const int margin = ScaleDpi(6, m_dpi);
    const int tabW = std::max(ScaleDpi(200, m_dpi), clientW - margin * 2);
    const int tabH = std::max(ScaleDpi(160, m_dpi), clientH - sbH - margin * 2);

    RECT rcTab{ margin, margin, margin + tabW, margin + tabH };
    if (m_mainTab.IsWindow())
        ::SetWindowPos(m_mainTab, nullptr, rcTab.left, rcTab.top, tabW, tabH, SWP_NOZORDER | SWP_NOACTIVATE);

    RECT rcPage = rcTab;
    if (m_mainTab.IsWindow())
        TabCtrl_AdjustRect(m_mainTab, FALSE, &rcPage);

    const int pageW = std::max(ScaleDpi(160, m_dpi), static_cast<int>(rcPage.right - rcPage.left));
    const int pageH = std::max(ScaleDpi(120, m_dpi), static_cast<int>(rcPage.bottom - rcPage.top));

    for (int i = 0; i < kPageCount; ++i)
    {
        if (HWND host = GetPageHost(i))
        {
            ::SetWindowPos(host, nullptr, rcPage.left, rcPage.top, pageW, pageH,
                SWP_NOZORDER | SWP_NOACTIVATE);
        }
    }
    if (HWND activeHost = GetPageHost(m_activePage))
    {
        ::SetWindowPos(activeHost, HWND_TOP, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    ResizeCommonControlsPage(m_pageCommon, pageW, pageH, m_dpi);
    ResizeBarsPickersPage(m_pageBars, pageW, pageH, m_dpi);
    ResizeRichEditPopupsPage(m_pageRichEdit, pageW, pageH, m_dpi);
    ResizeEdgeCasesPage(m_pageEdgeCases, pageW, pageH, m_dpi);
    ResizeNativeBaselinePage(m_pageNative, pageW, pageH, m_dpi);
    ResizeInspectorPage(m_pageInspector, pageW, pageH, m_dpi);
}

void CAtlMainWindow::SwitchPage(int index) noexcept
{
    if (index < 0 || index >= kPageCount)
        return;

    m_activePage = index;

    if (m_mainTab.IsWindow() && TabCtrl_GetCurSel(m_mainTab) != index)
        TabCtrl_SetCurSel(m_mainTab, index);

    // Сначала скрываем все неактивные страницы, чтобы при переходе к меньшему
    // индексу две страницы не оказывались видимыми одновременно.
    for (int i = 0; i < kPageCount; ++i)
    {
        if (i == index)
            continue;
        if (HWND host = GetPageHost(i))
            ::ShowWindow(host, SW_HIDE);
    }

    HWND activeHost = GetPageHost(index);
    const bool wasHidden = (activeHost != nullptr && !::IsWindowVisible(activeHost));

    // Пока новая страница ещё скрыта, очищаем область TabControl, чтобы при
    // DWM/Glass или отложенном WM_ERASEBKGND не оставались пиксели прошлой вкладки.
    if (wasHidden && m_mainTab.IsWindow())
    {
        ::RedrawWindow(m_mainTab, nullptr, nullptr,
            RDW_INVALIDATE | RDW_ERASE | RDW_UPDATENOW);
    }

    if (activeHost)
    {
        ::SetWindowPos(activeHost, HWND_TOP, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        ::RedrawWindow(activeHost, nullptr, nullptr,
            RDW_INVALIDATE | RDW_ERASE | RDW_FRAME | RDW_ALLCHILDREN | RDW_UPDATENOW);
    }

    if (m_statusBar.IsWindow())
    {
        wchar_t tabName[64]{};
        TCITEMW tci{};
        tci.mask = TCIF_TEXT;
        tci.pszText = tabName;
        tci.cchTextMax = static_cast<int>(std::size(tabName));
        m_mainTab.SendMessageW(TCM_GETITEMW, static_cast<WPARAM>(index), reinterpret_cast<LPARAM>(&tci));
        std::wstring pane = L"Tab: ";
        pane += tabName;
        m_statusBar.SendMessageW(SB_SETTEXTW, 1, reinterpret_cast<LPARAM>(pane.c_str()));
    }
}

void CAtlMainWindow::SetStatusText(LPCWSTR text) noexcept
{
    if (m_statusBar.IsWindow() && text)
        m_statusBar.SendMessageW(SB_SETTEXTW, 0, reinterpret_cast<LPARAM>(text));
}

void CAtlMainWindow::ShowListBoxPopup()
{
    if (!m_popupListBox.IsWindow())
    {
        m_popupListBox.ConfigureAsPopup([this](int sel) {
            wchar_t item[128]{};
            if (sel >= 0 && m_popupListBox.IsWindow())
                m_popupListBox.SendMessageW(LB_GETTEXT, static_cast<WPARAM>(sel), reinterpret_cast<LPARAM>(item));
            std::wstring msg = L"Last popup event: ATL:LISTBOX selected \"";
            msg += item;
            msg += L"\"";
            if (m_pageRichEdit.lblPopupResult.IsWindow())
                m_pageRichEdit.lblPopupResult.SetWindowTextW(msg.c_str());
            SetStatusText(msg.c_str());
        });

        RECT rc{ 0, 0, ScaleDpi(240, m_dpi), ScaleDpi(150, m_dpi) };
        HWND hPopup = m_popupListBox.Create(
            m_hWnd,
            rc,
            nullptr,
            WS_POPUP | WS_BORDER | WS_VSCROLL | LBS_NOTIFY | LBS_HASSTRINGS,
            WS_EX_TOPMOST | WS_EX_TOOLWINDOW);
        if (!hPopup)
            return;

        if (m_uiFont)
            m_popupListBox.SendMessageW(WM_SETFONT, reinterpret_cast<WPARAM>(m_uiFont.get()), TRUE);

        constexpr LPCWSTR items[] = {
            L"ATL:LISTBOX Popup Item 1",
            L"ATL:LISTBOX Popup Item 2",
            L"ATL:LISTBOX Popup Item 3",
            L"ATL:LISTBOX Popup Item 4",
            L"ATL:LISTBOX Popup Item 5",
            L"ATL:LISTBOX Popup Item 6",
        };
        for (LPCWSTR s : items)
            m_popupListBox.SendMessageW(LB_ADDSTRING, 0, reinterpret_cast<LPARAM>(s));
        m_popupListBox.SendMessageW(LB_SETCURSEL, 0, 0);
    }

    RECT anchor{};
    if (m_pageRichEdit.btnOpenListBoxPopup.IsWindow() && m_pageRichEdit.btnOpenListBoxPopup.IsWindowVisible())
        m_pageRichEdit.btnOpenListBoxPopup.GetWindowRect(&anchor);
    else
        GetWindowRect(&anchor);

    const int w = ScaleDpi(240, m_dpi);
    const int h = ScaleDpi(150, m_dpi);
    ::SetWindowPos(m_popupListBox, HWND_TOPMOST, anchor.left, anchor.bottom + ScaleDpi(2, m_dpi),
        w, h, SWP_NOACTIVATE);

    const bool useAnimate = m_pageRichEdit.chkUseAnimateWindow.IsWindow()
        && m_pageRichEdit.chkUseAnimateWindow.SendMessageW(BM_GETCHECK, 0, 0) == BST_CHECKED;

    if (useAnimate)
        ::AnimateWindow(m_popupListBox, 140, AW_SLIDE | AW_VER_POSITIVE | AW_ACTIVATE);
    else
        ::ShowWindow(m_popupListBox, SW_SHOW);

    ::SetFocus(m_popupListBox);
    SetStatusText(useAnimate ? L"Opened WS_POPUP ATL:LISTBOX via AnimateWindow" : L"Opened WS_POPUP ATL:LISTBOX");
    RefreshInspector();
}

void CAtlMainWindow::EnsureTooltipCreated()
{
    if (!m_tooltipPopup.IsWindow())
    {
        RECT rc{ 0, 0, 0, 0 };
        HWND hTip = m_tooltipPopup.Create(
            m_hWnd,
            rc,
            nullptr,
            WS_POPUP | TTS_ALWAYSTIP | TTS_NOPREFIX,
            WS_EX_TOPMOST);
        if (!hTip)
            return;

        m_tooltipPopup.SendMessageW(TTM_SETMAXTIPWIDTH, 0, ScaleDpi(320, m_dpi));
    }

    if (!m_tooltipToolAdded && m_pageRichEdit.btnTooltipTarget.IsWindow())
    {
        TTTOOLINFOW ti{};
        ti.cbSize = sizeof(ti);
        ti.hwnd = m_pageRichEdit.host.m_hWnd;
        ti.uFlags = TTF_SUBCLASS | TTF_IDISHWND;
        ti.uId = reinterpret_cast<UINT_PTR>(m_pageRichEdit.btnTooltipTarget.m_hWnd);
        ti.lpszText = const_cast<LPWSTR>(L"Hover tooltip rendered via ATL:tooltips_class32");
        if (m_tooltipPopup.SendMessageW(TTM_ADDTOOLW, 0, reinterpret_cast<LPARAM>(&ti)))
            m_tooltipToolAdded = true;
    }

    if (!m_tooltipTrackAdded)
    {
        TTTOOLINFOW ti{};
        ti.cbSize = sizeof(ti);
        ti.hwnd = m_hWnd;
        ti.uFlags = TTF_TRACK | TTF_ABSOLUTE;
        ti.uId = 1;
        ti.lpszText = const_cast<LPWSTR>(L"Tracked popup tooltip (class: ATL:tooltips_class32)");
        if (m_tooltipPopup.SendMessageW(TTM_ADDTOOLW, 0, reinterpret_cast<LPARAM>(&ti)))
            m_tooltipTrackAdded = true;
    }
}

void CAtlMainWindow::ShowTooltipTrackPopup()
{
    EnsureTooltipCreated();
    if (!m_tooltipPopup.IsWindow() || !m_tooltipTrackAdded)
        return;

    RECT anchor{};
    if (m_pageRichEdit.btnShowTooltipPopup.IsWindow() && m_pageRichEdit.btnShowTooltipPopup.IsWindowVisible())
        m_pageRichEdit.btnShowTooltipPopup.GetWindowRect(&anchor);
    else
        GetWindowRect(&anchor);

    TTTOOLINFOW ti{};
    ti.cbSize = sizeof(ti);
    ti.hwnd = m_hWnd;
    ti.uId = 1;
    m_tooltipPopup.SendMessageW(TTM_TRACKPOSITION, 0, MAKELPARAM(anchor.left + 8, anchor.bottom + 6));
    m_tooltipPopup.SendMessageW(TTM_TRACKACTIVATE, TRUE, reinterpret_cast<LPARAM>(&ti));

    if (m_pageRichEdit.lblPopupResult.IsWindow())
        m_pageRichEdit.lblPopupResult.SetWindowTextW(L"Last popup event: ATL:tooltips_class32 tracked popup shown");
    SetStatusText(L"Shown ATL:tooltips_class32 popup");
    RefreshInspector();
}

void CAtlMainWindow::OpenHexTopLevelWindow()
{
    if (m_hexPopupWindow.IsWindow())
    {
        m_hexPopupWindow.ShowWindow(SW_SHOW);
        ::SetForegroundWindow(m_hexPopupWindow);
        return;
    }

    RECT rc{ 0, 0, ScaleDpi(470, m_dpi), ScaleDpi(320, m_dpi) };
    RECT ownerRc{};
    if (GetWindowRect(&ownerRc))
        ::OffsetRect(&rc, ownerRc.left + ScaleDpi(80, m_dpi), ownerRc.top + ScaleDpi(80, m_dpi));

    if (m_hexPopupWindow.Create(m_hWnd, rc, L"ATL:<hex> Top-Level Test Window"))
    {
        m_hexPopupWindow.InitChildren(m_uiFont.get(), m_dpi);
        m_hexPopupWindow.ShowWindow(SW_SHOW);
        if (m_pageRichEdit.lblPopupResult.IsWindow())
        {
            std::wstring msg = L"Last popup event: Opened " + ReadClassName(m_hexPopupWindow.m_hWnd);
            m_pageRichEdit.lblPopupResult.SetWindowTextW(msg.c_str());
        }
        SetStatusText(L"Opened standalone ATL:<hex> window");
        RefreshInspector();
    }
}

void CAtlMainWindow::OpenHexModalDialog()
{
    CAtlHexModalDialog dlg;
    const bool accepted = dlg.ShowModal(m_hWnd, m_uiFont.get(), m_dpi);
    const std::wstring msg = accepted
        ? L"Last popup event: ATL:<hex> modal dialog closed with OK"
        : L"Last popup event: ATL:<hex> modal dialog canceled";
    if (m_pageRichEdit.lblPopupResult.IsWindow())
        m_pageRichEdit.lblPopupResult.SetWindowTextW(msg.c_str());
    SetStatusText(msg.c_str());
}

void CAtlMainWindow::RefreshInspector()
{
    m_rows.clear();

    std::unordered_map<HWND, const ControlMeta*> metaByHwnd;
    metaByHwnd.reserve(m_meta.size());
    for (const auto& m : m_meta)
    {
        if (m.hwnd)
        {
            metaByHwnd.emplace(m.hwnd, &m);
        }
        else
        {
            InspectorRow row{};
            row.className = m.expectedClass;
            row.category = m.category;
            row.notes = m.notes;
            m_rows.push_back(std::move(row));
        }
    }

    auto appendHwnd = [&](HWND hwnd, std::wstring_view fallbackNote) {
        if (!hwnd || !::IsWindow(hwnd))
            return;

        InspectorRow row{};
        row.className = ReadClassName(hwnd);
        row.id = static_cast<UINT>(::GetDlgCtrlID(hwnd));
        row.style = static_cast<DWORD>(::GetWindowLongW(hwnd, GWL_STYLE));
        row.exStyle = static_cast<DWORD>(::GetWindowLongW(hwnd, GWL_EXSTYLE));
        row.themed = (::GetWindowTheme(hwnd) != nullptr);

        auto it = metaByHwnd.find(hwnd);
        if (it != metaByHwnd.end())
        {
            row.category = it->second->category;
            row.notes = it->second->notes;
        }
        else if (IsHexSuffixClass(row.className))
        {
            row.category = L"ATL:<hex>";
            row.notes = fallbackNote;
        }
        else if (_wcsnicmp(row.className.c_str(), L"ATL:", 4) == 0)
        {
            row.category = L"ATL:Runtime";
            row.notes = fallbackNote;
        }
        else
        {
            row.category = L"Internal";
            row.notes = fallbackNote;
        }

        m_rows.push_back(std::move(row));
    };

    appendHwnd(m_hWnd, L"Main top-level window");

    struct EnumCtx
    {
        std::vector<HWND> children;
    } ctx;

    ::EnumChildWindows(m_hWnd, [](HWND child, LPARAM lp) -> BOOL {
        reinterpret_cast<EnumCtx*>(lp)->children.push_back(child);
        return TRUE;
    }, reinterpret_cast<LPARAM>(&ctx));

    for (HWND child : ctx.children)
        appendHwnd(child, L"Internal / child window");

    if (m_popupListBox.IsWindow())
        appendHwnd(m_popupListBox.m_hWnd, L"WS_POPUP ATL:LISTBOX");
    if (m_tooltipPopup.IsWindow())
        appendHwnd(m_tooltipPopup.m_hWnd, L"WS_POPUP ATL:tooltips_class32");
    if (m_hexPopupWindow.IsWindow())
        appendHwnd(m_hexPopupWindow.m_hWnd, L"Top-level ATL:<hex> popup");

    int countAtlWin32 = 0;
    int countAtlHex = 0;
    int countNative = 0;
    int countSkipped = 0;

    for (const auto& r : m_rows)
    {
        if (r.category == L"ATL:<Win32>")
            ++countAtlWin32;
        else if (r.category == L"ATL:<hex>")
            ++countAtlHex;
        else if (r.category == L"Native")
            ++countNative;
        else if (r.category == L"Skipped" || r.category == L"Failed")
            ++countSkipped;
    }

    if (m_pageInspector.listView.IsWindow())
    {
        HWND hLv = m_pageInspector.listView.m_hWnd;
        ::SendMessageW(hLv, WM_SETREDRAW, FALSE, 0);
        ::SendMessageW(hLv, LVM_DELETEALLITEMS, 0, 0);

        for (int i = 0; i < static_cast<int>(m_rows.size()); ++i)
        {
            const auto& r = m_rows[static_cast<size_t>(i)];
            LVITEMW item{};
            item.mask = LVIF_TEXT;
            item.iItem = i;
            item.pszText = const_cast<LPWSTR>(r.className.c_str());
            const int idx = static_cast<int>(::SendMessageW(hLv, LVM_INSERTITEMW, 0, reinterpret_cast<LPARAM>(&item)));
            if (idx >= 0)
            {
                auto setSub = [&](int sub, const std::wstring& s) {
                    LVITEMW si{};
                    si.mask = LVIF_TEXT;
                    si.iItem = idx;
                    si.iSubItem = sub;
                    si.pszText = const_cast<LPWSTR>(s.c_str());
                    ::SendMessageW(hLv, LVM_SETITEMTEXTW, static_cast<WPARAM>(idx), reinterpret_cast<LPARAM>(&si));
                };
                setSub(1, r.category);
                setSub(2, r.notes);
                setSub(3, std::to_wstring(r.id));
                setSub(4, FormatHex(r.style));
                setSub(5, FormatHex(r.exStyle));
                setSub(6, r.themed ? L"yes" : L"no");
            }
        }

        ::SendMessageW(hLv, WM_SETREDRAW, TRUE, 0);
        ::InvalidateRect(hLv, nullptr, TRUE);
    }

    wchar_t summary[256]{};
    swprintf_s(summary, L"Total: %zu | ATL:<Win32>: %d | ATL:<hex>: %d | Native: %d | Skip/Fail: %d",
        m_rows.size(), countAtlWin32, countAtlHex, countNative, countSkipped);
    if (m_pageInspector.lblSummary.IsWindow())
        m_pageInspector.lblSummary.SetWindowTextW(summary);

    if (m_statusBar.IsWindow())
    {
        wchar_t pane[128]{};
        swprintf_s(pane, L"%zu HWNDs | %u DPI", m_rows.size(), m_dpi);
        m_statusBar.SendMessageW(SB_SETTEXTW, 2, reinterpret_cast<LPARAM>(pane));
    }
}

void CAtlMainWindow::CopyInspectorDumpToClipboard()
{
    std::wstring tsv = L"Class\tCategory\tNotes\tID\tStyle\tExStyle\tThemed\r\n";
    for (const auto& r : m_rows)
    {
        tsv += r.className + L"\t" + r.category + L"\t" + r.notes + L"\t"
            + std::to_wstring(r.id) + L"\t" + FormatHex(r.style) + L"\t"
            + FormatHex(r.exStyle) + L"\t" + (r.themed ? L"yes" : L"no") + L"\r\n";
    }

    if (!::OpenClipboard(m_hWnd))
    {
        SetStatusText(L"Failed to open clipboard");
        return;
    }
    auto closeCb = wil::scope_exit([] { ::CloseClipboard(); });
    ::EmptyClipboard();

    const size_t bytes = (tsv.size() + 1) * sizeof(wchar_t);
    HGLOBAL mem = ::GlobalAlloc(GMEM_MOVEABLE, bytes);
    if (!mem)
        return;

    void* ptr = ::GlobalLock(mem);
    if (!ptr)
    {
        ::GlobalFree(mem);
        return;
    }
    memcpy(ptr, tsv.c_str(), bytes);
    ::GlobalUnlock(mem);

    if (!::SetClipboardData(CF_UNICODETEXT, mem))
        ::GlobalFree(mem);
    else
        SetStatusText(L"Copied Class Inspector TSV dump to clipboard");
}

void CAtlMainWindow::DumpInspectorToDebugOutput()
{
    ::OutputDebugStringW(L"[AtlGallery] === Class Inspector Dump ===\n");
    for (const auto& r : m_rows)
    {
        wchar_t line[640]{};
        swprintf_s(line, L"[AtlGallery] cls=\"%s\" cat=\"%s\" id=%u style=0x%08lX ex=0x%08lX themed=%d notes=\"%s\"\n",
            r.className.c_str(), r.category.c_str(), r.id, r.style, r.exStyle,
            r.themed ? 1 : 0, r.notes.c_str());
        ::OutputDebugStringW(line);
    }
    SetStatusText(L"Wrote Class Inspector dump to OutputDebugStringW");
}

void CAtlMainWindow::InvalidateAllGalleryWindows() noexcept
{
    ::RedrawWindow(m_hWnd, nullptr, nullptr, RDW_INVALIDATE | RDW_ERASE | RDW_FRAME | RDW_ALLCHILDREN);
    if (m_hexPopupWindow.IsWindow())
        ::RedrawWindow(m_hexPopupWindow, nullptr, nullptr, RDW_INVALIDATE | RDW_ERASE | RDW_FRAME | RDW_ALLCHILDREN);
    SetStatusText(L"Invalidated all gallery windows");
}

LRESULT CAtlMainWindow::OnSize(UINT, WPARAM, LPARAM lParam, BOOL&)
{
    LayoutMain(GET_X_LPARAM(lParam), GET_Y_LPARAM(lParam));
    return 0;
}

LRESULT CAtlMainWindow::OnGetMinMaxInfo(UINT, WPARAM, LPARAM lParam, BOOL&)
{
    auto* mmi = reinterpret_cast<MINMAXINFO*>(lParam);
    if (mmi)
    {
        mmi->ptMinTrackSize.x = ScaleDpi(960, m_dpi);
        mmi->ptMinTrackSize.y = ScaleDpi(620, m_dpi);
    }
    return 0;
}

LRESULT CAtlMainWindow::OnDpiChanged(UINT, WPARAM wParam, LPARAM lParam, BOOL&)
{
    m_dpi = HIWORD(wParam);
    if (m_dpi == 0)
        m_dpi = 96;

    RebuildFont();
    const auto* suggested = reinterpret_cast<const RECT*>(lParam);
    if (suggested)
    {
        ::SetWindowPos(m_hWnd, nullptr, suggested->left, suggested->top,
            suggested->right - suggested->left, suggested->bottom - suggested->top,
            SWP_NOZORDER | SWP_NOACTIVATE);
    }
    RefreshInspector();
    return 0;
}

LRESULT CAtlMainWindow::OnScroll(UINT msg, WPARAM wParam, LPARAM lParam, BOOL& bHandled)
{
    HWND src = reinterpret_cast<HWND>(lParam);
    if (!src)
    {
        bHandled = FALSE;
        return 0;
    }

    if (src == m_pageBars.trackHorz.m_hWnd)
    {
        const int pos = static_cast<int>(m_pageBars.trackHorz.SendMessageW(TBM_GETPOS, 0, 0));
        if (m_pageBars.progNormal.IsWindow())
            m_pageBars.progNormal.SendMessageW(PBM_SETPOS, static_cast<WPARAM>(pos), 0);
        wchar_t buf[32]{};
        swprintf_s(buf, L"Val: %d", pos);
        if (m_pageBars.lblTrackReadout.IsWindow())
            m_pageBars.lblTrackReadout.SetWindowTextW(buf);
        return 0;
    }

    if (src == m_pageStandard.scrollHorz.m_hWnd || src == m_pageStandard.scrollVert.m_hWnd)
    {
        const bool isHorz = (msg == WM_HSCROLL);
        int& pos = isHorz ? m_pageStandard.scrollPosH : m_pageStandard.scrollPosV;
        SCROLLINFO si{};
        si.cbSize = sizeof(si);
        si.fMask = SIF_ALL;
        if (::GetScrollInfo(src, SB_CTL, &si))
        {
            switch (LOWORD(wParam))
            {
            case SB_LINELEFT:      pos -= 1; break;
            case SB_LINERIGHT:     pos += 1; break;
            case SB_PAGELEFT:      pos -= static_cast<int>(si.nPage); break;
            case SB_PAGERIGHT:     pos += static_cast<int>(si.nPage); break;
            case SB_THUMBTRACK:
            case SB_THUMBPOSITION: pos = si.nTrackPos; break;
            default: break;
            }
            const int maxPos = std::max(si.nMin, si.nMax - static_cast<int>(si.nPage) + 1);
            pos = std::clamp(pos, si.nMin, maxPos);
            si.fMask = SIF_POS;
            si.nPos = pos;
            ::SetScrollInfo(src, SB_CTL, &si, TRUE);
        }

        wchar_t buf[64]{};
        swprintf_s(buf, L"Scroll H=%d  V=%d", m_pageStandard.scrollPosH, m_pageStandard.scrollPosV);
        if (m_pageStandard.lblScrollReadout.IsWindow())
            m_pageStandard.lblScrollReadout.SetWindowTextW(buf);
        return 0;
    }

    bHandled = FALSE;
    return 0;
}

LRESULT CAtlMainWindow::OnMeasureItem(UINT, WPARAM, LPARAM lParam, BOOL&)
{
    HandleGalleryMeasureItem(reinterpret_cast<MEASUREITEMSTRUCT*>(lParam), m_dpi);
    return TRUE;
}

LRESULT CAtlMainWindow::OnDrawItem(UINT, WPARAM, LPARAM lParam, BOOL&)
{
    HandleGalleryDrawItem(reinterpret_cast<DRAWITEMSTRUCT*>(lParam), m_dpi);
    return TRUE;
}

LRESULT CAtlMainWindow::OnNotify(UINT, WPARAM, LPARAM lParam, BOOL& bHandled)
{
    auto* nmhdr = reinterpret_cast<NMHDR*>(lParam);
    if (!nmhdr)
    {
        bHandled = FALSE;
        return 0;
    }

    if (nmhdr->idFrom == GalleryIds::kMainTab && nmhdr->code == TCN_SELCHANGE)
    {
        SwitchPage(TabCtrl_GetCurSel(m_mainTab));
        return 0;
    }

    if (nmhdr->idFrom == GalleryIds::kSysLink && (nmhdr->code == NM_CLICK || nmhdr->code == NM_RETURN))
    {
        auto* link = reinterpret_cast<NMLINK*>(lParam);
        std::wstring msg = L"SysLink clicked: ";
        msg += link->item.szUrl;
        SetStatusText(msg.c_str());
        return 0;
    }

    if (nmhdr->idFrom == GalleryIds::kBtnSplit && nmhdr->code == BCN_DROPDOWN)
    {
        RECT rc{};
        ::GetWindowRect(nmhdr->hwndFrom, &rc);
        wil::unique_hmenu menu{ ::CreatePopupMenu() };
        if (menu)
        {
            ::AppendMenuW(menu.get(), MF_STRING, GalleryIds::kSplitCmdBase + 0, L"Split Action 1");
            ::AppendMenuW(menu.get(), MF_STRING, GalleryIds::kSplitCmdBase + 1, L"Split Action 2");
            ::AppendMenuW(menu.get(), MF_SEPARATOR, 0, nullptr);
            ::AppendMenuW(menu.get(),
                MF_STRING | (m_splitChecked ? MF_CHECKED : MF_UNCHECKED),
                GalleryIds::kSplitCmdBase + 2,
                L"Toggle Check Option");

            TPMPARAMS tpm{};
            tpm.cbSize = sizeof(tpm);
            tpm.rcExclude = rc;
            ::TrackPopupMenuEx(menu.get(),
                TPM_LEFTALIGN | TPM_TOPALIGN | TPM_VERTICAL,
                rc.left, rc.bottom, m_hWnd, &tpm);
        }
        return 0;
    }

    if (nmhdr->code == TBN_DROPDOWN)
    {
        auto* tb = reinterpret_cast<NMTOOLBARW*>(lParam);
        RECT rc{};
        ::SendMessageW(nmhdr->hwndFrom, TB_GETRECT, static_cast<WPARAM>(tb->iItem), reinterpret_cast<LPARAM>(&rc));
        ::MapWindowPoints(nmhdr->hwndFrom, nullptr, reinterpret_cast<LPPOINT>(&rc), 2);
        wil::unique_hmenu menu{ ::CreatePopupMenu() };
        if (menu)
        {
            ::AppendMenuW(menu.get(), MF_STRING, IDM_FILE_REFRESH, L"Refresh Class Inspector");
            ::AppendMenuW(menu.get(), MF_STRING, IDM_PAINT_INVALIDATE_ALL, L"Invalidate All");
            ::TrackPopupMenu(menu.get(), TPM_LEFTALIGN | TPM_TOPALIGN, rc.left, rc.bottom, 0, m_hWnd, nullptr);
        }
        return TBDDRET_DEFAULT;
    }

    bHandled = FALSE;
    return 0;
}

LRESULT CAtlMainWindow::OnCommand(UINT, WPARAM wParam, LPARAM, BOOL& bHandled)
{
    const WORD id = LOWORD(wParam);
    switch (id)
    {
    case IDM_FILE_REFRESH:
    case GalleryIds::kBtnInspRefresh:
        RefreshInspector();
        SetStatusText(L"Class Inspector refreshed");
        return 0;

    case IDM_FILE_COPY_DUMP:
    case GalleryIds::kBtnInspCopyTsv:
        CopyInspectorDumpToClipboard();
        return 0;

    case GalleryIds::kBtnInspDebugDump:
        DumpInspectorToDebugOutput();
        return 0;

    case IDM_PAINT_INVALIDATE_ALL:
    case GalleryIds::kBtnInspInvalidate:
        InvalidateAllGalleryWindows();
        return 0;

    case IDM_FILE_EXIT:
        DestroyWindow();
        return 0;

    case IDM_POPUP_LISTBOX:
    case GalleryIds::kBtnOpenListBoxPopup:
        ShowListBoxPopup();
        return 0;

    case IDM_POPUP_TOOLTIP:
    case GalleryIds::kBtnShowTooltipPopup:
        ShowTooltipTrackPopup();
        return 0;

    case IDM_POPUP_HEX_TOPLEVEL:
    case GalleryIds::kBtnOpenHexWindow:
        OpenHexTopLevelWindow();
        return 0;

    case IDM_POPUP_HEX_MODAL:
    case GalleryIds::kBtnOpenHexModal:
        OpenHexModalDialog();
        return 0;

    case IDM_PAINT_GETDC:
    case GalleryIds::kBtnTriggerGetDc:
        m_pageEdgeCases.hexCanvas.PaintViaGetDC();
        SetStatusText(L"Triggered GetDC paint on ATL:<hex> canvas");
        return 0;

    case IDM_PAINT_COMPATDC:
    case GalleryIds::kBtnTriggerCompatDc:
        m_pageEdgeCases.hexCanvas.PaintViaCompatDC();
        SetStatusText(L"Triggered CompatDC BitBlt on ATL:<hex> canvas");
        return 0;

    case GalleryIds::kChkDoubleBuffer:
        m_pageEdgeCases.hexCanvas.SetUseDoubleBuffer(
            m_pageEdgeCases.chkDoubleBuffer.SendMessageW(BM_GETCHECK, 0, 0) == BST_CHECKED);
        SetStatusText(L"Toggled BeginPaint double-buffering on ATL:<hex> canvas");
        return 0;

    case GalleryIds::kLvBtnReport:
        if (m_pageCommon.listView.IsWindow())
            m_pageCommon.listView.SendMessageW(LVM_SETVIEW, LV_VIEW_DETAILS, 0);
        return 0;
    case GalleryIds::kLvBtnList:
        if (m_pageCommon.listView.IsWindow())
            m_pageCommon.listView.SendMessageW(LVM_SETVIEW, LV_VIEW_LIST, 0);
        return 0;
    case GalleryIds::kLvBtnIcon:
        if (m_pageCommon.listView.IsWindow())
            m_pageCommon.listView.SendMessageW(LVM_SETVIEW, LV_VIEW_ICON, 0);
        return 0;

    case GalleryIds::kBtnSplit:
        SetStatusText(L"ATL:BUTTON split button clicked");
        return 0;
    case GalleryIds::kSplitCmdBase + 0:
        SetStatusText(L"Split menu: Action 1");
        return 0;
    case GalleryIds::kSplitCmdBase + 1:
        SetStatusText(L"Split menu: Action 2");
        return 0;
    case GalleryIds::kSplitCmdBase + 2:
        m_splitChecked = !m_splitChecked;
        SetStatusText(m_splitChecked
            ? L"Split menu: Check option enabled"
            : L"Split menu: Check option disabled");
        return 0;

    case GalleryIds::kTbCmdBase + 0:
        SetStatusText(L"ATL:ToolbarWindow32 button: Open");
        return 0;
    case GalleryIds::kTbCmdBase + 1:
        SetStatusText(L"ATL:ToolbarWindow32 button: Check toggled");
        return 0;

    case IDM_HELP_ABOUT:
        ::MessageBoxW(m_hWnd,
            L"AtlGallery — Standalone ATL Controls Gallery\n\n"
            L"Tests ATL:<Win32>, ATL:<hex>, ATL:CustomCanvas, renamed superclasses,\n"
            L"popups (ATL:LISTBOX, ATL:tooltips_class32), and BeginPaint/GetDC/CompatDC paths.",
            L"About AtlGallery", MB_OK | MB_ICONINFORMATION);
        return 0;

    default:
        break;
    }

    bHandled = FALSE;
    return 0;
}

LRESULT CAtlMainWindow::OnDestroy(UINT, WPARAM, LPARAM, BOOL&)
{
    if (m_tooltipPopup.IsWindow())
        m_tooltipPopup.DestroyWindow();
    if (m_popupListBox.IsWindow())
        m_popupListBox.DestroyWindow();
    if (m_hexPopupWindow.IsWindow())
        m_hexPopupWindow.DestroyWindow();

    ::PostQuitMessage(0);
    return 0;
}
