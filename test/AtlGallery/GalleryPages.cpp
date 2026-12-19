#include "pch.h"
#include "GalleryPages.h"

namespace
{
    [[nodiscard]] HBITMAP CreateSolidIconBitmap(HDC hdcRef, int cx, int cy, COLORREF fill, COLORREF border) noexcept
    {
        BITMAPINFO bmi{};
        bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
        bmi.bmiHeader.biWidth = cx;
        bmi.bmiHeader.biHeight = -cy; // top-down DIB
        bmi.bmiHeader.biPlanes = 1;
        bmi.bmiHeader.biBitCount = 32;
        bmi.bmiHeader.biCompression = BI_RGB;

        void* bits = nullptr;
        wil::unique_hbitmap hbmp{ ::CreateDIBSection(hdcRef, &bmi, DIB_RGB_COLORS, &bits, nullptr, 0) };
        if (!hbmp || !bits)
            return nullptr;

        auto* px = static_cast<std::uint32_t*>(bits);
        const BYTE fr = GetRValue(fill), fg = GetGValue(fill), fb = GetBValue(fill);
        const BYTE br = GetRValue(border), bg = GetGValue(border), bb = GetBValue(border);

        const std::uint32_t fillArgb   = (0xFFu << 24) | (static_cast<std::uint32_t>(fr) << 16) | (static_cast<std::uint32_t>(fg) << 8) | fb;
        const std::uint32_t borderArgb = (0xFFu << 24) | (static_cast<std::uint32_t>(br) << 16) | (static_cast<std::uint32_t>(bg) << 8) | bb;
        const std::uint32_t clearArgb  = 0x00000000u;

        for (int y = 0; y < cy; ++y)
        {
            for (int x = 0; x < cx; ++x)
            {
                if (x == 0 || y == 0 || x == cx - 1 || y == cy - 1)
                    px[y * cx + x] = clearArgb;
                else if (x == 1 || y == 1 || x == cx - 2 || y == cy - 2)
                    px[y * cx + x] = borderArgb;
                else
                    px[y * cx + x] = fillArgb;
            }
        }
        return hbmp.release();
    }

    // Используем unique_ptr, чтобы объекты CWindowImpl не перемещались при росте vector
    // (ATL thunk хранит прямой указатель на this).
    HWND AddCaption(
        std::vector<std::unique_ptr<CAtlStatic>>& captions,
        HWND parent,
        int x, int y, int w, int h,
        LPCWSTR text,
        UINT dpi,
        std::vector<ControlMeta>& metaOut)
    {
        auto lbl = std::make_unique<CAtlStatic>();
        RECT rc{ ScaleDpi(x, dpi), ScaleDpi(y, dpi), ScaleDpi(x + w, dpi), ScaleDpi(y + h, dpi) };
        HWND hwnd = CreateAtlControlSafe(
            *lbl,
            parent,
            rc,
            text,
            WS_CHILD | WS_VISIBLE | SS_LEFT | SS_NOPREFIX,
            0,
            0,
            L"STATIC",
            L"ATL:<Win32>",
            L"Caption label",
            metaOut);
        captions.push_back(std::move(lbl));
        return hwnd;
    }

    HWND CreateNativeChild(
        HWND parent,
        LPCWSTR cls,
        LPCWSTR text,
        DWORD style,
        DWORD exStyle,
        int x, int y, int w, int h,
        UINT id,
        UINT dpi,
        std::wstring_view notes,
        std::vector<ControlMeta>& metaOut)
    {
        HWND hwnd = ::CreateWindowExW(
            exStyle,
            cls,
            text,
            style,
            ScaleDpi(x, dpi),
            ScaleDpi(y, dpi),
            ScaleDpi(w, dpi),
            ScaleDpi(h, dpi),
            parent,
            reinterpret_cast<HMENU>(static_cast<ULONG_PTR>(id)),
            ::GetModuleHandleW(nullptr),
            nullptr);

        ControlMeta entry{};
        entry.hwnd = hwnd;
        entry.expectedClass = cls;
        entry.category = hwnd ? L"Native" : L"Failed";
        entry.notes = notes;
        metaOut.push_back(std::move(entry));
        return hwnd;
    }

    void ApplyRichEditFormat(HWND hwnd, LPCWSTR text, COLORREF color, DWORD effects, bool autoUrl) noexcept
    {
        if (!hwnd)
            return;

        if (autoUrl)
            ::SendMessageW(hwnd, EM_AUTOURLDETECT, TRUE, 0);

        ::SetWindowTextW(hwnd, text);

        CHARFORMAT2W cf{};
        cf.cbSize = sizeof(cf);
        cf.dwMask = CFM_COLOR | CFM_BOLD | CFM_ITALIC | CFM_SIZE | CFM_FACE;
        cf.crTextColor = color;
        cf.dwEffects = effects;
        cf.yHeight = 190;
        wcscpy_s(cf.szFaceName, L"Segoe UI");
        ::SendMessageW(hwnd, EM_SETCHARFORMAT, SCF_ALL, reinterpret_cast<LPARAM>(&cf));
    }

    void PopulateListView(HWND hwnd, bool setViewIcons, UINT dpi) noexcept
    {
        if (!hwnd)
            return;

        ::SendMessageW(hwnd, LVM_SETEXTENDEDLISTVIEWSTYLE, 0,
            LVS_EX_FULLROWSELECT | LVS_EX_GRIDLINES | LVS_EX_CHECKBOXES | LVS_EX_DOUBLEBUFFER);

        struct ColDef { LPCWSTR title; int width; };
        constexpr ColDef cols[] = {
            { L"Control Class", 170 },
            { L"Module",        110 },
            { L"State",         100 },
        };

        for (int i = 0; i < static_cast<int>(std::size(cols)); ++i)
        {
            LVCOLUMNW col{};
            col.mask = LVCF_TEXT | LVCF_WIDTH | LVCF_SUBITEM;
            col.iSubItem = i;
            col.cx = ScaleDpi(cols[i].width, dpi);
            col.pszText = const_cast<LPWSTR>(cols[i].title);
            ::SendMessageW(hwnd, LVM_INSERTCOLUMNW, static_cast<WPARAM>(i), reinterpret_cast<LPARAM>(&col));
        }

        struct RowDef { LPCWSTR c0; LPCWSTR c1; LPCWSTR c2; int img; BOOL checked; };
        constexpr RowDef rows[] = {
            { L"ATL:EDIT",            L"user32.dll",   L"Mapped",   0, TRUE  },
            { L"ATL:LISTBOX",         L"user32.dll",   L"Popup",    1, TRUE  },
            { L"ATL:ToolbarWindow32", L"comctl32.dll", L"Mapped",   2, TRUE  },
            { L"ATL:SysListView32",   L"comctl32.dll", L"Pending",  3, FALSE },
            { L"ATL:SysTreeView32",   L"comctl32.dll", L"Pending",  0, FALSE },
        };

        for (int i = 0; i < static_cast<int>(std::size(rows)); ++i)
        {
            LVITEMW item{};
            item.mask = LVIF_TEXT | (setViewIcons ? LVIF_IMAGE : 0);
            item.iItem = i;
            item.iImage = rows[i].img;
            item.pszText = const_cast<LPWSTR>(rows[i].c0);
            const int idx = static_cast<int>(::SendMessageW(hwnd, LVM_INSERTITEMW, 0, reinterpret_cast<LPARAM>(&item)));
            if (idx >= 0)
            {
                LVITEMW sub{};
                sub.mask = LVIF_TEXT;
                sub.iItem = idx;
                sub.iSubItem = 1;
                sub.pszText = const_cast<LPWSTR>(rows[i].c1);
                ::SendMessageW(hwnd, LVM_SETITEMTEXTW, static_cast<WPARAM>(idx), reinterpret_cast<LPARAM>(&sub));
                sub.iSubItem = 2;
                sub.pszText = const_cast<LPWSTR>(rows[i].c2);
                ::SendMessageW(hwnd, LVM_SETITEMTEXTW, static_cast<WPARAM>(idx), reinterpret_cast<LPARAM>(&sub));
                if (rows[i].checked)
                    ListView_SetCheckState(hwnd, idx, TRUE);
            }
        }
    }

    void PopulateTreeView(HWND hwnd) noexcept
    {
        if (!hwnd)
            return;

        auto insertNode = [&](HTREEITEM parent, LPCWSTR text, int img) -> HTREEITEM {
            TVINSERTSTRUCTW tvis{};
            tvis.hParent = parent;
            tvis.hInsertAfter = TVI_LAST;
            tvis.item.mask = TVIF_TEXT | TVIF_IMAGE | TVIF_SELECTEDIMAGE;
            tvis.item.pszText = const_cast<LPWSTR>(text);
            tvis.item.iImage = img;
            tvis.item.iSelectedImage = img;
            return reinterpret_cast<HTREEITEM>(::SendMessageW(hwnd, TVM_INSERTITEMW, 0, reinterpret_cast<LPARAM>(&tvis)));
        };

        HTREEITEM root = insertNode(TVI_ROOT, L"ATL Controls", 0);
        HTREEITEM stdNode = insertNode(root, L"user32 Superclasses", 1);
        insertNode(stdNode, L"ATL:BUTTON", 2);
        insertNode(stdNode, L"ATL:EDIT", 2);
        insertNode(stdNode, L"ATL:LISTBOX", 2);
        HTREEITEM ccNode = insertNode(root, L"comctl32 Superclasses", 3);
        insertNode(ccNode, L"ATL:SysListView32", 0);
        insertNode(ccNode, L"ATL:SysTreeView32", 0);
        insertNode(ccNode, L"ATL:ToolbarWindow32", 0);

        ::SendMessageW(hwnd, TVM_EXPAND, TVE_EXPAND, reinterpret_cast<LPARAM>(root));
        ::SendMessageW(hwnd, TVM_EXPAND, TVE_EXPAND, reinterpret_cast<LPARAM>(stdNode));
        ::SendMessageW(hwnd, TVM_EXPAND, TVE_EXPAND, reinterpret_cast<LPARAM>(ccNode));
    }

