#pragma once

#include "pch.h"
#include "AtlControls.h"
#include "GalleryPages.h"
#include "Resource.h"

// Автономное top-level окно класса ATL:<hex> (для тестирования оконного маршрута).
class CAtlHexTopLevelWindow : public ATL::CWindowImpl<
    CAtlHexTopLevelWindow,
    ATL::CWindow,
    ATL::CFrameWinTraits>
{
public:
    DECLARE_WND_CLASS_EX(nullptr, CS_HREDRAW | CS_VREDRAW, COLOR_WINDOW)

    void InitChildren(HFONT font, UINT dpi);

    BEGIN_MSG_MAP(CAtlHexTopLevelWindow)
        MESSAGE_HANDLER(WM_ERASEBKGND, OnEraseBkgnd)
        MESSAGE_HANDLER(WM_CTLCOLORSTATIC, OnCtlColor)
        COMMAND_ID_HANDLER(IDCANCEL, OnCloseCmd)
        MESSAGE_HANDLER(WM_CLOSE, OnClose)
    END_MSG_MAP()

private:
    CAtlStatic m_label;
    CAtlEdit m_edit;
    CAtlHexCanvas m_canvas;
    CAtlButton m_btnClose;
    std::vector<ControlMeta> m_localMeta;

    LRESULT OnEraseBkgnd(UINT, WPARAM wParam, LPARAM, BOOL&);
    LRESULT OnCtlColor(UINT, WPARAM wParam, LPARAM, BOOL&);
    LRESULT OnCloseCmd(WORD, WORD, HWND, BOOL&);
    LRESULT OnClose(UINT, WPARAM, LPARAM, BOOL&);
};

// Модальное popup-окно класса ATL:<hex>.
class CAtlHexModalDialog : public ATL::CWindowImpl<
    CAtlHexModalDialog,
    ATL::CWindow,
    ATL::CWinTraits<WS_POPUP | WS_CAPTION | WS_SYSMENU | WS_VISIBLE, WS_EX_DLGMODALFRAME>>
{
public:
    DECLARE_WND_CLASS_EX(nullptr, CS_HREDRAW | CS_VREDRAW, COLOR_WINDOW)

    // Возвращает true при нажатии OK, false при Cancel/Close.
    [[nodiscard]] bool ShowModal(HWND owner, HFONT font, UINT dpi);

    BEGIN_MSG_MAP(CAtlHexModalDialog)
        MESSAGE_HANDLER(WM_ERASEBKGND, OnEraseBkgnd)
        MESSAGE_HANDLER(WM_CTLCOLORSTATIC, OnCtlColor)
        COMMAND_ID_HANDLER(IDOK, OnOk)
        COMMAND_ID_HANDLER(IDCANCEL, OnCancel)
        MESSAGE_HANDLER(WM_CLOSE, OnClose)
    END_MSG_MAP()

private:
    CAtlStatic m_label;
    CAtlEdit m_edit;
    CAtlButton m_btnOk;
    CAtlButton m_btnCancel;
    std::vector<ControlMeta> m_localMeta;
    bool m_closed = false;
    bool m_accepted = false;

    LRESULT OnEraseBkgnd(UINT, WPARAM wParam, LPARAM, BOOL&);
    LRESULT OnCtlColor(UINT, WPARAM wParam, LPARAM, BOOL&);
    LRESULT OnOk(WORD, WORD, HWND, BOOL&);
    LRESULT OnCancel(WORD, WORD, HWND, BOOL&);
    LRESULT OnClose(UINT, WPARAM, LPARAM, BOOL&);
};

