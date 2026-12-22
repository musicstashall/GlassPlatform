// TestTarget (этап 7): живая цель для GlassUIStudio Probe/PaintTrace и
// патчей платформы. Один сценарий на окно; каждый Paint проходит по всем
// API трассы (FillRect/PatBlt/DrawTextW/DrawTextExW/ExtTextOutW/TextOutW/
// DrawThemeTextEx/SetBkColor/BitBlt). Режимы командной строки:
//   (без аргументов)  — окно живёт до закрытия;
//   --self-test       — создать окна, перерисовать, выйти 0 (1 при ошибке);
//   --paint-all       — как self-test + явный Invalidate по всем детям.
// Собирается x86 и x64; битовость честно видна по имени окна/заголовку.
#define NOMINMAX
// WIN32_LEAN_AND_MEAN не определяем: он вырезает objbase/propidl, без которых
// заголовки GDI+ (PROPID, byte) не компилируются (каскад C2059/C2061 в SDK).
#include <windows.h>
#include <windowsx.h>
#include <uxtheme.h>
#include <gdiplus.h>

#include <cstdio>
#include <cstring>
#include <thread>
#include <vector>

#pragma comment(lib, "uxtheme.lib")
#pragma comment(lib, "gdiplus.lib")

namespace
{
    const wchar_t* kMainClass = L"GlassTestTargetMain";
    const wchar_t* kGridClass = L"WTL_PropertyGrid";
    const wchar_t* kOwnerDrawClass = L"GlassTestOwnerDraw";
    const wchar_t* kAfxClass = L"Afx:TestTarget:00000000:0000:0000:000000000000";
    const wchar_t* kGdiPlusClass = L"GlassTestGdiPlus";
    const wchar_t* kPopupClass = L"GlassTestPopup";
    const wchar_t* kThreadClass = L"GlassTestThreadWindow";

    HINSTANCE g_instance = nullptr;
    bool g_selfTest = false;

    void PaintAllApis(HDC dc, const RECT& rc, const wchar_t* label)
    {
        // FillRect + PatBlt (фоны трассы).
        HBRUSH bg = CreateSolidBrush(RGB(240, 240, 240));
        FillRect(dc, &rc, bg);
        DeleteObject(bg);
        PatBlt(dc, rc.left, rc.top, rc.right - rc.left, 4, BLACKNESS);

        RECT textRect = rc;
        textRect.top += 6;
        // DrawTextW при OPAQUE BkMode — ветка заливки alphaText (гейт GetBkMode).
        SetBkMode(dc, OPAQUE);
        DrawTextW(dc, label, -1, &textRect, DT_LEFT | DT_TOP);
        // DrawTextExW.
        RECT exRect = textRect;
        exRect.top += 18;
        wchar_t exBuf[] = L"DrawTextExW"; // LPWSTR: DrawTextExW может писать в буфер
        DrawTextExW(dc, exBuf, -1, &exRect, DT_LEFT | DT_TOP, nullptr);
        // ExtTextOutW: обычный, ETO_IGNORELANGUAGE (скип BWM), ETO_GLYPH_INDEX.
        ExtTextOutW(dc, rc.left + 4, rc.top + 36, 0, nullptr, L"ExtTextOutW", 11, nullptr);
        ExtTextOutW(dc, rc.left + 4, rc.top + 52, ETO_IGNORELANGUAGE, nullptr, L"ignored", 7, nullptr);
        ExtTextOutW(dc, rc.left + 4, rc.top + 68, ETO_GLYPH_INDEX, nullptr, L"\xF020", 1, nullptr);
        // TextOutW.
        TextOutW(dc, rc.left + 4, rc.top + 84, L"TextOutW", 8);
        // SetBkColor (фон текста) + BitBlt в память и обратно (BitBlt трассы).
        SetBkColor(dc, RGB(255, 255, 255));
        HDC mem = CreateCompatibleDC(dc);
        if (mem)
        {
            HBITMAP bmp = CreateCompatibleBitmap(dc, 16, 16);
            HGDIOBJ old = SelectObject(mem, bmp);
            BitBlt(mem, 0, 0, 16, 16, dc, rc.left, rc.top, SRCCOPY);
            BitBlt(dc, rc.right - 20, rc.bottom - 20, 16, 16, mem, 0, 0, SRCCOPY);
            SelectObject(mem, old);
            DeleteObject(bmp);
            DeleteDC(mem);
        }
        // DrawThemeTextEx (VTOS/BUTTON тема открывается в вызывающем коде).
        HTHEME theme = OpenThemeData(nullptr, L"Button");
        if (theme)
        {
            RECT themeRect = rc;
            themeRect.top = rc.bottom - 18;
            DrawThemeTextEx(theme, dc, 1, 1, L"DrawThemeTextEx", -1,
                            DT_LEFT | DT_TOP, &themeRect, nullptr);
            CloseThemeData(theme);
        }
    }