    void PopulateToolBar(HWND tb, HIMAGELIST himl) noexcept
    {
        if (!tb)
            return;

        ::SendMessageW(tb, TB_BUTTONSTRUCTSIZE, sizeof(TBBUTTON), 0);
        ::SendMessageW(tb, TB_SETEXTENDEDSTYLE, 0, TBSTYLE_EX_DRAWDDARROWS | TBSTYLE_EX_MIXEDBUTTONS);
        if (himl)
            ::SendMessageW(tb, TB_SETIMAGELIST, 0, reinterpret_cast<LPARAM>(himl));

        const INT_PTR s0 = ::SendMessageW(tb, TB_ADDSTRINGW, 0, reinterpret_cast<LPARAM>(L"Open\0"));
        const INT_PTR s1 = ::SendMessageW(tb, TB_ADDSTRINGW, 0, reinterpret_cast<LPARAM>(L"Check\0"));
        const INT_PTR s2 = ::SendMessageW(tb, TB_ADDSTRINGW, 0, reinterpret_cast<LPARAM>(L"Menu\0"));

        TBBUTTON buttons[] = {
            { 0, static_cast<int>(GalleryIds::kTbCmdBase + 0), TBSTATE_ENABLED, BTNS_BUTTON | BTNS_SHOWTEXT | BTNS_AUTOSIZE, {0}, 0, s0 },
            { 1, static_cast<int>(GalleryIds::kTbCmdBase + 1), TBSTATE_ENABLED | TBSTATE_CHECKED, BTNS_CHECK | BTNS_SHOWTEXT | BTNS_AUTOSIZE, {0}, 0, s1 },
            { 0, 0, 0, BTNS_SEP, {0}, 0, -1 },
            { 2, static_cast<int>(GalleryIds::kTbCmdBase + 2), TBSTATE_ENABLED, BTNS_DROPDOWN | BTNS_SHOWTEXT | BTNS_AUTOSIZE, {0}, 0, s2 },
        };

        ::SendMessageW(tb, TB_ADDBUTTONSW, static_cast<WPARAM>(std::size(buttons)), reinterpret_cast<LPARAM>(buttons));
        ::SendMessageW(tb, TB_AUTOSIZE, 0, 0);
    }
}

[[nodiscard]] HIMAGELIST CreateGalleryImageList(int cx, int cy) noexcept
{
    HIMAGELIST himl = ::ImageList_Create(cx, cy, ILC_COLOR32, 4, 2);
    if (!himl)
        return nullptr;

    HDC hdcScreen = ::GetDC(nullptr);
    if (!hdcScreen)
    {
        ::ImageList_Destroy(himl);
        return nullptr;
    }
    auto releaseDc = wil::scope_exit([&] { ::ReleaseDC(nullptr, hdcScreen); });

    constexpr COLORREF fills[]   = { RGB(52, 120, 246), RGB(46, 160, 67), RGB(217, 152, 15), RGB(207, 68, 70) };
    constexpr COLORREF borders[] = { RGB(24, 72, 170),  RGB(25, 108, 42), RGB(150, 96, 8),   RGB(145, 36, 38) };

    for (size_t i = 0; i < std::size(fills); ++i)
    {
        wil::unique_hbitmap bmp{ CreateSolidIconBitmap(hdcScreen, cx, cy, fills[i], borders[i]) };
        if (bmp)
            ::ImageList_Add(himl, bmp.get(), nullptr);
    }
    return himl;
}

[[nodiscard]] wil::unique_hbitmap CreateGallerySampleBitmap(int w, int h) noexcept
{
    HDC hdcScreen = ::GetDC(nullptr);
    if (!hdcScreen)
        return {};
    auto releaseDc = wil::scope_exit([&] { ::ReleaseDC(nullptr, hdcScreen); });

    BITMAPINFO bmi{};
    bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bmi.bmiHeader.biWidth = w;
    bmi.bmiHeader.biHeight = -h;
    bmi.bmiHeader.biPlanes = 1;
    bmi.bmiHeader.biBitCount = 32;
    bmi.bmiHeader.biCompression = BI_RGB;

    void* bits = nullptr;
    wil::unique_hbitmap hbmp{ ::CreateDIBSection(hdcScreen, &bmi, DIB_RGB_COLORS, &bits, nullptr, 0) };
    if (!hbmp || !bits)
        return {};

    auto* px = static_cast<std::uint32_t*>(bits);
    for (int y = 0; y < h; ++y)
    {
        for (int x = 0; x < w; ++x)
        {
            const bool alt = ((x / 8) + (y / 8)) % 2 == 0;
            const BYTE r = static_cast<BYTE>(alt ? (50 + (x * 160) / std::max(1, w)) : 235);
            const BYTE g = static_cast<BYTE>(alt ? (110 + (y * 100) / std::max(1, h)) : 240);
            const BYTE b = static_cast<BYTE>(alt ? 225 : 248);
            px[y * w + x] = (0xFFu << 24) | (static_cast<std::uint32_t>(r) << 16) | (static_cast<std::uint32_t>(g) << 8) | b;
        }
    }
    return hbmp;
}