// Главное окно тестовой галереи контролов ATL.
class CAtlMainWindow : public ATL::CWindowImpl<
    CAtlMainWindow,
    ATL::CWindow,
    ATL::CFrameWinTraits>
{
public:
    DECLARE_WND_CLASS_EX(L"AtlGalleryMainWindow", CS_HREDRAW | CS_VREDRAW, COLOR_WINDOW)

    void RefreshInspector();

    BEGIN_MSG_MAP(CAtlMainWindow)
        MESSAGE_HANDLER(WM_CREATE, OnCreate)
        MESSAGE_HANDLER(WM_SIZE, OnSize)
        MESSAGE_HANDLER(WM_GETMINMAXINFO, OnGetMinMaxInfo)
        MESSAGE_HANDLER(WM_DPICHANGED, OnDpiChanged)
        MESSAGE_HANDLER(WM_HSCROLL, OnScroll)
        MESSAGE_HANDLER(WM_VSCROLL, OnScroll)
        MESSAGE_HANDLER(WM_MEASUREITEM, OnMeasureItem)
        MESSAGE_HANDLER(WM_DRAWITEM, OnDrawItem)
        MESSAGE_HANDLER(WM_NOTIFY, OnNotify)
        MESSAGE_HANDLER(WM_COMMAND, OnCommand)
        MESSAGE_HANDLER(WM_DESTROY, OnDestroy)
    END_MSG_MAP()

private:
    struct ImageListDeleter
    {
        void operator()(HIMAGELIST h) const noexcept
        {
            if (h)
                ::ImageList_Destroy(h);
        }
    };

    struct InspectorRow
    {
        std::wstring className;
        std::wstring category;
        std::wstring notes;
        UINT         id = 0;
        DWORD        style = 0;
        DWORD        exStyle = 0;
        bool         themed = false;
    };

    static constexpr int kPageCount = 7;

    UINT m_dpi = 96;
    int  m_activePage = 0;
    wil::unique_hfont m_uiFont;
    wil::unique_hmenu m_mainMenu;
    std::unique_ptr<std::remove_pointer_t<HIMAGELIST>, ImageListDeleter> m_imageList;

    CAtlTabControl m_mainTab;
    CAtlStatusBar  m_statusBar;

    StandardPage       m_pageStandard;
    CommonControlsPage m_pageCommon;
    BarsPickersPage    m_pageBars;
    RichEditPopupsPage m_pageRichEdit;
    EdgeCasesPage      m_pageEdgeCases;
    NativeBaselinePage m_pageNative;
    InspectorPage      m_pageInspector;

    CAtlListBox           m_popupListBox;
    CAtlTooltipPopup      m_tooltipPopup;
    CAtlHexTopLevelWindow m_hexPopupWindow;
    bool                  m_tooltipToolAdded = false;
    bool                  m_tooltipTrackAdded = false;
    bool                  m_splitChecked = false;

    std::vector<ControlMeta>  m_meta;
    std::vector<InspectorRow> m_rows;

    [[nodiscard]] HWND GetPageHost(int index) const noexcept;
    void RebuildFont();
    void LayoutMain(int clientW, int clientH) noexcept;
    void SwitchPage(int index) noexcept;
    void SetStatusText(LPCWSTR text) noexcept;
    void ShowListBoxPopup();
    void EnsureTooltipCreated();
    void ShowTooltipTrackPopup();
    void OpenHexTopLevelWindow();
    void OpenHexModalDialog();
    void CopyInspectorDumpToClipboard();
    void DumpInspectorToDebugOutput();
    void InvalidateAllGalleryWindows() noexcept;

    LRESULT OnCreate(UINT, WPARAM, LPARAM, BOOL&);
    LRESULT OnSize(UINT, WPARAM, LPARAM lParam, BOOL&);
    LRESULT OnGetMinMaxInfo(UINT, WPARAM, LPARAM lParam, BOOL&);
    LRESULT OnDpiChanged(UINT, WPARAM wParam, LPARAM lParam, BOOL&);
    LRESULT OnScroll(UINT msg, WPARAM wParam, LPARAM lParam, BOOL& bHandled);
    LRESULT OnMeasureItem(UINT, WPARAM, LPARAM lParam, BOOL&);
    LRESULT OnDrawItem(UINT, WPARAM, LPARAM lParam, BOOL&);
    LRESULT OnNotify(UINT, WPARAM, LPARAM lParam, BOOL& bHandled);
    LRESULT OnCommand(UINT, WPARAM wParam, LPARAM lParam, BOOL& bHandled);
    LRESULT OnDestroy(UINT, WPARAM, LPARAM, BOOL&);
};