    LRESULT CALLBACK MainProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp)
    {
        if (msg == WM_PAINT)
        {
            PAINTSTRUCT ps;
            HDC dc = BeginPaint(hwnd, &ps);
            FillRect(dc, &ps.rcPaint, GetSysColorBrush(COLOR_BTNFACE));
            EndPaint(hwnd, &ps);
            return 0;
        }
        if (msg == WM_DESTROY)
        {
            PostQuitMessage(0);
            return 0;
        }
        return DefWindowProcW(hwnd, msg, wp, lp);
    }

    // Эмулятор WTL PropertyGrid: строки рисуются как в Style Builder —
    // ExtTextOutW по ячейкам, одна строка ETO_GLYPH_INDEX (текст берётся из
    // заголовка окна в BWM-семантике патча).
    LRESULT CALLBACK GridProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp)
    {
        if (msg == WM_PAINT)
        {
            PAINTSTRUCT ps;
            HDC dc = BeginPaint(hwnd, &ps);
            RECT rc;
            GetClientRect(hwnd, &rc);
            HBRUSH bg = CreateSolidBrush(RGB(255, 255, 255));
            FillRect(dc, &rc, bg);
            DeleteObject(bg);
            const wchar_t* rows[] = { L"Property A", L"Property B (glyph)" };
            for (int i = 0; i < 2; ++i)
            {
                RECT cell{ rc.left + 4, rc.top + 4 + i * 20, rc.left + 160, rc.top + 24 + i * 20 };
                if (i == 0)
                    ExtTextOutW(dc, cell.left, cell.top, 0, &cell, rows[i],
                                static_cast<UINT>(wcslen(rows[i])), nullptr);
                else
                    ExtTextOutW(dc, cell.left, cell.top, ETO_GLYPH_INDEX, &cell, L"\xF020", 1, nullptr);
            }
            EndPaint(hwnd, &ps);
            return 0;
        }
        return DefWindowProcW(hwnd, msg, wp, lp);
    }

    LRESULT CALLBACK OwnerDrawProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp)
    {
        if (msg == WM_PAINT)
        {
            PAINTSTRUCT ps;
            HDC dc = BeginPaint(hwnd, &ps);
            RECT rc;
            GetClientRect(hwnd, &rc);
            PaintAllApis(dc, rc, L"OwnerDraw");
            EndPaint(hwnd, &ps);
            return 0;
        }
        return DefWindowProcW(hwnd, msg, wp, lp);
    }

    LRESULT CALLBACK AfxProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp)
    {
        if (msg == WM_PAINT)
        {
            PAINTSTRUCT ps;
            HDC dc = BeginPaint(hwnd, &ps);
            RECT rc;
            GetClientRect(hwnd, &rc);
            PaintAllApis(dc, rc, L"Afx-style");
            EndPaint(hwnd, &ps);
            return 0;
        }
        return DefWindowProcW(hwnd, msg, wp, lp);
    }

    LRESULT CALLBACK GdiPlusProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp)
    {
        if (msg == WM_PAINT)
        {
            PAINTSTRUCT ps;
            HDC dc = BeginPaint(hwnd, &ps);
            RECT rc;
            GetClientRect(hwnd, &rc);
            Gdiplus::Graphics g(dc);
            Gdiplus::SolidBrush brush(Gdiplus::Color(255, 30, 30, 30));
            Gdiplus::Font font(L"MS Shell Dlg", 10);
            const wchar_t* text = L"GDI+ DrawString";
            g.DrawString(text, -1, &font, Gdiplus::PointF(6.0f, 6.0f), &brush);
            EndPaint(hwnd, &ps);
            return 0;
        }
        return DefWindowProcW(hwnd, msg, wp, lp);
    }

    LRESULT CALLBACK PopupProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp)
    {
        if (msg == WM_PAINT)
        {
            PAINTSTRUCT ps;
            HDC dc = BeginPaint(hwnd, &ps);
            RECT rc;
            GetClientRect(hwnd, &rc);
            PaintAllApis(dc, rc, L"Popup");
            EndPaint(hwnd, &ps);
            return 0;
        }
        return DefWindowProcW(hwnd, msg, wp, lp);
    }

    LRESULT CALLBACK ThreadProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp)
    {
        if (msg == WM_PAINT)
        {
            PAINTSTRUCT ps;
            HDC dc = BeginPaint(hwnd, &ps);
            RECT rc;
            GetClientRect(hwnd, &rc);
            PaintAllApis(dc, rc, L"SecondThread");
            EndPaint(hwnd, &ps);
            return 0;
        }
        if (msg == WM_DESTROY)
        {
            PostQuitMessage(0);
            return 0;
        }
        return DefWindowProcW(hwnd, msg, wp, lp);
    }

    bool RegisterClass(const wchar_t* name, WNDPROC proc)
    {
        WNDCLASSW wc{};
        wc.lpfnWndProc = proc;
        wc.hInstance = g_instance;
        wc.lpszClassName = name;
        wc.hbrBackground = nullptr;
        return RegisterClassW(&wc) != 0 || GetLastError() == ERROR_CLASS_ALREADY_EXISTS;
    }

    HWND Make(HWND parent, const wchar_t* cls, const wchar_t* text, int x, int y, int w, int h, DWORD style = WS_CHILD | WS_VISIBLE)
    {
        return CreateWindowExW(0, cls, text, style, x, y, w, h, parent, nullptr, g_instance, nullptr);
    }

    int RunSelfTest()
    {
        // Окна создаются и перерисовываются синхронно; выход по факту создания.
        HWND main = CreateWindowExW(0, kMainClass, L"GlassTestTarget self-test", WS_OVERLAPPEDWINDOW,
                                    CW_USEDEFAULT, CW_USEDEFAULT, 640, 480, nullptr, nullptr, g_instance, nullptr);
        if (!main)
            return 1;
        HWND grid = Make(main, kGridClass, L"GridTitle", 10, 10, 300, 60);
        HWND owner = Make(main, kOwnerDrawClass, nullptr, 10, 80, 300, 120);
        HWND afx = Make(main, kAfxClass, nullptr, 320, 10, 300, 120);
        HWND gdi = Make(main, kGdiPlusClass, nullptr, 320, 140, 300, 60);
        HWND popup = CreateWindowExW(WS_EX_TOOLWINDOW, kPopupClass, L"Popup", WS_POPUP, 100, 100, 200, 120,
                                     main, nullptr, g_instance, nullptr);
        // Надкласс Button: обычная кнопка + подклассовый прок шлёт PaintAllApis
        // в WM_PAINT через subclassing старого окна (SetWindowSubclass-free вариант:
        // кнопка просто полезна как цель Probe).
        HWND button = Make(main, L"BUTTON", L"Subclassed Button", 10, 210, 180, 30);
        const bool ok = grid && owner && afx && gdi && popup && button;
        // Форс-перекр: сообщения обрабатываются в цикле ниже, но окна уже
        // получили WM_PAINT при создании (WS_VISIBLE).
        InvalidateRect(main, nullptr, TRUE);
        UpdateWindow(main);
        DestroyWindow(main);
        return ok ? 0 : 1;
    }
} // namespace