void BuildStandardPage(StandardPage& page, HWND notifySink, UINT dpi, std::vector<ControlMeta>& metaOut)
{
    page.host.SetNotifySink(notifySink);
    const HWND p = page.host.m_hWnd;

    auto mkRc = [&](int x, int y, int w, int h) -> RECT {
        return { ScaleDpi(x, dpi), ScaleDpi(y, dpi), ScaleDpi(x + w, dpi), ScaleDpi(y + h, dpi) };
    };

    // --- Колонка 1: ATL:BUTTON ---
    CreateAtlControlSafe(page.btnGroup, p, mkRc(12, 10, 320, 420), L"ATL:BUTTON variants",
        WS_CHILD | WS_VISIBLE | BS_GROUPBOX, 0, GalleryIds::kBtnGroup,
        L"BUTTON", L"ATL:<Win32>", L"BS_GROUPBOX", metaOut);

    CreateAtlControlSafe(page.btnPush, p, mkRc(28, 36, 138, 30), L"Push Button",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON, 0, GalleryIds::kBtnPush,
        L"BUTTON", L"ATL:<Win32>", L"BS_PUSHBUTTON", metaOut);

    CreateAtlControlSafe(page.btnDefault, p, mkRc(178, 36, 138, 30), L"Default Button",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_DEFPUSHBUTTON, 0, GalleryIds::kBtnDefault,
        L"BUTTON", L"ATL:<Win32>", L"BS_DEFPUSHBUTTON", metaOut);

    CreateAtlControlSafe(page.btnDisabled, p, mkRc(28, 76, 138, 30), L"Disabled",
        WS_CHILD | WS_VISIBLE | WS_DISABLED | BS_PUSHBUTTON, 0, GalleryIds::kBtnDisabled,
        L"BUTTON", L"ATL:<Win32>", L"Disabled BS_PUSHBUTTON", metaOut);

    HWND hIconBtn = CreateAtlControlSafe(page.btnIcon, p, mkRc(178, 76, 138, 30), L"Icon",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON | BS_ICON, 0, GalleryIds::kBtnIcon,
        L"BUTTON", L"ATL:<Win32>", L"BS_ICON", metaOut);
    if (hIconBtn)
    {
        HICON hInfo = ::LoadIconW(nullptr, IDI_INFORMATION);
        ::SendMessageW(hIconBtn, BM_SETIMAGE, IMAGE_ICON, reinterpret_cast<LPARAM>(hInfo));
    }

    HWND hChk = CreateAtlControlSafe(page.btnCheck, p, mkRc(28, 122, 280, 24), L"CheckBox (BS_AUTOCHECKBOX)",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_AUTOCHECKBOX, 0, GalleryIds::kBtnCheck,
        L"BUTTON", L"ATL:<Win32>", L"BS_AUTOCHECKBOX", metaOut);
    if (hChk) ::SendMessageW(hChk, BM_SETCHECK, BST_CHECKED, 0);

    HWND hChk3 = CreateAtlControlSafe(page.btnCheck3, p, mkRc(28, 152, 280, 24), L"Tri-state CheckBox (BS_AUTO3STATE)",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_AUTO3STATE, 0, GalleryIds::kBtnCheck3,
        L"BUTTON", L"ATL:<Win32>", L"BS_AUTO3STATE", metaOut);
    if (hChk3) ::SendMessageW(hChk3, BM_SETCHECK, BST_INDETERMINATE, 0);

    HWND hRad1 = CreateAtlControlSafe(page.btnRadio1, p, mkRc(28, 186, 280, 24), L"Radio Option A",
        WS_CHILD | WS_VISIBLE | WS_GROUP | WS_TABSTOP | BS_AUTORADIOBUTTON, 0, GalleryIds::kBtnRadio1,
        L"BUTTON", L"ATL:<Win32>", L"BS_AUTORADIOBUTTON", metaOut);
    if (hRad1) ::SendMessageW(hRad1, BM_SETCHECK, BST_CHECKED, 0);

    CreateAtlControlSafe(page.btnRadio2, p, mkRc(28, 214, 280, 24), L"Radio Option B",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_AUTORADIOBUTTON, 0, GalleryIds::kBtnRadio2,
        L"BUTTON", L"ATL:<Win32>", L"BS_AUTORADIOBUTTON", metaOut);

    CreateAtlControlSafe(page.btnSplit, p, mkRc(28, 256, 288, 34), L"Split Button (BS_SPLITBUTTON)",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_SPLITBUTTON, 0, GalleryIds::kBtnSplit,
        L"BUTTON", L"ATL:<Win32>", L"BS_SPLITBUTTON", metaOut);

    CreateAtlControlSafe(page.btnOwnerDraw, p, mkRc(28, 304, 288, 42), L"Owner-Draw ATL:BUTTON",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_OWNERDRAW, 0, GalleryIds::kBtnOwnerDraw,
        L"BUTTON", L"ATL:<Win32>", L"BS_OWNERDRAW (WM_DRAWITEM)", metaOut);

    AddCaption(page.captions, p, 28, 360, 288, 56,
        L"Note: ATL:BUTTON superclasses user32 BUTTON.\n"
        L"Owner-draw button paints via DrawThemeBackground + DrawTextW.",
        dpi, metaOut);

    // --- Колонка 2: ATL:STATIC и ATL:EDIT ---
    AddCaption(page.captions, p, 352, 10, 320, 20, L"ATL:STATIC variants:", dpi, metaOut);

    CreateAtlControlSafe(page.lblLeft, p, mkRc(352, 34, 150, 22), L"Left-aligned label",
        WS_CHILD | WS_VISIBLE | SS_LEFT | SS_NOPREFIX, 0, GalleryIds::kStaticLeft,
        L"STATIC", L"ATL:<Win32>", L"SS_LEFT", metaOut);

    CreateAtlControlSafe(page.lblCenter, p, mkRc(510, 34, 162, 22), L"Centered label",
        WS_CHILD | WS_VISIBLE | WS_BORDER | SS_CENTER | SS_NOPREFIX, 0, GalleryIds::kStaticCenter,
        L"STATIC", L"ATL:<Win32>", L"SS_CENTER | WS_BORDER", metaOut);

    CreateAtlControlSafe(page.lblEtched, p, mkRc(352, 62, 320, 4), nullptr,
        WS_CHILD | WS_VISIBLE | SS_ETCHEDHORZ, 0, GalleryIds::kStaticEtched,
        L"STATIC", L"ATL:<Win32>", L"SS_ETCHEDHORZ", metaOut);

    HWND hStaticIcon = CreateAtlControlSafe(page.lblIcon, p, mkRc(352, 76, 40, 40), nullptr,
        WS_CHILD | WS_VISIBLE | SS_ICON, 0, GalleryIds::kStaticIcon,
        L"STATIC", L"ATL:<Win32>", L"SS_ICON", metaOut);
    if (hStaticIcon)
        ::SendMessageW(hStaticIcon, STM_SETICON, reinterpret_cast<WPARAM>(::LoadIconW(nullptr, IDI_SHIELD)), 0);

    page.sampleBitmap = CreateGallerySampleBitmap(ScaleDpi(264, dpi), ScaleDpi(38, dpi));
    HWND hStaticBmp = CreateAtlControlSafe(page.lblBitmap, p, mkRc(408, 76, 264, 38), nullptr,
        WS_CHILD | WS_VISIBLE | SS_BITMAP | WS_BORDER, 0, GalleryIds::kStaticBitmap,
        L"STATIC", L"ATL:<Win32>", L"SS_BITMAP (32-bpp DIB)", metaOut);
    if (hStaticBmp && page.sampleBitmap)
        ::SendMessageW(hStaticBmp, STM_SETIMAGE, IMAGE_BITMAP, reinterpret_cast<LPARAM>(page.sampleBitmap.get()));

    AddCaption(page.captions, p, 352, 130, 320, 20, L"ATL:EDIT variants:", dpi, metaOut);

    CreateAtlControlSafe(page.editSingle, p, mkRc(352, 154, 320, 26), L"Single-line ATL:EDIT",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | ES_AUTOHSCROLL, WS_EX_CLIENTEDGE, GalleryIds::kEditSingle,
        L"EDIT", L"ATL:<Win32>", L"Single-line ES_AUTOHSCROLL", metaOut);

    CreateAtlControlSafe(page.editPassword, p, mkRc(352, 190, 320, 26), L"Secret123",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | ES_PASSWORD | ES_AUTOHSCROLL, WS_EX_CLIENTEDGE, GalleryIds::kEditPassword,
        L"EDIT", L"ATL:<Win32>", L"ES_PASSWORD", metaOut);

    CreateAtlControlSafe(page.editReadOnly, p, mkRc(352, 226, 320, 26), L"Read-only ATL:EDIT",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | ES_READONLY | ES_AUTOHSCROLL, WS_EX_CLIENTEDGE, GalleryIds::kEditReadOnly,
        L"EDIT", L"ATL:<Win32>", L"ES_READONLY", metaOut);

    CreateAtlControlSafe(page.editDisabled, p, mkRc(352, 262, 320, 26), L"Disabled ATL:EDIT",
        WS_CHILD | WS_VISIBLE | WS_DISABLED | ES_AUTOHSCROLL, WS_EX_CLIENTEDGE, GalleryIds::kEditDisabled,
        L"EDIT", L"ATL:<Win32>", L"WS_DISABLED", metaOut);

    CreateAtlControlSafe(page.editMultiline, p, mkRc(352, 298, 320, 132),
        L"Multiline ATL:EDIT\r\nLine 2: scrolling test\r\nLine 3: selection highlight\r\n"
        L"Line 4: long text line to exercise horizontal scrolling inside ATL:EDIT control\r\n"
        L"Line 5\r\nLine 6\r\nLine 7\r\nLine 8",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | WS_VSCROLL | WS_HSCROLL | ES_MULTILINE | ES_AUTOVSCROLL | ES_AUTOHSCROLL | ES_WANTRETURN,
        WS_EX_CLIENTEDGE, GalleryIds::kEditMultiline,
        L"EDIT", L"ATL:<Win32>", L"ES_MULTILINE | WS_VSCROLL | WS_HSCROLL", metaOut);

    // --- Колонка 3: ATL:LISTBOX, ATL:COMBOBOX, ATL:SCROLLBAR ---
    AddCaption(page.captions, p, 692, 10, 340, 20, L"ATL:LISTBOX (standard & owner-draw):", dpi, metaOut);

    HWND hLbStd = CreateAtlControlSafe(page.listStd, p, mkRc(692, 34, 165, 118), nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | WS_VSCROLL | LBS_NOTIFY | LBS_HASSTRINGS,
        WS_EX_CLIENTEDGE, GalleryIds::kListBoxStd,
        L"LISTBOX", L"ATL:<Win32>", L"Standard WS_CHILD LISTBOX", metaOut);
    if (hLbStd)
    {
        for (int i = 1; i <= 10; ++i)
        {
            wchar_t item[48]{};
            swprintf_s(item, L"ListBox Item %d", i);
            ::SendMessageW(hLbStd, LB_ADDSTRING, 0, reinterpret_cast<LPARAM>(item));
        }
        ::SendMessageW(hLbStd, LB_SETCURSEL, 1, 0);
    }

    HWND hLbOd = CreateAtlControlSafe(page.listOwnerDraw, p, mkRc(867, 34, 165, 118), nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | WS_VSCROLL | LBS_NOTIFY | LBS_HASSTRINGS | LBS_OWNERDRAWFIXED,
        WS_EX_CLIENTEDGE, GalleryIds::kListBoxOwnerDraw,
        L"LISTBOX", L"ATL:<Win32>", L"LBS_OWNERDRAWFIXED (ExtTextOutW)", metaOut);
    if (hLbOd)
    {
        constexpr LPCWSTR odItems[] = { L"Blue Row", L"Green Row", L"Amber Row", L"Coral Row", L"Slate Row", L"Cyan Row" };
        for (LPCWSTR s : odItems)
            ::SendMessageW(hLbOd, LB_ADDSTRING, 0, reinterpret_cast<LPARAM>(s));
        ::SendMessageW(hLbOd, LB_SETCURSEL, 0, 0);
    }

    AddCaption(page.captions, p, 692, 164, 340, 20, L"ATL:COMBOBOX (DropDown / List / Simple):", dpi, metaOut);

    auto fillCombo = [](HWND cb) {
        if (!cb) return;
        constexpr LPCWSTR items[] = { L"Alpha", L"Beta", L"Gamma", L"Delta", L"Epsilon" };
        for (LPCWSTR s : items)
            ::SendMessageW(cb, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(s));
        ::SendMessageW(cb, CB_SETCURSEL, 0, 0);
    };

    fillCombo(CreateAtlControlSafe(page.comboDropDown, p, mkRc(692, 188, 340, 180), nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | WS_VSCROLL | CBS_DROPDOWN | CBS_AUTOHSCROLL, 0, GalleryIds::kComboDropDown,
        L"COMBOBOX", L"ATL:<Win32>", L"CBS_DROPDOWN (spawns ComboLBox)", metaOut));

    fillCombo(CreateAtlControlSafe(page.comboDropDownList, p, mkRc(692, 224, 340, 180), nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | WS_VSCROLL | CBS_DROPDOWNLIST, 0, GalleryIds::kComboDropDownList,
        L"COMBOBOX", L"ATL:<Win32>", L"CBS_DROPDOWNLIST", metaOut));

    fillCombo(CreateAtlControlSafe(page.comboSimple, p, mkRc(692, 260, 340, 108), nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | WS_VSCROLL | CBS_SIMPLE, 0, GalleryIds::kComboSimple,
        L"COMBOBOX", L"ATL:<Win32>", L"CBS_SIMPLE", metaOut));

    AddCaption(page.captions, p, 692, 378, 300, 20, L"ATL:SCROLLBAR (standalone H/V):", dpi, metaOut);

    HWND hSbH = CreateAtlControlSafe(page.scrollHorz, p, mkRc(692, 402, 290, 22), nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | SBS_HORZ, 0, GalleryIds::kScrollHorz,
        L"SCROLLBAR", L"ATL:<Win32>", L"SBS_HORZ", metaOut);
    if (hSbH)
    {
        SCROLLINFO si{ sizeof(si), SIF_RANGE | SIF_PAGE | SIF_POS, 0, 100, 15, page.scrollPosH, 0 };
        ::SetScrollInfo(hSbH, SB_CTL, &si, TRUE);
    }

    HWND hSbV = CreateAtlControlSafe(page.scrollVert, p, mkRc(1002, 378, 22, 118), nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | SBS_VERT, 0, GalleryIds::kScrollVert,
        L"SCROLLBAR", L"ATL:<Win32>", L"SBS_VERT", metaOut);
    if (hSbV)
    {
        SCROLLINFO si{ sizeof(si), SIF_RANGE | SIF_PAGE | SIF_POS, 0, 100, 15, page.scrollPosV, 0 };
        ::SetScrollInfo(hSbV, SB_CTL, &si, TRUE);
    }

    CreateAtlControlSafe(page.lblScrollReadout, p, mkRc(692, 434, 290, 24), L"Scroll H=25  V=40",
        WS_CHILD | WS_VISIBLE | SS_LEFT | SS_NOPREFIX, 0, GalleryIds::kScrollReadout,
        L"STATIC", L"ATL:<Win32>", L"ScrollBar readout", metaOut);
}

void BuildCommonControlsPage(CommonControlsPage& page, HWND notifySink, HIMAGELIST himl, UINT dpi, std::vector<ControlMeta>& metaOut)
{
    page.host.SetNotifySink(notifySink);
    const HWND p = page.host.m_hWnd;
    auto mkRc = [&](int x, int y, int w, int h) -> RECT {
        return { ScaleDpi(x, dpi), ScaleDpi(y, dpi), ScaleDpi(x + w, dpi), ScaleDpi(y + h, dpi) };
    };

    AddCaption(page.captions, p, 12, 10, 280, 22, L"ATL:SysListView32 (mode switch):", dpi, metaOut);
    CreateAtlControlSafe(page.btnReport, p, mkRc(300, 8, 72, 24), L"Report",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON, 0, GalleryIds::kLvBtnReport,
        L"BUTTON", L"ATL:<Win32>", L"ListView Report mode", metaOut);
    CreateAtlControlSafe(page.btnList, p, mkRc(380, 8, 72, 24), L"List",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON, 0, GalleryIds::kLvBtnList,
        L"BUTTON", L"ATL:<Win32>", L"ListView List mode", metaOut);
    CreateAtlControlSafe(page.btnIcon, p, mkRc(460, 8, 72, 24), L"Icon",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON, 0, GalleryIds::kLvBtnIcon,
        L"BUTTON", L"ATL:<Win32>", L"ListView Icon mode", metaOut);

    HWND hLv = CreateAtlControlSafe(page.listView, p, mkRc(12, 38, 520, 240), nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | LVS_REPORT | LVS_SHOWSELALWAYS | LVS_SHAREIMAGELISTS,
        WS_EX_CLIENTEDGE, GalleryIds::kListView,
        L"SysListView32", L"ATL:<Win32>", L"LVS_REPORT | CHECKBOXES | GRIDLINES", metaOut);
    if (hLv)
    {
        if (himl)
            ::SendMessageW(hLv, LVM_SETIMAGELIST, LVSIL_SMALL, reinterpret_cast<LPARAM>(himl));
        PopulateListView(hLv, himl != nullptr, dpi);
    }

    AddCaption(page.captions, p, 548, 10, 320, 22, L"ATL:SysTreeView32:", dpi, metaOut);
    HWND hTv = CreateAtlControlSafe(page.treeView, p, mkRc(548, 38, 380, 240), nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | TVS_HASBUTTONS | TVS_HASLINES | TVS_LINESATROOT | TVS_CHECKBOXES | TVS_SHOWSELALWAYS,
        WS_EX_CLIENTEDGE, GalleryIds::kTreeView,
        L"SysTreeView32", L"ATL:<Win32>", L"TVS_HASBUTTONS | TVS_CHECKBOXES", metaOut);
    if (hTv)
    {
        ::SendMessageW(hTv, TVM_SETEXTENDEDSTYLE, TVS_EX_DOUBLEBUFFER, TVS_EX_DOUBLEBUFFER);
        if (himl)
            ::SendMessageW(hTv, TVM_SETIMAGELIST, TVSIL_NORMAL, reinterpret_cast<LPARAM>(himl));
        PopulateTreeView(hTv);
    }

    CreateAtlControlSafe(page.lblHeader, p, mkRc(12, 294, 400, 20), L"ATL:SysHeader32 (standalone):",
        WS_CHILD | WS_VISIBLE | SS_LEFT | SS_NOPREFIX, 0, 0,
        L"STATIC", L"ATL:<Win32>", L"Caption label", metaOut);
    HWND hHdr = CreateAtlControlSafe(page.header, p, mkRc(12, 318, 520, 28), nullptr,
        WS_CHILD | WS_VISIBLE | WS_BORDER | HDS_BUTTONS | HDS_HORZ | HDS_FULLDRAG | CCS_NOPARENTALIGN | CCS_NORESIZE,
        0, GalleryIds::kHeader,
        L"SysHeader32", L"ATL:<Win32>", L"Standalone HDS_BUTTONS header", metaOut);
    if (hHdr)
    {
        constexpr LPCWSTR hdrCols[] = { L"Column A", L"Column B", L"Column C" };
        for (int i = 0; i < 3; ++i)
        {
            HDITEMW hdi{};
            hdi.mask = HDI_TEXT | HDI_WIDTH | HDI_FORMAT;
            hdi.fmt = HDF_LEFT | HDF_STRING;
            hdi.cxy = ScaleDpi(170, dpi);
            hdi.pszText = const_cast<LPWSTR>(hdrCols[i]);
            ::SendMessageW(hHdr, HDM_INSERTITEMW, static_cast<WPARAM>(i), reinterpret_cast<LPARAM>(&hdi));
        }
    }

    CreateAtlControlSafe(page.lblComboBoxEx, p, mkRc(12, 360, 400, 20), L"ATL:ComboBoxEx32:",
        WS_CHILD | WS_VISIBLE | SS_LEFT | SS_NOPREFIX, 0, 0,
        L"STATIC", L"ATL:<Win32>", L"Caption label", metaOut);
    HWND hCbEx = CreateAtlControlSafe(page.comboBoxEx, p, mkRc(12, 384, 520, 180), nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | CBS_DROPDOWNLIST, 0, GalleryIds::kComboBoxEx,
        L"ComboBoxEx32", L"ATL:<Win32>", L"Extended ComboBox with icons", metaOut);
    if (hCbEx)
    {
        if (himl)
            ::SendMessageW(hCbEx, CBEM_SETIMAGELIST, 0, reinterpret_cast<LPARAM>(himl));
        constexpr LPCWSTR exItems[] = { L"Blue ATL Item", L"Green ATL Item", L"Amber ATL Item", L"Coral ATL Item" };
        for (int i = 0; i < static_cast<int>(std::size(exItems)); ++i)
        {
            COMBOBOXEXITEMW cbei{};
            cbei.mask = CBEIF_TEXT | CBEIF_IMAGE | CBEIF_SELECTEDIMAGE;
            cbei.iItem = i;
            cbei.pszText = const_cast<LPWSTR>(exItems[i]);
            cbei.iImage = i;
            cbei.iSelectedImage = i;
            ::SendMessageW(hCbEx, CBEM_INSERTITEMW, 0, reinterpret_cast<LPARAM>(&cbei));
        }
        ::SendMessageW(hCbEx, CB_SETCURSEL, 0, 0);
    }

    CreateAtlControlSafe(page.lblMiniTab, p, mkRc(548, 294, 380, 20), L"ATL:SysTabControl32 (nested):",
        WS_CHILD | WS_VISIBLE | SS_LEFT | SS_NOPREFIX, 0, 0,
        L"STATIC", L"ATL:<Win32>", L"Caption label", metaOut);
    HWND hTab = CreateAtlControlSafe(page.miniTab, p, mkRc(548, 318, 380, 120), nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | TCS_TABS, 0, GalleryIds::kMiniTab,
        L"SysTabControl32", L"ATL:<Win32>", L"Nested tab control", metaOut);
    if (hTab)
    {
        constexpr LPCWSTR tabs[] = { L"Tab One", L"Tab Two", L"Tab Three" };
        for (int i = 0; i < 3; ++i)
        {
            TCITEMW tci{};
            tci.mask = TCIF_TEXT;
            tci.pszText = const_cast<LPWSTR>(tabs[i]);
            ::SendMessageW(hTab, TCM_INSERTITEMW, static_cast<WPARAM>(i), reinterpret_cast<LPARAM>(&tci));
        }
    }
}