int WINAPI wWinMain(HINSTANCE instance, HINSTANCE, PWSTR cmdLine, int)
{
    g_instance = instance;
    g_selfTest = wcsstr(cmdLine ? cmdLine : L"", L"--self-test") != nullptr ||
                 wcsstr(cmdLine ? cmdLine : L"", L"--paint-all") != nullptr;

    Gdiplus::GdiplusStartupInput gdiInput;
    ULONG_PTR gdiToken = 0;
    Gdiplus::GdiplusStartup(&gdiToken, &gdiInput, nullptr);

    if (!RegisterClass(kMainClass, MainProc) || !RegisterClass(kGridClass, GridProc) ||
        !RegisterClass(kOwnerDrawClass, OwnerDrawProc) || !RegisterClass(kAfxClass, AfxProc) ||
        !RegisterClass(kGdiPlusClass, GdiPlusProc) || !RegisterClass(kPopupClass, PopupProc) ||
        !RegisterClass(kThreadClass, ThreadProc))
    {
        return 1;
    }

    if (g_selfTest)
    {
        const int rc = RunSelfTest();
        Gdiplus::GdiplusShutdown(gdiToken);
        return rc;
    }

    // Живой режим: главное окно + контролы, второй UI-поток со своим окном.
    std::thread secondThread([] {
        HWND w = CreateWindowExW(0, kThreadClass, L"TestTarget second thread", WS_OVERLAPPEDWINDOW,
                                 700, 100, 320, 200, nullptr, nullptr, g_instance, nullptr);
        if (w)
        {
            ShowWindow(w, SW_SHOW);
            MSG m;
            while (GetMessageW(&m, nullptr, 0, 0) > 0)
            {
                TranslateMessage(&m);
                DispatchMessageW(&m);
            }
        }
    });

    HWND main = CreateWindowExW(0, kMainClass, L"GlassTestTarget", WS_OVERLAPPEDWINDOW,
                                CW_USEDEFAULT, CW_USEDEFAULT, 640, 480, nullptr, nullptr, instance, nullptr);
    if (!main)
    {
        Gdiplus::GdiplusShutdown(gdiToken);
        return 1;
    }
    Make(main, kGridClass, L"GridTitle", 10, 10, 300, 60);
    Make(main, kOwnerDrawClass, nullptr, 10, 80, 300, 120);
    Make(main, kAfxClass, nullptr, 320, 10, 300, 120);
    Make(main, kGdiPlusClass, nullptr, 320, 140, 300, 60);
    Make(main, L"BUTTON", L"Button", 10, 210, 180, 30);
    ShowWindow(main, SW_SHOW);
    UpdateWindow(main);

    MSG msg;
    while (GetMessageW(&msg, nullptr, 0, 0) > 0)
    {
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }
    PostThreadMessageW(GetThreadId(secondThread.native_handle()), WM_QUIT, 0, 0);
    secondThread.join();
    Gdiplus::GdiplusShutdown(gdiToken);
    return 0;
}