void BuildBarsPickersPage(BarsPickersPage& page, HWND notifySink, HIMAGELIST himl, UINT dpi, std::vector<ControlMeta>& metaOut)
{
    page.host.SetNotifySink(notifySink);
    const HWND p = page.host.m_hWnd;
    auto mkRc = [&](int x, int y, int w, int h) -> RECT {
        return { ScaleDpi(x, dpi), ScaleDpi(y, dpi), ScaleDpi(x + w, dpi), ScaleDpi(y + h, dpi) };
    };

    AddCaption(page.captions, p, 12, 8, 520, 20, L"ATL:ReBarWindow32 (hosts ATL:ToolbarWindow32 + ATL:COMBOBOX):", dpi, metaOut);
    HWND hRebar = CreateAtlControlSafe(page.reBar, p, mkRc(12, 30, 960, 38), nullptr,
        WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS | WS_CLIPCHILDREN | RBS_VARHEIGHT | RBS_BANDBORDERS | CCS_NODIVIDER | CCS_NOPARENTALIGN | CCS_NORESIZE,
        0, GalleryIds::kReBar,
        L"ReBarWindow32", L"ATL:<Win32>", L"RBS_BANDBORDERS rebar", metaOut);
    if (hRebar)
    {
        HWND hRbTb = CreateAtlControlSafe(page.reBarToolBar, hRebar, mkRc(0, 0, 320, 30), nullptr,
            WS_CHILD | WS_VISIBLE | TBSTYLE_FLAT | TBSTYLE_LIST | TBSTYLE_TRANSPARENT | CCS_NODIVIDER | CCS_NOPARENTALIGN | CCS_NORESIZE,
            0, GalleryIds::kReBarToolBar,
            L"ToolbarWindow32", L"ATL:<Win32>", L"Toolbar inside ReBar band", metaOut);
        PopulateToolBar(hRbTb, himl);

        SIZE tbSize{};
        if (hRbTb)
            ::SendMessageW(hRbTb, TB_GETMAXSIZE, 0, reinterpret_cast<LPARAM>(&tbSize));

        if (hRbTb)
        {
            REBARBANDINFOW rbbi{};
            rbbi.cbSize = sizeof(rbbi);
            rbbi.fMask = RBBIM_STYLE | RBBIM_CHILD | RBBIM_CHILDSIZE | RBBIM_SIZE;
            rbbi.fStyle = RBBS_GRIPPERALWAYS | RBBS_CHILDEDGE;
            rbbi.hwndChild = hRbTb;
            rbbi.cxMinChild = std::max<int>(tbSize.cx, ScaleDpi(180, dpi));
            rbbi.cyMinChild = std::max<int>(tbSize.cy, ScaleDpi(28, dpi));
            rbbi.cx = ScaleDpi(360, dpi);
            ::SendMessageW(hRebar, RB_INSERTBANDW, static_cast<WPARAM>(-1), reinterpret_cast<LPARAM>(&rbbi));
        }

        HWND hRbCb = CreateAtlControlSafe(page.reBarCombo, hRebar, mkRc(0, 0, 180, 150), nullptr,
            WS_CHILD | WS_VISIBLE | WS_TABSTOP | CBS_DROPDOWNLIST, 0, GalleryIds::kReBarCombo,
            L"COMBOBOX", L"ATL:<Win32>", L"ComboBox inside ReBar band", metaOut);
        if (hRbCb)
        {
            ::SendMessageW(hRbCb, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(L"Band Option 1"));
            ::SendMessageW(hRbCb, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(L"Band Option 2"));
            ::SendMessageW(hRbCb, CB_SETCURSEL, 0, 0);

            RECT cbRc{};
            ::GetWindowRect(hRbCb, &cbRc);
            REBARBANDINFOW rbbi{};
            rbbi.cbSize = sizeof(rbbi);
            rbbi.fMask = RBBIM_STYLE | RBBIM_TEXT | RBBIM_CHILD | RBBIM_CHILDSIZE | RBBIM_SIZE;
            rbbi.fStyle = RBBS_GRIPPERALWAYS | RBBS_CHILDEDGE;
            rbbi.lpText = const_cast<LPWSTR>(L"Mode:");
            rbbi.hwndChild = hRbCb;
            rbbi.cxMinChild = ScaleDpi(140, dpi);
            rbbi.cyMinChild = std::max<int>(cbRc.bottom - cbRc.top, ScaleDpi(24, dpi));
            rbbi.cx = ScaleDpi(260, dpi);
            ::SendMessageW(hRebar, RB_INSERTBANDW, static_cast<WPARAM>(-1), reinterpret_cast<LPARAM>(&rbbi));
        }
    }

    AddCaption(page.captions, p, 12, 82, 420, 20, L"ATL:ToolbarWindow32 (standalone):", dpi, metaOut);
    HWND hTb = CreateAtlControlSafe(page.standaloneToolBar, p, mkRc(12, 104, 420, 32), nullptr,
        WS_CHILD | WS_VISIBLE | WS_BORDER | TBSTYLE_FLAT | TBSTYLE_LIST | CCS_NODIVIDER | CCS_NOPARENTALIGN | CCS_NORESIZE,
        0, GalleryIds::kStandaloneToolBar,
        L"ToolbarWindow32", L"ATL:<Win32>", L"Standalone flat toolbar", metaOut);
    PopulateToolBar(hTb, himl);

    AddCaption(page.captions, p, 12, 152, 420, 20, L"ATL:msctls_progress32 (normal / paused / error / marquee):", dpi, metaOut);
    auto initProg = [](HWND h, int pos, DWORD state) {
        if (!h) return;
        ::SendMessageW(h, PBM_SETRANGE32, 0, 100);
        ::SendMessageW(h, PBM_SETPOS, static_cast<WPARAM>(pos), 0);
        if (state != PBST_NORMAL)
            ::SendMessageW(h, PBM_SETSTATE, state, 0);
    };
    initProg(CreateAtlControlSafe(page.progNormal, p, mkRc(12, 176, 360, 20), nullptr,
        WS_CHILD | WS_VISIBLE | PBS_SMOOTH, 0, GalleryIds::kProgressNormal,
        L"msctls_progress32", L"ATL:<Win32>", L"PBST_NORMAL", metaOut), 65, PBST_NORMAL);
    initProg(CreateAtlControlSafe(page.progPaused, p, mkRc(12, 204, 360, 20), nullptr,
        WS_CHILD | WS_VISIBLE | PBS_SMOOTH, 0, GalleryIds::kProgressPaused,
        L"msctls_progress32", L"ATL:<Win32>", L"PBST_PAUSED", metaOut), 45, PBST_PAUSED);
    initProg(CreateAtlControlSafe(page.progError, p, mkRc(12, 232, 360, 20), nullptr,
        WS_CHILD | WS_VISIBLE | PBS_SMOOTH, 0, GalleryIds::kProgressError,
        L"msctls_progress32", L"ATL:<Win32>", L"PBST_ERROR", metaOut), 80, PBST_ERROR);
    HWND hMarq = CreateAtlControlSafe(page.progMarquee, p, mkRc(12, 260, 360, 20), nullptr,
        WS_CHILD | WS_VISIBLE | PBS_MARQUEE, 0, GalleryIds::kProgressMarquee,
        L"msctls_progress32", L"ATL:<Win32>", L"PBS_MARQUEE", metaOut);
    if (hMarq)
        ::SendMessageW(hMarq, PBM_SETMARQUEE, TRUE, 30);

    AddCaption(page.captions, p, 12, 294, 360, 20, L"ATL:msctls_trackbar32 (linked to normal progress) & UpDown:", dpi, metaOut);
    HWND hTrkH = CreateAtlControlSafe(page.trackHorz, p, mkRc(12, 318, 280, 32), nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | TBS_HORZ | TBS_AUTOTICKS, 0, GalleryIds::kTrackBarHorz,
        L"msctls_trackbar32", L"ATL:<Win32>", L"TBS_HORZ | TBS_AUTOTICKS", metaOut);
    if (hTrkH)
    {
        ::SendMessageW(hTrkH, TBM_SETRANGE, TRUE, MAKELPARAM(0, 100));
        ::SendMessageW(hTrkH, TBM_SETTICFREQ, 10, 0);
        ::SendMessageW(hTrkH, TBM_SETPOS, TRUE, 65);
    }
    CreateAtlControlSafe(page.lblTrackReadout, p, mkRc(300, 322, 72, 22), L"Val: 65",
        WS_CHILD | WS_VISIBLE | SS_LEFT | SS_NOPREFIX, 0, GalleryIds::kTrackReadout,
        L"STATIC", L"ATL:<Win32>", L"TrackBar readout", metaOut);

    HWND hTrkV = CreateAtlControlSafe(page.trackVert, p, mkRc(384, 176, 36, 174), nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | TBS_VERT | TBS_AUTOTICKS, 0, GalleryIds::kTrackBarVert,
        L"msctls_trackbar32", L"ATL:<Win32>", L"TBS_VERT | TBS_AUTOTICKS", metaOut);
    if (hTrkV)
    {
        ::SendMessageW(hTrkV, TBM_SETRANGE, TRUE, MAKELPARAM(0, 100));
        ::SendMessageW(hTrkV, TBM_SETTICFREQ, 20, 0);
        ::SendMessageW(hTrkV, TBM_SETPOS, TRUE, 50);
    }

    HWND hBuddy = CreateAtlControlSafe(page.upDownBuddy, p, mkRc(12, 364, 120, 26), L"42",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | ES_NUMBER | ES_RIGHT, WS_EX_CLIENTEDGE, GalleryIds::kUpDownBuddy,
        L"EDIT", L"ATL:<Win32>", L"UpDown buddy ATL:EDIT", metaOut);
    HWND hUd = CreateAtlControlSafe(page.upDown, p, mkRc(132, 364, 22, 26), nullptr,
        WS_CHILD | WS_VISIBLE | UDS_SETBUDDYINT | UDS_ALIGNRIGHT | UDS_ARROWKEYS | UDS_NOTHOUSANDS, 0, GalleryIds::kUpDown,
        L"msctls_updown32", L"ATL:<Win32>", L"UDS_SETBUDDYINT | UDS_ALIGNRIGHT", metaOut);
    if (hUd && hBuddy)
    {
        ::SendMessageW(hUd, UDM_SETBUDDY, reinterpret_cast<WPARAM>(hBuddy), 0);
        ::SendMessageW(hUd, UDM_SETRANGE32, 0, 100);
        ::SendMessageW(hUd, UDM_SETPOS32, 0, 42);
    }

    AddCaption(page.captions, p, 12, 404, 400, 20, L"ATL:SysLink / ATL:msctls_hotkey32 / ATL:SysIPAddress32:", dpi, metaOut);
    CreateAtlControlSafe(page.sysLink, p, mkRc(12, 428, 380, 24),
        L"Sample <a href=\"https://github.com/musicstashall/GlassPlatform\">GlassPlatform</a> link in ATL:SysLink",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP, 0, GalleryIds::kSysLink,
        L"SysLink", L"ATL:<Win32>", L"Hyperlink control", metaOut);

    CreateAtlControlSafe(page.hotKey, p, mkRc(12, 460, 180, 26), nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP, WS_EX_CLIENTEDGE, GalleryIds::kHotKey,
        L"msctls_hotkey32", L"ATL:<Win32>", L"HotKey input", metaOut);

    HWND hIp = CreateAtlControlSafe(page.ipAddress, p, mkRc(204, 460, 188, 26), nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP, 0, GalleryIds::kIpAddress,
        L"SysIPAddress32", L"ATL:<Win32>", L"IPv4 address input", metaOut);
    if (hIp)
        ::SendMessageW(hIp, IPM_SETADDRESS, 0, MAKEIPADDRESS(127, 0, 0, 1));

    // --- Правая колонка: DateTimePick, MonthCal, Animate ---
    AddCaption(page.captions, p, 456, 82, 320, 20, L"ATL:SysDateTimePick32 (date & time):", dpi, metaOut);
    CreateAtlControlSafe(page.dtpDate, p, mkRc(456, 104, 240, 26), nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | DTS_LONGDATEFORMAT, 0, GalleryIds::kDtpDate,
        L"SysDateTimePick32", L"ATL:<Win32>", L"DTS_LONGDATEFORMAT", metaOut);
    CreateAtlControlSafe(page.dtpTime, p, mkRc(708, 104, 150, 26), nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | DTS_TIMEFORMAT | DTS_UPDOWN, 0, GalleryIds::kDtpTime,
        L"SysDateTimePick32", L"ATL:<Win32>", L"DTS_TIMEFORMAT | DTS_UPDOWN", metaOut);

    AddCaption(page.captions, p, 456, 146, 320, 20, L"ATL:SysMonthCal32:", dpi, metaOut);
    HWND hMc = CreateAtlControlSafe(page.monthCal, p, mkRc(456, 170, 260, 180), nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | WS_BORDER | MCS_DAYSTATE, 0, GalleryIds::kMonthCal,
        L"SysMonthCal32", L"ATL:<Win32>", L"Month calendar", metaOut);
    if (hMc)
    {
        RECT minRc{};
        if (::SendMessageW(hMc, MCM_GETMINREQRECT, 0, reinterpret_cast<LPARAM>(&minRc)))
        {
            ::SetWindowPos(hMc, nullptr, 0, 0,
                std::max<int>(minRc.right - minRc.left, ScaleDpi(240, dpi)),
                std::max<int>(minRc.bottom - minRc.top, ScaleDpi(165, dpi)),
                SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
        }
    }

    AddCaption(page.captions, p, 456, 378, 360, 20, L"ATL:SysAnimate32 (frame placeholder):", dpi, metaOut);
    CreateAtlControlSafe(page.animate, p, mkRc(456, 402, 240, 44), nullptr,
        WS_CHILD | WS_VISIBLE | WS_BORDER | ACS_CENTER | ACS_TRANSPARENT, 0, GalleryIds::kAnimate,
        L"SysAnimate32", L"ATL:<Win32>", L"Animation control placeholder", metaOut);

    HWND hNestedSb = CreateAtlControlSafe(page.nestedStatusBar, p, mkRc(12, 502, 960, 24), nullptr,
        WS_CHILD | WS_VISIBLE | WS_BORDER | SBARS_SIZEGRIP | CCS_NOPARENTALIGN | CCS_NORESIZE, 0, GalleryIds::kNestedStatusBar,
        L"msctls_statusbar32", L"ATL:<Win32>", L"Nested status bar (CCS_NOPARENTALIGN)", metaOut);
    if (hNestedSb)
    {
        int parts[] = { ScaleDpi(260, dpi), ScaleDpi(540, dpi), -1 };
        ::SendMessageW(hNestedSb, SB_SETPARTS, 3, reinterpret_cast<LPARAM>(parts));
        ::SendMessageW(hNestedSb, SB_SETTEXTW, 0, reinterpret_cast<LPARAM>(L"Nested ATL:msctls_statusbar32"));
        ::SendMessageW(hNestedSb, SB_SETTEXTW, 1, reinterpret_cast<LPARAM>(L"Pane 2"));
        ::SendMessageW(hNestedSb, SB_SETTEXTW, 2, reinterpret_cast<LPARAM>(L"Pane 3"));
    }
}

void BuildRichEditPopupsPage(RichEditPopupsPage& page, HWND notifySink, UINT dpi, std::vector<ControlMeta>& metaOut)
{
    page.host.SetNotifySink(notifySink);
    const HWND p = page.host.m_hWnd;
    auto mkRc = [&](int x, int y, int w, int h) -> RECT {
        return { ScaleDpi(x, dpi), ScaleDpi(y, dpi), ScaleDpi(x + w, dpi), ScaleDpi(y + h, dpi) };
    };

    AddCaption(page.captions, p, 12, 10, 440, 20, L"ATL:RichEdit20W (riched20.dll):", dpi, metaOut);
    HWND hRe20 = CreateAtlControlSafe(page.richEdit20, p, mkRc(12, 34, 480, 220), nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | WS_VSCROLL | ES_MULTILINE | ES_AUTOVSCROLL | ES_WANTRETURN,
        WS_EX_CLIENTEDGE, GalleryIds::kRichEdit20,
        L"RichEdit20W", L"ATL:<Win32>", L"riched20.dll superclass", metaOut);
    ApplyRichEditFormat(hRe20,
        L"ATL:RichEdit20W sample text.\r\n"
        L"Bold formatted text to verify text/background rendering under hooks.\r\n"
        L"Second paragraph for scroll and selection tests.",
        RGB(20, 60, 140), CFE_BOLD, false);

    CreateAtlControlSafe(page.lblRichEdit50, p, mkRc(512, 10, 440, 20), L"ATL:RICHEDIT50W (msftedit.dll):",
        WS_CHILD | WS_VISIBLE | SS_LEFT | SS_NOPREFIX, 0, 0,
        L"STATIC", L"ATL:<Win32>", L"Caption label", metaOut);
    HWND hRe50 = CreateAtlControlSafe(page.richEdit50, p, mkRc(512, 34, 480, 220), nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | WS_VSCROLL | ES_MULTILINE | ES_AUTOVSCROLL | ES_WANTRETURN,
        WS_EX_CLIENTEDGE, GalleryIds::kRichEdit50,
        L"RICHEDIT50W", L"ATL:<Win32>", L"msftedit.dll superclass", metaOut);
    ApplyRichEditFormat(hRe50,
        L"ATL:RICHEDIT50W sample text.\r\n"
        L"Auto-detected URL: https://github.com/musicstashall/GlassPlatform\r\n"
        L"Italic formatted text for D2D/GDI paint path checks.",
        RGB(30, 110, 60), CFE_ITALIC, true);

    AddCaption(page.captions, p, 12, 276, 600, 20, L"Popup & Top-Level ATL Windows:", dpi, metaOut);

    CreateAtlControlSafe(page.btnOpenListBoxPopup, p, mkRc(12, 304, 240, 32), L"Open WS_POPUP ATL:LISTBOX",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON, 0, GalleryIds::kBtnOpenListBoxPopup,
        L"BUTTON", L"ATL:<Win32>", L"Popup ATL:LISTBOX launcher", metaOut);

    CreateAtlControlSafe(page.chkUseAnimateWindow, p, mkRc(268, 308, 250, 24), L"Use AnimateWindow (AW_SLIDE)",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_AUTOCHECKBOX, 0, GalleryIds::kChkUseAnimateWindow,
        L"BUTTON", L"ATL:<Win32>", L"AnimateWindow toggle", metaOut);

    CreateAtlControlSafe(page.btnShowTooltipPopup, p, mkRc(12, 348, 240, 32), L"Show ATL:tooltips_class32 Popup",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON, 0, GalleryIds::kBtnShowTooltipPopup,
        L"BUTTON", L"ATL:<Win32>", L"Tooltip popup launcher", metaOut);

    CreateAtlControlSafe(page.btnTooltipTarget, p, mkRc(268, 348, 240, 32), L"Hover for ATL:tooltips_class32",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON, 0, GalleryIds::kBtnTooltipTarget,
        L"BUTTON", L"ATL:<Win32>", L"Tooltip hover target", metaOut);

    CreateAtlControlSafe(page.btnOpenHexWindow, p, mkRc(12, 392, 240, 32), L"Open ATL:<hex> Top-Level Window",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON, 0, GalleryIds::kBtnOpenHexWindow,
        L"BUTTON", L"ATL:<Win32>", L"ATL:<hex> top-level launcher", metaOut);

    CreateAtlControlSafe(page.btnOpenHexModal, p, mkRc(268, 392, 240, 32), L"Open ATL:<hex> Modal Dialog",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON, 0, GalleryIds::kBtnOpenHexModal,
        L"BUTTON", L"ATL:<Win32>", L"ATL:<hex> modal dialog launcher", metaOut);

    CreateAtlControlSafe(page.lblPopupResult, p, mkRc(12, 440, 560, 26), L"Last popup event: (none)",
        WS_CHILD | WS_VISIBLE | SS_LEFT | SS_NOPREFIX, 0, GalleryIds::kPopupListBoxResult,
        L"STATIC", L"ATL:<Win32>", L"Popup selection readout", metaOut);
}

void BuildEdgeCasesPage(EdgeCasesPage& page, HWND notifySink, UINT dpi, std::vector<ControlMeta>& metaOut)
{
    page.host.SetNotifySink(notifySink);
    const HWND p = page.host.m_hWnd;
    auto mkRc = [&](int x, int y, int w, int h) -> RECT {
        return { ScaleDpi(x, dpi), ScaleDpi(y, dpi), ScaleDpi(x + w, dpi), ScaleDpi(y + h, dpi) };
    };

    AddCaption(page.captions, p, 12, 10, 440, 20, L"Nested ATL:<hex> container (DECLARE_WND_CLASS_EX(nullptr)):", dpi, metaOut);
    page.nestedContainer.SetNotifySink(notifySink);
    HWND hNested = CreateAtlControlSafe(page.nestedContainer, p, mkRc(12, 34, 460, 150), L"ATLHexContainer",
        WS_CHILD | WS_VISIBLE | WS_BORDER | WS_CLIPCHILDREN | WS_CLIPSIBLINGS, 0, GalleryIds::kHexNestedContainer,
        nullptr, L"ATL:<hex>", L"DECLARE_WND_CLASS_EX(nullptr) container", metaOut);
    if (hNested)
    {
        CreateAtlControlSafe(page.nestedLabel, hNested, mkRc(16, 16, 420, 24),
            L"Children inside nested ATL:<hex> container:",
            WS_CHILD | WS_VISIBLE | SS_LEFT | SS_NOPREFIX, 0, GalleryIds::kHexNestedLabel,
            L"STATIC", L"ATL:<Win32>", L"Inside ATL:<hex>", metaOut);
        CreateAtlControlSafe(page.nestedButton, hNested, mkRc(16, 48, 180, 30), L"Nested ATL:BUTTON",
            WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON, 0, GalleryIds::kHexNestedButton,
            L"BUTTON", L"ATL:<Win32>", L"Inside ATL:<hex>", metaOut);
        CreateAtlControlSafe(page.nestedEdit, hNested, mkRc(16, 90, 320, 26), L"ATL:EDIT inside ATL:<hex>",
            WS_CHILD | WS_VISIBLE | WS_TABSTOP | ES_AUTOHSCROLL, WS_EX_CLIENTEDGE, GalleryIds::kHexNestedEdit,
            L"EDIT", L"ATL:<Win32>", L"Inside ATL:<hex>", metaOut);
    }

    AddCaption(page.captions, p, 496, 10, 480, 20, L"Custom-painted ATL:<hex> canvas (BeginPaint / GetDC / CompatDC):", dpi, metaOut);
    CreateAtlControlSafe(page.hexCanvas, p, mkRc(496, 34, 496, 150), L"ATLHexCanvas",
        WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS, 0, GalleryIds::kHexCanvas,
        nullptr, L"ATL:<hex>", L"Custom paint (FillRect/DrawThemeBackground/ExtTextOutW/BitBlt)", metaOut);

    CreateAtlControlSafe(page.chkDoubleBuffer, p, mkRc(496, 194, 210, 24), L"BeginPaint uses CompatDC",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_AUTOCHECKBOX, 0, GalleryIds::kChkDoubleBuffer,
        L"BUTTON", L"ATL:<Win32>", L"Double-buffer toggle", metaOut);
    CreateAtlControlSafe(page.btnTriggerGetDc, p, mkRc(714, 192, 134, 28), L"Trigger GetDC",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON, 0, GalleryIds::kBtnTriggerGetDc,
        L"BUTTON", L"ATL:<Win32>", L"Direct GetDC paint test", metaOut);
    CreateAtlControlSafe(page.btnTriggerCompatDc, p, mkRc(856, 192, 136, 28), L"Trigger CompatDC",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON, 0, GalleryIds::kBtnTriggerCompatDc,
        L"BUTTON", L"ATL:<Win32>", L"CompatDC + BitBlt test", metaOut);

    AddCaption(page.captions, p, 12, 238, 460, 20, L"Non-hex custom ATL:* class (ATL:CustomCanvas):", dpi, metaOut);
    CreateAtlControlSafe(page.customNamedCanvas, p, mkRc(12, 262, 460, 74), L"CustomCanvas",
        WS_CHILD | WS_VISIBLE, 0, GalleryIds::kCustomNamedCanvas,
        nullptr, L"ATL:Custom", L"DECLARE_WND_CLASS_EX(L\"ATL:CustomCanvas\")", metaOut);

    AddCaption(page.captions, p, 496, 238, 480, 20, L"Renamed superclass without ATL: prefix (AtlGalleryNamedEdit):", dpi, metaOut);
    CreateAtlControlSafe(page.namedSuperEdit, p, mkRc(496, 262, 496, 28),
        L"Superclassed EDIT named AtlGalleryNamedEdit (no ATL: prefix)",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | ES_AUTOHSCROLL, WS_EX_CLIENTEDGE, GalleryIds::kNamedSuperEdit,
        L"EDIT", L"Named Super", L"DECLARE_WND_SUPERCLASS(L\"AtlGalleryNamedEdit\", L\"EDIT\")", metaOut);

    AddCaption(page.captions, p, 12, 356, 460, 20, L"ATL:STATIC with overridden WM_PAINT (caller = AtlGallery.exe):", dpi, metaOut);
    page.customPaintStatic.SetCustomPaint(true);
    CreateAtlControlSafe(page.customPaintStatic, p, mkRc(12, 380, 460, 44),
        L"Custom WM_PAINT inside ATL:STATIC (EXE caller, not user32)",
        WS_CHILD | WS_VISIBLE | WS_BORDER, 0, GalleryIds::kCustomPaintStatic,
        L"STATIC", L"ATL:<Win32>", L"Overridden WM_PAINT in EXE", metaOut);

    AddCaption(page.captions, p, 496, 356, 496, 20, L"DECLARE_WND_SUPERCLASS(nullptr, L\"BUTTON\") -> ATL:<hex>:", dpi, metaOut);
    CreateAtlControlSafe(page.hexNullSuperButton, p, mkRc(496, 380, 320, 34), L"Null-name ATL BUTTON (-> ATL:<hex>)",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON, 0, GalleryIds::kHexNullSuperButton,
        L"BUTTON", L"ATL:<hex>", L"DECLARE_WND_SUPERCLASS(nullptr, L\"BUTTON\")", metaOut);
}

void BuildNativeBaselinePage(NativeBaselinePage& page, HWND notifySink, HIMAGELIST himl, UINT dpi, std::vector<ControlMeta>& metaOut)
{
    page.host.SetNotifySink(notifySink);
    const HWND p = page.host.m_hWnd;

    page.btnGroup = CreateNativeChild(p, L"Button", L"Native Win32 Baseline",
        WS_CHILD | WS_VISIBLE | BS_GROUPBOX, 0, 12, 10, 310, 230, GalleryIds::kNativeGroup, dpi, L"GroupBox", metaOut);
    page.btnPush = CreateNativeChild(p, L"Button", L"Native Button",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON, 0, 28, 38, 130, 30, GalleryIds::kNativeBtnPush, dpi, L"Push button", metaOut);
    page.btnCheck = CreateNativeChild(p, L"Button", L"Native CheckBox",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_AUTOCHECKBOX, 0, 28, 78, 180, 24, GalleryIds::kNativeBtnCheck, dpi, L"CheckBox", metaOut);
    if (page.btnCheck) ::SendMessageW(page.btnCheck, BM_SETCHECK, BST_CHECKED, 0);
    page.btnRadio = CreateNativeChild(p, L"Button", L"Native RadioButton",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_AUTORADIOBUTTON, 0, 28, 110, 180, 24, GalleryIds::kNativeBtnRadio, dpi, L"RadioButton", metaOut);
    if (page.btnRadio) ::SendMessageW(page.btnRadio, BM_SETCHECK, BST_CHECKED, 0);
    page.lblStatic = CreateNativeChild(p, L"Static", L"Native Static label",
        WS_CHILD | WS_VISIBLE | SS_LEFT | SS_NOPREFIX, 0, 28, 146, 260, 22, GalleryIds::kNativeStatic, dpi, L"Static", metaOut);
    page.edit = CreateNativeChild(p, L"Edit", L"Native Edit",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | ES_AUTOHSCROLL, WS_EX_CLIENTEDGE, 28, 178, 270, 26, GalleryIds::kNativeEdit, dpi, L"Edit", metaOut);

    page.listBox = CreateNativeChild(p, L"ListBox", nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | WS_VSCROLL | LBS_NOTIFY | LBS_HASSTRINGS, WS_EX_CLIENTEDGE, 340, 16, 200, 110, GalleryIds::kNativeListBox, dpi, L"ListBox", metaOut);
    if (page.listBox)
    {
        ::SendMessageW(page.listBox, LB_ADDSTRING, 0, reinterpret_cast<LPARAM>(L"Native Item 1"));
        ::SendMessageW(page.listBox, LB_ADDSTRING, 0, reinterpret_cast<LPARAM>(L"Native Item 2"));
        ::SendMessageW(page.listBox, LB_ADDSTRING, 0, reinterpret_cast<LPARAM>(L"Native Item 3"));
        ::SendMessageW(page.listBox, LB_SETCURSEL, 0, 0);
    }

    page.comboBox = CreateNativeChild(p, L"ComboBox", nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | CBS_DROPDOWNLIST, 0, 340, 138, 200, 140, GalleryIds::kNativeComboBox, dpi, L"ComboBox", metaOut);
    if (page.comboBox)
    {
        ::SendMessageW(page.comboBox, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(L"Native Combo 1"));
        ::SendMessageW(page.comboBox, CB_ADDSTRING, 0, reinterpret_cast<LPARAM>(L"Native Combo 2"));
        ::SendMessageW(page.comboBox, CB_SETCURSEL, 0, 0);
    }

    page.progress = CreateNativeChild(p, L"msctls_progress32", nullptr,
        WS_CHILD | WS_VISIBLE | PBS_SMOOTH, 0, 340, 178, 200, 20, GalleryIds::kNativeProgress, dpi, L"ProgressBar", metaOut);
    if (page.progress)
    {
        ::SendMessageW(page.progress, PBM_SETRANGE32, 0, 100);
        ::SendMessageW(page.progress, PBM_SETPOS, 60, 0);
    }

    page.trackBar = CreateNativeChild(p, L"msctls_trackbar32", nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | TBS_HORZ | TBS_AUTOTICKS, 0, 340, 208, 200, 30, GalleryIds::kNativeTrackBar, dpi, L"TrackBar", metaOut);
    if (page.trackBar)
    {
        ::SendMessageW(page.trackBar, TBM_SETRANGE, TRUE, MAKELPARAM(0, 100));
        ::SendMessageW(page.trackBar, TBM_SETPOS, TRUE, 60);
    }

    page.tab = CreateNativeChild(p, L"SysTabControl32", nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | TCS_TABS, 0, 560, 16, 360, 220, GalleryIds::kNativeTab, dpi, L"TabControl", metaOut);
    if (page.tab)
    {
        constexpr LPCWSTR tabs[] = { L"Native A", L"Native B" };
        for (int i = 0; i < 2; ++i)
        {
            TCITEMW tci{};
            tci.mask = TCIF_TEXT;
            tci.pszText = const_cast<LPWSTR>(tabs[i]);
            ::SendMessageW(page.tab, TCM_INSERTITEMW, static_cast<WPARAM>(i), reinterpret_cast<LPARAM>(&tci));
        }
    }

    page.listView = CreateNativeChild(p, L"SysListView32", nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | LVS_REPORT | LVS_SHAREIMAGELISTS, WS_EX_CLIENTEDGE, 12, 260, 528, 220, GalleryIds::kNativeListView, dpi, L"ListView", metaOut);
    if (page.listView)
    {
        if (himl)
            ::SendMessageW(page.listView, LVM_SETIMAGELIST, LVSIL_SMALL, reinterpret_cast<LPARAM>(himl));
        PopulateListView(page.listView, himl != nullptr, dpi);
    }

    page.treeView = CreateNativeChild(p, L"SysTreeView32", nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | TVS_HASBUTTONS | TVS_HASLINES | TVS_LINESATROOT | TVS_CHECKBOXES, WS_EX_CLIENTEDGE, 560, 260, 360, 220, GalleryIds::kNativeTreeView, dpi, L"TreeView", metaOut);
    if (page.treeView)
    {
        if (himl)
            ::SendMessageW(page.treeView, TVM_SETIMAGELIST, TVSIL_NORMAL, reinterpret_cast<LPARAM>(himl));
        PopulateTreeView(page.treeView);
    }
}

void BuildInspectorPage(InspectorPage& page, HWND notifySink, UINT dpi, std::vector<ControlMeta>& metaOut)
{
    page.host.SetNotifySink(notifySink);
    const HWND p = page.host.m_hWnd;
    auto mkRc = [&](int x, int y, int w, int h) -> RECT {
        return { ScaleDpi(x, dpi), ScaleDpi(y, dpi), ScaleDpi(x + w, dpi), ScaleDpi(y + h, dpi) };
    };

    CreateAtlControlSafe(page.btnRefresh, p, mkRc(12, 10, 104, 28), L"Refresh",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON, 0, GalleryIds::kBtnInspRefresh,
        L"BUTTON", L"ATL:<Win32>", L"Inspector refresh", metaOut);
    CreateAtlControlSafe(page.btnCopyTsv, p, mkRc(124, 10, 128, 28), L"Copy TSV Dump",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON, 0, GalleryIds::kBtnInspCopyTsv,
        L"BUTTON", L"ATL:<Win32>", L"Clipboard TSV export", metaOut);
    CreateAtlControlSafe(page.btnDebugDump, p, mkRc(260, 10, 150, 28), L"OutputDebugString",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON, 0, GalleryIds::kBtnInspDebugDump,
        L"BUTTON", L"ATL:<Win32>", L"Debug trace dump", metaOut);
    CreateAtlControlSafe(page.btnInvalidate, p, mkRc(418, 10, 120, 28), L"Invalidate All",
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON, 0, GalleryIds::kBtnInspInvalidate,
        L"BUTTON", L"ATL:<Win32>", L"Force repaint", metaOut);
    CreateAtlControlSafe(page.lblSummary, p, mkRc(552, 14, 480, 22), L"Total: 0",
        WS_CHILD | WS_VISIBLE | SS_LEFT | SS_NOPREFIX, 0, GalleryIds::kInspSummary,
        L"STATIC", L"ATL:<Win32>", L"Inspector summary", metaOut);

    HWND hLv = CreateAtlControlSafe(page.listView, p, mkRc(12, 46, 980, 480), nullptr,
        WS_CHILD | WS_VISIBLE | WS_TABSTOP | LVS_REPORT | LVS_SHOWSELALWAYS | LVS_SINGLESEL,
        WS_EX_CLIENTEDGE, GalleryIds::kInspectorListView,
        L"SysListView32", L"ATL:<Win32>", L"Class Inspector ListView", metaOut);
    if (hLv)
    {
        ::SendMessageW(hLv, LVM_SETEXTENDEDLISTVIEWSTYLE, 0,
            LVS_EX_FULLROWSELECT | LVS_EX_GRIDLINES | LVS_EX_DOUBLEBUFFER);

        struct Col { LPCWSTR text; int width; };
        constexpr Col cols[] = {
            { L"Runtime Class Name", 210 },
            { L"Category",           110 },
            { L"Base / Notes",       250 },
            { L"ID",                  64 },
            { L"Style",              100 },
            { L"ExStyle",            100 },
            { L"Theme",               64 },
        };
        for (int i = 0; i < static_cast<int>(std::size(cols)); ++i)
        {
            LVCOLUMNW c{};
            c.mask = LVCF_TEXT | LVCF_WIDTH | LVCF_SUBITEM;
            c.iSubItem = i;
            c.cx = ScaleDpi(cols[i].width, dpi);
            c.pszText = const_cast<LPWSTR>(cols[i].text);
            ::SendMessageW(hLv, LVM_INSERTCOLUMNW, static_cast<WPARAM>(i), reinterpret_cast<LPARAM>(&c));
        }
    }
}

void ResizeCommonControlsPage(CommonControlsPage& page, int w, int h, UINT dpi) noexcept
{
    const int pad = ScaleDpi(12, dpi);
    const int gap = ScaleDpi(16, dpi);
    const int availW = std::max(ScaleDpi(600, dpi), w - pad * 2 - gap);
    const int leftW = availW * 58 / 100;
    const int rightW = availW - leftW;
    const int topY = ScaleDpi(38, dpi);
    const int lvH = std::max(ScaleDpi(180, dpi), h - ScaleDpi(210, dpi));

    if (page.listView.IsWindow())
        ::SetWindowPos(page.listView, nullptr, pad, topY, leftW, lvH, SWP_NOZORDER | SWP_NOACTIVATE);
    if (page.treeView.IsWindow())
        ::SetWindowPos(page.treeView, nullptr, pad + leftW + gap, topY, rightW, lvH, SWP_NOZORDER | SWP_NOACTIVATE);
    const int bottomY = topY + lvH + ScaleDpi(14, dpi);
    if (page.lblHeader.IsWindow())
        ::SetWindowPos(page.lblHeader, nullptr, pad, bottomY, leftW, ScaleDpi(20, dpi), SWP_NOZORDER | SWP_NOACTIVATE);
    if (page.header.IsWindow())
        ::SetWindowPos(page.header, nullptr, pad, bottomY + ScaleDpi(24, dpi), leftW, ScaleDpi(28, dpi), SWP_NOZORDER | SWP_NOACTIVATE);
    if (page.lblComboBoxEx.IsWindow())
        ::SetWindowPos(page.lblComboBoxEx, nullptr, pad, bottomY + ScaleDpi(66, dpi), leftW, ScaleDpi(20, dpi), SWP_NOZORDER | SWP_NOACTIVATE);
    if (page.comboBoxEx.IsWindow())
        ::SetWindowPos(page.comboBoxEx, nullptr, pad, bottomY + ScaleDpi(90, dpi), leftW, ScaleDpi(180, dpi), SWP_NOZORDER | SWP_NOACTIVATE);
    if (page.lblMiniTab.IsWindow())
        ::SetWindowPos(page.lblMiniTab, nullptr, pad + leftW + gap, bottomY, rightW, ScaleDpi(20, dpi), SWP_NOZORDER | SWP_NOACTIVATE);
    if (page.miniTab.IsWindow())
        ::SetWindowPos(page.miniTab, nullptr, pad + leftW + gap, bottomY + ScaleDpi(24, dpi), rightW, ScaleDpi(100, dpi), SWP_NOZORDER | SWP_NOACTIVATE);
}

void ResizeBarsPickersPage(BarsPickersPage& page, int w, int h, UINT dpi) noexcept
{
    const int pad = ScaleDpi(12, dpi);
    const int barW = std::max(ScaleDpi(480, dpi), w - pad * 2);
    if (page.reBar.IsWindow())
        ::SetWindowPos(page.reBar, nullptr, pad, ScaleDpi(30, dpi), barW, ScaleDpi(38, dpi), SWP_NOZORDER | SWP_NOACTIVATE);
    if (page.nestedStatusBar.IsWindow())
        ::SetWindowPos(page.nestedStatusBar, nullptr, pad, std::max(ScaleDpi(460, dpi), h - ScaleDpi(36, dpi)), barW, ScaleDpi(24, dpi), SWP_NOZORDER | SWP_NOACTIVATE);
}

void ResizeRichEditPopupsPage(RichEditPopupsPage& page, int w, int /*h*/, UINT dpi) noexcept
{
    const int pad = ScaleDpi(12, dpi);
    const int gap = ScaleDpi(20, dpi);
    const int halfW = std::max(ScaleDpi(280, dpi), (w - pad * 2 - gap) / 2);
    const int reH = ScaleDpi(220, dpi);
    if (page.richEdit20.IsWindow())
        ::SetWindowPos(page.richEdit20, nullptr, pad, ScaleDpi(34, dpi), halfW, reH, SWP_NOZORDER | SWP_NOACTIVATE);
    if (page.lblRichEdit50.IsWindow())
        ::SetWindowPos(page.lblRichEdit50, nullptr, pad + halfW + gap, ScaleDpi(10, dpi), halfW, ScaleDpi(20, dpi), SWP_NOZORDER | SWP_NOACTIVATE);
    if (page.richEdit50.IsWindow())
        ::SetWindowPos(page.richEdit50, nullptr, pad + halfW + gap, ScaleDpi(34, dpi), halfW, reH, SWP_NOZORDER | SWP_NOACTIVATE);
}

void ResizeEdgeCasesPage(EdgeCasesPage& page, int w, int /*h*/, UINT dpi) noexcept
{
    const int pad = ScaleDpi(12, dpi);
    const int rightX = ScaleDpi(496, dpi);
    const int rightW = std::max(ScaleDpi(260, dpi), w - rightX - pad);
    if (page.hexCanvas.IsWindow())
        ::SetWindowPos(page.hexCanvas, nullptr, rightX, ScaleDpi(34, dpi), rightW, ScaleDpi(150, dpi), SWP_NOZORDER | SWP_NOACTIVATE);
    if (page.namedSuperEdit.IsWindow())
        ::SetWindowPos(page.namedSuperEdit, nullptr, rightX, ScaleDpi(262, dpi), rightW, ScaleDpi(28, dpi), SWP_NOZORDER | SWP_NOACTIVATE);
}

void ResizeNativeBaselinePage(NativeBaselinePage& page, int w, int h, UINT dpi) noexcept
{
    const int pad = ScaleDpi(12, dpi);
    const int topY = ScaleDpi(260, dpi);
    const int botH = std::max(ScaleDpi(160, dpi), h - topY - pad);
    const int gap = ScaleDpi(20, dpi);
    const int lvW = std::max(ScaleDpi(300, dpi), (w - pad * 2 - gap) * 58 / 100);
    const int tvW = std::max(ScaleDpi(200, dpi), w - pad * 2 - gap - lvW);
    if (page.listView)
        ::SetWindowPos(page.listView, nullptr, pad, topY, lvW, botH, SWP_NOZORDER | SWP_NOACTIVATE);
    if (page.treeView)
        ::SetWindowPos(page.treeView, nullptr, pad + lvW + gap, topY, tvW, botH, SWP_NOZORDER | SWP_NOACTIVATE);
}

void ResizeInspectorPage(InspectorPage& page, int w, int h, UINT dpi) noexcept
{
    const int pad = ScaleDpi(12, dpi);
    const int topY = ScaleDpi(46, dpi);
    if (page.listView.IsWindow())
    {
        ::SetWindowPos(page.listView, nullptr, pad, topY,
            std::max(ScaleDpi(300, dpi), w - pad * 2),
            std::max(ScaleDpi(160, dpi), h - topY - pad),
            SWP_NOZORDER | SWP_NOACTIVATE);
    }
}

void HandleGalleryMeasureItem(MEASUREITEMSTRUCT* mis, UINT dpi) noexcept
{
    if (!mis)
        return;
    if (mis->CtlID == GalleryIds::kListBoxOwnerDraw)
        mis->itemHeight = static_cast<UINT>(ScaleDpi(24, dpi));
}

void HandleGalleryDrawItem(DRAWITEMSTRUCT* dis, UINT dpi) noexcept
{
    if (!dis || !dis->hDC)
        return;

    if (dis->CtlID == GalleryIds::kBtnOwnerDraw)
    {
        const bool selected = (dis->itemState & ODS_SELECTED) != 0;
        const bool disabled = (dis->itemState & ODS_DISABLED) != 0;
        const int state = disabled ? PBS_DISABLED : (selected ? PBS_PRESSED : PBS_HOT);

        HTHEME hTheme = ::OpenThemeData(dis->hwndItem, L"Button");
        if (hTheme)
        {
            auto closeTheme = wil::scope_exit([&] { ::CloseThemeData(hTheme); });
            ::DrawThemeBackground(hTheme, dis->hDC, BP_PUSHBUTTON, state, &dis->rcItem, nullptr);
        }
        else
        {
            ::DrawFrameControl(dis->hDC, &dis->rcItem, DFC_BUTTON,
                DFCS_BUTTONPUSH | (selected ? DFCS_PUSHED : 0));
        }

        // Акцентная левая полоска, показывающая owner-draw отрисовку.
        RECT stripe{ dis->rcItem.left + ScaleDpi(4, dpi), dis->rcItem.top + ScaleDpi(5, dpi),
                     dis->rcItem.left + ScaleDpi(10, dpi), dis->rcItem.bottom - ScaleDpi(5, dpi) };
        wil::unique_hbrush accent{ ::CreateSolidBrush(RGB(52, 120, 246)) };
        if (accent)
            ::FillRect(dis->hDC, &stripe, accent.get());

        ::SetBkMode(dis->hDC, TRANSPARENT);
        ::SetTextColor(dis->hDC, ::GetSysColor(disabled ? COLOR_GRAYTEXT : COLOR_BTNTEXT));
        RECT textRc = dis->rcItem;
        textRc.left += ScaleDpi(16, dpi);
        ::DrawTextW(dis->hDC, L"Owner-Draw ATL:BUTTON", -1, &textRc,
            DT_SINGLELINE | DT_VCENTER | DT_LEFT | DT_END_ELLIPSIS);

        if (dis->itemState & ODS_FOCUS)
        {
            RECT focusRc = dis->rcItem;
            ::InflateRect(&focusRc, -ScaleDpi(3, dpi), -ScaleDpi(3, dpi));
            ::DrawFocusRect(dis->hDC, &focusRc);
        }
        return;
    }

    if (dis->CtlID == GalleryIds::kListBoxOwnerDraw && dis->itemID != static_cast<UINT>(-1))
    {
        const bool selected = (dis->itemState & ODS_SELECTED) != 0;
        const COLORREF bgColor = selected ? ::GetSysColor(COLOR_HIGHLIGHT) : ::GetSysColor(COLOR_WINDOW);
        const COLORREF fgColor = selected ? ::GetSysColor(COLOR_HIGHLIGHTTEXT) : ::GetSysColor(COLOR_WINDOWTEXT);

        wil::unique_hbrush bgBrush{ ::CreateSolidBrush(bgColor) };
        if (bgBrush)
            ::FillRect(dis->hDC, &dis->rcItem, bgBrush.get());

        constexpr COLORREF swatches[] = {
            RGB(52, 120, 246), RGB(46, 160, 67), RGB(217, 152, 15),
            RGB(207, 68, 70), RGB(100, 116, 139), RGB(6, 182, 212)
        };
        const COLORREF swatchColor = swatches[dis->itemID % std::size(swatches)];
        const int pad = ScaleDpi(4, dpi);
        RECT swatch{ dis->rcItem.left + pad, dis->rcItem.top + pad,
                     dis->rcItem.left + pad + ScaleDpi(14, dpi), dis->rcItem.bottom - pad };
        wil::unique_hbrush swBrush{ ::CreateSolidBrush(swatchColor) };
        if (swBrush)
            ::FillRect(dis->hDC, &swatch, swBrush.get());

        wchar_t text[128]{};
        ::SendMessageW(dis->hwndItem, LB_GETTEXT, dis->itemID, reinterpret_cast<LPARAM>(text));
        ::SetBkColor(dis->hDC, bgColor);
        ::SetTextColor(dis->hDC, fgColor);
        ::SetBkMode(dis->hDC, OPAQUE);
        ::ExtTextOutW(dis->hDC, swatch.right + ScaleDpi(8, dpi), dis->rcItem.top + ScaleDpi(3, dpi),
            ETO_CLIPPED, &dis->rcItem, text, static_cast<UINT>(wcslen(text)), nullptr);

        if (dis->itemState & ODS_FOCUS)
            ::DrawFocusRect(dis->hDC, &dis->rcItem);
    }
}

void ApplyFontRecursive(HWND root, HFONT font) noexcept
{
    if (!root || !font)
        return;

    struct Ctx { HFONT font; };
    Ctx ctx{ font };
    ::EnumChildWindows(root, [](HWND child, LPARAM lp) -> BOOL {
        auto* c = reinterpret_cast<Ctx*>(lp);
        ::SendMessageW(child, WM_SETFONT, reinterpret_cast<WPARAM>(c->font), TRUE);
        return TRUE;
    }, reinterpret_cast<LPARAM>(&ctx));
}
